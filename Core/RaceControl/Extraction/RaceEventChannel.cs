using System.Runtime.InteropServices;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.Extraction;

/// <summary>
/// Event channel from the telemetry thread (one writer) to the history thread (one reader): a lock-free SPSC ring of
/// <see cref="DefaultCapacity"/> fixed-size drafts (05 §7.1, §12; contract <see cref="IRaceEventChannel"/>, CORE-01).
/// <para>
/// <b>Writer never waits</b> (05 §1 p.3, B-03): no locks, no spinning, no allocation on the steady path. A draft that does
/// not fit is dropped and counted; losses accumulate in one <see cref="AccumulatedGap"/> per source generation.
/// </para>
/// <para>
/// <b>ExtractorSeq</b> (05 §7.2): every draft offered to the channel (written or dropped) and every draft accounted by
/// <see cref="AccountDropped"/> consumes the next number, starting at 1; the counter never resets in the process (a new
/// generation or a reconnection continues it). A gap marker carries no number of its own: its <c>ExtractorSeq</c> equals
/// the <c>ToExtractorSeq</c> of the gap it closes. Hence the reader's continuity rule (05 §7.1): with <c>expected</c> = last
/// seen + 1, a data draft has <c>ExtractorSeq == expected</c>; a marker has <c>FromExtractorSeq == expected</c> and
/// <c>ExtractorSeq == ToExtractorSeq</c>. Any other jump is a writer bug. The counter is <c>uint</c> by contract; after
/// 2³² − 1 numbers (≈ 50 days at 1 000 events/s) it wraps and gap bounds are clamped to <see cref="uint.MaxValue"/>, while
/// the loss counts stay exact (u64).
/// </para>
/// <para>
/// <b>Gaps</b> (05 §7.1, §7.5, amendment C):
/// <list type="bullet">
/// <item>While a gap is open, a draft is written only if the ring has room for every pending marker plus the draft
/// (≥ 2 slots for one gap); then <c>TelemetryGapDetected{ChannelOverflow, from, to, dropped}</c> goes first.</item>
/// <item><see cref="AccountDropped"/> (frame buffer overflow) joins the same open gap and writes the marker at once when
/// the ring has a free slot.</item>
/// <item><see cref="BeginGeneration"/> closes the open gap in the old generation; its marker is written before any draft of
/// the new generation. If the ring is full, closed gaps wait in order (FIFO) and are written first when room appears.</item>
/// <item><see cref="Complete"/> hands every unreported gap to the reader past the ring (<see cref="TryTakeFinalGap"/>).
/// Complete is final: later drafts are not delivered; they are still numbered and counted in <see cref="DroppedTotal"/>
/// and <see cref="RaceEventChannelState.PendingGap"/>.</item>
/// </list>
/// </para>
/// <para>
/// <b>Reader</b> (history thread): drain with <see cref="Drain"/> until it returns 0, then wait on
/// <see cref="DataAvailable"/> (≤ 250 ms). After <see cref="RaceEventChannelState.IsCompleted"/>: drain the ring to the end,
/// then call <see cref="TryTakeFinalGap"/> until it returns false (gaps come oldest first).
/// </para>
/// <para>Dispose only after both threads have stopped using the channel.</para>
/// </summary>
public sealed class RaceEventChannel : IRaceEventChannel, IDisposable
{
    /// <summary>8192 slots (05 §7.1, B-16).</summary>
    public const int DefaultCapacity = 8192;

    private readonly RaceEventDraft[] _ring;
    private readonly int _mask;
    private readonly AutoResetEvent _dataAvailable = new(false);

    // Ring positions (monotonic, never wrap in practice). Each on its own cache line: the writer owns _tail, the reader _head.
    private PaddedLong _tail;
    private PaddedLong _head;

    // ---- writer state (telemetry thread). Read by other threads only through State (seqlock) or DroppedTotal.
    private int _stateVersion;          // seqlock: odd while the writer changes the fields below
    private ulong _nextSeq = 1;         // internal 64-bit counter; ExtractorSeq = low 32 bits
    private uint _lastSeq;
    private long _generation;
    private AccumulatedGap _openGap = AccumulatedGap.Empty(0);
    private int _openGapSessionNum;
    private RaceEventSource _openGapSource;
    private int _lastSessionNum;
    private RaceEventSource _lastSource;
    private readonly Queue<ClosedGap> _closedGaps = new(4); // closed in an older generation, marker not written yet
    private ulong _droppedTotal;
    private int _completed;             // 0/1, published after _finalGaps
    private AccumulatedGap[]? _finalGaps;

    // ---- reader state (history thread).
    private int _finalTaken;

    public RaceEventChannel(int capacity = DefaultCapacity)
    {
        if (capacity < 2 || (capacity & (capacity - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(capacity), "capacity must be a power of two ≥ 2");
        _ring = new RaceEventDraft[capacity];
        _mask = capacity - 1;
    }

    public int Capacity => _ring.Length;

    /// <summary>Drafts in the ring right now (approximate when read from a third thread).</summary>
    public int Count => (int)(Volatile.Read(ref _tail.Value) - Volatile.Read(ref _head.Value));

    public WaitHandle DataAvailable => _dataAvailable;

    public ulong DroppedTotal => Volatile.Read(ref _droppedTotal);

    // ================================================================ writer

    public bool TryWrite(in RaceEventDraft draft)
    {
        BeginMutation();
        try
        {
            _lastSessionNum = draft.Header.SessionNum;
            _lastSource = draft.Source;

            if (_completed == 0)
            {
                long tail = _tail.Value;
                long head = Volatile.Read(ref _head.Value);
                int free = _ring.Length - (int)(tail - head);
                int markers = _closedGaps.Count + (_openGap.IsEmpty ? 0 : 1);
                if (free >= markers + 1)
                {
                    long t = tail;
                    while (_closedGaps.TryDequeue(out var closed)) PutMarker(ref t, closed);
                    if (!_openGap.IsEmpty) PutMarker(ref t, CloseOpenGap());

                    uint seq = TakeSeq();
                    ref var slot = ref _ring[(int)t & _mask];
                    slot = draft;
                    slot.Header = slot.Header with { ExtractorSeq = seq };
                    t++;
                    Publish(tail, t);
                    return true;
                }
            }

            ulong dropped = _nextSeq;
            TakeSeq();
            double time = draft.Header.SessionTime;
            AddToOpenGap(dropped, dropped, 1, time, time, draft.Header.SessionNum, draft.Source);
            return false;
        }
        finally
        {
            EndMutation();
        }
    }

    public void AccountDropped(int count, double fromSessionTime, double toSessionTime)
    {
        if (count <= 0) return;
        BeginMutation();
        try
        {
            ulong from = _nextSeq;
            _nextSeq += (ulong)count;
            ulong to = _nextSeq - 1;
            _lastSeq = unchecked((uint)to);
            AddToOpenGap(from, to, (ulong)count, fromSessionTime, toSessionTime, _lastSessionNum, _lastSource);
            if (_completed == 0) FlushMarkers();
        }
        finally
        {
            EndMutation();
        }
    }

    public void BeginGeneration(long sourceGeneration)
    {
        if (sourceGeneration == _generation) return;
        BeginMutation();
        try
        {
            if (!_openGap.IsEmpty) _closedGaps.Enqueue(CloseOpenGap());
            _generation = sourceGeneration;
            _openGap = AccumulatedGap.Empty(sourceGeneration);
            if (_completed == 0) FlushMarkers();
        }
        finally
        {
            EndMutation();
        }
    }

    public void Complete()
    {
        if (_completed != 0) return;
        BeginMutation();
        try
        {
            if (!_openGap.IsEmpty) _closedGaps.Enqueue(CloseOpenGap());
            var final = new AccumulatedGap[_closedGaps.Count];
            for (int i = 0; i < final.Length; i++) final[i] = _closedGaps.Dequeue().Gap;
            _finalGaps = final;
            Volatile.Write(ref _completed, 1);
        }
        finally
        {
            EndMutation();
        }
        _dataAvailable.Set();
    }

    // ================================================================ reader

    public int Drain(Span<RaceEventDraft> into)
    {
        long head = _head.Value;
        long tail = Volatile.Read(ref _tail.Value);
        int n = (int)Math.Min(tail - head, into.Length);
        if (n <= 0) return 0;

        int start = (int)head & _mask;
        int first = Math.Min(n, _ring.Length - start);
        var a = _ring.AsSpan(start, first);
        a.CopyTo(into);
        a.Clear(); // release attachment references before the slots are handed back to the writer
        if (first < n)
        {
            var b = _ring.AsSpan(0, n - first);
            b.CopyTo(into[first..]);
            b.Clear();
        }
        // Full fence: the writer's empty→non-empty check (Publish) and this release must not be reordered with the next
        // read of _tail, or a wake-up could be missed (Dekker pair with Publish).
        Interlocked.Exchange(ref _head.Value, head + n);
        return n;
    }

    public bool TryTakeFinalGap(out AccumulatedGap gap)
    {
        if (Volatile.Read(ref _completed) != 0)
        {
            var final = Volatile.Read(ref _finalGaps)!;
            if (_finalTaken < final.Length)
            {
                gap = final[_finalTaken++];
                return true;
            }
        }
        gap = default;
        return false;
    }

    /// <summary>Consistent snapshot (seqlock: the reader retries, the writer never waits).</summary>
    public RaceEventChannelState State
    {
        get
        {
            var spin = new SpinWait();
            while (true)
            {
                int v1 = Volatile.Read(ref _stateVersion);
                if ((v1 & 1) == 0)
                {
                    uint lastSeq = _lastSeq;
                    ulong dropped = _droppedTotal;
                    long generation = _generation;
                    var gap = _openGap;
                    bool completed = _completed != 0;
                    long tail = _tail.Value;
                    Interlocked.MemoryBarrier();
                    if (Volatile.Read(ref _stateVersion) == v1)
                    {
                        long head = Volatile.Read(ref _head.Value);
                        int count = (int)Math.Clamp(tail - head, 0, _ring.Length);
                        return new RaceEventChannelState(_ring.Length, count, lastSeq, dropped, generation, gap, completed);
                    }
                }
                spin.SpinOnce(sleep1Threshold: -1);
            }
        }
    }

    public void Dispose() => _dataAvailable.Dispose();

    // ================================================================ internals (writer)

    private uint TakeSeq()
    {
        uint seq = unchecked((uint)_nextSeq);
        _nextSeq++;
        _lastSeq = seq;
        return seq;
    }

    private void AddToOpenGap(ulong from, ulong to, ulong count, double fromTime, double toTime, int sessionNum, in RaceEventSource source)
    {
        if (_openGap.IsEmpty)
        {
            _openGapSessionNum = sessionNum;
            _openGapSource = source;
        }
        _openGap = _openGap.AddRange(ClampSeq(from), ClampSeq(to), count, fromTime, toTime);
        Volatile.Write(ref _droppedTotal, unchecked(_droppedTotal + count));
    }

    private static uint ClampSeq(ulong seq) => seq > uint.MaxValue ? uint.MaxValue : (uint)seq;

    private ClosedGap CloseOpenGap()
    {
        var closed = new ClosedGap(_openGap, _openGapSessionNum, _openGapSource);
        _openGap = AccumulatedGap.Empty(_generation);
        return closed;
    }

    /// <summary>Writes waiting markers while there is room (closed gaps first, then the open one). No draft follows.</summary>
    private void FlushMarkers()
    {
        long tail = _tail.Value;
        int free = _ring.Length - (int)(tail - Volatile.Read(ref _head.Value));
        long t = tail;
        while (free > 0 && _closedGaps.Count > 0)
        {
            PutMarker(ref t, _closedGaps.Dequeue());
            free--;
        }
        if (free > 0 && _closedGaps.Count == 0 && !_openGap.IsEmpty) PutMarker(ref t, CloseOpenGap());
        if (t != tail) Publish(tail, t);
    }

    private void PutMarker(ref long t, in ClosedGap closed)
    {
        ref var slot = ref _ring[(int)t & _mask];
        slot = closed.Gap.ToMarker(closed.SessionNum, closed.Source);
        // The marker stands for the range it closes: ExtractorSeq = ToExtractorSeq (see the class summary).
        slot.Header = slot.Header with { ExtractorSeq = closed.Gap.ToExtractorSeq };
        t++;
    }

    /// <summary>Releases the written slots to the reader; signals when the reader may have seen the ring empty.</summary>
    private void Publish(long oldTail, long newTail)
    {
        // Full fence (Dekker pair with Drain): if the reader has already consumed everything before oldTail it may be
        // about to wait, so it must be woken. Otherwise it is still draining and will see the new slots itself.
        Interlocked.Exchange(ref _tail.Value, newTail);
        if (Volatile.Read(ref _head.Value) >= oldTail) _dataAvailable.Set();
    }

    private void BeginMutation() => Interlocked.Increment(ref _stateVersion);

    private void EndMutation() => Volatile.Write(ref _stateVersion, _stateVersion + 1);

    private readonly record struct ClosedGap(AccumulatedGap Gap, int SessionNum, RaceEventSource Source);

    /// <summary>A long alone on a 128-byte block, so the writer's and the reader's positions do not share a cache line.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct PaddedLong
    {
        [FieldOffset(64)] public long Value;
    }
}

namespace ApexHUD.Core.RaceControl.Contracts;

/// <summary>
/// Per-frame event buffer of <c>SnapshotBuilder</c> (05 §5, 11 §3.1): a preallocated array of
/// <see cref="DefaultCapacity"/> drafts, cleared at the start of <c>Build</c> and read by <c>TelemetryService</c> after it.
/// Single-threaded (telemetry thread). Writing never allocates and never throws on a full buffer.
/// <para>
/// Overflow (05 §7.5, amendment C): drafts that do not fit are not lost silently. The buffer counts them and keeps the
/// session-time bounds; whoever transfers the frame into the channel folds them into the channel's accumulated gap
/// (<see cref="IRaceEventChannel.AccountDropped"/>), so they end up in one <c>TelemetryGapDetected{ChannelOverflow}</c>.
/// </para>
/// </summary>
public sealed class RaceEventBuffer
{
    /// <summary>256 events per frame (05 §5).</summary>
    public const int DefaultCapacity = 256;

    private readonly RaceEventDraft[] _items;
    private int _count;

    public RaceEventBuffer(int capacity = DefaultCapacity)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _items = new RaceEventDraft[capacity];
        ResetOverflow();
    }

    public int Capacity => _items.Length;
    public int Count => _count;

    /// <summary>Drafts refused since the last <see cref="Clear"/>.</summary>
    public int OverflowCount { get; private set; }
    /// <summary>Smallest session time of a refused draft; NaN when none.</summary>
    public double OverflowFromSessionTime { get; private set; }
    /// <summary>Largest session time of a refused draft; NaN when none.</summary>
    public double OverflowToSessionTime { get; private set; }

    /// <summary>The drafts of this frame in insertion order.</summary>
    public ReadOnlySpan<RaceEventDraft> Items => new(_items, 0, _count);

    public ref readonly RaceEventDraft this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_count) throw new ArgumentOutOfRangeException(nameof(index));
            return ref _items[index];
        }
    }

    /// <summary>Start of a frame: empties the buffer and the overflow record. References to attachments are released.</summary>
    public void Clear()
    {
        Array.Clear(_items, 0, _count);
        _count = 0;
        ResetOverflow();
    }

    /// <summary>Copies the draft into the next slot. On a full buffer records the overflow and returns false.</summary>
    public bool TryAdd(in RaceEventDraft draft)
    {
        if (_count < _items.Length)
        {
            _items[_count++] = draft;
            return true;
        }

        double t = draft.Header.SessionTime;
        if (OverflowCount == 0)
        {
            OverflowFromSessionTime = t;
            OverflowToSessionTime = t;
        }
        else
        {
            if (t < OverflowFromSessionTime) OverflowFromSessionTime = t;
            if (t > OverflowToSessionTime) OverflowToSessionTime = t;
        }
        OverflowCount++;
        return false;
    }

    private void ResetOverflow()
    {
        OverflowCount = 0;
        OverflowFromSessionTime = double.NaN;
        OverflowToSessionTime = double.NaN;
    }
}

namespace ApexHUD.Core.RaceControl.Contracts;

/// <summary>
/// Event channel from the telemetry thread (single writer) to the history thread (single reader), 05 §7.1, §12.
/// Implementation: TEL-01 (SPSC ring of 8192, lock-free). Contract:
/// <list type="bullet">
/// <item>The writer never blocks or waits (05 §1 p.3, B-03). Every draft offered to the channel consumes one
/// <c>ExtractorSeq</c>, which the channel stamps into the stored copy, whether it is delivered or dropped.</item>
/// <item>A dropped draft extends the <see cref="AccumulatedGap"/>; when ≥ 2 slots are free again the channel first writes
/// <c>TelemetryGapDetected{ChannelOverflow, from, to, dropped}</c> (05 §7.1), then new drafts.</item>
/// <item>Losses before the channel (RaceEventBuffer overflow) join the same accumulated gap (05 §7.5).</item>
/// <item>On <see cref="Complete"/> a pending gap is handed to the reader past the ring (<see cref="TryTakeFinalGap"/>);
/// on <see cref="BeginGeneration"/> a pending gap is closed in the old generation before any event of the new one (05 §7.5).</item>
/// </list>
/// </summary>
public interface IRaceEventChannel
{
    /// <summary>Writer: copies the draft into the ring. Never blocks; false = dropped and counted (05 §7.1).</summary>
    bool TryWrite(in RaceEventDraft draft);

    /// <summary>
    /// Writer: accounts <paramref name="count"/> drafts lost before reaching the channel (frame buffer overflow,
    /// <see cref="RaceEventBuffer.OverflowCount"/>). They consume <c>ExtractorSeq</c> values and join the accumulated gap.
    /// </summary>
    void AccountDropped(int count, double fromSessionTime, double toSessionTime);

    /// <summary>Writer: the source generation changed (05 §3.3). A pending gap stays in the old generation (05 §7.5).</summary>
    void BeginGeneration(long sourceGeneration);

    /// <summary>Writer: no more drafts (source closed / shutdown). The pending gap becomes the final gap for the reader.</summary>
    void Complete();

    /// <summary>Reader: moves up to <c>into.Length</c> drafts out of the ring; returns how many. History thread only.</summary>
    int Drain(Span<RaceEventDraft> into);

    /// <summary>Reader: after <see cref="Complete"/>, takes the gap that could not be written into the ring.</summary>
    bool TryTakeFinalGap(out AccumulatedGap gap);

    /// <summary>Signalled when drafts or the final gap are available; the reader waits ≤ 250 ms (05 §7.1).</summary>
    WaitHandle DataAvailable { get; }

    /// <summary>Total drafts lost in this process (u64, never saturates, 05 §7.5).</summary>
    ulong DroppedTotal { get; }

    /// <summary>Consistent snapshot of the channel state for diagnostics and the reader (05 §7.5).</summary>
    RaceEventChannelState State { get; }
}

/// <summary>
/// Channel state (05 §7.5, amendment C): the accumulated gap with from/to <c>ExtractorSeq</c> and session time,
/// dropped count (u64) and source generation.
/// </summary>
public readonly record struct RaceEventChannelState(
    int Capacity,
    int Count,
    uint LastExtractorSeq,
    ulong DroppedTotal,
    long SourceGeneration,
    AccumulatedGap PendingGap,
    bool IsCompleted);

/// <summary>
/// Losses not yet reported by a marker (05 §7.1, §7.5): one gap with the minimum and maximum <c>ExtractorSeq</c> and
/// session time of the lost drafts, their exact count (u64) and the source generation they belong to.
/// Pure value; <see cref="Add"/> and <see cref="AddRange"/> return a new gap.
/// </summary>
public readonly record struct AccumulatedGap(
    uint FromExtractorSeq,
    uint ToExtractorSeq,
    double FromSessionTime,
    double ToSessionTime,
    ulong Dropped,
    long SourceGeneration)
{
    /// <summary>No losses in <paramref name="sourceGeneration"/>.</summary>
    public static AccumulatedGap Empty(long sourceGeneration) => new(0, 0, double.NaN, double.NaN, 0, sourceGeneration);

    public bool IsEmpty => Dropped == 0;

    /// <summary>Adds one lost draft.</summary>
    public AccumulatedGap Add(uint extractorSeq, double sessionTime) => AddRange(extractorSeq, extractorSeq, 1, sessionTime, sessionTime);

    /// <summary>Adds <paramref name="count"/> lost drafts with the given bounds. Bounds widen to min/max; the count adds without saturation.</summary>
    public AccumulatedGap AddRange(uint fromExtractorSeq, uint toExtractorSeq, ulong count, double fromSessionTime, double toSessionTime)
    {
        if (count == 0) return this;
        if (toExtractorSeq < fromExtractorSeq) throw new ArgumentOutOfRangeException(nameof(toExtractorSeq));
        if (IsEmpty)
            return this with
            {
                FromExtractorSeq = fromExtractorSeq, ToExtractorSeq = toExtractorSeq,
                FromSessionTime = fromSessionTime, ToSessionTime = toSessionTime, Dropped = count,
            };
        return this with
        {
            FromExtractorSeq = Math.Min(FromExtractorSeq, fromExtractorSeq),
            ToExtractorSeq = Math.Max(ToExtractorSeq, toExtractorSeq),
            FromSessionTime = MinTime(FromSessionTime, fromSessionTime),
            ToSessionTime = MaxTime(ToSessionTime, toSessionTime),
            Dropped = unchecked(Dropped + count),
        };
    }

    /// <summary>
    /// The marker draft <c>TelemetryGapDetected{ChannelOverflow}</c> for this gap. Header time = start of the gap, so a
    /// state rebuilt for any moment inside the gap already shows it (05 §9.3).
    /// </summary>
    public RaceEventDraft ToMarker(int sessionNum, RaceEventSource source = default)
    {
        if (IsEmpty) throw new InvalidOperationException("empty gap has no marker");
        var payload = new TelemetryGapPayload
        {
            Reason = GapReason.ChannelOverflow,
            FromSessionTime = FromSessionTime, ToSessionTime = ToSessionTime,
            FromExtractorSeq = FromExtractorSeq, ToExtractorSeq = ToExtractorSeq,
            Dropped = Dropped, SourceGeneration = SourceGeneration,
        };
        double t = double.IsNaN(FromSessionTime) ? 0 : FromSessionTime;
        return RaceEventDraft.Create(RaceEventKind.TelemetryGapDetected, t, sessionNum, -1, -1,
            ValueOrigin.Observed, EventQuality.None, in payload, null, source with { SourceGeneration = SourceGeneration });
    }

    private static double MinTime(double a, double b) => double.IsNaN(a) ? b : double.IsNaN(b) ? a : Math.Min(a, b);
    private static double MaxTime(double a, double b) => double.IsNaN(a) ? b : double.IsNaN(b) ? a : Math.Max(a, b);
}

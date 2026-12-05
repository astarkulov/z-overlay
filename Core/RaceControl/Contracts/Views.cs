namespace ApexHUD.Core.RaceControl.Contracts;

/// <summary>
/// Read side of the history for the strategy, the composer and the UI (05 §12). Implementation: HistoryEngine (HIST-03).
/// </summary>
public interface IHistoryView
{
    /// <summary>Latest immutable state, published with <c>Volatile.Write</c>; read with <c>Volatile.Read</c>.</summary>
    RaceHistoryState Current { get; }

    /// <summary>Monotonic version; increments on every applied batch.</summary>
    long Version { get; }

    /// <summary>Raised on the history thread. Subscribers only set a flag — no work, no waiting (05 §12).</summary>
    event Action<long>? VersionChanged;
}

/// <summary>Command entry for the UI (05 §6.3, §12). Only the UI thread writes; queue of 1024 (HIST-03).</summary>
public interface IRaceCommandSink
{
    /// <summary>false → the UI shows an error and nothing was applied (10 §5.3).</summary>
    bool TryEnqueue(RaceCommand command);
}

/// <summary>Latest strategy snapshot (05 §8, §12). Implementation: StrategyEngine (MATH-02).</summary>
public interface IStrategyView
{
    /// <summary>Null until the first computation.</summary>
    StrategySnapshot? Current { get; }
}

/// <summary>
/// Volatile slot of the latest <see cref="LiveRaceSample"/> (05 §2, §5): last writer wins. Written by the telemetry thread
/// (TEL-04), read by the strategy and the composer, which never call telemetry engines.
/// </summary>
public interface ILiveRaceSampleView
{
    LiveRaceSample? Current { get; }
}

/// <summary>
/// Window density (10 §12, amendment E): one set of size tokens per mode. UX-07 minimums hold in every mode.
/// Settings default: <see cref="Comfortable"/> (04 §10). Values match the shortcuts Ctrl+Alt+1…3.
/// </summary>
public enum DensityMode : byte
{
    /// <summary>Density of the mock-ups.</summary>
    Compact = 1,
    Comfortable = 2,
    Large = 3,
}

/// <summary>UI scale limits of the window (04 §10 <c>UiScale</c>, 10 §12): 80…200 % in steps of 10, default 100 %.</summary>
public static class UiScaleLimits
{
    public const int MinPercent = 80;
    public const int MaxPercent = 200;
    public const int StepPercent = 10;
    public const int DefaultPercent = 100;
}

/// <summary>Display hints attached to a value. The UI decides the text; the model never formats numbers (10 §12).</summary>
[Flags]
public enum ValueFlags : ushort
{
    None = 0,
    /// <summary>Lower bound only: "≥ n" (partial history, 04 §3 p.2).</summary>
    AtLeast = 1,
    /// <summary>Not final yet (e.g. pit net loss before 3 clean laps, 07 §4.3).</summary>
    Provisional = 2,
    /// <summary>Under caution: assumption less accurate (07 §7).</summary>
    UnderCaution = 4,
    /// <summary>Deviation over the alert threshold (07 §4.4).</summary>
    Anomaly = 8,
    PersonalBest = 16,
    ClassBest = 32,
    /// <summary>Slow lap (pit, traffic) — shown muted (10 §4.1).</summary>
    Slow = 64,
    /// <summary>Visit not observed yet: "ждёт ✎" (10 §4.1, LT-26).</summary>
    AwaitingMark = 128,
    /// <summary>Some input was Stale/Lost; the range was widened (07 §9 p.4).</summary>
    InputsStale = 256,
    /// <summary>Live columns warming up after a seek (05 §9.2 p.6).</summary>
    WarmingUp = 512,
    /// <summary>Outcome ambiguous (e.g. leader at the time limit, 07 §8.2).</summary>
    Ambiguous = 1024,
}

/// <summary>
/// One value with its origin and freshness (03 §2, 04 §3). Unknown is represented by <see cref="ValueOrigin.Unknown"/>
/// and NaN, never by 0: <see cref="IsKnown"/> is false for both <see cref="Unknown"/> and <c>default</c>.
/// Integral quantities (positions, laps, counts) are whole numbers. Units: seconds, laps, litres.
/// </summary>
public readonly record struct ValueCell(double Value, ValueOrigin Origin, Freshness Freshness, ValueFlags Flags = ValueFlags.None)
{
    public static ValueCell Unknown => new(double.NaN, ValueOrigin.Unknown, Freshness.Fresh);

    /// <summary>True when there is a number to show.</summary>
    public bool IsKnown => Origin != ValueOrigin.Unknown && double.IsFinite(Value);

    /// <summary>A known value; throws on <see cref="ValueOrigin.Unknown"/> or a non-finite number.</summary>
    public static ValueCell Known(double value, ValueOrigin origin, Freshness freshness, ValueFlags flags = ValueFlags.None)
    {
        if (origin == ValueOrigin.Unknown) throw new ArgumentOutOfRangeException(nameof(origin), "use ValueCell.Unknown");
        if (!double.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value));
        return new ValueCell(value, origin, freshness, flags);
    }
}

/// <summary>
/// Estimate or prediction as a range with a central value (04 §3 p.3, 07 §9): "P2 (P2–P4)", "2 (2–3)", "54–57".
/// <see cref="Hi"/> may be +∞ for an open upper end ("≥ n"). Not a probability.
/// </summary>
public readonly record struct RangeCell(
    double Lo, double Mid, double Hi, ValueOrigin Origin, Freshness Freshness, Strength Strength, ValueFlags Flags = ValueFlags.None)
{
    public static RangeCell Unknown => new(double.NaN, double.NaN, double.NaN, ValueOrigin.Unknown, Freshness.Fresh, Strength.None);

    public bool IsKnown => Origin != ValueOrigin.Unknown && double.IsFinite(Lo) && double.IsFinite(Mid) && !double.IsNaN(Hi);

    /// <summary>A known range; requires finite <c>lo ≤ mid ≤ hi</c> (hi may be +∞).</summary>
    public static RangeCell Known(double lo, double mid, double hi, ValueOrigin origin, Freshness freshness, Strength strength, ValueFlags flags = ValueFlags.None)
    {
        if (origin == ValueOrigin.Unknown) throw new ArgumentOutOfRangeException(nameof(origin), "use RangeCell.Unknown");
        if (!double.IsFinite(lo) || !double.IsFinite(mid) || double.IsNaN(hi) || double.IsNegativeInfinity(hi))
            throw new ArgumentOutOfRangeException(nameof(mid));
        if (lo > mid || mid > hi) throw new ArgumentOutOfRangeException(nameof(mid), "range must satisfy lo ≤ mid ≤ hi");
        return new RangeCell(lo, mid, hi, origin, freshness, strength, flags);
    }
}

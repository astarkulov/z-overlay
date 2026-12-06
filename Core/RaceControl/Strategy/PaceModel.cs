using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.Strategy;

/// <summary>
/// First pass of the pace model (07 §6.2) kept for tests and explanations: centre, MAD, σ̂ and the outlier band
/// before the single exclusion, and the laps that were excluded. NaN when there were no laps.
/// </summary>
public sealed record PaceAnalysis
{
    /// <summary>c of the first pass (median of the window), s/lap.</summary>
    public double FirstCenter { get; init; } = double.NaN;
    /// <summary>MAD of the first pass, s.</summary>
    public double FirstMad { get; init; } = double.NaN;
    /// <summary>σ̂ = 1.4826·MAD of the first pass, s.</summary>
    public double FirstSigma { get; init; } = double.NaN;
    /// <summary>Outlier band max(3σ̂, 0.015·c) of the first pass, s.</summary>
    public double Band { get; init; } = double.NaN;
    /// <summary>Window laps (chronological) before the exclusion.</summary>
    public IReadOnlyList<double> Window { get; init; } = Array.Empty<double>();
    /// <summary>Laps excluded as outliers (chronological).</summary>
    public IReadOnlyList<double> Excluded { get; init; } = Array.Empty<double>();
    /// <summary>Result after the exclusion (07 §6.2, §6.4).</summary>
    public PaceEstimate Estimate { get; init; } = new();
}

/// <summary>
/// Race Control pace model (07 §6): clean laps (§6.1), robust centre and spread with one outlier exclusion (§6.2),
/// rolling mean of 5 (LT-17) and the scenario band for predictions (§6.4). A separate calculation over the history;
/// phase 2 <c>LapPaceTracker</c> stays for fuel and overlays (07 §6.2). Pure functions, no state, no IO.
/// Unknown is NaN with <see cref="Strength.None"/>, never 0.
/// </summary>
public static class PaceModel
{
    /// <summary>Window: last clean laps of the current stint (07 §6.2).</summary>
    public const int WindowLaps = 7;
    /// <summary>Rolling mean length (LT-17).</summary>
    public const int AverageLaps = 5;
    /// <summary>σ̂ = MadToSigma · MAD (07 §1).</summary>
    public const double MadToSigma = 1.4826;
    /// <summary>Outlier band: max(OutlierSigmas·σ̂, OutlierFraction·c) (07 §6.2).</summary>
    public const double OutlierSigmas = 3.0;
    public const double OutlierFraction = 0.015;
    /// <summary>Scenario band δ = max(BandFraction·c, σ̂) (07 §6.4). A heuristic, not a confidence interval.</summary>
    public const double BandFraction = 0.002;
    /// <summary>Strong pace needs σ̂ ≤ 0.5 % of c (07 §9).</summary>
    public const double StrongSigmaFraction = 0.005;

    private const LapFlags NotClean =
        LapFlags.PitIn | LapFlags.PitOut | LapFlags.Caution | LapFlags.AfterGap | LapFlags.Backfilled
        | LapFlags.Tow | LapFlags.OffWorld | LapFlags.FirstLap;

    /// <summary>
    /// Clean-lap rule 07 §6.1 without the outlier band (applied by <see cref="Analyze"/>): time source SdkLastLap or
    /// CrossingDelta, a positive finite time, not PitIn/PitOut, no caution, not after a gap or backfilled, no tow or
    /// NotInWorld, not the first lap of the race.
    /// </summary>
    public static bool IsClean(LapRecord lap) =>
        lap.Source is LapTimeSource.SdkLastLap or LapTimeSource.CrossingDelta
        && double.IsFinite(lap.LapTime) && lap.LapTime > 0
        && (lap.Flags & NotClean) == 0;

    /// <summary>
    /// Window of an entry (07 §6.2): up to <see cref="WindowLaps"/> last clean laps of the current stint; when there
    /// are fewer, the missing ones come from the same driver's earlier laps, then from any other laps of the entry
    /// (most recent first). Returned chronologically (by lap number).
    /// </summary>
    public static IReadOnlyList<LapRecord> SelectWindow(EntryHistory entry)
    {
        var clean = new List<LapRecord>();
        foreach (var lap in entry.Laps)
            if (IsClean(lap)) clean.Add(lap);
        if (clean.Count == 0) return Array.Empty<LapRecord>();
        clean.Sort((a, b) => a.LapNumber.CompareTo(b.LapNumber));

        int stint = entry.Stints.Count > 0 ? entry.Stints[^1].StintNumber : entry.Laps[^1].StintNumber;
        int driver = entry.CurrentDriverId >= 0 ? entry.CurrentDriverId : entry.Laps[^1].DriverId;

        var picked = new List<LapRecord>(WindowLaps);
        var used = new HashSet<int>();
        void Take(Func<LapRecord, bool> match)
        {
            for (int i = clean.Count - 1; i >= 0 && picked.Count < WindowLaps; i--)
            {
                var lap = clean[i];
                if (!used.Contains(lap.LapNumber) && match(lap))
                {
                    picked.Add(lap);
                    used.Add(lap.LapNumber);
                }
            }
        }
        Take(l => l.StintNumber == stint);
        if (driver >= 0) Take(l => l.DriverId == driver);
        Take(_ => true);
        picked.Sort((a, b) => a.LapNumber.CompareTo(b.LapNumber));
        return picked;
    }

    /// <summary>Pace of an entry from its history (07 §6.4: c of the current stint and driver).</summary>
    public static PaceEstimate ForEntry(EntryHistory entry, Freshness freshness = Freshness.Fresh)
    {
        var window = SelectWindow(entry);
        var times = new double[window.Count];
        for (int i = 0; i < times.Length; i++) times[i] = window[i].LapTime;
        return Analyze(times, freshness).Estimate;
    }

    /// <summary>Pace of chronological clean lap times (07 §6.2; only the last <see cref="WindowLaps"/> are used).</summary>
    public static PaceEstimate Estimate(IReadOnlyList<double> cleanLapTimes, Freshness freshness = Freshness.Fresh)
        => Analyze(cleanLapTimes, freshness).Estimate;

    /// <summary>
    /// 07 §6.2: window = last <see cref="WindowLaps"/> laps; c = median, σ̂ = 1.4826·MAD; laps with
    /// |x − c| &gt; max(3σ̂, 0.015·c) are excluded once, then c and σ̂ are recomputed; the mean of 5 is the mean of the
    /// last 5 non-outliers. 07 §6.4: δ = max(0.002·c, σ̂), P̂_lo = c − δ, P̂_hi = c + δ.
    /// Non-finite or non-positive times are ignored (they are not clean laps).
    /// </summary>
    public static PaceAnalysis Analyze(IReadOnlyList<double> cleanLapTimes, Freshness freshness = Freshness.Fresh)
    {
        var valid = new List<double>(cleanLapTimes.Count);
        foreach (double x in cleanLapTimes)
            if (double.IsFinite(x) && x > 0) valid.Add(x);
        int skip = Math.Max(0, valid.Count - WindowLaps);
        var window = valid.GetRange(skip, valid.Count - skip);
        if (window.Count == 0)
            return new PaceAnalysis { Estimate = new PaceEstimate { Strength = Strength.None, Freshness = freshness } };

        double c0 = Median(window);
        double mad0 = Mad(window, c0);
        double sigma0 = MadToSigma * mad0;
        double band = Math.Max(OutlierSigmas * sigma0, OutlierFraction * c0);

        var kept = new List<double>(window.Count);
        var excluded = new List<double>();
        foreach (double x in window)
            (Math.Abs(x - c0) > band ? excluded : kept).Add(x);

        double c = Median(kept);
        double sigma = MadToSigma * Mad(kept, c);
        int avgFrom = Math.Max(0, kept.Count - AverageLaps);
        double sum = 0;
        for (int i = avgFrom; i < kept.Count; i++) sum += kept[i];
        double avg5 = kept.Count >= AverageLaps ? sum / AverageLaps : double.NaN;
        double delta = Math.Max(BandFraction * c, sigma);

        return new PaceAnalysis
        {
            FirstCenter = c0,
            FirstMad = mad0,
            FirstSigma = sigma0,
            Band = band,
            Window = window,
            Excluded = excluded,
            Estimate = new PaceEstimate
            {
                Center = c,
                Sigma = sigma,
                Average5 = avg5,
                Low = c - delta,
                High = c + delta,
                CleanLaps = kept.Count,
                Strength = StrengthOf(kept.Count, sigma, c),
                Freshness = freshness,
            },
        };
    }

    /// <summary>
    /// Robustness class of the pace (07 §9 p.2): ≥ 5 clean laps with σ̂ ≤ 0.5 % — strong; 3–4 laps (or ≥ 5 with a
    /// wider spread) — medium; 1–2 — weak; 0 — none.
    /// </summary>
    public static Strength StrengthOf(int cleanLaps, double sigma, double center)
    {
        if (cleanLaps <= 0) return Strength.None;
        if (cleanLaps <= 2) return Strength.Weak;
        if (cleanLaps >= 5 && sigma <= StrongSigmaFraction * center) return Strength.Strong;
        return Strength.Medium;
    }

    /// <summary>
    /// Seconds from progress <paramref name="progressNow"/> to <paramref name="targetProgress"/> at the current pace
    /// (07 §6.4: P̂ of the current stint and driver). 07 §13 П11 (г): the lap of a planned stop comes from the stint
    /// length in laps (<see cref="StopsModel.PlannedStopLaps"/>); the pace only sets when that lap is reached, so a pace
    /// change moves the time of the stop, not its lap. NaN when an input is unknown or the target is behind.
    /// </summary>
    public static double SecondsToProgress(double progressNow, double targetProgress, double pace)
    {
        if (!double.IsFinite(progressNow) || !double.IsFinite(targetProgress) || !double.IsFinite(pace) || pace <= 0) return double.NaN;
        double laps = targetProgress - progressNow;
        return laps < 0 ? double.NaN : laps * pace;
    }

    /// <summary>Median; NaN for an empty list.</summary>
    public static double Median(IReadOnlyList<double> values)
    {
        if (values.Count == 0) return double.NaN;
        var sorted = new double[values.Count];
        for (int i = 0; i < sorted.Length; i++) sorted[i] = values[i];
        Array.Sort(sorted);
        int m = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[m] : (sorted[m - 1] + sorted[m]) / 2.0;
    }

    private static double Mad(IReadOnlyList<double> values, double center)
    {
        if (values.Count == 0) return double.NaN;
        var dev = new double[values.Count];
        for (int i = 0; i < dev.Length; i++) dev[i] = Math.Abs(values[i] - center);
        return Median(dev);
    }
}

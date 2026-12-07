using System.Collections.Immutable;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Core.RaceControl.Strategy;

/// <summary>
/// "Почему изменилось" (07 §10), MVP: which inputs moved the net gap of a rival j against us (o) between a base
/// snapshot and now. The change is split exactly as 07 §10 does:
/// <code>Δ(NT_j − NT_o) = Δ(G_j − G_o) + ΔR_j − ΔR_o,   R = ρ + n·E[L_stop]</code>
/// and ΔR_j further into the change of n (<see cref="ExplanationKind.StopsEstimateChanged"/>: Δn·E[L] after) and the
/// rest — E[L] or ρ (<see cref="ExplanationKind.InputsChanged"/>). Δ(G_j − G_o) is <see cref="ExplanationKind.TrackPace"/>;
/// −ΔR_o is <see cref="ExplanationKind.OwnPlan"/>. When j completed a stop in between, its part (ΔG and ΔR) is one
/// <see cref="ExplanationKind.StopCompleted"/> contribution linked to <c>PitVisitCompleted</c>.
/// Significant: the order of j and o changed, or |Δ| &gt; <see cref="SignificantSeconds"/>; the
/// <see cref="MaxItems"/> largest contributions of significant pairs are shown. The base moves only when something
/// significant was explained, so a slow pace drift adds up until it matters ("#7 быстрее … за 8 кругов: +4.8 с").
/// NT_j − NT_o equals NetGap_j − NetGap_o (the class minimum cancels), so the snapshot needs no extra fields.
/// Pure functions, no IO.
/// </summary>
public static class Explanations
{
    /// <summary>07 §10: a change above this many seconds is significant.</summary>
    public const double SignificantSeconds = 2.0;
    /// <summary>07 §10: the three largest contributions are shown.</summary>
    public const int MaxItems = 3;
    /// <summary>Contributions smaller than this are rounding noise and are not listed, s.</summary>
    public const double MinContributionSeconds = 0.05;

    /// <summary>R mid = ρ + n·E[L] from the snapshot fields; NaN when unknown (n &gt; 0 needs E[L]).</summary>
    public static double RemainingMid(EntryStrategy e)
    {
        var n = e.StopsRemaining;
        if (!n.IsKnown) return double.NaN;
        double rho = e.CurrentVisitRemainder.IsKnown ? e.CurrentVisitRemainder.Mid : 0;
        if (n.Mid <= 0) return rho;
        return e.ExpectedStopLoss.IsKnown ? rho + n.Mid * e.ExpectedStopLoss.Mid : double.NaN;
    }

    /// <summary>
    /// Contributions to the change of every rival's net gap against <paramref name="ownEntryId"/> from
    /// <paramref name="baseline"/> to <paramref name="current"/>, only for significant pairs, largest first, at most
    /// <see cref="MaxItems"/>. <paramref name="completedStops"/>: entry → Seq of the <c>PitVisitCompleted</c> since the
    /// base (07 §10 "Остановка сделана"). Empty when nothing significant changed or a number is unknown.
    /// </summary>
    public static ImmutableArray<ChangeExplanation> Explain(ImmutableArray<EntryStrategy?> baseline, ImmutableArray<EntryStrategy?> current,
        int ownEntryId, IReadOnlyDictionary<int, long>? completedStops = null)
    {
        var ownBefore = At(baseline, ownEntryId);
        var ownAfter = At(current, ownEntryId);
        if (ownBefore is null || ownAfter is null) return ImmutableArray<ChangeExplanation>.Empty;
        if (!ownBefore.NetGap.IsKnown || !ownAfter.NetGap.IsKnown) return ImmutableArray<ChangeExplanation>.Empty;
        double rOwnBefore = RemainingMid(ownBefore), rOwnAfter = RemainingMid(ownAfter);
        if (!double.IsFinite(rOwnBefore) || !double.IsFinite(rOwnAfter)) return ImmutableArray<ChangeExplanation>.Empty;
        double dROwn = rOwnAfter - rOwnBefore;

        var items = new List<ChangeExplanation>();
        bool ownPlanListed = false;
        int n = Math.Min(baseline.Length, current.Length);
        for (int j = 0; j < n; j++)
        {
            if (j == ownEntryId) continue;
            var before = baseline[j];
            var after = current[j];
            if (before is null || after is null) continue;
            if (!before.NetGap.IsKnown || !after.NetGap.IsKnown) continue;
            if (!before.NetPosition.IsKnown || !after.NetPosition.IsKnown) continue;   // other class or unranked
            double rBefore = RemainingMid(before), rAfter = RemainingMid(after);
            if (!double.IsFinite(rBefore) || !double.IsFinite(rAfter)) continue;

            double relBefore = before.NetGap.Mid - ownBefore.NetGap.Mid;
            double relAfter = after.NetGap.Mid - ownAfter.NetGap.Mid;
            double total = relAfter - relBefore;
            bool orderChanged = Math.Sign(before.NetPosition.Mid - ownBefore.NetPosition.Mid)
                != Math.Sign(after.NetPosition.Mid - ownAfter.NetPosition.Mid);
            if (!orderChanged && !(Math.Abs(total) > SignificantSeconds)) continue;

            double dR = rAfter - rBefore;
            double track = total - dR + dROwn;   // Δ(G_j − G_o)

            if (completedStops is not null && completedStops.TryGetValue(j, out long seq))
            {
                Add(items, new ChangeExplanation
                {
                    Kind = ExplanationKind.StopCompleted, EntryId = j, Contribution = track + dR,
                    Before = relBefore, After = relAfter, RelatedSeq = seq,
                });
            }
            else
            {
                Add(items, new ChangeExplanation
                {
                    Kind = ExplanationKind.TrackPace, EntryId = j, Contribution = track,
                    Before = relBefore - (rBefore - rOwnBefore), After = relAfter - (rAfter - rOwnAfter),
                });
                double nBefore = before.StopsRemaining.Mid, nAfter = after.StopsRemaining.Mid;
                double stopsPart = 0;
                if (nAfter != nBefore)
                {
                    double l = after.ExpectedStopLoss.IsKnown ? after.ExpectedStopLoss.Mid
                        : before.ExpectedStopLoss.IsKnown ? before.ExpectedStopLoss.Mid : double.NaN;
                    if (double.IsFinite(l))
                    {
                        stopsPart = (nAfter - nBefore) * l;
                        Add(items, new ChangeExplanation
                        {
                            Kind = ExplanationKind.StopsEstimateChanged, EntryId = j, Contribution = stopsPart,
                            Before = nBefore, After = nAfter,
                        });
                    }
                }
                Add(items, new ChangeExplanation
                {
                    Kind = ExplanationKind.InputsChanged, EntryId = j, Contribution = dR - stopsPart, Before = rBefore, After = rAfter,
                });
            }

            if (!ownPlanListed)
            {
                ownPlanListed = true;
                Add(items, new ChangeExplanation
                {
                    Kind = ExplanationKind.OwnPlan, EntryId = ownEntryId, Contribution = -dROwn, Before = rOwnBefore, After = rOwnAfter,
                });
            }
        }

        items.Sort((a, b) =>
        {
            int byMagnitude = Math.Abs(b.Contribution).CompareTo(Math.Abs(a.Contribution));
            if (byMagnitude != 0) return byMagnitude;
            int byEntry = a.EntryId.CompareTo(b.EntryId);
            return byEntry != 0 ? byEntry : a.Kind.CompareTo(b.Kind);
        });
        if (items.Count > MaxItems) items.RemoveRange(MaxItems, items.Count - MaxItems);
        return items.ToImmutableArray();
    }

    /// <summary>Seq of the latest <c>PitVisitCompleted</c> of each entry with Seq &gt; <paramref name="afterSeq"/>.</summary>
    public static IReadOnlyDictionary<int, long> CompletedStopsSince(RaceHistoryState h, long afterSeq)
    {
        var result = new Dictionary<int, long>();
        foreach (var e in Alerts.NewEvents(h, afterSeq))
            if (e.Kind == RaceEventKind.PitVisitCompleted && e.EntryId >= 0) result[e.EntryId] = e.Seq;
        return result;
    }

    private static void Add(List<ChangeExplanation> items, ChangeExplanation e)
    {
        if (double.IsFinite(e.Contribution) && Math.Abs(e.Contribution) >= MinContributionSeconds) items.Add(e);
    }

    private static EntryStrategy? At(ImmutableArray<EntryStrategy?> entries, int id) =>
        id >= 0 && id < entries.Length ? entries[id] : null;
}

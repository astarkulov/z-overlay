using System.Globalization;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.RaceControl.Strategy;

namespace ApexHUD.Windows.RaceControl.Views.Strategy;

/// <summary>
/// Texts of the strategy panels S-01, S-03, S-05 and S-10 (09 §3–4, §6.6; 07 §10; 04 §7.4). Pure functions without WPF:
/// numbers come unformatted in the contracts and are formatted only here and in <c>TimingColumns</c> (10 §12).
/// Invariant culture with a decimal point and the ASCII minus (09 §4.1–4.2). Unknown is «—», an estimate without any
/// strength is «?», never 0 (04 §3 p.2). No probabilities anywhere (04 §3 p.3); the net position is never "actual".
/// </summary>
public static class StrategyText
{
    public const string Dash = "—";
    public const string NotSeen = "?";

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Int(double v) => Math.Round(v, MidpointRounding.AwayFromZero).ToString("0", Inv);

    /// <summary>Net position in a card, in full (09 §4.4): «P2 (P2–P4)», «P3» when the bounds agree, «?» without strength.</summary>
    public static string NetFull(RangeCell net)
    {
        if (!net.IsKnown) return net.Origin == ValueOrigin.Unknown ? Dash : NotSeen;
        if (net.Strength == Strength.None) return NotSeen;
        string mid = "P" + Int(net.Mid);
        if (double.IsPositiveInfinity(net.Hi)) return mid + " (P" + Int(net.Lo) + "–?)";
        if (Int(net.Lo) == Int(net.Hi)) return mid;
        return mid + " (P" + Int(net.Lo) + "–P" + Int(net.Hi) + ")";
    }

    /// <summary>Net position in a table cell (09 §4.4): «P4 (3–5)».</summary>
    public static string NetShort(RangeCell net)
    {
        if (!net.IsKnown) return net.Origin == ValueOrigin.Unknown ? Dash : NotSeen;
        if (net.Strength == Strength.None) return NotSeen;
        string mid = "P" + Int(net.Mid);
        if (double.IsPositiveInfinity(net.Hi)) return mid + " (" + Int(net.Lo) + "–?)";
        if (Int(net.Lo) == Int(net.Hi)) return mid;
        return mid + " (" + Int(net.Lo) + "–" + Int(net.Hi) + ")";
    }

    /// <summary>A count with a range (stops): «2», «2 (2–3)», «≥ 2» for an open upper end.</summary>
    public static string Count(RangeCell c)
    {
        if (!c.IsKnown) return c.Origin == ValueOrigin.Unknown ? Dash : NotSeen;
        if (c.Strength == Strength.None && c.Origin is ValueOrigin.Estimated or ValueOrigin.Predicted) return NotSeen;
        if (double.IsPositiveInfinity(c.Hi) || (c.Flags & ValueFlags.AtLeast) != 0) return "≥ " + Int(c.Lo);
        if (Int(c.Lo) == Int(c.Hi)) return Int(c.Mid);
        return Int(c.Mid) + " (" + Int(c.Lo) + "–" + Int(c.Hi) + ")";
    }

    /// <summary>A lap range (09 §4.4): «361–363», one number when the bounds agree.</summary>
    public static string Laps(RangeCell c)
    {
        if (!c.IsKnown) return c.Origin == ValueOrigin.Unknown ? Dash : NotSeen;
        if (c.Strength == Strength.None && c.Origin is ValueOrigin.Estimated or ValueOrigin.Predicted) return NotSeen;
        if (double.IsPositiveInfinity(c.Hi)) return "≥ " + Int(c.Lo);
        string lo = Int(c.Lo), hi = Int(c.Hi);
        return lo == hi ? lo : lo + "–" + hi;
    }

    /// <summary>Seconds with one decimal: «41.3».</summary>
    public static string Seconds(double s) => double.IsFinite(s) ? s.ToString("0.0", Inv) : Dash;

    /// <summary>Signed seconds with one decimal and the ASCII minus (09 §4.2): «+4.8», «-2.1».</summary>
    public static string SignedSeconds(double s)
    {
        if (!double.IsFinite(s)) return Dash;
        double r = Math.Round(s, 1, MidpointRounding.AwayFromZero);
        return (r > 0 ? "+" : r < 0 ? "-" : "±") + Math.Abs(r).ToString("0.0", Inv);
    }

    /// <summary>Litres per lap with two decimals: «0.12».</summary>
    public static string LitresPerLap(double l) => double.IsFinite(l) ? l.ToString("0.00", Inv) : Dash;

    /// <summary>Clock of the race (time since the start): «1:02:03», «12:34» under an hour. Negative or unknown → «—».</summary>
    public static string RaceClock(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return Dash;
        long s = (long)Math.Floor(seconds);
        long h = s / 3600, m = s / 60 % 60, sec = s % 60;
        return h > 0
            ? string.Create(Inv, $"{h}:{m:00}:{sec:00}")
            : string.Create(Inv, $"{m:00}:{sec:00}");
    }

    /// <summary>Hours and minutes of a duration: «02:14», «24:00» (chip of the history start).</summary>
    public static string HoursMinutes(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return Dash;
        long m = (long)Math.Floor(seconds / 60);
        return string.Create(Inv, $"{m / 60:00}:{m % 60:00}");
    }

    /// <summary>A short duration in words: «23 с», «4 мин», «1 ч 05 мин».</summary>
    public static string Duration(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return Dash;
        if (seconds < 90) return Int(seconds) + " с";
        double minutes = Math.Round(seconds / 60, MidpointRounding.AwayFromZero);
        if (minutes < 60) return Int(minutes) + " мин";
        long m = (long)minutes;
        return string.Create(Inv, $"{m / 60} ч {m % 60:00} мин");
    }

    /// <summary>Age of a value for the freshness chip (09 §4.4): «0.1 с», «41 с», «2 мин».</summary>
    public static string Age(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return Dash;
        if (seconds < 10) return seconds.ToString("0.0", Inv) + " с";
        if (seconds < 90) return Int(seconds) + " с";
        return Int(seconds / 60) + " мин";
    }

    /// <summary>Russian plural: 1 круг, 2 круга, 5 кругов.</summary>
    public static string Plural(long n, string one, string few, string many)
    {
        long a = Math.Abs(n) % 100, b = a % 10;
        if (a is >= 11 and <= 14) return many;
        return b == 1 ? one : b is >= 2 and <= 4 ? few : many;
    }

    /// <summary>«#17 Team» from an identity; «#17» without a team name; «—» without an entry.</summary>
    public static string Team(EntryIdentity? identity)
    {
        if (identity is null) return Dash;
        string number = string.IsNullOrEmpty(identity.CarNumber) ? "" : "#" + identity.CarNumber;
        if (string.IsNullOrWhiteSpace(identity.TeamName)) return number.Length > 0 ? number : Dash;
        return number.Length > 0 ? number + " " + identity.TeamName : identity.TeamName;
    }

    /// <summary>«#17» of an entry of the history, or «#?» when it is not known.</summary>
    public static string Car(RaceHistoryState? h, int entryId)
    {
        var e = h?.EntryAt(entryId);
        return e is null || string.IsNullOrEmpty(e.Identity.CarNumber) ? "#?" : "#" + e.Identity.CarNumber;
    }

    /// <summary>Name of a race phase for the flag chip of S-01.</summary>
    public static string Phase(RacePhase phase) => phase switch
    {
        RacePhase.PreRace => "до старта",
        RacePhase.Green => "зелёный",
        RacePhase.Caution => "жёлтый · FCY",
        RacePhase.Red => "красный",
        RacePhase.White => "белый",
        RacePhase.Checkered => "финиш",
        RacePhase.CoolDown => "после финиша",
        _ => "флаг ?",
    };

    /// <summary>Source chip of S-01 (10 §3, §10): «LIVE · iRacing» or the mode.</summary>
    public static string Source(HistorySpace space, ReplayMode replay) => space switch
    {
        HistorySpace.Live when replay == ReplayMode.Replay => "РЕПЛЕЙ IRACING",
        HistorySpace.Live => "LIVE · iRacing",
        HistorySpace.IracingReplay => "РЕПЛЕЙ IRACING",
        HistorySpace.FilePlayback => "ВОСПРОИЗВЕДЕНИЕ ФАЙЛА",
        HistorySpace.Simulation => "СИМУЛЯЦИЯ",
        HistorySpace.Demo => "ДЕМО · данные вымышлены",
        _ => "источник ?",
    };

    /// <summary>Recording state for the history chip (04 §10, 06 §14).</summary>
    public static string Recording(RecordingState state) => state switch
    {
        RecordingState.Recording => "запись вкл",
        RecordingState.MemoryOnly => "только в памяти",
        _ => "запись выкл",
    };

    // ---------------------------------------------------------------- alerts (04 §7.4, 09 §6.6)

    /// <summary>Tag of an alert in the feed (09 §6.6): ПИТ, NET, ⚠, СТРАТ.</summary>
    public static string AlertTag(AlertKind kind) => kind switch
    {
        AlertKind.RivalPitEntry => "ПИТ",
        AlertKind.StationaryLonger or AlertKind.StationaryShorter => "ПИТ ⚠",
        AlertKind.NetPositionChanged => "NET",
        AlertKind.OwnPitWindowOpens or AlertKind.OwnPitWindowCloses or AlertKind.FuelSaveNeeded => "СТРАТ",
        _ => "⚠",
    };

    /// <summary>
    /// One alert as a short line with its reason (04 §7.4). The 07 §4.4 template for stops: «Стоянка #63 41.2 с при
    /// обычных 31.1 с — возможно шины или пилот, проверьте» — a hint, never an assertion.
    /// </summary>
    public static string AlertText(in StrategyAlert a, RaceHistoryState? h)
    {
        string car = Car(h, a.EntryId);
        return a.Kind switch
        {
            AlertKind.RivalPitEntry => $"{car} въехал на пит-лейн · визит {Int(a.Value)} — соперник из watchlist или ±2 Net",
            AlertKind.StationaryLonger => $"Стоянка {car} {Seconds(a.Value)} с при обычных {Seconds(a.Reference)} с — дольше обычного: возможно шины или пилот, проверьте",
            AlertKind.StationaryShorter => $"Стоянка {car} {Seconds(a.Value)} с при обычных {Seconds(a.Reference)} с — короче обычного: возможно без шин или без пилота, проверьте",
            AlertKind.OwnPitWindowOpens => "Наше окно пита открыто: пит сейчас не добавляет остановку" +
                                            (double.IsFinite(a.Value) ? $" · до финиша ≈ {Int(a.Value)} кр" : ""),
            AlertKind.OwnPitWindowCloses => "Наше окно пита закрывается: топлива на " +
                                             (double.IsFinite(a.Value) ? a.Value.ToString("0.0", Inv) : Dash) + " кр — пит на этом круге",
            // 07 §5.1, DL-044, DL-046: the needed saving to the planned stop on lap K (Reference) or to the finish, an estimate
            AlertKind.FuelSaveNeeded => "Топливо: " + Alerts.FuelSaveText(in a),
            AlertKind.NetPositionChanged => $"Наша чистая позиция (с учётом питов) P{Int(a.Reference)} → P{Int(a.Value)} · оценка",
            AlertKind.DataStale => "Данные устарели: источник не обновляется — значения последние известные",
            AlertKind.DataLost => "Нет данных: источник потерян — история ждёт возвращения",
            AlertKind.HistoryGap => "Разрыв истории " + (double.IsFinite(a.Value) ? Duration(a.Value) : "?") + " — значения через разрыв с «≥»",
            AlertKind.ChannelOverflow => "Очередь событий переполнена: разрыв истории " + (double.IsFinite(a.Value) ? Duration(a.Value) : "?"),
            AlertKind.HistoryStopped => "История остановлена после ошибки — до перезапуска окно не пополняется",
            AlertKind.RecordingMemoryOnly => "Запись на диск невозможна: история только в памяти",
            _ => "Алерт",
        };
    }

    // ---------------------------------------------------------------- explanations (07 §10)

    /// <summary>
    /// One «почему изменилось» line (07 §10, MATH-02 MVP: which inputs changed). Contribution is the change of the rival's
    /// net gap against us, s: «+» is good for us.
    /// </summary>
    public static string ExplanationText(in ChangeExplanation x, RaceHistoryState? h)
    {
        string car = Car(h, x.EntryId);
        return x.Kind switch
        {
            ExplanationKind.StopCompleted => $"{car} отстоял: отрыв net от нас {SignedSeconds(x.Before)} → {SignedSeconds(x.After)} с",
            ExplanationKind.StopsEstimateChanged => $"{car}: остановок {Int(x.Before)}→{Int(x.After)} · оценка по стинтам",
            ExplanationKind.TrackPace => $"{car}: темп на трассе {SignedSeconds(x.Contribution)} с к нам",
            ExplanationKind.OwnPlan => $"наш план: время на питах до финиша {Seconds(x.Before)} → {Seconds(x.After)} с",
            ExplanationKind.ManualObservation => $"{car}: ручная отметка ✎ изменила оценку",
            ExplanationKind.InputsChanged => $"{car}: потери на питах до финиша {Seconds(x.Before)} → {Seconds(x.After)} с",
            _ => $"{car}: входы изменились",
        };
    }

    /// <summary>Sign of a contribution (10 §3): «▲ 4.8» good for us, «▼ 2.1» bad, «±0.0».</summary>
    public static string ExplanationShift(in ChangeExplanation x)
    {
        if (!double.IsFinite(x.Contribution)) return NotSeen;
        double r = Math.Round(x.Contribution, 1, MidpointRounding.AwayFromZero);
        if (r == 0) return "±0.0";
        return (r > 0 ? "▲ " : "▼ ") + Math.Abs(r).ToString("0.0", Inv);
    }
}

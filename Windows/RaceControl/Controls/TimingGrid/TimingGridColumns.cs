using System.Collections.Immutable;
using System.Globalization;
using ApexHUD.Core.RaceControl.Contracts;

namespace ApexHUD.Windows.RaceControl.Controls;

/// <summary>Stage of a column (04 §5): M — MVP, A — Advanced, O — Optional. Only M columns are shown in the MVP (10 §4.2).</summary>
public enum ColumnStage : byte
{
    Mvp = 1,
    Advanced = 2,
    Optional = 3,
}

/// <summary>Groups of the column chooser (10 §4.2): Позиции, Время, Питы, Стратегия, Шины, Качество.</summary>
public enum ColumnGroup : byte
{
    Positions = 1,
    Time = 2,
    Pits = 3,
    Strategy = 4,
    Tyres = 5,
    Quality = 6,
}

public enum CellAlign : byte
{
    Left = 0,
    Center = 1,
    Right = 2,
}

/// <summary>How a cell is drawn besides its text (09 §6).</summary>
public enum CellDecor : byte
{
    None = 0,
    /// <summary>LT-01 / LT-02: position cell on <c>LabTheme.Cell</c>; gold for our row (10 §4.1).</summary>
    PositionCell = 1,
    /// <summary>LT-06: slanted class stripe before the number (09 §2.5).</summary>
    ClassStripe = 2,
    /// <summary>LT-28: status tag (09 §6.3); empty on track.</summary>
    StatusTag = 3,
    /// <summary>LT-29: freshness marker (09 §3.2).</summary>
    QualityMarker = 4,
    /// <summary>LT-26: 2 × 2 tyre glyph before the text (09 §6.12).</summary>
    TyreGlyph = 5,
    /// <summary>Watchlist star ★ / ☆.</summary>
    Star = 6,
}

/// <summary>Text role of a cell value (09 §2.2–2.4). The grid maps it to a brush per row background (<see cref="TimingGridStyle"/>).</summary>
public enum CellTone : byte
{
    Text = 0,
    Secondary = 1,
    Muted = 2,
    Gold = 3,
    GoldText = 4,
    Green = 5,
    Purple = 6,
    Warning = 7,
    Red = 8,
    Manual = 9,
    BlueText = 10,
}

/// <summary>Meaningful signs drawn as geometry, not font glyphs (09 §8): ✎ ◆ ⚠ ✕ ★ ☆.</summary>
public enum CellSign : byte
{
    None = 0,
    /// <summary>✎ manual mark (<c>Manual</c>).</summary>
    Manual = 1,
    /// <summary>◆ best lap of the class (<c>Purple</c>).</summary>
    ClassBest = 2,
    /// <summary>⚠ deviation over the alert threshold (<c>Warning</c>, 07 §4.4).</summary>
    Anomaly = 3,
}

/// <summary>
/// The formatted content of one cell. <see cref="Text"/> is the value; <see cref="Secondary"/> is the range or a word
/// («(3–5)», «расчёт») drawn smaller and muted. Unknown values are «—» (no data) or «?» (not seen), never 0 (AC-M-05).
/// <see cref="DecorValue"/> carries the status (LT-28), freshness (LT-29) or tyre origin (LT-26) for the decor.
/// </summary>
public readonly record struct CellContent(
    string Text,
    string? Secondary = null,
    CellTone Tone = CellTone.Text,
    CellSign Sign = CellSign.None,
    bool Bold = false,
    CellDecor Decor = CellDecor.None,
    byte DecorValue = 0)
{
    /// <summary>The text a reader sees, without geometry signs: value plus secondary (used by tests and tooltips).</summary>
    public string Display => Secondary is null ? Text : Text.Length == 0 ? Secondary : Text + " " + Secondary;
}

/// <summary>
/// A Live Timing column (10 §4.1): id LT-xx of 04 §5 (or <see cref="TimingColumns.Watch"/>), header caption (two lines
/// for Net), width in DIP at density <c>Compact</c> (the mock-ups; other densities scale it, see
/// <see cref="TimingColumns.WidthFor"/>), alignment, stage and chooser group. <see cref="Numeric"/> columns draw digits
/// with tabular width (UX-10, 09 §4.2). <see cref="HeaderSign"/> is a geometry sign after the caption (✎ of «Шины ✎»);
/// ≈ and ○ are text of the caption (09 §8: math signs are text).
/// </summary>
public sealed record TimingColumn(
    string Id,
    string Caption,
    string? Caption2,
    double Width,
    CellAlign Align,
    ColumnStage Stage,
    ColumnGroup Group,
    bool Numeric,
    string Description,
    CellSign HeaderSign = CellSign.None)
{
    /// <summary>The header as read: caption, sign, second line («NET ≈ / с учётом питов», «Шины ✎»).</summary>
    public string HeaderText =>
        Caption + (HeaderSign == CellSign.Manual ? " ✎" : "") + (Caption2 is null ? "" : " / " + Caption2);
}

/// <summary>Built-in column presets (10 §4.2) and the user's own set (10 §12 <c>UserColumns</c>).</summary>
public enum ColumnPresetId : byte
{
    Compact = 1,
    Strategy = 2,
    Pits = 3,
    Pace = 4,
    Full = 5,
    User = 6,
}

/// <summary>
/// Column catalog, presets and cell formatting of Advanced Live Timing (04 §5, 10 §4, 09 §3–4). Pure functions without
/// WPF: the view-model and the tests use them directly; <see cref="TimingGrid"/> draws the result.
/// Numbers come unformatted in <see cref="RowModel"/> (10 §12); this is the one place that formats them (invariant
/// culture, decimal point — 09 §4.1, ASCII minus — 09 §4.2).
/// </summary>
public static class TimingColumns
{
    /// <summary>The watchlist star column ★ (10 §4.1 «—»): no LT id in 04 §5.</summary>
    public const string Watch = "WATCH";

    public const string Dash = "—";
    public const string NotSeen = "?";

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static TimingColumn C(string id, string caption, double width, CellAlign align, ColumnStage stage, ColumnGroup group,
        bool numeric, string description, string? caption2 = null, CellSign sign = CellSign.None) =>
        new(id, caption, caption2, width, align, stage, group, numeric, description, sign);

    /// <summary>
    /// Every column in the order of 04 §5 (the order of the preset «Полный»), plus the star after LT-02 as in 10 §4.1.
    /// Widths and captions — 10 §4.1 (ranges «152–158», «84–86», «84–92» take the upper value).
    /// </summary>
    public static readonly ImmutableArray<TimingColumn> All =
    [
        C("LT-01", "Поз.", 34, CellAlign.Center, ColumnStage.Mvp, ColumnGroup.Positions, true, "Позиция на трассе по прогрессу гонки · расчёт из измерений"),
        C("LT-02", "Кл", 34, CellAlign.Center, ColumnStage.Mvp, ColumnGroup.Positions, true, "Позиция в классе на трассе · расчёт"),
        C(Watch, "★", 20, CellAlign.Center, ColumnStage.Mvp, ColumnGroup.Positions, false, "Watchlist · хранится в истории гонки"),
        C("LT-03", "Офиц.", 40, CellAlign.Center, ColumnStage.Optional, ColumnGroup.Positions, true, "Позиция iRacing на последнем пересечении линии · измерение SDK"),
        C("LT-04", "NET ≈", 82, CellAlign.Left, ColumnStage.Mvp, ColumnGroup.Strategy, true,
            "Чистая позиция в классе с учётом оставшихся питов · оценка с диапазоном, допущения — в подсказке", "с учётом питов"),
        C("LT-05", "Финиш ≈", 82, CellAlign.Left, ColumnStage.Advanced, ColumnGroup.Strategy, true, "Прогноз финишной позиции в классе · прогноз"),
        C("LT-06", "№", 50, CellAlign.Left, ColumnStage.Mvp, ColumnGroup.Positions, true, "Номер машины и полоса цвета класса · измерение"),
        C("LT-07", "Команда", 156, CellAlign.Left, ColumnStage.Mvp, ColumnGroup.Positions, false, "Команда (или пилот вне командной гонки) · измерение"),
        C("LT-08", "Пилот", 90, CellAlign.Left, ColumnStage.Mvp, ColumnGroup.Positions, false, "Текущий пилот · ○ наблюдение по SessionInfo, с задержкой"),
        C("LT-09", "Машина", 120, CellAlign.Left, ColumnStage.Mvp, ColumnGroup.Positions, false, "Модель машины · измерение"),
        C("LT-10", "Класс", 50, CellAlign.Left, ColumnStage.Mvp, ColumnGroup.Positions, false, "Класс · измерение"),
        C("LT-11", "Кр", 40, CellAlign.Right, ColumnStage.Mvp, ColumnGroup.Time, true, "Пройдено кругов · измерение SDK"),
        C("LT-12", "Отрыв", 66, CellAlign.Right, ColumnStage.Mvp, ColumnGroup.Time, true, "Отставание от лидера класса: секунды или «+N кр» · расчёт"),
        C("LT-13", "Инт.", 56, CellAlign.Right, ColumnStage.Mvp, ColumnGroup.Time, true, "До машины впереди в классе · расчёт"),
        C("LT-14", "Посл.", 68, CellAlign.Right, ColumnStage.Mvp, ColumnGroup.Time, true, "Последний круг · измерение SDK"),
        C("LT-15", "Лучш.", 68, CellAlign.Right, ColumnStage.Mvp, ColumnGroup.Time, true, "Лучший круг · измерение SDK; ◆ — лучший в классе"),
        C("LT-16", "Чист. темп", 66, CellAlign.Right, ColumnStage.Mvp, ColumnGroup.Time, true, "Робастная медиана чистых кругов стинта · расчёт"),
        C("LT-17", "Ср. 5", 60, CellAlign.Right, ColumnStage.Mvp, ColumnGroup.Time, true, "Скользящее среднее 5 чистых кругов · расчёт"),
        C("LT-18", "Тренд", 66, CellAlign.Right, ColumnStage.Advanced, ColumnGroup.Time, true, "Тренд темпа, не износ · расчёт"),
        C("LT-19", "Стинт", 50, CellAlign.Right, ColumnStage.Mvp, ColumnGroup.Pits, true, "Кругов с последнего выезда из боксов («≥» при неполной истории) · расчёт"),
        C("LT-20", "Питы", 40, CellAlign.Right, ColumnStage.Mvp, ColumnGroup.Pits, true, "Визитов на пит-лейн («≥ n» при позднем подключении) · наблюдение"),
        C("LT-21", "Пит-лейн", 64, CellAlign.Right, ColumnStage.Mvp, ColumnGroup.Pits, true, "Время на пит-лейне в последнем визите, с · наблюдение"),
        C("LT-22", "Стоянка ○", 70, CellAlign.Right, ColumnStage.Mvp, ColumnGroup.Pits, true,
            "Время без движения в боксе в последнем визите, с · ○ наблюдение, не время сервиса; ⚠ — отклонение"),
        C("LT-23", "Потеря", 58, CellAlign.Right, ColumnStage.Mvp, ColumnGroup.Pits, true, "Чистая потеря последнего визита, с · расчёт"),
        C("LT-24", "Ост. пит ≈", 70, CellAlign.Left, ColumnStage.Mvp, ColumnGroup.Strategy, true,
            "Оставшиеся остановки: свои — расчёт по топливу, чужие — оценка с диапазоном"),
        C("LT-25", "Окно ≈", 72, CellAlign.Left, ColumnStage.Mvp, ColumnGroup.Strategy, true, "Диапазон кругов следующего пита · оценка"),
        C("LT-26", "Шины", 86, CellAlign.Left, ColumnStage.Mvp, ColumnGroup.Tyres, true,
            "Возраст шин в кругах с последней подтверждённой смены · ✎ ручная отметка или наблюдение; «?» — смену не видели",
            sign: CellSign.Manual),
        C("LT-27", "Состав", 50, CellAlign.Left, ColumnStage.Mvp, ColumnGroup.Tyres, true, "Состав шин, если SDK его отдаёт · измерение SDK"),
        C("LT-28", "Статус", 92, CellAlign.Left, ColumnStage.Mvp, ColumnGroup.Quality, true, "На трассе — пусто; ПИТ, БОКС, ВЫЕЗД, ГАРАЖ, НЕТ В МИРЕ, ФИНИШ"),
        C("LT-29", "Кач", 24, CellAlign.Center, ColumnStage.Mvp, ColumnGroup.Quality, false,
            "Свежесть строки: пусто — свежие, ○ стареют, ● устарели, ✕ потеряны; разрывы и предупреждения — в подсказке"),
        C("LT-30", "Δ поз.", 44, CellAlign.Right, ColumnStage.Optional, ColumnGroup.Positions, true, "Изменение позиции за N кругов · расчёт"),
        C("LT-31", "Ремонты", 50, CellAlign.Right, ColumnStage.Optional, ColumnGroup.Pits, true, "Быстрые ремонты · измерение SDK"),
        C("LT-32", "Время пилота", 76, CellAlign.Right, ColumnStage.Advanced, ColumnGroup.Time, true, "Время текущего пилота за рулём · расчёт"),
        C("LT-33", "Посл. виз.", 66, CellAlign.Right, ColumnStage.Mvp, ColumnGroup.Pits, true, "Круг последнего визита на пит-лейн · наблюдение"),
        C("LT-34", "Обычно ○", 66, CellAlign.Right, ColumnStage.Mvp, ColumnGroup.Pits, true, "Медиана стоянок участника, с · расчёт по наблюдениям; «?» без визитов"),
        C("LT-35", "Наблюдения", 104, CellAlign.Left, ColumnStage.Mvp, ColumnGroup.Pits, true, "Покрытие визитов ручными отметками: ✎ + частично / всего"),
    ];

    private static readonly Dictionary<string, TimingColumn> ById = All.ToDictionary(c => c.Id, StringComparer.Ordinal);

    public static TimingColumn Get(string id) => ById[id];

    public static bool TryGet(string id, out TimingColumn column) => ById.TryGetValue(id, out column!);

    /// <summary>Columns of the MVP stage: the only ones a preset may show (10 §4.2).</summary>
    public static bool IsAvailable(TimingColumn column) => column.Stage == ColumnStage.Mvp;

    /// <summary>
    /// The pinned group, in every preset (10 §4.2): «Кл (или Поз.)», ★, №, Команда. With the class filter «Все» rows go in
    /// overall order (10 §4.4), so «Поз.» is pinned in front of «Кл».
    /// </summary>
    public static ImmutableArray<string> PinnedIds(bool allClasses) =>
        allClasses ? ["LT-01", "LT-02", Watch, "LT-06", "LT-07"] : ["LT-02", Watch, "LT-06", "LT-07"];

    /// <summary>Preset captions as in 10 §4.2.</summary>
    public static string PresetTitle(ColumnPresetId preset) => preset switch
    {
        ColumnPresetId.Compact => "Компактный",
        ColumnPresetId.Strategy => "Стратегия",
        ColumnPresetId.Pits => "Питы",
        ColumnPresetId.Pace => "Темп",
        ColumnPresetId.Full => "Полный",
        _ => "Свой",
    };

    /// <summary>Genitive for «Свой (на основе Стратегии)» (10 §4.2).</summary>
    public static string PresetTitleGenitive(ColumnPresetId preset) => preset switch
    {
        ColumnPresetId.Compact => "Компактного",
        ColumnPresetId.Strategy => "Стратегии",
        ColumnPresetId.Pits => "Питов",
        ColumnPresetId.Pace => "Темпа",
        ColumnPresetId.Full => "Полного",
        _ => "своего",
    };

    /// <summary>
    /// Columns after the pinned group for a built-in preset (10 §4.2), including Advanced/Optional ones in their place;
    /// <see cref="PresetColumns"/> drops what the stage does not have.
    /// </summary>
    public static ImmutableArray<string> PresetDefinition(ColumnPresetId preset) => preset switch
    {
        ColumnPresetId.Compact => ["LT-04", "LT-12", "LT-13", "LT-14", "LT-24", "LT-28", "LT-29"],
        ColumnPresetId.Strategy =>
            ["LT-08", "LT-04", "LT-11", "LT-12", "LT-13", "LT-14", "LT-16", "LT-17", "LT-19", "LT-20", "LT-24", "LT-25", "LT-26", "LT-28", "LT-29"],
        ColumnPresetId.Pits =>
            ["LT-08", "LT-28", "LT-20", "LT-33", "LT-21", "LT-22", "LT-23", "LT-34", "LT-19", "LT-26", "LT-35", "LT-25", "LT-29"],
        // «Ср. 10 (A)» is the configurable window of LT-17 (Advanced): no separate column in the MVP
        ColumnPresetId.Pace =>
            ["LT-08", "LT-11", "LT-14", "LT-15", "LT-16", "LT-17", "LT-18", "LT-19", "LT-26", "LT-32", "LT-28", "LT-29"],
        ColumnPresetId.Full => [.. All.Select(c => c.Id)],
        _ => [],
    };

    /// <summary>
    /// Visible columns of a preset: the pinned group, then the preset's columns of the MVP stage, without repeating
    /// a pinned one. <paramref name="userColumns"/> is used for <see cref="ColumnPresetId.User"/>.
    /// </summary>
    public static ImmutableArray<TimingColumn> PresetColumns(ColumnPresetId preset, bool allClasses, IReadOnlyList<string>? userColumns = null)
    {
        var pinned = PinnedIds(allClasses);
        var result = ImmutableArray.CreateBuilder<TimingColumn>();
        foreach (var id in pinned) result.Add(Get(id));
        IReadOnlyList<string> rest = preset == ColumnPresetId.User ? (userColumns ?? []) : PresetDefinition(preset);
        foreach (var id in rest)
        {
            if (!TryGet(id, out var c) || !IsAvailable(c) || pinned.Contains(id)) continue;
            if (result.Any(x => x.Id == id)) continue;
            result.Add(c);
        }
        return result.ToImmutable();
    }

    /// <summary>
    /// Column width at a density (10 §12): the Compact width of 10 §4.1 is sized for the 13 px data font with 6 px cell
    /// padding; the content part scales with the data font size and the padding follows the mode.
    /// </summary>
    public static double WidthFor(TimingColumn column, double dataFontSize, double cellPaddingX)
    {
        const double compactFont = 13, compactPadding = 6;
        double content = Math.Max(0, column.Width - 2 * compactPadding);
        return Math.Round(content * dataFontSize / compactFont + 2 * cellPaddingX);
    }

    // ---------------------------------------------------------------- formatting (09 §3–4, 10 §4.1)

    /// <summary>Formats the cell of <paramref name="column"/> for <paramref name="row"/>. Never «0» for an unknown value (UX-13).</summary>
    public static CellContent Format(TimingColumn column, RowModel row, bool isWatched = false) => column.Id switch
    {
        "LT-01" => Position(row.TrackPosition, row.IsOwn),
        "LT-02" => Position(row.ClassPosition, row.IsOwn),
        Watch => new CellContent("", Decor: CellDecor.Star, DecorValue: isWatched ? (byte)1 : (byte)0),
        "LT-03" => Integer(row.OfficialPosition),
        "LT-04" => NetPosition(row.NetPosition),
        "LT-06" => new CellContent(row.CarNumber.Length == 0 ? Dash : "#" + row.CarNumber, Tone: row.CarNumber.Length == 0 ? CellTone.Muted : CellTone.Text,
            Bold: true, Decor: CellDecor.ClassStripe),
        "LT-07" => Name(row.TeamName, row.IsOwn ? CellTone.GoldText : CellTone.Text, bold: true),
        "LT-08" => Name(row.DriverName, CellTone.Secondary),
        "LT-09" => Name(row.CarName, CellTone.Text),
        "LT-10" => Name(row.ClassName, CellTone.Text),
        "LT-11" => Integer(row.Laps),
        "LT-12" => Gap(row.GapToClassLeader),
        "LT-13" => Interval(row.Interval),
        "LT-14" => LapTimeCell(row.LastLap, decimals: 3, isBestColumn: false),
        "LT-15" => LapTimeCell(row.BestLap, decimals: 3, isBestColumn: true),
        "LT-16" => LapTimeCell(row.CleanPace, decimals: 2, isBestColumn: false),
        "LT-17" => LapTimeCell(row.Average5, decimals: 2, isBestColumn: false),
        "LT-19" => Integer(row.StintLaps),
        "LT-20" => Integer(row.PitCount),
        "LT-21" => Seconds1(row.PitLaneSeconds),
        "LT-22" => Seconds1(row.StationarySeconds),
        "LT-23" => Seconds1(row.PitLoss),
        "LT-24" => StopsRemaining(row.StopsRemaining),
        "LT-25" => LapWindow(row.PitWindowLaps),
        "LT-26" => TyreAge(row.TireAgeLaps),
        "LT-27" => Integer(row.TireCompound),
        "LT-28" => Status(row.Status, row.StatusSeconds),
        "LT-29" => Quality(row.Quality),
        "LT-33" => Integer(row.LastVisitLap),
        "LT-34" => Seconds1(row.TypicalStationary, unknownText: NotSeen),
        "LT-35" => Observations(row.Observations),
        // Advanced and Optional columns have no data in the MVP: nothing, not zeros (10 §1)
        _ => new CellContent(Dash, Tone: CellTone.Muted),
    };

    public static CellContent Format(string columnId, RowModel row, bool isWatched = false) => Format(Get(columnId), row, isWatched);

    private static CellContent Unknown(string text = Dash) => new(text, Tone: CellTone.Muted);

    /// <summary>Prefix of a value by origin when the column header does not carry it (AC-UX-06: origin not only by colour).</summary>
    private static (string Prefix, string Suffix, CellSign Sign) OriginMarks(ValueOrigin origin) => origin switch
    {
        ValueOrigin.Manual => ("", "", CellSign.Manual),
        ValueOrigin.Estimated or ValueOrigin.Predicted => ("≈", "", CellSign.None),
        ValueOrigin.UserAssumption => ("", "*", CellSign.None),
        _ => ("", "", CellSign.None),
    };

    private static string AtLeast(ValueFlags flags) => (flags & ValueFlags.AtLeast) != 0 ? "≥" : "";

    private static CellContent Position(ValueCell cell, bool own)
    {
        if (!cell.IsKnown) return Unknown();
        var marks = OriginMarks(cell.Origin);
        return new CellContent(marks.Prefix + Int(cell.Value) + marks.Suffix, Sign: marks.Sign, Bold: true,
            Decor: CellDecor.PositionCell, DecorValue: own ? (byte)1 : (byte)0);
    }

    private static CellContent Integer(ValueCell cell)
    {
        if (!cell.IsKnown) return Unknown();
        var marks = OriginMarks(cell.Origin);
        return new CellContent(AtLeast(cell.Flags) + marks.Prefix + Int(cell.Value) + marks.Suffix, Sign: marks.Sign);
    }

    private static CellContent Name(string text, CellTone tone, bool bold = false) =>
        string.IsNullOrWhiteSpace(text) ? Unknown() : new CellContent(text, Tone: tone, Bold: bold);

    private static CellContent Gap(GapCell gap)
    {
        // 07 §3.2: a lap or more behind is shown in laps
        if (gap.LapsBehind >= 1) return new CellContent("+" + gap.LapsBehind.ToString(Inv) + " кр");
        if (!gap.Seconds.IsKnown) return Unknown();
        var marks = OriginMarks(gap.Seconds.Origin);
        return new CellContent(marks.Prefix + SignedSeconds(gap.Seconds.Value) + marks.Suffix, Sign: marks.Sign);
    }

    private static CellContent Interval(ValueCell cell)
    {
        if (!cell.IsKnown) return Unknown();
        var marks = OriginMarks(cell.Origin);
        return new CellContent(marks.Prefix + SignedSeconds(cell.Value) + marks.Suffix, Tone: CellTone.Muted, Sign: marks.Sign);
    }

    private static CellContent LapTimeCell(ValueCell cell, int decimals, bool isBestColumn)
    {
        if (!cell.IsKnown) return Unknown();
        var marks = OriginMarks(cell.Origin);
        string text = marks.Prefix + LapTime(cell.Value, decimals) + marks.Suffix;
        // 10 §4.1: personal best Green; slow (pit, traffic) Muted; ◆ Purple — best of the class
        if ((cell.Flags & ValueFlags.ClassBest) != 0)
            return new CellContent(text, Tone: CellTone.Purple, Sign: CellSign.ClassBest);
        if (!isBestColumn && (cell.Flags & ValueFlags.PersonalBest) != 0)
            return new CellContent(text, Tone: CellTone.Green, Sign: marks.Sign);
        if ((cell.Flags & ValueFlags.Slow) != 0)
            return new CellContent(text, Tone: CellTone.Muted, Sign: marks.Sign);
        return new CellContent(text, Sign: marks.Sign);
    }

    private static CellContent Seconds1(ValueCell cell, string unknownText = Dash)
    {
        if (!cell.IsKnown) return Unknown(unknownText);
        var marks = OriginMarks(cell.Origin);
        string text = AtLeast(cell.Flags) + marks.Prefix + cell.Value.ToString("0.0", Inv) + marks.Suffix;
        if ((cell.Flags & ValueFlags.Anomaly) != 0)
            return new CellContent(text, Tone: CellTone.Warning, Sign: CellSign.Anomaly);
        if ((cell.Flags & ValueFlags.Provisional) != 0)
            return new CellContent(text, Tone: CellTone.Muted, Sign: marks.Sign);
        return new CellContent(text, Sign: marks.Sign);
    }

    /// <summary>LT-04: centre with P, range without P (09 §4.4): «P4 (3–5)»; equal bounds → «P4»; no strength → «?».</summary>
    private static CellContent NetPosition(RangeCell cell)
    {
        if (!cell.IsKnown) return Unknown();
        if (cell.Strength == Strength.None) return Unknown(NotSeen);
        string mid = "P" + Int(cell.Mid);
        return new CellContent(mid, RangeSuffix(cell), Bold: true);
    }

    /// <summary>LT-24: own stops are a calculation — «9 расчёт»; rivals' are an estimate — «9 (9–10)» (10 §4.1).</summary>
    private static CellContent StopsRemaining(RangeCell cell)
    {
        if (!cell.IsKnown) return Unknown();
        if (cell.Strength == Strength.None && cell.Origin is ValueOrigin.Estimated or ValueOrigin.Predicted) return Unknown(NotSeen);
        string mid = AtLeast(cell.Flags) + Int(cell.Mid);
        if (cell.Origin is ValueOrigin.Computed or ValueOrigin.Measured)
            return new CellContent(mid, "расчёт", Bold: true);
        var marks = OriginMarks(cell.Origin);
        return new CellContent(mid + marks.Suffix, RangeSuffix(cell), Bold: true, Sign: marks.Sign);
    }

    /// <summary>LT-25: lap range «364–367» (09 §4.4: short dash without spaces).</summary>
    private static CellContent LapWindow(RangeCell cell)
    {
        if (!cell.IsKnown) return Unknown();
        if (cell.Strength == Strength.None && cell.Origin is ValueOrigin.Estimated or ValueOrigin.Predicted) return Unknown(NotSeen);
        return new CellContent(RangeText(cell.Lo, cell.Hi));
    }

    /// <summary>
    /// LT-26 (09 §6.12, 07 §5.4): «14», «22–49», «≥13», «?», «ждёт ✎». Never a continuation of an old count; an unseen
    /// change is «?» or «≥ n». <see cref="CellContent.DecorValue"/> is the <see cref="ValueOrigin"/> for the glyph.
    /// </summary>
    private static CellContent TyreAge(RangeCell cell)
    {
        byte origin = (byte)cell.Origin;
        if ((cell.Flags & ValueFlags.AwaitingMark) != 0)
            return new CellContent("ждёт", Tone: CellTone.Gold, Sign: CellSign.Manual, Decor: CellDecor.TyreGlyph, DecorValue: origin);
        if (!cell.IsKnown) return new CellContent(NotSeen, Tone: CellTone.Muted, Decor: CellDecor.TyreGlyph);
        string text;
        if (double.IsPositiveInfinity(cell.Hi) || (cell.Flags & ValueFlags.AtLeast) != 0)
            text = "≥" + Int(cell.Lo);
        else
            text = RangeText(cell.Lo, cell.Hi);
        return new CellContent(text, Sign: cell.Origin == ValueOrigin.Manual ? CellSign.Manual : CellSign.None,
            Decor: CellDecor.TyreGlyph, DecorValue: origin);
    }

    /// <summary>LT-28 (10 §4.1): ПИТ 0:06, БОКС 0:21, ВЫЕЗД, ГАРАЖ 4:12, НЕТ В МИРЕ, ФИНИШ; on track the cell is empty.</summary>
    private static CellContent Status(RowStatus status, ValueCell seconds)
    {
        string timer = seconds.IsKnown ? " " + Clock(seconds.Value) : "";
        return status switch
        {
            RowStatus.OnTrack => new CellContent("", Decor: CellDecor.StatusTag, DecorValue: (byte)status),
            RowStatus.PitLane => new CellContent("ПИТ" + timer, Tone: CellTone.Gold, Decor: CellDecor.StatusTag, DecorValue: (byte)status),
            RowStatus.InStall => new CellContent("БОКС" + timer, Tone: CellTone.Gold, Decor: CellDecor.StatusTag, DecorValue: (byte)status),
            RowStatus.PitExit => new CellContent("ВЫЕЗД", Tone: CellTone.BlueText, Decor: CellDecor.StatusTag, DecorValue: (byte)status),
            RowStatus.Garage => new CellContent("ГАРАЖ" + timer, Tone: CellTone.Muted, Decor: CellDecor.StatusTag, DecorValue: (byte)status),
            RowStatus.NotInWorld => new CellContent("НЕТ В МИРЕ", Tone: CellTone.Muted, Decor: CellDecor.StatusTag, DecorValue: (byte)status),
            RowStatus.Finished => new CellContent("ФИНИШ", Tone: CellTone.Secondary, Decor: CellDecor.StatusTag, DecorValue: (byte)status),
            RowStatus.Left => new CellContent("ВЫБЫЛ", Tone: CellTone.Muted, Decor: CellDecor.StatusTag, DecorValue: (byte)status),
            _ => Unknown(),
        };
    }

    /// <summary>LT-29 (09 §3.2): Fresh — empty, Aging — ○, Stale — ●, Lost — ✕ (drawn as shapes; text for readers).</summary>
    private static CellContent Quality(RowQuality q) => q.Freshness switch
    {
        Freshness.Aging => new CellContent("○", Tone: CellTone.Secondary, Decor: CellDecor.QualityMarker, DecorValue: (byte)q.Freshness),
        Freshness.Stale => new CellContent("●", Tone: CellTone.Warning, Decor: CellDecor.QualityMarker, DecorValue: (byte)q.Freshness),
        Freshness.Lost => new CellContent("✕", Tone: CellTone.Red, Decor: CellDecor.QualityMarker, DecorValue: (byte)q.Freshness),
        _ => new CellContent("", Decor: CellDecor.QualityMarker, DecorValue: (byte)q.Freshness),
    };

    /// <summary>
    /// LT-35 «7+1/13» (10 §4.1). The contract has no «unknown» for coverage, and the history fills it with visits: with
    /// no visit the cell is «—» (nothing to cover), not «0/0».
    /// </summary>
    private static CellContent Observations(ObservationCoverage o)
    {
        if (o.Total <= 0) return Unknown();
        string text = o.Partial > 0
            ? string.Create(Inv, $"{o.Marked}+{o.Partial}/{o.Total}")
            : string.Create(Inv, $"{o.Marked}/{o.Total}");
        return new CellContent(text, Sign: o.Marked + o.Partial > 0 ? CellSign.Manual : CellSign.None);
    }

    private static string? RangeSuffix(RangeCell cell)
    {
        if (double.IsPositiveInfinity(cell.Hi)) return "(≥" + Int(cell.Lo) + ")";
        if (Int(cell.Lo) == Int(cell.Hi)) return null;
        return "(" + RangeText(cell.Lo, cell.Hi) + ")";
    }

    /// <summary>«361–363»; equal bounds give one number (09 §6.4).</summary>
    public static string RangeText(double lo, double hi)
    {
        if (double.IsPositiveInfinity(hi)) return "≥" + Int(lo);
        string a = Int(lo), b = Int(hi);
        return a == b ? a : a + "–" + b;
    }

    /// <summary>Whole number, invariant; ASCII «-» for negatives (09 §4.2: Bahnschrift has no U+2212).</summary>
    public static string Int(double value) => Math.Round(value, MidpointRounding.AwayFromZero).ToString("0", Inv);

    /// <summary>Lap time «m:ss.fff» (09 §4.4); under a minute «ss.fff».</summary>
    public static string LapTime(double seconds, int decimals = 3)
    {
        double scale = Math.Pow(10, decimals);
        long units = (long)Math.Round(Math.Abs(seconds) * scale, MidpointRounding.AwayFromZero);
        long perMinute = (long)(60 * scale);
        long minutes = units / perMinute;
        double rest = (units % perMinute) / scale;
        string sign = seconds < 0 ? "-" : "";
        string fmt = decimals switch { 1 => "00.0", 2 => "00.00", _ => "00.000" };
        if (minutes == 0) return sign + rest.ToString(fmt.Substring(1), Inv);
        return sign + minutes.ToString(Inv) + ":" + rest.ToString(fmt, Inv);
    }

    /// <summary>Gap or interval «+11.4», «+1:14.3» (09 §4.4).</summary>
    public static string SignedSeconds(double seconds)
    {
        string sign = seconds < 0 ? "-" : "+";
        double a = Math.Abs(seconds);
        if (Math.Round(a, 1, MidpointRounding.AwayFromZero) >= 60) return sign + LapTime(a, 1);
        return sign + a.ToString("0.0", Inv);
    }

    /// <summary>Timer «m:ss» of the status tag (10 §4.1: ПИТ 0:06, ГАРАЖ 4:12).</summary>
    public static string Clock(double seconds)
    {
        long s = (long)Math.Floor(Math.Max(0, seconds));
        return (s / 60).ToString(Inv) + ":" + (s % 60).ToString("00", Inv);
    }

    // ---------------------------------------------------------------- tooltip (09 §6.9)

    /// <summary>Origin in plain words (09 §3.1, last column).</summary>
    public static string OriginText(ValueOrigin origin) => origin switch
    {
        ValueOrigin.Measured => "измерение SDK",
        ValueOrigin.Observed => "наблюдение: вывод по данным SDK",
        ValueOrigin.Computed => "расчёт из измерений",
        ValueOrigin.Estimated => "оценка",
        ValueOrigin.Predicted => "прогноз",
        ValueOrigin.Manual => "ваша отметка",
        ValueOrigin.UserAssumption => "допущение: задано вами",
        _ => "нет данных",
    };

    /// <summary>Freshness in words for a value (09 §3.2); empty when fresh.</summary>
    public static string FreshnessText(Freshness freshness) => freshness switch
    {
        Freshness.Aging => "стареет",
        Freshness.Stale => "⚠ устарело",
        Freshness.Lost => "потеряно",
        _ => "",
    };

    /// <summary>Tooltip of a cell: column, origin and freshness of the value, extras (official position, stint minutes).</summary>
    public static string Tooltip(TimingColumn column, RowModel row)
    {
        var lines = new List<string>(4) { column.HeaderText + " — " + column.Description };
        void Value(ValueOrigin origin, Freshness freshness)
        {
            string f = FreshnessText(freshness);
            lines.Add(OriginText(origin) + (f.Length > 0 ? " · " + f : ""));
        }
        switch (column.Id)
        {
            case "LT-01":
            case "LT-02":
                Value((column.Id == "LT-01" ? row.TrackPosition : row.ClassPosition).Origin,
                      (column.Id == "LT-01" ? row.TrackPosition : row.ClassPosition).Freshness);
                // LT-03 is a tooltip in the MVP (04 §5)
                lines.Add("Офиц. (iRacing, последнее пересечение линии): " +
                          (row.OfficialPosition.IsKnown ? Int(row.OfficialPosition.Value) : Dash));
                break;
            case "LT-04": Range(row.NetPosition); lines.Add("С учётом оставшихся питов по допущениям; оценка, не позиция на трассе"); break;
            case "LT-24": Range(row.StopsRemaining); break;
            case "LT-25": Range(row.PitWindowLaps); break;
            case "LT-26": Range(row.TireAgeLaps); break;
            case "LT-19":
                Value(row.StintLaps.Origin, row.StintLaps.Freshness);
                if (row.StintSeconds.IsKnown) lines.Add("В стинте: " + Int(row.StintSeconds.Value / 60) + " мин");
                break;
            case "LT-28": Value(row.StatusSeconds.Origin, row.StatusSeconds.Freshness); break;
            case "LT-29":
                lines.Add("Свежесть: " + (row.Quality.Freshness == Freshness.Fresh ? "свежие" : FreshnessText(row.Quality.Freshness)));
                if (row.Quality.GapCount > 0) lines.Add("Разрывов истории: " + row.Quality.GapCount.ToString(Inv));
                if ((row.Quality.Coverage & CoverageFlags.PartialStart) != 0) lines.Add("История неполная: значения «≥ n»");
                if ((row.Quality.Warnings & RowWarnings.StaleInputs) != 0) lines.Add("Входы расчётов устарели");
                if ((row.Quality.Warnings & RowWarnings.IdentityChanged) != 0) lines.Add("Состав участника менялся");
                break;
            default:
                if (CellOf(column.Id, row) is { } cell) Value(cell.Origin, cell.Freshness);
                break;
        }
        return string.Join("\n", lines);

        void Range(RangeCell r)
        {
            Value(r.Origin, r.Freshness);
            if (r.IsKnown && r.Origin is ValueOrigin.Estimated or ValueOrigin.Predicted)
                lines.Add("устойчивость: " + StrengthText(r.Strength) + (((r.Flags & ValueFlags.InputsStale) != 0) ? " · входы устарели, диапазон шире" : ""));
        }
    }

    private static string StrengthText(Strength s) => s switch
    {
        Strength.Strong => "высокая",
        Strength.Medium => "средняя",
        Strength.Weak => "низкая",
        _ => "нет",
    };

    /// <summary>The single value cell of a column, if it has one (for the tooltip).</summary>
    private static ValueCell? CellOf(string id, RowModel r) => id switch
    {
        "LT-03" => r.OfficialPosition,
        "LT-11" => r.Laps,
        "LT-12" => r.GapToClassLeader.Seconds,
        "LT-13" => r.Interval,
        "LT-14" => r.LastLap,
        "LT-15" => r.BestLap,
        "LT-16" => r.CleanPace,
        "LT-17" => r.Average5,
        "LT-20" => r.PitCount,
        "LT-21" => r.PitLaneSeconds,
        "LT-22" => r.StationarySeconds,
        "LT-23" => r.PitLoss,
        "LT-27" => r.TireCompound,
        "LT-33" => r.LastVisitLap,
        "LT-34" => r.TypicalStationary,
        _ => null,
    };

    // ---------------------------------------------------------------- sorting (10 §4.4)

    /// <summary>
    /// Sort key of a cell: <see cref="SortKey.Unknown"/> for «—» and «?» (always at the bottom, both directions);
    /// estimates by centre, ties by the lower bound (10 §4.4). <paramref name="allClasses"/>: «Кл» in mode «Все» keeps the
    /// overall order (10 §4.4), so its key is the track position.
    /// </summary>
    public static SortKey SortKeyOf(string columnId, RowModel r, bool isWatched, bool allClasses) => columnId switch
    {
        "LT-01" => V(r.TrackPosition),
        "LT-02" => allClasses ? V(r.TrackPosition) : V(r.ClassPosition),
        Watch => new SortKey(isWatched ? 0 : 1, 0),
        "LT-03" => V(r.OfficialPosition),
        "LT-04" => R(r.NetPosition),
        "LT-06" => CarNumberKey(r.CarNumber),
        "LT-07" => T(r.TeamName),
        "LT-08" => T(r.DriverName),
        "LT-09" => T(r.CarName),
        "LT-10" => T(r.ClassName),
        "LT-11" => V(r.Laps),
        "LT-12" => r.GapToClassLeader.LapsBehind >= 1
            ? new SortKey(r.GapToClassLeader.LapsBehind, r.GapToClassLeader.Seconds.IsKnown ? r.GapToClassLeader.Seconds.Value : 0)
            : r.GapToClassLeader.Seconds.IsKnown ? new SortKey(0, r.GapToClassLeader.Seconds.Value) : SortKey.Unknown,
        "LT-13" => V(r.Interval),
        "LT-14" => V(r.LastLap),
        "LT-15" => V(r.BestLap),
        "LT-16" => V(r.CleanPace),
        "LT-17" => V(r.Average5),
        "LT-19" => V(r.StintLaps),
        "LT-20" => V(r.PitCount),
        "LT-21" => V(r.PitLaneSeconds),
        "LT-22" => V(r.StationarySeconds),
        "LT-23" => V(r.PitLoss),
        "LT-24" => R(r.StopsRemaining),
        "LT-25" => R(r.PitWindowLaps),
        "LT-26" => R(r.TireAgeLaps),
        "LT-27" => V(r.TireCompound),
        "LT-28" => r.Status == RowStatus.Unknown ? SortKey.Unknown : new SortKey((int)r.Status, r.StatusSeconds.IsKnown ? r.StatusSeconds.Value : 0),
        "LT-29" => new SortKey((int)r.Quality.Freshness, r.Quality.GapCount),
        "LT-33" => V(r.LastVisitLap),
        "LT-34" => V(r.TypicalStationary),
        "LT-35" => r.Observations.Total > 0 ? new SortKey((r.Observations.Marked + r.Observations.Partial) / (double)r.Observations.Total, r.Observations.Total) : SortKey.Unknown,
        _ => SortKey.Unknown,
    };

    private static SortKey V(ValueCell c) => c.IsKnown ? new SortKey(c.Value, 0) : SortKey.Unknown;

    private static SortKey R(RangeCell c) => c.IsKnown ? new SortKey(c.Mid, c.Lo) : SortKey.Unknown;

    private static SortKey T(string s) => string.IsNullOrWhiteSpace(s) ? SortKey.Unknown : new SortKey(0, 0, s);

    private static SortKey CarNumberKey(string number)
    {
        if (string.IsNullOrWhiteSpace(number)) return SortKey.Unknown;
        return int.TryParse(number, NumberStyles.Integer, Inv, out int n) ? new SortKey(n, 0) : new SortKey(int.MaxValue, 0, number);
    }
}

/// <summary>Comparable key of a cell for sorting (10 §4.4). Unknown keys sort last in both directions.</summary>
public readonly record struct SortKey(double Primary, double Secondary, string? Text = null, bool IsUnknown = false)
{
    public static SortKey Unknown => new(0, 0, null, true);

    /// <summary>Compares two known keys: primary, then secondary, then text (ordinal, case-insensitive).</summary>
    public static int CompareKnown(in SortKey a, in SortKey b)
    {
        int c = a.Primary.CompareTo(b.Primary);
        if (c != 0) return c;
        c = a.Secondary.CompareTo(b.Secondary);
        if (c != 0) return c;
        return string.Compare(a.Text, b.Text, StringComparison.OrdinalIgnoreCase);
    }
}

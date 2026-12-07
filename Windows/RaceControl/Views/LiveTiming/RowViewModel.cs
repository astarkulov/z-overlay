using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Windows.RaceControl.Controls;

namespace ApexHUD.Windows.RaceControl.Views.LiveTiming;

/// <summary>
/// One Live Timing row, stable by <see cref="EntryId"/> for the lifetime of the table (10 §4.5, §11.2): a frame updates
/// its <see cref="Model"/> in place, so the WPF container, the selection and the scroll position survive any update.
/// Formatted cells are cached per model and rebuilt only when the model changes (B-10: unchanged rows cost nothing).
/// Runs on the UI thread.
/// </summary>
public sealed class RowViewModel
{
    /// <summary>How long ▲/▼ stays next to the position after a change (09 §9, 10 §4.5).</summary>
    public static readonly TimeSpan PositionChangeVisible = TimeSpan.FromSeconds(10);

    private readonly Dictionary<string, CellContent> _cells = new(StringComparer.Ordinal);
    private bool? _watchOverride;

    public RowViewModel(RowModel model, TimeSpan now)
    {
        ArgumentNullException.ThrowIfNull(model);
        EntryId = model.EntryId;
        Model = model;
        PositionChangedAt = now - PositionChangeVisible;
    }

    public int EntryId { get; }

    /// <summary>The latest row of the frame (unformatted numbers, origin and freshness per value).</summary>
    public RowModel Model { get; private set; }

    public bool IsSelected { get; private set; }

    /// <summary>Watchlist state: the history's value, or the user's toggle until the history confirms it.</summary>
    public bool IsWatched => _watchOverride ?? Model.IsWatched;

    /// <summary>A toggle was sent and the history has not reflected it yet.</summary>
    public bool HasPendingWatch => _watchOverride.HasValue;

    /// <summary>Position in the displayed order (for the alternating row background); −1 when not displayed.</summary>
    public int DisplayIndex { get; private set; } = -1;

    /// <summary>Last class-position change: + gained (▲), − lost (▼); 0 none (09 §9).</summary>
    public int PositionDelta { get; private set; }

    public TimeSpan PositionChangedAt { get; private set; }

    /// <summary>Incremented on every visible change; the row element redraws when it moves.</summary>
    public long Version { get; private set; }

    /// <summary>Frame stamp of the last frame that contained this entry (set by <see cref="LiveTimingViewModel"/>).</summary>
    internal long LastSeenFrame { get; set; }

    /// <summary>Raised when the row must be redrawn (model, selection, watch, index parity, ▲/▼ expiry).</summary>
    public event EventHandler? Changed;

    /// <summary>True while ▲/▼ is shown (10 s after the change).</summary>
    public bool ShowsPositionChange(TimeSpan now) => PositionDelta != 0 && now - PositionChangedAt < PositionChangeVisible;

    /// <summary>The formatted cell of a column (cached until the model changes).</summary>
    public CellContent Cell(TimingColumn column)
    {
        if (column.Id == TimingColumns.Watch) return TimingColumns.Format(column, Model, IsWatched);
        if (!_cells.TryGetValue(column.Id, out var c))
        {
            c = TimingColumns.Format(column, Model, IsWatched);
            _cells[column.Id] = c;
        }
        return c;
    }

    /// <summary>
    /// Applies the row of a new frame. Returns false and raises nothing when the row is equal to the current one
    /// (record value equality): an unchanged row is not redrawn.
    /// </summary>
    internal bool Apply(RowModel model, TimeSpan now)
    {
        if (model.EntryId != EntryId) throw new ArgumentException("EntryId of a row never changes", nameof(model));
        if (model.Equals(Model)) return false;
        var old = Model;
        Model = model;
        _cells.Clear();
        if (old.ClassPosition.IsKnown && model.ClassPosition.IsKnown && old.ClassId == model.ClassId)
        {
            // Smaller position number is better: 5 → 4 is a gain (▲, +1)
            int delta = (int)Math.Round(old.ClassPosition.Value - model.ClassPosition.Value);
            if (delta != 0)
            {
                PositionDelta = delta;
                PositionChangedAt = now;
            }
        }
        if (_watchOverride is { } w && w == model.IsWatched) _watchOverride = null;
        Raise();
        return true;
    }

    /// <summary>Hides ▲/▼ once its 10 s are over (redraw only for rows that showed it).</summary>
    internal bool ExpirePositionChange(TimeSpan now)
    {
        if (PositionDelta == 0 || now - PositionChangedAt < PositionChangeVisible) return false;
        PositionDelta = 0;
        Raise();
        return true;
    }

    internal void SetSelected(bool selected)
    {
        if (IsSelected == selected) return;
        IsSelected = selected;
        Raise();
    }

    internal void SetWatchOverride(bool? watched)
    {
        if (_watchOverride == watched) return;
        _watchOverride = watched;
        Raise();
    }

    internal void SetDisplayIndex(int index)
    {
        if (DisplayIndex == index) return;
        bool parityChanged = DisplayIndex < 0 || index < 0 || (DisplayIndex & 1) != (index & 1);
        DisplayIndex = index;
        if (parityChanged) Raise();
    }

    /// <summary>Redraw without a data change (density, columns, horizontal offset are drawn by the grid itself).</summary>
    internal void Invalidate() => Raise();

    private void Raise()
    {
        Version++;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

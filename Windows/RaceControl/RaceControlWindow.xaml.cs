using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Theme;
using ApexHUD.Windows.RaceControl.Shell;
using ApexHUD.Windows.RaceControl.Views.PitWall;

namespace ApexHUD.Windows.RaceControl;

/// <summary>
/// The Race Control window (10 §7, 05 §11.1): a normal WPF window with the standard frame — in the taskbar, Alt+Tab,
/// not on top, not click-through, no owner, not <c>Application.MainWindow</c>. Closing closes only this window.
/// States: normal, maximized, borderless full screen on the monitor bounds (F11; F11 or Esc leaves). Monitor choice is
/// in the window menu; placement rules are the pure <see cref="WindowPlacement"/>. The shell — rail, S-01 strip, slots —
/// follows <see cref="ShellViewModel"/>; density and UI scale (80…200 % as the root LayoutTransform) follow 10 §12.
/// Ctrl+Z / Ctrl+Y anywhere in the window go to the Pit Wall undo stack (DL-033, <see cref="UndoTarget"/>).
/// Works in DIP only; the process DPI mode is not changed (10 §7.5).
/// </summary>
public partial class RaceControlWindow : Window, IRaceControlWindowHost
{
    public const string MoveToMonitorHeader = "Переместить на монитор…";
    public const string FullscreenHeader = "Полноэкранный режим";

    private readonly ShellViewModel _vm;
    private readonly Func<SavedWindowPlacement?>? _loadPlacement;
    private readonly Action<SavedWindowPlacement>? _savePlacement;
    private readonly Func<Matrix, IReadOnlyList<MonitorInfo>> _monitorSource;
    private readonly Dictionary<SectionId, Func<FrameworkElement>> _sectionViewFactories = new();
    private readonly Dictionary<(string Slot, SectionId Section), FrameworkElement> _sectionViews = new();

    private RaceControlWindowMode _mode = RaceControlWindowMode.Normal;
    private bool _returnToMaximized;
    private bool _maximizeOnFirstActivation;
    private bool _applyingBounds;
    private Rect _normalBounds = Rect.Empty;
    private Rect _targetBounds = Rect.Empty;
    private MonitorInfo? _monitor;

    /// <param name="shell">Shell state; a new one with defaults (Strategist, Comfortable, 100 %) when null.</param>
    /// <param name="loadPlacement">Saved placement (<c>RaceControlSettings.Window</c>, wired by INT-01); null = first start.</param>
    /// <param name="savePlacement">Called when the window closes, with the placement to save.</param>
    /// <param name="monitors">Monitor list in DIP for a device transform; Windows monitors by default (tests pass fakes).</param>
    public RaceControlWindow(
        ShellViewModel? shell = null,
        Func<SavedWindowPlacement?>? loadPlacement = null,
        Action<SavedWindowPlacement>? savePlacement = null,
        Func<Matrix, IReadOnlyList<MonitorInfo>>? monitors = null)
    {
        _vm = shell ?? new ShellViewModel();
        _loadPlacement = loadPlacement;
        _savePlacement = savePlacement;
        _monitorSource = monitors ?? MonitorEnumerator.FromSystem;

        InitializeComponent();

        _vm.LayoutChanged += (_, _) => { RebuildRail(); RebuildWorkspace(); };
        _vm.AppearanceChanged += (_, _) => ApplyAppearance();
        _vm.FrameApplied += (_, _) => { if (WindowState != WindowState.Minimized) UpdateFrameTexts(); };

        PreviewKeyDown += OnPreviewKeyDown;
        Activated += OnActivated;
        Closing += OnClosing;
        StateChanged += OnStateChanged;
        LocationChanged += (_, _) => TrackNormalBounds();
        SizeChanged += (_, _) => TrackNormalBounds();

        ApplyAppearance();
        RebuildWorkspace();
        UpdateFrameTexts();
    }

    public ShellViewModel Shell => _vm;

    /// <summary>Normal, maximized or full screen (a pending maximize of a non-activated open counts as maximized).</summary>
    public RaceControlWindowMode Mode => _maximizeOnFirstActivation ? RaceControlWindowMode.Maximized : _mode;

    /// <summary>The monitor the window is placed on (null before placement).</summary>
    public MonitorInfo? CurrentMonitor => _monitor;

    /// <summary>
    /// The bounds in DIP the window last asked for (placement, full screen, move to a monitor), or its real bounds after
    /// the user moved or resized the shown window; empty before placement. This is what the placement rules computed.
    /// The real HWND may differ: Windows caps a window's size at <c>SM_CXMAXTRACK</c> × <c>SM_CYMAXTRACK</c>
    /// (<see cref="SystemParameters.MaximumWindowTrackWidth"/>, the virtual screen plus the frame) through the default
    /// <c>WM_GETMINMAXINFO</c>, and WPF writes the capped size back into <c>Width</c>/<c>Height</c>. Bounds of a
    /// monitor that really exists always fit; a larger rectangle (a fake monitor in a test) does not.
    /// </summary>
    public Rect TargetBounds => _targetBounds;

    /// <summary>Takes the latest frame on the UI thread (05 §8). A minimized window does not redraw (10 §7.6).</summary>
    public void ApplyFrame(RaceControlFrame frame) => _vm.ApplyFrame(frame);

    /// <summary>
    /// Registers the view of a section (UI-02…UI-04). A view is created once per slot and kept across layout changes,
    /// so its selection and scroll survive switching workspaces, collapsing and maximizing.
    /// </summary>
    public void SetSectionView(SectionId section, Func<FrameworkElement> factory)
    {
        _sectionViewFactories[section] = factory;
        foreach (var key in _sectionViews.Keys.Where(k => k.Section == section).ToList())
            _sectionViews.Remove(key);
        RebuildWorkspace();
    }

    // ---------------- Monitors and placement (10 §7.3–7.4) ----------------

    /// <summary>Monitors in DIP of this window (system-aware process: one device transform for all, 10 §7.5).</summary>
    /// <remarks>
    /// Before the first Show the window is not yet the root visual of its source, so
    /// <c>PresentationSource.FromVisual</c> is null even after <c>EnsureHandle</c>; the transform is taken from the
    /// <see cref="HwndSource"/> of the HWND instead, otherwise a placement before Show would treat pixels as DIP at a
    /// Windows scale other than 100 %.
    /// </remarks>
    public IReadOnlyList<MonitorInfo> GetMonitors()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var source = (hwnd != IntPtr.Zero ? HwndSource.FromHwnd(hwnd) : null) ?? PresentationSource.FromVisual(this);
        var fromDevice = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        return _monitorSource(fromDevice);
    }

    /// <summary>
    /// Places the hidden window for its first show (10 §7.4): creates the HWND without showing it, resolves the saved
    /// placement against the monitors and sets the normal-state bounds and activation. Returns what to do after Show.
    /// </summary>
    public ShowPlan PrepareShow(bool activate)
    {
        new WindowInteropHelper(this).EnsureHandle();
        var placement = WindowPlacement.Resolve(_loadPlacement?.Invoke(), GetMonitors());
        var plan = WindowPlacement.PlanShow(placement, activate);
        _monitor = placement.Monitor;
        _normalBounds = placement.NormalBounds;
        _returnToMaximized = placement.ReturnToMaximized;
        ShowActivated = plan.ShowActivated;
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowState = WindowState.Normal;
        SetBounds(plan.BoundsBeforeShow);
        _mode = RaceControlWindowMode.Normal;
        _maximizeOnFirstActivation = plan.MaximizeOnFirstActivation;
        return plan;
    }

    void IRaceControlWindowHost.ShowWindow(bool activate)
    {
        var plan = PrepareShow(activate);
        Show();
        if (plan.MaximizeAfterShow)
        {
            WindowState = WindowState.Maximized;
            _mode = RaceControlWindowMode.Maximized;
        }
        if (plan.FullscreenAfterShow)
            EnterFullscreen(_monitor);
    }

    bool IRaceControlWindowHost.IsMinimized => WindowState == WindowState.Minimized;

    void IRaceControlWindowHost.RestoreIfMinimized()
    {
        if (WindowState == WindowState.Minimized)
            WindowState = _mode == RaceControlWindowMode.Maximized ? WindowState.Maximized : WindowState.Normal;
    }

    /// <summary>What to save (10 §7.4): monitor, normal bounds in DIP, maximized, full screen.</summary>
    public SavedWindowPlacement CapturePlacement()
    {
        var normal = _normalBounds;
        if (_mode == RaceControlWindowMode.Normal && !_maximizeOnFirstActivation && WindowState == WindowState.Normal)
            normal = CurrentBounds();
        else if (WindowState == WindowState.Maximized && !RestoreBounds.IsEmpty)
            normal = RestoreBounds;

        bool fullscreen = _mode == RaceControlWindowMode.Fullscreen;
        bool maximized = fullscreen ? _returnToMaximized : Mode == RaceControlWindowMode.Maximized;
        var monitors = GetMonitors();
        var monitor = _monitor ?? WindowPlacement.MonitorOf(normal, monitors);
        return new SavedWindowPlacement(monitor.DeviceName, normal, maximized, fullscreen);
    }

    /// <summary>F11.</summary>
    public void ToggleFullscreen()
    {
        if (_mode == RaceControlWindowMode.Fullscreen) ExitFullscreen();
        else EnterFullscreen(null);
    }

    /// <summary>Borderless full screen on the monitor bounds (over this monitor's taskbar); remembers the state it came from.</summary>
    public void EnterFullscreen(MonitorInfo? monitor)
    {
        if (_mode == RaceControlWindowMode.Fullscreen) return;
        if (WindowState == WindowState.Maximized)
        {
            _returnToMaximized = true;
            if (!RestoreBounds.IsEmpty) _normalBounds = RestoreBounds;
        }
        else if (_maximizeOnFirstActivation)
            _returnToMaximized = true;
        else
        {
            _returnToMaximized = false;
            _normalBounds = CurrentBounds();
        }

        var target = monitor ?? _monitor ?? WindowPlacement.MonitorOf(_normalBounds, GetMonitors());
        _monitor = target;
        _maximizeOnFirstActivation = false;
        _mode = RaceControlWindowMode.Fullscreen;
        _applyingBounds = true;
        try
        {
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            SetBounds(WindowPlacement.FullscreenBounds(target));
        }
        finally { _applyingBounds = false; }
    }

    /// <summary>Back to the state before full screen (F11 or Esc).</summary>
    public void ExitFullscreen()
    {
        if (_mode != RaceControlWindowMode.Fullscreen) return;
        _applyingBounds = true;
        try
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            if (!_normalBounds.IsEmpty) SetBounds(_normalBounds);
            _mode = _returnToMaximized ? RaceControlWindowMode.Maximized : RaceControlWindowMode.Normal;
            if (_returnToMaximized) WindowState = WindowState.Maximized;
        }
        finally { _applyingBounds = false; }
    }

    /// <summary>"Переместить на монитор…": keeps the state; full screen re-stretches to the new monitor (10 §7.3).</summary>
    public void MoveToMonitor(MonitorInfo target)
    {
        var from = _monitor ?? WindowPlacement.MonitorOf(_normalBounds.IsEmpty ? CurrentBounds() : _normalBounds, GetMonitors());
        var source = _normalBounds.IsEmpty ? CurrentBounds() : _normalBounds;
        if (_mode == RaceControlWindowMode.Normal && !_maximizeOnFirstActivation && WindowState == WindowState.Normal)
            source = CurrentBounds();
        _normalBounds = WindowPlacement.MoveToMonitor(source, from, target);
        _monitor = target;

        _applyingBounds = true;
        try
        {
            if (_mode == RaceControlWindowMode.Fullscreen)
                SetBounds(WindowPlacement.FullscreenBounds(target));
            else if (_maximizeOnFirstActivation)
                SetBounds(target.WorkArea);
            else if (WindowState == WindowState.Maximized)
            {
                // Order of 10 §7.4: bounds in the normal state, then maximize, so Windows maximizes on that monitor
                WindowState = WindowState.Normal;
                SetBounds(_normalBounds);
                WindowState = WindowState.Maximized;
            }
            else
                SetBounds(_normalBounds);
        }
        finally { _applyingBounds = false; }
    }

    /// <summary>
    /// The window's bounds as the placement rules know them (<see cref="TargetBounds"/>), so the next rule never starts
    /// from a size Windows capped; read from the window only before the first placement.
    /// </summary>
    private Rect CurrentBounds() => _targetBounds.IsEmpty ? ReadBounds() : _targetBounds;

    private Rect ReadBounds()
    {
        double w = double.IsNaN(Width) ? ActualWidth : Width;
        double h = double.IsNaN(Height) ? ActualHeight : Height;
        return new Rect(Left, Top, w, h);
    }

    private void SetBounds(Rect r)
    {
        bool outer = _applyingBounds;
        _applyingBounds = true;
        try
        {
            _targetBounds = r;
            Left = r.X;
            Top = r.Y;
            Width = r.Width;
            Height = r.Height;
        }
        finally { _applyingBounds = outer; }
    }

    private void TrackNormalBounds()
    {
        if (_applyingBounds || !IsLoaded || WindowState != WindowState.Normal) return;
        // The shown window was moved or resized by the user (or by Windows): the real bounds are now the known ones
        _targetBounds = ReadBounds();
        if (_maximizeOnFirstActivation) return;
        if (_mode == RaceControlWindowMode.Normal)
            _normalBounds = _targetBounds;
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (_mode != RaceControlWindowMode.Fullscreen && !_applyingBounds)
        {
            if (WindowState == WindowState.Maximized) _mode = RaceControlWindowMode.Maximized;
            else if (WindowState == WindowState.Normal) _mode = RaceControlWindowMode.Normal;
        }
        if (WindowState != WindowState.Minimized) UpdateFrameTexts();
    }

    private void OnActivated(object? sender, EventArgs e)
    {
        // The user activated a window that was shown without activation: now it may be maximized (10 §7.1)
        if (!_maximizeOnFirstActivation) return;
        _maximizeOnFirstActivation = false;
        _applyingBounds = true;
        try
        {
            if (!_normalBounds.IsEmpty) SetBounds(_normalBounds);
            WindowState = WindowState.Maximized;
            _mode = RaceControlWindowMode.Maximized;
        }
        finally { _applyingBounds = false; }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        // Closing closes only this window; it is never cancelled and never ends ApexHUD (10 §7.6)
        if (_savePlacement == null) return;
        try { _savePlacement(CapturePlacement()); }
        catch (Exception ex) { ApexHUD.Core.Diagnostics.Log.Warn("RaceControl", "Window placement not saved: " + ex.Message); }
    }

    // ---------------- Keyboard (10 §9, §12) ----------------

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        // The window sees the key first (tunnelling) and marks it handled, so a view below never acts on it a second time
        if (HandleKey(key, Keyboard.Modifiers, e.OriginalSource)) e.Handled = true;
    }

    /// <summary>
    /// The undo stack Ctrl+Z / Ctrl+Y of the whole window go to (DL-033): the <see cref="PitWallViewModel"/> of the
    /// registered S-04 views (UI-03, <see cref="PitWallView.Register"/>), until a common undo service of 10 §11
    /// (<c>UndoService</c>) exists. Read from the section views the window created, so a re-registered Pit Wall is
    /// followed at once; null while no Pit Wall view was created — then no mark was made in this window either.
    /// </summary>
    public PitWallViewModel? UndoTarget
    {
        get
        {
            foreach (var view in _sectionViews.Values)
                if (view is PitWallView pitWall) return pitWall.ViewModel;
            return null;
        }
    }

    /// <summary>Window keys as <see cref="HandleKey(Key, ModifierKeys, object?)"/> with the focus outside a text field.</summary>
    public bool HandleKey(Key key, ModifierKeys modifiers) => HandleKey(key, modifiers, null);

    /// <summary>
    /// Window keys: Ctrl+1…6 workspaces; Ctrl+Alt+1…3 density; Ctrl+= / Ctrl+− / Ctrl+0 scale; Ctrl+Z undo and
    /// Ctrl+Y / Ctrl+Shift+Z redo in the Pit Wall stack (<see cref="UndoTarget"/>, DL-033); F11 full screen; Esc cascade
    /// (sections → maximized panel → full screen). Local keys of this window only (10 §9).
    /// </summary>
    /// <param name="focus">
    /// Element that has the keyboard focus (the original source of the key). In a text field (<see cref="TextBoxBase"/>)
    /// Ctrl+Z / Ctrl+Y stay the field's own undo and redo and are not taken by the window.
    /// </param>
    public bool HandleKey(Key key, ModifierKeys modifiers, object? focus)
    {
        bool ctrl = (modifiers & ModifierKeys.Control) != 0;
        bool alt = (modifiers & ModifierKeys.Alt) != 0;
        int digit = Digit(key);

        if (ctrl && alt)
        {
            if (digit is >= 1 and <= 3)
            {
                _vm.Density = (DensityMode)digit;
                return true;
            }
            return false;
        }

        if (ctrl)
        {
            if (digit is >= 1 and <= 6)
            {
                _vm.SwitchWorkspace((WorkspaceId)digit);
                return true;
            }
            switch (key)
            {
                case Key.OemPlus:
                case Key.Add:
                    _vm.ZoomIn();
                    return true;
                case Key.OemMinus:
                case Key.Subtract:
                    _vm.ZoomOut();
                    return true;
            }
            if (digit == 0)
            {
                _vm.ResetZoom();
                return true;
            }
            bool shift = (modifiers & ModifierKeys.Shift) != 0;
            if (key == Key.Z || (key == Key.Y && !shift))
                return RouteUndo(redo: key == Key.Y || shift, focus);
            return false;
        }

        if (modifiers != ModifierKeys.None) return false;
        if (key == Key.F11)
        {
            ToggleFullscreen();
            return true;
        }
        if (key == Key.Escape)
        {
            if (_vm.HandleEscape()) return true;
            if (_mode == RaceControlWindowMode.Fullscreen)
            {
                ExitFullscreen();
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Ctrl+Z (undo) or Ctrl+Y / Ctrl+Shift+Z (redo) anywhere in the window → the Pit Wall stack (DL-033): one action
    /// per key, as the toast and the card promise (10 §5.3–5.4). Not taken in a text field (its own undo) and not
    /// without a Pit Wall in the window. An empty stack still takes the key: there is nothing else for it to do here.
    /// </summary>
    private bool RouteUndo(bool redo, object? focus)
    {
        if (focus is TextBoxBase) return false;
        var target = UndoTarget;
        if (target == null) return false;
        if (redo) target.Redo();
        else target.Undo();
        return true;
    }

    private static int Digit(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => key - Key.D0,
        >= Key.NumPad0 and <= Key.NumPad9 => key - Key.NumPad0,
        _ => -1,
    };

    // ---------------- Window menu (10 §7.3, §12) ----------------

    private void WindowMenuButton_Click(object sender, RoutedEventArgs e) => OpenWindowMenu(WindowMenuButton);

    private void OpenWindowMenu(FrameworkElement target)
    {
        var menu = BuildWindowMenu(GetMonitors());
        menu.PlacementTarget = target;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>The window menu: density, scale, full screen, "Переместить на монитор…" with one item per monitor.</summary>
    public ContextMenu BuildWindowMenu(IReadOnlyList<MonitorInfo> monitors)
    {
        var menu = new ContextMenu();

        var density = new MenuItem { Header = "Плотность" };
        AddDensity(density, DensityMode.Compact, "Компактная", "Ctrl+Alt+1");
        AddDensity(density, DensityMode.Comfortable, "Обычная", "Ctrl+Alt+2");
        AddDensity(density, DensityMode.Large, "Крупная", "Ctrl+Alt+3");
        menu.Items.Add(density);

        var scale = new MenuItem { Header = string.Create(CultureInfo.InvariantCulture, $"Масштаб · {_vm.UiScalePercent} %") };
        scale.Items.Add(Item("Крупнее", "Ctrl+=", _vm.ZoomIn));
        scale.Items.Add(Item("Мельче", "Ctrl+−", _vm.ZoomOut));
        scale.Items.Add(Item("100 %", "Ctrl+0", _vm.ResetZoom));
        menu.Items.Add(scale);

        menu.Items.Add(new Separator());
        var full = Item(FullscreenHeader, "F11", ToggleFullscreen);
        full.IsCheckable = true;
        full.IsChecked = _mode == RaceControlWindowMode.Fullscreen;
        menu.Items.Add(full);

        var move = new MenuItem { Header = MoveToMonitorHeader };
        for (int i = 0; i < monitors.Count; i++)
        {
            var m = monitors[i];
            var item = Item(WindowPlacement.MonitorLabel(i + 1, m), null, () => MoveToMonitor(m));
            item.IsCheckable = true;
            item.IsChecked = _monitor != null && string.Equals(_monitor.DeviceName, m.DeviceName, StringComparison.OrdinalIgnoreCase);
            move.Items.Add(item);
        }
        menu.Items.Add(move);
        return menu;

        void AddDensity(MenuItem parent, DensityMode mode, string header, string keys)
        {
            var item = Item(header, keys, () => _vm.Density = mode);
            item.IsCheckable = true;
            item.IsChecked = _vm.Density == mode;
            parent.Items.Add(item);
        }
    }

    private static MenuItem Item(string header, string? keys, Action action)
    {
        var item = new MenuItem { Header = header, InputGestureText = keys ?? "" };
        item.Click += (_, _) => action();
        return item;
    }

    // ---------------- Appearance: density and scale (10 §12) ----------------

    private void ApplyAppearance()
    {
        var s = _vm.Sizes;
        Resources[LabWorkspace.SizeKeys.RowHeight] = s.RowHeight;
        Resources[LabWorkspace.SizeKeys.TableHeaderHeight] = s.TableHeaderHeight;
        Resources[LabWorkspace.SizeKeys.ToolbarHeight] = s.ToolbarHeight;
        Resources[LabWorkspace.SizeKeys.WindowHeaderHeight] = s.WindowHeaderHeight;
        Resources[LabWorkspace.SizeKeys.PanelHeaderHeight] = s.PanelHeaderHeight;
        Resources[LabWorkspace.SizeKeys.DataFontSize] = s.DataFontSize;
        Resources[LabWorkspace.SizeKeys.SecondaryFontSize] = s.SecondaryFontSize;
        Resources[LabWorkspace.SizeKeys.LabelFontSize] = s.LabelFontSize;
        Resources[LabWorkspace.SizeKeys.CaptionFontSize] = s.CaptionFontSize;
        Resources[LabWorkspace.SizeKeys.TextFontSize] = s.TextFontSize;
        Resources[LabWorkspace.SizeKeys.CellPaddingX] = s.CellPaddingX;
        Resources[LabWorkspace.SizeKeys.PanelPadding] = s.PanelPadding;
        Resources[LabWorkspace.SizeKeys.RailWidth] = s.RailWidth;
        Resources[LabWorkspace.SizeKeys.RailButtonHeight] = s.RailButtonHeight;
        Resources[LabWorkspace.SizeKeys.IconSize] = s.IconSize;
        SetResourceReference(FontSizeProperty, LabWorkspace.SizeKeys.TextFontSize);

        var scale = new ScaleTransform(_vm.UiScale, _vm.UiScale);
        scale.Freeze();
        ShellRoot.LayoutTransform = scale;
        ScaleText.Text = string.Create(CultureInfo.InvariantCulture, $"Масштаб {_vm.UiScalePercent} %");
        RebuildRail();
    }

    // ---------------- Shell: rail, slots, empty state ----------------

    private void UpdateFrameTexts()
    {
        WorkspaceTitleText.Text = _vm.ActiveDefinition.Title;
        StatusChipText.Text = _vm.StatusText;
        EmptyState.Visibility = _vm.HasRace ? Visibility.Collapsed : Visibility.Visible;
        EmptyStateTitle.Text = ShellViewModel.NoRaceTitle;
        EmptyStateText.Text = ShellViewModel.NoRaceExplanation;
    }

    private void RebuildRail()
    {
        RailTop.Children.Clear();
        RailBottom.Children.Clear();
        foreach (var ws in Workspaces.All)
        {
            var id = ws.Id;
            bool active = id == _vm.ActiveWorkspace;
            var button = RailButton(ws.Icon, ws.RailCaption, active, () => _vm.SwitchWorkspace(id));
            button.ToolTip = ws.Title + " · Ctrl+" + ((int)id).ToString(CultureInfo.InvariantCulture);
            AutomationPropertiesHelper(button, "rc-ws-" + id.ToString().ToLowerInvariant(), ws.Title);
            RailTop.Children.Add(button);
        }

        var export = RailButton(LabWorkspaceIcons.Export, "Экспорт", false, () => { });
        export.IsEnabled = false; // Advanced stage (10 §2.1)
        export.ToolTip = "Экспорт — этап Advanced";
        AutomationPropertiesHelper(export, "rc-export", "Экспорт");
        RailBottom.Children.Add(export);

        Button? settings = null;
        settings = RailButton(LabWorkspaceIcons.Settings, "Настройки", false, () => OpenWindowMenu(settings!));
        settings.ToolTip = "Плотность, масштаб, монитор";
        AutomationPropertiesHelper(settings, "rc-settings", "Настройки");
        RailBottom.Children.Add(settings);

        if (WorkspaceTitleText != null) WorkspaceTitleText.Text = _vm.ActiveDefinition.Title;
    }

    private Button RailButton(LabWorkspaceIcon icon, string caption, bool active, Action click)
    {
        var s = _vm.Sizes;
        var iconEl = LabWorkspaceIcons.Create(icon, active ? LabTheme.Gold : LabWorkspace.TextSecondary, s.IconSize);
        iconEl.HorizontalAlignment = HorizontalAlignment.Center;
        // The caption is never cut (10 §2.1: no icon without its caption; UI-10M): SemiCondensed (09 §4.1, as the dense
        // table) and no side padding, so «Настройки» and «Менеджер» fit the rail of every density
        var text = new TextBlock
        {
            Text = caption,
            Margin = new Thickness(0, 3, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontStretch = FontStretches.SemiCondensed,
            Foreground = active ? LabTheme.Text : LabWorkspace.TextSecondary,
            FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
        };
        text.SetResourceReference(TextBlock.FontSizeProperty, LabWorkspace.SizeKeys.CaptionFontSize);
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(iconEl);
        panel.Children.Add(text);
        var button = new Button
        {
            Style = (Style)FindResource("RcFlatButton"),
            Content = panel,
            Padding = new Thickness(0),
            Margin = new Thickness(2, 1, 2, 1),
            Background = active ? LabWorkspace.Selected : Brushes.Transparent,
        };
        button.SetResourceReference(HeightProperty, LabWorkspace.SizeKeys.RailButtonHeight);
        button.Click += (_, _) => click();
        return button;
    }

    private static void AutomationPropertiesHelper(FrameworkElement e, string id, string name)
    {
        System.Windows.Automation.AutomationProperties.SetAutomationId(e, id);
        System.Windows.Automation.AutomationProperties.SetName(e, name);
    }

    private void RebuildWorkspace()
    {
        if (WorkspaceHost == null) return;
        // Detach cached section views from their old slots before reuse
        foreach (var view in _sectionViews.Values)
            if (view.Parent is Border b) b.Child = null;

        var def = _vm.ActiveDefinition;
        if (WorkspaceTitleText != null) WorkspaceTitleText.Text = def.Title;
        if (_vm.MaximizedSlot is { } maxKey && def.FindSlot(maxKey) is { } maxSlot)
        {
            WorkspaceHost.Child = BuildSlot(maxSlot, maximized: true);
            return;
        }

        var grid = new Grid();
        for (int i = 0; i < def.Columns.Length; i++)
        {
            if (i > 0)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(LabWorkspace.PanelGap) });
                var splitter = new GridSplitter
                {
                    Width = LabWorkspace.PanelGap,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    ResizeBehavior = GridResizeBehavior.PreviousAndNext,
                    Background = LabWorkspace.Canvas,
                    Focusable = false,
                };
                Grid.SetColumn(splitter, grid.ColumnDefinitions.Count - 1);
                grid.Children.Add(splitter);
            }
            var col = def.Columns[i];
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(col.Weight, GridUnitType.Star), MinWidth = 160 });
            var colGrid = BuildColumn(col);
            Grid.SetColumn(colGrid, grid.ColumnDefinitions.Count - 1);
            grid.Children.Add(colGrid);
        }
        WorkspaceHost.Child = grid;
    }

    private Grid BuildColumn(ColumnDefinitionSpec col)
    {
        var g = new Grid();
        for (int j = 0; j < col.Slots.Length; j++)
        {
            var slot = col.Slots[j];
            bool collapsed = _vm.IsCollapsed(slot.Key);
            if (j > 0)
            {
                bool resizable = !collapsed && !_vm.IsCollapsed(col.Slots[j - 1].Key);
                g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(LabWorkspace.PanelGap) });
                if (resizable)
                {
                    var splitter = new GridSplitter
                    {
                        Height = LabWorkspace.PanelGap,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        ResizeBehavior = GridResizeBehavior.PreviousAndNext,
                        ResizeDirection = GridResizeDirection.Rows,
                        Background = LabWorkspace.Canvas,
                        Focusable = false,
                    };
                    Grid.SetRow(splitter, g.RowDefinitions.Count - 1);
                    g.Children.Add(splitter);
                }
            }
            g.RowDefinitions.Add(collapsed
                ? new RowDefinition { Height = GridLength.Auto }
                : new RowDefinition { Height = new GridLength(slot.Weight, GridUnitType.Star), MinHeight = 60 });
            var panel = BuildSlot(slot, maximized: false);
            Grid.SetRow(panel, g.RowDefinitions.Count - 1);
            g.Children.Add(panel);
        }
        return g;
    }

    private FrameworkElement BuildSlot(SlotDefinition slot, bool maximized)
    {
        bool collapsed = !maximized && _vm.IsCollapsed(slot.Key);
        var active = _vm.ActiveTab(slot.Key);

        var header = new DockPanel { Background = LabWorkspace.PanelHeader, LastChildFill = true };
        header.SetResourceReference(HeightProperty, LabWorkspace.SizeKeys.PanelHeaderHeight);

        if (slot.Maximizable)
        {
            var b = IconButton(maximized ? LabWorkspaceIcons.Restore : LabWorkspaceIcons.Maximize,
                maximized ? "Вернуть панель (Esc)" : "Развернуть на всю область (двойной щелчок по заголовку)",
                () => _vm.ToggleMaximize(slot.Key));
            DockPanel.SetDock(b, Dock.Right);
            header.Children.Add(b);
        }
        if (slot.Collapsible && !maximized)
        {
            var b = IconButton(collapsed ? LabWorkspaceIcons.TriangleRight : LabWorkspaceIcons.TriangleDown,
                collapsed ? "Развернуть панель" : "Свернуть панель",
                () => _vm.ToggleCollapsed(slot.Key));
            DockPanel.SetDock(b, Dock.Right);
            header.Children.Add(b);
        }

        var tabs = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var tab in slot.Tabs)
        {
            var info = Workspaces.Section(tab.Section);
            bool isActive = tab.Section == active && !collapsed;
            var text = new TextBlock
            {
                Text = tab.Title.ToUpperInvariant(),
                FontWeight = FontWeights.Bold,
                Foreground = isActive ? LabTheme.Text : LabWorkspace.TextSecondary,
                VerticalAlignment = VerticalAlignment.Center,
            };
            text.SetResourceReference(TextBlock.FontSizeProperty, LabWorkspace.SizeKeys.LabelFontSize);
            var underline = new Border
            {
                BorderBrush = isActive ? LabTheme.Gold : Brushes.Transparent,
                BorderThickness = new Thickness(0, 0, 0, 2),
                Child = text,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            var section = tab.Section;
            var b = new Button
            {
                Style = (Style)FindResource("RcFlatButton"),
                Content = underline,
                Padding = new Thickness(6, 0, 6, 0),
                VerticalContentAlignment = VerticalAlignment.Stretch,
                ToolTip = info.Code + " · " + info.Title,
            };
            b.Click += (_, _) => _vm.ActivateTab(slot.Key, section);
            AutomationPropertiesHelper(b, "rc-tab-" + slot.Key + "-" + info.Code.ToLowerInvariant(), tab.Title);
            tabs.Children.Add(b);
        }
        header.Children.Add(tabs);
        if (slot.Maximizable)
            header.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ClickCount == 2)
                {
                    _vm.ToggleMaximize(slot.Key);
                    e.Handled = true;
                }
            };

        var root = new DockPanel { Background = LabWorkspace.Panel, LastChildFill = true };
        AutomationPropertiesHelper(root, "rc-slot-" + slot.Key, string.Join(", ", slot.Tabs.Select(t => t.Title)));
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        if (!collapsed)
            root.Children.Add(new Border { Child = SlotContent(slot, active, maximized), ClipToBounds = true });
        return root;
    }

    /// <summary>
    /// The content of a slot: the view of its active tab; in a slot with a <see cref="SlotDefinition.Companion"/> that is
    /// not active, the companion's view stays beside it (the Strategist's «Карта» keeps the pace chart, Q5 of UX-01,
    /// DL-065). A maximized slot shows the active tab alone. The views are the cached ones of the slot, each in its own
    /// border, so <see cref="RebuildWorkspace"/> detaches them as any other view.
    /// </summary>
    private FrameworkElement SlotContent(SlotDefinition slot, SectionId active, bool maximized)
    {
        var main = SectionContent(slot.Key, active);
        if (maximized || slot.Companion is not { } companion || companion == active || !slot.Contains(companion)
            || !_sectionViewFactories.ContainsKey(companion))
            return main;
        var side = SectionContent(slot.Key, companion);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 120 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star), MinWidth = 240 });
        var left = new Border { Child = main };
        var right = new Border { Child = side, BorderBrush = LabWorkspace.Line, BorderThickness = new Thickness(1, 0, 0, 0) };
        Grid.SetColumn(right, 1);
        grid.Children.Add(left);
        grid.Children.Add(right);
        return grid;
    }

    private Button IconButton(LabWorkspaceIcon icon, string tooltip, Action click)
    {
        var b = new Button
        {
            Style = (Style)FindResource("RcFlatButton"),
            Content = LabWorkspaceIcons.Create(icon, LabWorkspace.TextSecondary),
            Padding = new Thickness(6, 0, 6, 0),
            ToolTip = tooltip,
        };
        System.Windows.Automation.AutomationProperties.SetName(b, tooltip);
        b.Click += (_, _) => click();
        return b;
    }

    private FrameworkElement SectionContent(string slotKey, SectionId section)
    {
        if (_sectionViewFactories.TryGetValue(section, out var factory))
        {
            if (!_sectionViews.TryGetValue((slotKey, section), out var view))
            {
                view = factory();
                _sectionViews[(slotKey, section)] = view;
            }
            return view;
        }

        // No view yet: an honest placeholder, never zeros (10 §1: in the MVP an Advanced section is empty, not a stub with numbers)
        var info = Workspaces.Section(section);
        var text = new TextBlock
        {
            Text = info.Stage == SectionStage.Advanced ? info.Title + " — этап Advanced" : info.Title + " · нет данных",
            Foreground = LabTheme.Muted,
            Margin = new Thickness(12, 10, 12, 10),
            TextWrapping = TextWrapping.Wrap,
        };
        text.SetResourceReference(TextBlock.FontSizeProperty, LabWorkspace.SizeKeys.TextFontSize);
        return text;
    }
}

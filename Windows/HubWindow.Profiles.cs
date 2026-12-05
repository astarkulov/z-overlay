using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.Input;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Sdk;

namespace ApexHUD.Windows;

/// <summary>
/// Hub pages "Профили раскладок" and "Горячие клавиши". Profiles are edited through <see cref="LayoutProfiles"/>,
/// which owns the rules and the checks; making one live goes through the app, which re-applies every window.
/// Hotkey bindings are edited in the settings; the app re-registers them and this page shows what Windows refused.
/// </summary>
public partial class HubWindow
{
    private const int MaxProfiles = 50;
    private const string HotkeyWaiting = "нажми сочетание…";

    private Action<string, string>? _onSwitchProfile;
    private string? _profSelected;
    private (string CarPath, string CarName, string Session, bool Usable) _profNow = ("", "", "", false);

    private readonly Dictionary<HotkeyAction, (TextBox Box, System.Windows.Shapes.Ellipse Dot, TextBlock Status, Button Clear)> _hotkeyRows = new();
    private HotkeyAction? _hotkeyCapturing;
    private Core.Input.GlobalHotkeys? _hotkeys;

    /// <summary>The global hotkeys (owned by the app: they work while the Hub is hidden); the Hotkeys page edits
    /// their bindings in the settings and shows what could not be registered.</summary>
    public Core.Input.GlobalHotkeys? Hotkeys
    {
        get => _hotkeys;
        set
        {
            _hotkeys = value;
            if (_hotkeyRows.Count > 0) RefreshHotkeyRows();
        }
    }

    private void InitProfilePages(Action<string, string>? onSwitchProfile)
    {
        _onSwitchProfile = onSwitchProfile;
        foreach (var (id, desc) in LayoutProfiles.Presets)
            ProfPresetCombo.Items.Add(new ComboBoxItem { Content = id == "Custom" ? "Копия текущей раскладки" : "Пресет " + id, Tag = id, ToolTip = desc });
        ProfPresetCombo.SelectedIndex = 0;
        BuildHotkeyRows();

        // A capture box must never keep the hotkeys released once the user is elsewhere
        Deactivated += (_, _) =>
        {
            if (_hotkeyCapturing == null) return;
            EndHotkeyCapture();
            FocusManager.SetFocusedElement(this, null); // or WPF re-focuses the box (and suspends again) on return
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) EndHotkeyCapture();
        };
    }

    /// <summary>Part of <see cref="SyncUiFromSettings"/> (runs with _syncingUi set).</summary>
    private void SyncProfilePagesFromSettings()
    {
        AutoSwitchProfilesCheck.IsChecked = _settings.AutoSwitchProfiles;
        RebuildProfileList();
        RefreshHotkeyRows();
    }

    /// <summary>Called on navigation.</summary>
    private void OnProfilePagesShown()
    {
        if (PageLayouts.Visibility == Visibility.Visible) UpdateCurrentCarLine();
        if (PageHotkeys.Visibility == Visibility.Visible) RefreshHotkeyRows();
        else EndHotkeyCapture();
    }

    /// <summary>From <see cref="UpdateConnectionStatus"/>: the car and session a "+ current car" rule would use.</summary>
    private void UpdateProfilePages(TelemetrySnapshot snap)
    {
        string car = snap.Session.PlayerCarPath ?? "";
        string kind = LayoutProfiles.SessionKind(snap.Session.SessionType, snap.Session.IsRaceSession, snap.Session.IsQualifySession);
        // The showcase demo has no real car (and never switches profiles); scenarios and recordings do
        bool usable = snap.IsConnected && snap.Source != DataSourceKind.Demo && car.Length > 0;
        var now = (car, snap.Session.PlayerCarName ?? "", kind, usable);
        if (now == _profNow) return;
        _profNow = now;
        if (PageLayouts.Visibility == Visibility.Visible) UpdateCurrentCarLine();
    }

    // ------------------------------------------------------------------ profile list

    private bool IsActiveProfile(LayoutProfile p) => string.Equals(p.Name, _settings.ActiveProfile, StringComparison.OrdinalIgnoreCase);

    private LayoutProfile? SelectedProfile => LayoutProfiles.Find(_settings, _profSelected);

    private void RebuildProfileList()
    {
        if (SelectedProfile == null) _profSelected = _settings.ActiveProfile;
        bool was = _syncingUi;
        _syncingUi = true;
        try
        {
            ProfList.Items.Clear();
            foreach (var p in _settings.Profiles)
            {
                var item = new ListBoxItem { Content = BuildProfileRow(p), Tag = p.Name, ToolTip = ProfileTooltip(p) };
                ProfList.Items.Add(item);
                if (string.Equals(p.Name, _profSelected, StringComparison.OrdinalIgnoreCase)) ProfList.SelectedItem = item;
            }
        }
        finally
        {
            _syncingUi = was;
        }
        ShowSelectedProfile();
        RebuildOverviewProfiles();
    }

    private FrameworkElement BuildProfileRow(LayoutProfile p)
    {
        bool active = IsActiveProfile(p);
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });

        // The live profile: a bar on the left and a bold name (like the player's row in the widgets)
        g.Children.Add(new Border
        {
            Background = FormatHelpers.GetFrozenBrush(active ? "#FF22C55E" : "#00000000"),
            CornerRadius = new CornerRadius(1.5),
            Margin = new Thickness(0, 1, 0, 1)
        });
        var name = new TextBlock
        {
            Text = p.Name + (active ? "  · активен" : ""),
            FontSize = 12.5,
            FontWeight = active ? FontWeights.Bold : FontWeights.SemiBold,
            Foreground = FormatHelpers.GetFrozenBrush(active ? "#FFF4F4F5" : "#FFC9C9CF"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(7, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(name, 1);
        g.Children.Add(name);
        var preset = new TextBlock
        {
            Text = p.Preset.Length > 0 ? p.Preset : "свой",
            FontSize = 11.5,
            Foreground = FormatHelpers.GetFrozenBrush("#FF9B9BA4"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(preset, 2);
        g.Children.Add(preset);
        var rules = new TextBlock
        {
            Text = RulesText(p),
            FontSize = 11.5,
            Foreground = FormatHelpers.GetFrozenBrush(p.Sessions.Count + p.Cars.Count > 0 ? "#FFE4E4E7" : "#FF6C6C75"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(rules, 3);
        g.Children.Add(rules);
        return g;
    }

    private static string ProfileTooltip(LayoutProfile p)
    {
        var sb = new StringBuilder(p.Name);
        int on = p.Widgets.Count(kv => kv.Value?.Enabled == true);
        sb.Append("\nВиджетов включено: ").Append(on);
        if (p.Sessions.Count > 0) sb.Append("\nСессии: ").Append(SessionsText(p));
        if (p.Cars.Count > 0) sb.Append("\nАвтомобили: ").Append(string.Join(", ", p.Cars));
        if (p.Sessions.Count + p.Cars.Count == 0) sb.Append("\nВключается только вручную или горячей клавишей");
        return sb.ToString();
    }

    private static string SessionsText(LayoutProfile p) =>
        string.Join(", ", LayoutProfiles.SessionKinds.Where(k => p.Sessions.Contains(k, StringComparer.Ordinal)).Select(SessionName));

    private static string RulesText(LayoutProfile p)
    {
        var parts = new List<string>();
        if (p.Sessions.Count > 0) parts.Add(SessionsText(p));
        if (p.Cars.Count > 0) parts.Add(p.Cars.Count == 1 ? p.Cars[0] : CarsCount(p.Cars.Count));
        return parts.Count == 0 ? "вручную" : string.Join(" · ", parts);
    }

    private static string SessionName(string kind) => kind switch
    {
        "Practice" => "практика",
        "Qualify" => "квалификация",
        "Race" => "гонка",
        _ => kind
    };

    private static string CarsCount(int n)
    {
        int m10 = n % 10, m100 = n % 100;
        string word = m10 == 1 && m100 != 11 ? "автомобиль"
            : m10 is >= 2 and <= 4 && (m100 < 12 || m100 > 14) ? "автомобиля"
            : "автомобилей";
        return n.ToString(Inv) + " " + word;
    }

    private void ShowSelectedProfile()
    {
        var p = SelectedProfile;
        bool has = p != null;
        bool active = has && IsActiveProfile(p!);
        ProfActivateBtn.IsEnabled = has && !active;
        ProfActivateBtn.Content = active ? "Уже активен" : "Сделать активным";
        ProfDuplicateBtn.IsEnabled = has && _settings.Profiles.Count < MaxProfiles;
        ProfResetBtn.IsEnabled = has;
        ProfDeleteBtn.IsEnabled = has && !active && _settings.Profiles.Count > 1;
        ProfExportBtn.IsEnabled = has;
        ProfCreateBtn.IsEnabled = _settings.Profiles.Count < MaxProfiles;
        ProfImportBtn.IsEnabled = _settings.Profiles.Count < MaxProfiles;
        ProfDetailPanel.IsEnabled = has;
        ProfDetailTitle.Text = has ? "ПРОФИЛЬ «" + p!.Name + "»" + (active ? " — АКТИВЕН" : "") : "ВЫБРАННЫЙ ПРОФИЛЬ";

        bool was = _syncingUi;
        _syncingUi = true;
        try
        {
            // Text the user is typing survives a refresh caused by something else (a hotkey, an automatic switch)
            bool sameShown = has && string.Equals(ProfNameBox.Tag as string, p!.Name, StringComparison.Ordinal);
            if (!(sameShown && ProfNameBox.IsKeyboardFocusWithin)) ProfNameBox.Text = p?.Name ?? "";
            if (!(sameShown && ProfCarsBox.IsKeyboardFocusWithin)) ProfCarsBox.Text = p == null ? "" : string.Join(", ", p.Cars);
            ProfNameBox.Tag = p?.Name;
            ProfSessPractice.IsChecked = p?.Sessions.Contains("Practice") == true;
            ProfSessQualify.IsChecked = p?.Sessions.Contains("Qualify") == true;
            ProfSessRace.IsChecked = p?.Sessions.Contains("Race") == true;
        }
        finally
        {
            _syncingUi = was;
        }
        UpdateCurrentCarLine();
    }

    private void UpdateCurrentCarLine()
    {
        var p = SelectedProfile;
        if (!_profNow.Usable)
        {
            ProfCurrentCarText.Text = "Текущий автомобиль появится, когда будут данные iRacing, сценария или записи.";
            ProfAddCarBtn.IsEnabled = false;
            return;
        }
        string car = _profNow.CarName.Length > 0 ? _profNow.CarName + " (" + _profNow.CarPath + ")" : _profNow.CarPath;
        string session = _profNow.Session.Length > 0 ? " · сессия: " + SessionName(_profNow.Session) : "";
        ProfCurrentCarText.Text = "Сейчас: " + car + session;
        ProfAddCarBtn.IsEnabled = p != null && p.Cars.Count < 50
            && !p.Cars.Contains(_profNow.CarPath, StringComparer.OrdinalIgnoreCase);
    }

    private void ProfMessage(string text, bool warn)
    {
        ProfActionText.Text = text;
        ProfActionText.Foreground = FormatHelpers.GetFrozenBrush(warn ? "#FFFFB067" : "#FF9B9BA4");
        ProfActionText.Visibility = Visibility.Visible;
    }

    /// <summary>Saves the edited profile list (the live layout changes only when the active profile was edited).</summary>
    private void SaveProfiles(string message, bool warn = false)
    {
        _onSettingsChanged();
        RebuildProfileList();
        ProfMessage(message, warn);
    }

    private void ProfList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || ProfList.SelectedItem is not ListBoxItem { Tag: string name }) return;
        _profSelected = name;
        ShowSelectedProfile();
    }

    private void ProfList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(ProfList, (DependencyObject)e.OriginalSource) is ListBoxItem { Tag: string name })
            ActivateProfile(name);
    }

    private void ProfActivate_Click(object sender, RoutedEventArgs e)
    {
        if (_profSelected != null) ActivateProfile(_profSelected);
    }

    private void ActivateProfile(string name)
    {
        var p = LayoutProfiles.Find(_settings, name);
        if (p == null || IsActiveProfile(p)) return;
        if (_onSwitchProfile != null) _onSwitchProfile(p.Name, "Hub");
        else if (LayoutProfiles.Switch(_settings, p.Name))
        {
            SyncUiFromSettings();
            _onSettingsChanged();
        }
        _profSelected = _settings.ActiveProfile;
        RebuildProfileList();
        ProfMessage(IsActiveProfile(p)
            ? "Активен профиль «" + p.Name + "»: виджеты переставлены по его раскладке. Прежняя раскладка сохранена в своём профиле."
            : "Не удалось переключиться на «" + p.Name + "» (подробности в журнале).", !IsActiveProfile(p));
    }

    private void ProfPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProfPresetCombo.SelectedItem is ComboBoxItem { ToolTip: string desc }) ProfPresetDescText.Text = desc;
    }

    private void ProfCreate_Click(object sender, RoutedEventArgs e)
    {
        if (ProfPresetCombo.SelectedItem is not ComboBoxItem { Tag: string preset }) return;
        if (_settings.Profiles.Count >= MaxProfiles)
        {
            ProfMessage("Профилей уже " + MaxProfiles + " — удали ненужный, чтобы создать новый.", true);
            return;
        }
        var p = LayoutProfiles.Create(_settings, preset, preset == "Custom" ? "Своя раскладка" : null);
        _profSelected = p.Name;
        SaveProfiles("Создан профиль «" + p.Name + "». Он не активен — нажми «Сделать активным», чтобы применить его.");
    }

    private void ProfDuplicate_Click(object sender, RoutedEventArgs e)
    {
        if (_profSelected == null) return;
        if (_settings.Profiles.Count >= MaxProfiles)
        {
            ProfMessage("Профилей уже " + MaxProfiles + " — удали ненужный, чтобы создать новый.", true);
            return;
        }
        var copy = LayoutProfiles.Duplicate(_settings, _profSelected);
        if (copy == null) return;
        _profSelected = copy.Name;
        SaveProfiles("Создана копия «" + copy.Name + "». Правил автопереключения у копии нет — задай их ниже, если нужно.");
    }

    private void ProfReset_Click(object sender, RoutedEventArgs e)
    {
        var p = SelectedProfile;
        if (p == null) return;
        bool active = IsActiveProfile(p);
        string to = LayoutProfiles.Presets.Any(x => x.Id == p.Preset && x.Id != "Custom") ? "пресету «" + p.Preset + "»" : "раскладке по умолчанию";
        var answer = MessageBox.Show(this,
            "Вернуть профиль «" + p.Name + "» к " + to + "?\n\nПозиции, размеры, яркость и колонки виджетов в этом профиле будут заменены"
            + (active ? ". Профиль активен — виджеты переставятся сразу." : "."),
            "ApexHUD — профили", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        LayoutProfiles.Reset(_settings, p.Name);
        if (active) SyncUiFromSettings();
        SaveProfiles("Профиль «" + p.Name + "» сброшен к " + to + ".");
    }

    private void ProfDelete_Click(object sender, RoutedEventArgs e)
    {
        var p = SelectedProfile;
        if (p == null) return;
        var answer = MessageBox.Show(this,
            "Удалить профиль «" + p.Name + "»?\n\nЕго раскладка будет потеряна. Чтобы сохранить её, сначала сделай «Экспорт…».",
            "ApexHUD — профили", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        string? error = LayoutProfiles.Delete(_settings, p.Name);
        if (error != null)
        {
            ProfMessage(error, true);
            return;
        }
        _profSelected = _settings.ActiveProfile;
        SaveProfiles("Профиль «" + p.Name + "» удалён.");
    }

    private void ProfRename_Click(object sender, RoutedEventArgs e) => RenameSelectedProfile();

    private void ProfNameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        RenameSelectedProfile();
    }

    private void RenameSelectedProfile()
    {
        var p = SelectedProfile;
        if (p == null) return;
        string old = p.Name;
        string typed = ProfNameBox.Text.Trim();
        if (string.Equals(LayoutProfiles.CleanName(typed), old, StringComparison.Ordinal)) return;
        string? error = LayoutProfiles.Rename(_settings, old, typed);
        if (error != null)
        {
            ProfMessage(error, true);
            return;
        }
        _profSelected = p.Name;
        bool stripped = !string.Equals(p.Name, typed, StringComparison.Ordinal);
        SaveProfiles("Профиль «" + old + "» переименован в «" + p.Name + "»."
            + (stripped ? " Символы \\ / : * ? \" < > | и лишняя длина убраны." : ""), stripped);
    }

    private void ProfSession_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        var p = SelectedProfile;
        if (p == null) return;
        var on = new List<string>();
        if (ProfSessPractice.IsChecked == true) on.Add("Practice");
        if (ProfSessQualify.IsChecked == true) on.Add("Qualify");
        if (ProfSessRace.IsChecked == true) on.Add("Race");
        p.Sessions = on;
        SaveProfiles(RuleMessage(p));
    }

    private string RuleMessage(LayoutProfile p) =>
        p.Sessions.Count + p.Cars.Count == 0
            ? "У профиля «" + p.Name + "» нет правил — он включается только вручную или горячей клавишей."
            : "Профиль «" + p.Name + "» включается: " + RulesText(p) + (_settings.AutoSwitchProfiles ? "." : " (когда автопереключение включено).");

    private void ProfCarsApply_Click(object sender, RoutedEventArgs e) => ApplyCarsFromBox();

    private void ProfCarsBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        ApplyCarsFromBox();
    }

    private void ApplyCarsFromBox()
    {
        var p = SelectedProfile;
        if (p == null) return;
        string[] typed = ProfCarsBox.Text.Split(new[] { ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        var clean = LayoutProfiles.CleanCars(typed);
        var dropped = typed.Where(t => !clean.Contains(t.Trim(), StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(5)
            .Select(t => t.Length > 24 ? t.Substring(0, 24) + "…" : t).ToList();
        p.Cars = clean;
        ProfCarsBox.Text = string.Join(", ", clean);
        string message = RuleMessage(p);
        if (dropped.Count > 0)
            message += " Пропущено: " + string.Join(", ", dropped) + " — в идентификаторе машины iRacing (CarPath) бывают только латинские буквы, цифры, «_», «-» и «.».";
        SaveProfiles(message, dropped.Count > 0);
    }

    private void ProfAddCar_Click(object sender, RoutedEventArgs e)
    {
        var p = SelectedProfile;
        if (p == null || !_profNow.Usable) return;
        p.Cars = LayoutProfiles.CleanCars(p.Cars.Append(_profNow.CarPath));
        SaveProfiles(RuleMessage(p));
    }

    private void AutoSwitchProfiles_Click(object sender, RoutedEventArgs e)
    {
        _settings.AutoSwitchProfiles = AutoSwitchProfilesCheck.IsChecked == true;
        _onSettingsChanged();
    }

    private void ProfExport_Click(object sender, RoutedEventArgs e)
    {
        var p = SelectedProfile;
        if (p == null) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "Профиль ApexHUD (*.json)|*.json",
            FileName = p.Name + ".apexhud-profile.json",
            DefaultExt = ".json",
            AddExtension = true,
            OverwritePrompt = true
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dlg.FileName, LayoutProfiles.Export(_settings, p.Name), new UTF8Encoding(false));
            ProfMessage("Профиль «" + p.Name + "» сохранён в файл " + Path.GetFileName(dlg.FileName) + ".", false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.Warn("Profiles", "Export failed: " + ex.GetType().Name);
            ProfMessage("Не удалось сохранить файл: " + ex.Message, true);
        }
    }

    private void ProfImport_Click(object sender, RoutedEventArgs e)
    {
        if (_settings.Profiles.Count >= MaxProfiles)
        {
            ProfMessage("Профилей уже " + MaxProfiles + " — удали ненужный, чтобы импортировать новый.", true);
            return;
        }
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Профиль ApexHUD (*.json)|*.json|Все файлы (*.*)|*.*" };
        if (dlg.ShowDialog(this) != true) return;
        string json;
        try
        {
            var info = new FileInfo(dlg.FileName);
            if (info.Length > LayoutProfiles.MaxImportBytes)
            {
                ProfMessage("Файл не похож на профиль ApexHUD: больше " + LayoutProfiles.MaxImportBytes / 1024 + " КБ.", true);
                return;
            }
            json = File.ReadAllText(dlg.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            ProfMessage("Не удалось прочитать файл: " + ex.Message, true);
            return;
        }
        var result = LayoutProfiles.Import(json);
        if (result.Error != null || result.Profile == null)
        {
            Log.Warn("Profiles", "Import refused: " + result.Error);
            ProfMessage("Профиль не импортирован: " + result.Error, true);
            return;
        }
        var added = LayoutProfiles.AddImported(_settings, result.Profile);
        _profSelected = added.Name;
        string message = "Импортирован профиль «" + added.Name + "». Он не активен — нажми «Сделать активным», чтобы применить его.";
        if (result.Warnings.Count > 0) message += " Пропущено: " + string.Join("; ", result.Warnings.Take(6)) + ".";
        SaveProfiles(message, result.Warnings.Count > 0);
    }

    // ------------------------------------------------------------------ hotkeys

    private void BuildHotkeyRows()
    {
        HotkeyPanel.Children.Clear();
        _hotkeyRows.Clear();
        var mono = (FontFamily)FindResource("HudMonoFont");
        var boxStyle = (Style)FindResource("DarkTextBox");
        var buttonStyle = (Style)FindResource("ModernButton");
        bool widgetHeader = false;
        foreach (HotkeyAction a in Enum.GetValues<HotkeyAction>())
        {
            string? widget = HotkeyMap.WidgetOf(a);
            if (widget != null && !widgetHeader)
            {
                widgetHeader = true;
                HotkeyPanel.Children.Add(new TextBlock
                {
                    Text = "ПОКАЗАТЬ / СКРЫТЬ ВИДЖЕТ",
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = FormatHelpers.GetFrozenBrush("#FF6C6C75"),
                    Margin = new Thickness(0, 8, 0, 6)
                });
            }

            var g = new Grid { Margin = new Thickness(0, 0, 0, 5) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(15) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var dot = new System.Windows.Shapes.Ellipse { Width = 7, Height = 7, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
            g.Children.Add(dot);
            var label = new TextBlock
            {
                Text = widget != null ? WidgetDefs.First(d => d.Key == widget).Label : HotkeyMap.Label(a),
                FontSize = 12.5,
                Foreground = FormatHelpers.GetFrozenBrush("#FFE4E4E7"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            Grid.SetColumn(label, 1);
            g.Children.Add(label);

            var box = new TextBox
            {
                Style = boxStyle,
                IsReadOnly = true,
                IsReadOnlyCaretVisible = false,
                IsUndoEnabled = false,
                AllowDrop = false,
                Cursor = Cursors.Hand,
                FontFamily = mono,
                FontSize = 12,
                TextAlignment = TextAlignment.Center,
                Tag = a,
                ToolTip = "Щёлкни и нажми сочетание"
            };
            HotkeyAction action = a;
            box.PreviewKeyDown += HotkeyBox_PreviewKeyDown;
            box.GotKeyboardFocus += (_, _) => BeginHotkeyCapture(action);
            box.LostKeyboardFocus += (_, _) =>
            {
                if (_hotkeyCapturing == action) EndHotkeyCapture();
            };
            box.ContextMenuOpening += (_, e) => e.Handled = true; // no Copy/Paste menu on a capture box
            Grid.SetColumn(box, 2);
            g.Children.Add(box);

            var clear = new Button
            {
                Style = buttonStyle,
                Content = "✕",
                FontSize = 11,
                Padding = new Thickness(0),
                Width = 26,
                Height = 26,
                HorizontalAlignment = HorizontalAlignment.Right,
                ToolTip = "Убрать сочетание"
            };
            clear.Click += (_, _) =>
            {
                FinishHotkeyCapture();
                SetHotkey(action, "");
            };
            Grid.SetColumn(clear, 3);
            g.Children.Add(clear);

            var status = new TextBlock
            {
                FontSize = 11,
                Foreground = FormatHelpers.GetFrozenBrush("#FFFFB067"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 2),
                Visibility = Visibility.Collapsed
            };
            Grid.SetRow(status, 1);
            Grid.SetColumn(status, 1);
            Grid.SetColumnSpan(status, 3);
            g.Children.Add(status);

            HotkeyPanel.Children.Add(g);
            _hotkeyRows[a] = (box, dot, status, clear);
        }
    }

    private string Binding(HotkeyAction a) => _settings.Hotkeys.TryGetValue(a.ToString(), out var t) ? t : "";

    /// <summary>Why a bound action does not work right now, or null.</summary>
    private string? HotkeyProblem(HotkeyAction a)
    {
        if (Binding(a).Length == 0) return null;
        if (_hotkeys == null) return "горячие клавиши недоступны — не удалось создать окно для них (подробности в журнале)";
        return _hotkeys.Problems.TryGetValue(a, out var p) ? p : null;
    }

    private void RefreshHotkeyRows()
    {
        foreach (var a in _hotkeyRows.Keys) RefreshHotkeyRow(a);
        UpdateFooterHint();
    }

    private void RefreshHotkeyRow(HotkeyAction a)
    {
        var row = _hotkeyRows[a];
        string text = Binding(a);
        bool bound = text.Length > 0;
        string? problem = HotkeyProblem(a);
        if (_hotkeyCapturing != a)
        {
            row.Box.Text = bound ? text : "не назначено";
            row.Box.Foreground = FormatHelpers.GetFrozenBrush(bound ? "#FFF4F4F5" : "#FF6C6C75");
        }
        row.Clear.Visibility = bound ? Visibility.Visible : Visibility.Hidden;
        row.Dot.Fill = FormatHelpers.GetFrozenBrush(problem != null ? "#FFFF8A3D" : bound ? "#FF22C55E" : "#FF3A3A42");
        row.Dot.ToolTip = problem != null ? "Не работает" : bound ? "Зарегистрировано в Windows" : "Не назначено";
        row.Status.Text = problem ?? "";
        row.Status.Visibility = problem != null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateFooterHint()
    {
        string key = Binding(HotkeyAction.ToggleLock);
        string hint = key.Length == 0 ? "закрепить — кнопкой слева внизу"
            : HotkeyProblem(HotkeyAction.ToggleLock) == null ? "закрепить / открепить: " + key
            : key + " не работает — см. «Горячие клавиши»";
        FooterHintText.Text = "iRacing: Borderless Windowed • " + hint;
    }

    private void HotkeyMessage(string text, bool warn)
    {
        HotkeyActionText.Text = text;
        HotkeyActionText.Foreground = FormatHelpers.GetFrozenBrush(warn ? "#FFFFB067" : "#FF9B9BA4");
        HotkeyActionText.Visibility = Visibility.Visible;
    }

    private void BeginHotkeyCapture(HotkeyAction a)
    {
        if (_hotkeyCapturing == a || !_hotkeyRows.TryGetValue(a, out var row)) return;
        var previous = _hotkeyCapturing;
        _hotkeyCapturing = a;
        if (previous != null) RefreshHotkeyRow(previous.Value);
        // A combination ApexHUD holds would go to Windows' hotkey handler, never to this box
        _hotkeys?.Suspend();
        row.Box.Text = HotkeyWaiting;
        row.Box.Foreground = FormatHelpers.GetFrozenBrush("#FFF2C94C");
        HotkeyMessage("«" + HotkeyMap.Label(a) + "»: нажми сочетание. Esc — отмена, Backspace — убрать. Пока поле ждёт, сочетания ApexHUD отключены.", false);
    }

    private void EndHotkeyCapture()
    {
        if (_hotkeyCapturing == null) return;
        _hotkeyCapturing = null;
        _hotkeys?.Resume();
        RefreshHotkeyRows();
    }

    /// <summary>Ends a capture and takes the keyboard focus off the box (so it does not start again on its own).</summary>
    private void FinishHotkeyCapture()
    {
        if (_hotkeyRows.Values.Any(r => r.Box.IsKeyboardFocusWithin))
        {
            Keyboard.ClearFocus();
            FocusManager.SetFocusedElement(this, null);
        }
        EndHotkeyCapture();
    }

    private void HotkeyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox { Tag: HotkeyAction a }) return;
        Key key = e.Key switch
        {
            Key.System => e.SystemKey,
            Key.ImeProcessed => e.ImeProcessedKey,
            Key.DeadCharProcessed => e.DeadCharProcessedKey,
            _ => e.Key
        };
        if (key == Key.Tab && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0) return; // focus navigation
        e.Handled = true;
        if (e.IsRepeat) return;
        HandleHotkeyKey(a, key, Keyboard.Modifiers);
    }

    /// <summary>
    /// A key pressed while <paramref name="a"/>'s box waits. Internal so the visual test can drive it (it cannot fake
    /// the modifier state through real key events). The combination is saved only when it can be registered at all:
    /// a usable key, Ctrl or Alt (or F13–F24), and not bound to another action.
    /// </summary>
    internal void HandleHotkeyKey(HotkeyAction a, Key key, ModifierKeys mods)
    {
        if (!_hotkeyRows.TryGetValue(a, out var row)) return;
        BeginHotkeyCapture(a);
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            row.Box.Text = ModifiersText(mods) + "…";
            return;
        }
        if (mods == ModifierKeys.None && key == Key.Escape)
        {
            FinishHotkeyCapture();
            HotkeyMessage("«" + HotkeyMap.Label(a) + "»: без изменений.", false);
            return;
        }
        if (mods == ModifierKeys.None && key is Key.Back or Key.Delete)
        {
            FinishHotkeyCapture();
            SetHotkey(a, "");
            return;
        }
        string? refusal = null;
        string text = "";
        uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        if ((mods & ModifierKeys.Windows) != 0)
            refusal = "сочетания с клавишей Win заняты Windows — используй Ctrl или Alt";
        else if (Hotkey.KeyName(vk) == null)
            refusal = "клавишу «" + key + "» назначить нельзя: подходят буквы, цифры, F1–F24, NumPad 0–9, стрелки, Insert, Delete, Home, End, PageUp, PageDown, Space, Pause";
        else
        {
            uint m = ((mods & ModifierKeys.Control) != 0 ? Hotkey.Ctrl : 0)
                   | ((mods & ModifierKeys.Alt) != 0 ? Hotkey.Alt : 0)
                   | ((mods & ModifierKeys.Shift) != 0 ? Hotkey.Shift : 0);
            var hk = new Hotkey(m, vk);
            text = hk.ToString();
            if (hk.Problem() is { } problem) refusal = text + ": " + problem;
            else
            {
                foreach (HotkeyAction other in Enum.GetValues<HotkeyAction>())
                    if (other != a && Binding(other) == text)
                    {
                        refusal = text + " уже назначено на «" + HotkeyMap.Label(other) + "» — убери его там или выбери другое сочетание";
                        break;
                    }
            }
        }
        if (refusal != null)
        {
            row.Box.Text = HotkeyWaiting;
            HotkeyMessage("«" + HotkeyMap.Label(a) + "»: " + refusal + ".", true);
            return;
        }
        FinishHotkeyCapture();
        SetHotkey(a, text);
    }

    private static string ModifiersText(ModifierKeys mods)
    {
        var parts = new List<string>();
        if ((mods & ModifierKeys.Control) != 0) parts.Add("Ctrl");
        if ((mods & ModifierKeys.Alt) != 0) parts.Add("Alt");
        if ((mods & ModifierKeys.Shift) != 0) parts.Add("Shift");
        if ((mods & ModifierKeys.Windows) != 0) parts.Add("Win");
        return string.Join("+", parts) + (parts.Count > 0 ? "+" : "");
    }

    private void SetHotkey(HotkeyAction a, string text)
    {
        _settings.Hotkeys[a.ToString()] = text;
        _onSettingsChanged(); // the app re-registers (unchanged bindings are left alone)
        RefreshHotkeyRows();
        string label = "«" + HotkeyMap.Label(a) + "»: ";
        if (text.Length == 0) HotkeyMessage(label + "сочетание убрано.", false);
        else if (HotkeyProblem(a) is { } problem) HotkeyMessage(label + problem + ".", true);
        else HotkeyMessage(label + text + " — зарегистрировано в Windows.", false);
    }

    private void HotkeysDefaults_Click(object sender, RoutedEventArgs e)
    {
        FinishHotkeyCapture();
        var answer = MessageBox.Show(this,
            "Вернуть сочетания по умолчанию?\n\nCtrl+Shift+L — закрепить / открепить виджеты, Ctrl+Shift+H — скрыть / показать все. Остальные сочетания будут убраны.",
            "ApexHUD — горячие клавиши", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        _settings.Hotkeys = HotkeyMap.Normalize(null);
        _onSettingsChanged();
        RefreshHotkeyRows();
        string? summary = _hotkeys?.Summary();
        HotkeyMessage(summary == null ? "Сочетания по умолчанию восстановлены." : "Сочетания по умолчанию восстановлены, но: " + summary, summary != null);
    }
}

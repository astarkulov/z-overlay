using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.Telemetry;
using ApexHUD.Core.Telemetry.Replay;
using ApexHUD.Core.Telemetry.Sdk;

namespace ApexHUD.Windows;

/// <summary>
/// Hub pages "Записи и воспроизведение" (FILE PLAYBACK controls and the recordings folder) and "Диагностика".
/// File IO (listing, export, Recycle Bin) runs off the UI thread; playback commands go to the telemetry worker,
/// which owns the playback state — this page only shows what the snapshots report.
/// </summary>
public partial class HubWindow
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly double[] PlaybackSpeeds = { 0.25, 0.5, 1, 2, 4, 8, 16 };
    private static readonly int[] FolderLimitsGb = { 2, 5, 10, 20, 50, 100 };

    private Action<PlaybackCommand>? _onPlaybackCommand;
    private Func<DiagnosticContext>? _diagnosticsProvider;

    // Playback panel
    private bool _pbUserSeeking;                       // mouse down on the seek bar: snapshots must not move the thumb
    private bool _pbSyncing;                           // the code is moving the thumb
    private double _pbDuration = double.NaN;
    private DateTime _pbSeekSentUtc = DateTime.MinValue;
    private long _pbSeekCountAtSend;
    private long _lastSeekCount;                       // the worker's seek counter as last reported

    // Recordings
    private bool _recListLoading;
    private bool _recActionBusy;
    private DateTime _recLoadedUtc = DateTime.MinValue;
    private (RecorderState? State, int Segment) _lastRecorder = (null, 0);

    // Diagnostics
    private DispatcherTimer? _diagTimer;
    private readonly Dictionary<string, TextBlock> _diagValues = new();
    private string _diagLayout = "";

    private void InitTelemetryPages(Action<PlaybackCommand>? onPlaybackCommand, Func<DiagnosticContext>? diagnostics)
    {
        _onPlaybackCommand = onPlaybackCommand;
        _diagnosticsProvider = diagnostics;
        foreach (double s in PlaybackSpeeds)
            PbSpeedCombo.Items.Add(new ComboBoxItem { Content = SpeedText(s), Tag = s });
        foreach (int gb in FolderLimitsGb)
            RecLimitCombo.Items.Add(new ComboBoxItem { Content = gb.ToString(Inv) + " ГБ", Tag = gb });
        IsVisibleChanged += (_, _) => UpdateDiagTimer();
        SetPlaybackIdle(null);
    }

    /// <summary>Part of <see cref="SyncUiFromSettings"/> (runs with _syncingUi set).</summary>
    private void SyncTelemetryPagesFromSettings()
    {
        SelectOrAdd(PbSpeedCombo, _settings.SimulationSpeed, v => SpeedText((double)v));
        PbLoopCheck.IsChecked = _settings.PlaybackLoop;
        RecordLiveCheck.IsChecked = _settings.RecordLiveTelemetry;
        SelectOrAdd(RecLimitCombo, _settings.RecordingFolderLimitGb, v => ((int)v).ToString(Inv) + " ГБ");
    }

    /// <summary>Selects the item whose Tag equals <paramref name="value"/>; a value not in the list (set elsewhere)
    /// gets its own item, so the combo never shows a value other than the one in force.</summary>
    private static void SelectOrAdd(ComboBox combo, IConvertible value, Func<object, string> text)
    {
        double want = value.ToDouble(Inv);
        int insertAt = combo.Items.Count;
        for (int i = 0; i < combo.Items.Count; i++)
        {
            var item = (ComboBoxItem)combo.Items[i];
            double v = Convert.ToDouble(item.Tag, Inv);
            if (Math.Abs(v - want) < 1e-9)
            {
                combo.SelectedItem = item;
                return;
            }
            if (v > want && insertAt == combo.Items.Count) insertAt = i;
        }
        var added = new ComboBoxItem { Content = text(value), Tag = value };
        combo.Items.Insert(insertAt, added);
        combo.SelectedItem = added;
    }

    private static string SpeedText(double s) => s.ToString("0.##", Inv) + "×";

    /// <summary>Called on navigation: refresh what the shown page needs.</summary>
    private void OnTelemetryPagesShown()
    {
        if (PageRecordings.Visibility == Visibility.Visible) _ = RefreshRecordingsAsync(force: false);
        UpdateDiagTimer();
    }

    /// <summary>From <see cref="UpdateConnectionStatus"/> (≈15 Hz while snapshots arrive).</summary>
    private void UpdateTelemetryPages(TelemetrySnapshot snap)
    {
        WatchRecorderForListRefresh(snap.Recording);
        if (PageRecordings.Visibility != Visibility.Visible) return;
        UpdatePlaybackPanel(snap);
        UpdateRecordingStatus(snap);
    }

    // ------------------------------------------------------------------ playback panel

    private void UpdatePlaybackPanel(TelemetrySnapshot snap)
    {
        var pb = snap.Source == DataSourceKind.Playback ? snap.Playback : null;
        if (pb == null)
        {
            SetPlaybackIdle(snap);
            return;
        }

        _lastSeekCount = pb.SeekCount;
        PbSeekRow.IsEnabled = true;
        PbTransport.IsEnabled = true;
        PbFileText.Text = pb.FileName;
        PbFileText.ToolTip = pb.FileName;
        if (pb.Seeking) SetChip("ПЕРЕМОТКА", "38BDF8");
        else if (pb.Ended) SetChip("КОНЕЦ ЗАПИСИ", "9B9BA4");
        else if (pb.Paused) SetChip("ПАУЗА", "F0B90B");
        else SetChip("ВОСПРОИЗВЕДЕНИЕ", "22C55E");
        PbPlayPauseBtn.Content = pb.Paused || pb.Ended ? "▶  Играть" : "❚❚  Пауза";

        _pbDuration = pb.Duration;
        // A seek just sent: keep the thumb where the user put it until the worker reports the seek
        if (pb.Seeking || pb.SeekCount != _pbSeekCountAtSend) _pbSeekSentUtc = DateTime.MinValue;
        bool seekPending = DateTime.UtcNow - _pbSeekSentUtc < TimeSpan.FromSeconds(1.5);
        if (!_pbUserSeeking && !seekPending)
        {
            double pos = pb.Seeking ? pb.SeekTarget : pb.Position;
            double max = double.IsFinite(pb.Duration) && pb.Duration > 0 ? pb.Duration : Math.Max(1, pos);
            _pbSyncing = true;
            try
            {
                PbSeekSlider.Maximum = max;
                PbSeekSlider.Value = Math.Clamp(pos, 0, max);
            }
            finally { _pbSyncing = false; }
            PbTimeText.Text = DiagnosticReport.Clock(pos) + " / " + DurationText();
        }

        var info = new List<string> { "формат v" + pb.FormatVersion.ToString(Inv) };
        if (pb.FileFrames is long total) info.Add(DiagnosticReport.Count(total) + " кадров");
        long gaps = pb.FileDroppedFrames ?? pb.GapFrames; // the whole file when it has metadata, else as far as read
        if (gaps > 0) info.Add("пропущено при записи " + DiagnosticReport.Count(gaps) + " (медленный диск, ошибка записи или остановка по пределу)");
        if (pb.Complete == false) info.Add("файл не завершён");
        if (pb.Anonymized) info.Add("без личных данных");
        info.Add("×" + pb.Speed.ToString("0.##", Inv));
        if (pb.Loop) info.Add("по кругу");
        PbInfoText.Text = string.Join(" · ", info);

        if (string.IsNullOrEmpty(pb.Problem)) PbProblemText.Visibility = Visibility.Collapsed;
        else
        {
            PbProblemText.Text = "Проблема файла: " + pb.Problem;
            PbProblemText.Visibility = Visibility.Visible;
        }
    }

    private void SetPlaybackIdle(TelemetrySnapshot? snap)
    {
        PbSeekRow.IsEnabled = false;
        PbTransport.IsEnabled = false;
        PbPlayPauseBtn.Content = "▶  Играть";
        PbProblemText.Visibility = Visibility.Collapsed;
        PbTimeText.Text = "--:-- / --:--";
        _pbSyncing = true;
        try { PbSeekSlider.Value = 0; }
        finally { _pbSyncing = false; }

        bool selected = _settings.DemoMode && _settings.DemoSource == "Playback" && !string.IsNullOrEmpty(_settings.PlaybackFile);
        if (selected)
        {
            PbFileText.Text = Path.GetFileName(_settings.PlaybackFile);
            SetChip("ОТКРЫВАЕТСЯ", "38BDF8");
            PbInfoText.Text = "";
        }
        else
        {
            PbFileText.Text = "Запись не воспроизводится";
            SetChip(snap == null ? "—" : DiagnosticReport.SourceName(snap.Source, snap.IsDemo && snap.Source == DataSourceKind.Live), "6C6C75");
            PbInfoText.Text = "Выбери запись в списке ниже и нажми «Воспроизвести». Оверлеи покажут её с пометкой FILE PLAYBACK; "
                              + "данные iRacing в это время не используются (вернуться — выключить демо-режим).";
        }
    }

    private void SetChip(string text, string rgb)
    {
        PbStateText.Text = text;
        PbStateText.Foreground = FormatHelpers.GetFrozenBrush("#FF" + rgb);
        PbStateChip.Background = FormatHelpers.GetFrozenBrush("#1A" + rgb);
        PbStateChip.BorderBrush = FormatHelpers.GetFrozenBrush("#55" + rgb);
    }

    private string DurationText() => double.IsFinite(_pbDuration) ? DiagnosticReport.Clock(_pbDuration) : "…";

    private void SendPlayback(PlaybackCommandKind kind, double seconds = 0) =>
        _onPlaybackCommand?.Invoke(new PlaybackCommand(kind, seconds));

    private void PbPlayPause_Click(object sender, RoutedEventArgs e) => SendPlayback(PlaybackCommandKind.TogglePause);
    private void PbStop_Click(object sender, RoutedEventArgs e) => SendPlayback(PlaybackCommandKind.Stop);
    private void PbRestart_Click(object sender, RoutedEventArgs e) => SendPlayback(PlaybackCommandKind.Restart);

    private void PbSeek_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (PbSeekRow.IsEnabled) _pbUserSeeking = true;
    }

    private void PbSeek_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_pbUserSeeking) return;
        _pbUserSeeking = false;
        SendSeek();
    }

    private void PbSeek_KeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End)
            SendSeek();
    }

    private void SendSeek()
    {
        _pbSeekSentUtc = DateTime.UtcNow;
        _pbSeekCountAtSend = _lastSeekCount;
        SendPlayback(PlaybackCommandKind.Seek, PbSeekSlider.Value);
    }

    private void PbSeek_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_pbSyncing || PbTimeText == null) return;
        PbTimeText.Text = "→ " + DiagnosticReport.Clock(e.NewValue) + " / " + DurationText(); // where the seek will go
    }

    private void PbSpeed_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || _settings == null || PbSpeedCombo.SelectedItem is not ComboBoxItem item) return;
        _settings.SimulationSpeed = Convert.ToDouble(item.Tag, Inv);
        _onSettingsChanged();
    }

    private void PbLoop_Click(object sender, RoutedEventArgs e)
    {
        _settings.PlaybackLoop = PbLoopCheck.IsChecked == true;
        _onSettingsChanged();
    }

    // ------------------------------------------------------------------ recording status

    private void RecordLive_Click(object sender, RoutedEventArgs e)
    {
        _settings.RecordLiveTelemetry = RecordLiveCheck.IsChecked == true;
        RecordTelemetryCheck.IsChecked = _settings.RecordLiveTelemetry; // the Overview switch shows the same setting
        _onSettingsChanged();
    }

    private void RecLimit_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || _settings == null || RecLimitCombo.SelectedItem is not ComboBoxItem item) return;
        _settings.RecordingFolderLimitGb = Convert.ToInt32(item.Tag, Inv);
        _onSettingsChanged();
        _ = RefreshRecordingsAsync(force: true);
    }

    private void UpdateRecordingStatus(TelemetrySnapshot snap)
    {
        var (state, color, reason) = RecordingState(snap);
        RecStateText.Text = "Состояние: " + state;
        RecStateText.Foreground = FormatHelpers.GetFrozenBrush(color);
        RecReasonText.Text = reason;
        RecReasonText.Visibility = reason.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The recorder's state in words, its colour, and what to do about a problem ("" = nothing).</summary>
    private (string State, string Color, string Reason) RecordingState(TelemetrySnapshot snap)
    {
        var r = snap.Recording;
        string reason = "";
        string state;
        string color = "#FF9B9BA4";
        if (r == null)
        {
            var (text, problem) = DiagnosticReport.RecorderIdleState(_settings.RecordLiveTelemetry, snap);
            state = text;
            if (problem)
            {
                color = "#FFFFB067";
                reason = "Выключи и включи запись, чтобы попробовать снова.";
            }
        }
        else
        {
            switch (r.State)
            {
                case RecorderState.Starting:
                    state = "запускается…";
                    break;
                case RecorderState.Recording:
                    state = "● идёт запись — " + SizeText(r.Bytes) + " · " + DiagnosticReport.Clock(r.Seconds)
                            + (r.Segment > 1 ? " · файл " + r.Segment.ToString(Inv) : "");
                    color = "#FFF87171";
                    if (r.DroppedFrames > 0)
                        reason = $"Запись не успевает (медленный диск или занятый процессор): пропущено {DiagnosticReport.Count(r.DroppedFrames)} кадров записи (оверлей не затронут, пропуски отмечены в файле).";
                    if (r.LowDiskSpace)
                        reason = (reason.Length > 0 ? reason + " " : "") + "Мало места на диске: запись остановится, когда свободного места станет меньше 1 ГБ.";
                    break;
                case RecorderState.Stopping:
                    state = "завершается файл…";
                    break;
                case RecorderState.Stopped:
                    state = "остановлена";
                    color = "#FFFFB067";
                    reason = "Запись остановлена: " + ReasonText(r.Reason) + ". Выключи и включи запись, чтобы начать новую.";
                    break;
                default:
                    state = "ошибка";
                    color = "#FFF87171";
                    reason = "Ошибка записи: " + ReasonText(r.Reason) + ". Файл восстановится при следующем запуске.";
                    break;
            }
        }
        return (state, color, reason);
    }

    /// <summary>A finished file (a stop, or the next segment) appears in the folder: reload the list shortly after.</summary>
    private void WatchRecorderForListRefresh(RecordingStatus? r)
    {
        var now = (r?.State, r?.Segment ?? 0);
        if (now == _lastRecorder) return;
        bool finishedSomething = _lastRecorder.State is RecorderState.Recording or RecorderState.Stopping
                                 && (now.State != _lastRecorder.State || now.Item2 != _lastRecorder.Segment);
        _lastRecorder = now;
        if (!finishedSomething) return;
        _recLoadedUtc = DateTime.MinValue; // stale: reload when shown
        if (PageRecordings.Visibility == Visibility.Visible) _ = RefreshSoonAsync();
    }

    private async Task RefreshSoonAsync()
    {
        await Task.Delay(1500); // the recorder thread finishes and renames the file after it stopped accepting frames
        await RefreshRecordingsAsync(force: true);
    }

    /// <summary>Recorder / service reasons are English (they also go to the log); the Hub shows them in Russian.</summary>
    private static string ReasonText(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return "без причины";
        string r = reason.Trim();
        if (r.StartsWith("recovered", StringComparison.Ordinal)) return "восстановлена после сбоя (ApexHUD закрылся до конца записи)";
        if (r.StartsWith("file size or length limit", StringComparison.Ordinal)) return "продолжена в следующем файле";
        if (r.Contains("recordings folder", StringComparison.Ordinal) && r.Contains("limit", StringComparison.Ordinal))
            return "папка записей достигла лимита — удали старые записи или увеличь лимит";
        if (r.StartsWith("low disk space", StringComparison.Ordinal)) return "мало места на диске";
        if (r.StartsWith("write error", StringComparison.Ordinal)) return "ошибка записи на диск (" + Log.Sanitize(r) + ")";
        if (r.StartsWith("the file could not be finished", StringComparison.Ordinal)) return "файл не удалось завершить (" + Log.Sanitize(r) + ")";
        return r switch
        {
            "stopped" => "остановлена",
            "ApexHUD closed" => "ApexHUD закрыт",
            "source disconnected" => "iRacing отключился",
            "source switched" => "переключён источник данных",
            "recording turned off" => "запись выключена",
            "test" => "тест",
            _ => Log.Sanitize(r)
        };
    }

    // ------------------------------------------------------------------ recordings folder

    private async Task RefreshRecordingsAsync(bool force)
    {
        if (_recListLoading) return;
        if (!force && DateTime.UtcNow - _recLoadedUtc < TimeSpan.FromSeconds(10)) return;
        _recListLoading = true;
        RecRefreshBtn.IsEnabled = false;
        string dir = TelemetryRecorder.DefaultDirectory;
        int limitGb = _settings.RecordingFolderLimitGb;
        try
        {
            var (list, bytes, free) = await Task.Run(() =>
            {
                var l = RecordingCatalog.List(dir);
                long b = RecordingCatalog.FolderBytes(dir);
                long f = -1;
                try { f = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!).AvailableFreeSpace; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { f = -1; }
                return (l, b, f);
            });
            _recLoadedUtc = DateTime.UtcNow;

            string? selected = (RecList.SelectedItem as ListBoxItem)?.Tag is RecordingEntry s ? s.Path : null;
            RecList.Items.Clear();
            foreach (var entry in list)
            {
                var item = new ListBoxItem { Content = BuildRecRow(entry), Tag = entry, ToolTip = RecTooltip(entry) };
                RecList.Items.Add(item);
                if (string.Equals(entry.Path, selected, StringComparison.OrdinalIgnoreCase)) RecList.SelectedItem = item;
            }
            RecEmptyText.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            long limit = (long)limitGb * 1024 * 1024 * 1024;
            RecFolderText.Text = $"Записей: {list.Count.ToString(Inv)} · занято {SizeText(bytes)} из {limitGb.ToString(Inv)} ГБ"
                                 + (free >= 0 ? " · свободно на диске " + SizeText(free) : "");
            RecFolderText.Foreground = FormatHelpers.GetFrozenBrush(bytes >= limit * 0.9 ? "#FFFFB067" : "#FF9B9BA4");
            RecFolderText.ToolTip = bytes >= limit
                ? "Папка достигла лимита: новая запись не начнётся, пока не удалишь старые записи или не увеличишь лимит."
                : null;
        }
        catch (Exception ex)
        {
            // Listing is read-only; whatever failed (folder removed, no access) is shown, logged and retried on the next refresh
            RecFolderText.Text = "Папку записей не удалось прочитать: " + Log.Sanitize(ex.Message);
            Log.Warn("Hub", "Listing recordings failed: " + ex.Message);
        }
        finally
        {
            _recListLoading = false;
            RecRefreshBtn.IsEnabled = true;
            UpdateRecButtons();
        }
    }

    private FrameworkElement BuildRecRow(RecordingEntry e)
    {
        var mono = (FontFamily)FindResource("HudMonoFont");
        var g = new Grid();
        foreach (double w in new[] { 92.0, -1, 58, 66, 112 })
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = w < 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(w) });

        var meta = e.Meta;
        DateTime local = (meta != null && meta.StartedUtc != default ? meta.StartedUtc : e.ModifiedUtc).ToLocalTime();
        string track = meta == null || string.IsNullOrWhiteSpace(meta.Track) ? "—" : meta.Track;
        if (meta is { Segment: > 1 }) track += " · часть " + meta.Segment.ToString(Inv);
        var (status, color) = RecStatus(meta);

        AddCell(g, 0, local.ToString("dd.MM HH:mm", Inv), mono, "#FFC9C9CF", right: false, margin: 0);
        AddCell(g, 1, track, null, "#FFF4F4F5", right: false, margin: 0);
        AddCell(g, 2, meta == null ? "?" : DiagnosticReport.Clock(meta.DurationSeconds), mono, "#FFC9C9CF", right: true, margin: 0);
        AddCell(g, 3, SizeText(e.SizeBytes), mono, "#FFC9C9CF", right: true, margin: 0);
        AddCell(g, 4, status, null, color, right: false, margin: 12);
        return g;
    }

    private static void AddCell(Grid g, int col, string text, FontFamily? font, string color, bool right, double margin)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            Foreground = FormatHelpers.GetFrozenBrush(color),
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Margin = new Thickness(margin, 0, col == 1 ? 8 : 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        if (font != null) tb.FontFamily = font;
        Grid.SetColumn(tb, col);
        g.Children.Add(tb);
    }

    private static (string Text, string Color) RecStatus(RecordingMeta? meta)
    {
        if (meta == null) return ("нет описания", "#FF9B9BA4");
        if (meta.EndReason.StartsWith("recovered", StringComparison.Ordinal)) return ("восстановлена", "#FFFFB067");
        if (!meta.Complete) return ("не завершена", "#FFFFB067");
        if (meta.DroppedFrames > 0) return ("есть пропуски", "#FFFFB067");
        if (meta.Anonymized) return ("обезличена", "#FFF2C94C");
        return ("завершена", "#FF4ADE80");
    }

    private static string RecTooltip(RecordingEntry e)
    {
        var sb = new StringBuilder();
        sb.Append(e.FileName);
        var m = e.Meta;
        if (m == null)
        {
            sb.Append("\nОписания (.json) нет: длительность станет известна при воспроизведении.");
            return sb.ToString();
        }
        if (m.StartedUtc != default) sb.Append("\nНачало: ").Append(m.StartedUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss", Inv));
        sb.Append("\nКадров: ").Append(DiagnosticReport.Count(m.Frames));
        if (m.DroppedFrames > 0) sb.Append(" · пропущено при записи: ").Append(DiagnosticReport.Count(m.DroppedFrames)).Append(" (медленный диск, ошибка записи или остановка по пределу)");
        if (m.Segment > 1) sb.Append("\nЧасть ").Append(m.Segment.ToString(Inv)).Append(" длинной сессии");
        if (!string.IsNullOrWhiteSpace(m.EndReason)) sb.Append("\nОкончание: ").Append(ReasonText(m.EndReason));
        if (m.Anonymized) sb.Append("\nИмена и ID участников заменены");
        if (!string.IsNullOrEmpty(m.AppVersion)) sb.Append("\nApexHUD ").Append(m.AppVersion).Append(", формат v").Append(m.FormatVersion.ToString(Inv));
        return sb.ToString();
    }

    /// <summary>"1.5 МБ" with a no-break space: a wrapped line never separates the number from its unit.</summary>
    private static string SizeText(long bytes)
    {
        if (bytes < 0) return "?";
        if (bytes >= 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024 * 1024)).ToString("0.0", Inv) + " ГБ";
        if (bytes >= 1024 * 1024) return (bytes / (1024.0 * 1024)).ToString("0.0", Inv) + " МБ";
        return Math.Max(1, (int)Math.Ceiling(bytes / 1024.0)).ToString(Inv) + " КБ";
    }

    private RecordingEntry? SelectedRecording => (RecList.SelectedItem as ListBoxItem)?.Tag as RecordingEntry;

    private void UpdateRecButtons()
    {
        bool has = SelectedRecording != null && !_recActionBusy;
        RecPlayBtn.IsEnabled = has;
        RecExportBtn.IsEnabled = has;
        RecDeleteBtn.IsEnabled = has;
    }

    private void RecList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateRecButtons();

    private void RecList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(RecList, d) is ListBoxItem)
            PlaySelected();
    }

    private void RecPlay_Click(object sender, RoutedEventArgs e) => PlaySelected();

    private void RecRefresh_Click(object sender, RoutedEventArgs e) => _ = RefreshRecordingsAsync(force: true);

    private bool IsPlaying(string path)
    {
        if (!_settings.DemoMode || _settings.DemoSource != "Playback" || string.IsNullOrEmpty(_settings.PlaybackFile)) return false;
        try { return string.Equals(Path.GetFullPath(_settings.PlaybackFile), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    private void PlaySelected()
    {
        var entry = SelectedRecording;
        if (entry == null) return;
        if (!File.Exists(entry.Path))
        {
            RecActionText.Text = "Файл не найден (удалён или перемещён) — список обновлён.";
            _ = RefreshRecordingsAsync(force: true);
            return;
        }
        if (IsPlaying(entry.Path))
        {
            SendPlayback(PlaybackCommandKind.Play); // already the source: continue (from the start if it had ended)
            return;
        }
        _settings.PlaybackFile = entry.Path;
        _settings.DemoSource = "Playback";
        _settings.DemoMode = true;
        SyncUiFromSettings();
        _onSettingsChanged();
        RecActionText.Text = "Воспроизводится «" + entry.FileName + "». Чтобы вернуться к iRacing, выключи демо-режим.";
    }

    private async void RecExport_Click(object sender, RoutedEventArgs e)
    {
        var entry = SelectedRecording;
        if (entry == null || _recActionBusy) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Экспорт записи без личных данных",
            Filter = "ApexHUD telemetry (*.ahtel)|*.ahtel",
            FileName = Path.GetFileNameWithoutExtension(entry.FileName) + "-anonymized" + RecordingFormat.Extension,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            DefaultExt = RecordingFormat.Extension,
            AddExtension = true,
            OverwritePrompt = false // the export never overwrites: a taken name gets " (2)"
        };
        if (dlg.ShowDialog(this) != true) return;
        string destination = dlg.FileName.EndsWith(RecordingFormat.Extension, StringComparison.OrdinalIgnoreCase)
            ? dlg.FileName
            : dlg.FileName + RecordingFormat.Extension;

        SetRecBusy(true, "Экспорт без личных данных…");
        try
        {
            var result = await Task.Run(() => RecordingAnonymizer.Export(entry.Path, destination));
            RecActionText.Text = "Сохранено: «" + Path.GetFileName(result.Path) + "» — " + DiagnosticReport.Count(result.Meta.Frames)
                                 + " кадров; имена, ID, сетапы и раскраски заменены."
                                 + (result.Meta.Complete ? "" : " Исходная запись не завершена: скопирована до места обрыва.");
            if (string.Equals(Path.GetDirectoryName(result.Path), TelemetryRecorder.DefaultDirectory, StringComparison.OrdinalIgnoreCase))
                _ = RefreshRecordingsAsync(force: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            RecActionText.Text = "Экспорт не удался: " + Log.Sanitize(ex.Message);
            Log.Warn("Recorder", "Anonymized export failed: " + ex.Message);
        }
        finally
        {
            SetRecBusy(false, null);
        }
    }

    private async void RecDelete_Click(object sender, RoutedEventArgs e)
    {
        var entry = SelectedRecording;
        if (entry == null || _recActionBusy) return;
        if (IsPlaying(entry.Path))
        {
            RecActionText.Text = "Эта запись сейчас воспроизводится. Сначала выбери другой источник (или выключи демо-режим).";
            return;
        }
        var answer = MessageBox.Show(this,
            "Переместить запись «" + entry.FileName + "» в корзину Windows?\n\nЕё можно будет восстановить из корзины.",
            "ApexHUD — записи", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        SetRecBusy(true, "Перемещение в корзину…");
        bool ok;
        try
        {
            ok = await Task.Run(() => RecordingCatalog.MoveToRecycleBin(entry.Path));
        }
        finally
        {
            SetRecBusy(false, null);
        }
        RecActionText.Text = ok
            ? "«" + entry.FileName + "» перемещена в корзину."
            : "Не удалось переместить в корзину (файл занят или нет доступа; подробности в журнале).";
        await RefreshRecordingsAsync(force: true);
    }

    private void SetRecBusy(bool busy, string? text)
    {
        _recActionBusy = busy;
        if (text != null) RecActionText.Text = text;
        UpdateRecButtons();
    }

    private void RecOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        string dir = TelemetryRecorder.DefaultDirectory;
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            RecActionText.Text = "Не удалось открыть папку: " + Log.Sanitize(ex.Message);
        }
    }

    // ------------------------------------------------------------------ diagnostics

    private void UpdateDiagTimer()
    {
        bool want = IsVisible && PageDiagnostics.Visibility == Visibility.Visible && _diagnosticsProvider != null;
        if (!want)
        {
            _diagTimer?.Stop();
            return;
        }
        if (_diagTimer == null)
        {
            _diagTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
            _diagTimer.Tick += (_, _) => RefreshDiagnostics();
        }
        if (!_diagTimer.IsEnabled)
        {
            RefreshDiagnostics();
            _diagTimer.Start();
        }
    }

    private void RefreshDiagnostics()
    {
        try
        {
            var ctx = _diagnosticsProvider?.Invoke();
            if (ctx == null) return;
            var rows = DiagnosticReport.Rows(ctx);
            string layout = string.Join("\n", rows.Select(r => r.Section + "/" + r.Label));
            if (layout != _diagLayout)
            {
                _diagLayout = layout;
                BuildDiagLayout(rows);
            }
            foreach (var r in rows)
                if (_diagValues.TryGetValue(r.Section + "/" + r.Label, out var tb) && tb.Text != r.Value) tb.Text = r.Value;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Process counters can fail transiently; the page shows the last values and says so in the log
            Log.Warn("Hub", "Diagnostics refresh failed: " + ex.Message);
        }
    }

    private void BuildDiagLayout(List<DiagnosticRow> rows)
    {
        DiagPanel.Children.Clear();
        _diagValues.Clear();
        var mono = (FontFamily)FindResource("HudMonoFont");
        var title = (Style)FindResource("SectionTitle");
        foreach (var group in rows.GroupBy(r => r.Section))
        {
            DiagPanel.Children.Add(new TextBlock { Text = group.Key.ToUpperInvariant(), Style = title });
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(168) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            int i = 0;
            foreach (var r in group)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var label = new TextBlock
                {
                    Text = r.Label,
                    FontSize = 11.5,
                    Foreground = FormatHelpers.GetFrozenBrush("#FF9B9BA4"),
                    Margin = new Thickness(0, 3, 10, 3),
                    TextWrapping = TextWrapping.Wrap
                };
                var value = new TextBlock
                {
                    Text = r.Value,
                    FontFamily = mono,
                    FontSize = 11.5,
                    Foreground = FormatHelpers.GetFrozenBrush("#FFE4E4E7"),
                    Margin = new Thickness(0, 3, 0, 3),
                    TextWrapping = TextWrapping.Wrap
                };
                Grid.SetRow(label, i);
                Grid.SetRow(value, i);
                Grid.SetColumn(value, 1);
                grid.Children.Add(label);
                grid.Children.Add(value);
                _diagValues[r.Section + "/" + r.Label] = value;
                i++;
            }
            DiagPanel.Children.Add(new Border
            {
                Background = FormatHelpers.GetFrozenBrush("#FF18181B"),
                BorderBrush = FormatHelpers.GetFrozenBrush("#FF2A2A30"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(14, 8, 14, 8),
                Margin = new Thickness(0, 0, 0, 14),
                Child = grid
            });
        }
    }

    private void DiagExport_Click(object sender, RoutedEventArgs e)
    {
        if (_diagnosticsProvider == null) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Сохранить диагностический отчёт",
            Filter = "Текст (*.txt)|*.txt",
            FileName = "apexhud-diagnostics-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", Inv) + ".txt",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            DefaultExt = ".txt",
            AddExtension = true
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            string text = DiagnosticReport.Build(_diagnosticsProvider()); // built now: the moment of the export
            File.WriteAllText(dlg.FileName, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            DiagActionText.Text = "Отчёт сохранён: «" + Path.GetFileName(dlg.FileName)
                                  + "». В нём нет имён и ID участников, SessionInfo, путей и имён файлов — его можно приложить к сообщению об ошибке.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagActionText.Text = "Отчёт не сохранён: " + Log.Sanitize(ex.Message);
        }
        DiagActionText.Visibility = Visibility.Visible;
    }

    private void DiagOpenLog_Click(object sender, RoutedEventArgs e)
    {
        string? path = Log.FilePath;
        try
        {
            if (string.IsNullOrEmpty(path)) throw new IOException("журнал отключён");
            string dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            var psi = File.Exists(path)
                ? new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"")
                : new ProcessStartInfo("explorer.exe", "\"" + dir + "\"");
            psi.UseShellExecute = true;
            Process.Start(psi)?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            DiagActionText.Text = "Не удалось открыть журнал: " + Log.Sanitize(ex.Message);
            DiagActionText.Visibility = Visibility.Visible;
        }
    }
}

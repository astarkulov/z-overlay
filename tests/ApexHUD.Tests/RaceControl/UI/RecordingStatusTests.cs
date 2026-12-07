using System.Collections.Immutable;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ApexHUD.Core.Diagnostics;
using ApexHUD.Core.Native;
using ApexHUD.Core.RaceControl.Composition;
using ApexHUD.Core.RaceControl.Contracts;
using ApexHUD.Core.Settings;
using ApexHUD.Core.Telemetry.TrackMap;
using ApexHUD.Core.Theme;
using ApexHUD.Windows.RaceControl.Shell;
using ApexHUD.Windows.RaceControl.Views.Overview;
using ApexHUD.Windows.RaceControl.Views.Recording;
using RecordingData = ApexHUD.Core.RaceControl.Contracts.RecordingStatusView;
using StatusView = ApexHUD.Windows.RaceControl.Views.Recording.RecordingStatusView;
using WpfPath = System.Windows.Shapes.Path;

namespace ApexHUD.Tests.RaceControl.UI;

/// <summary>A command sink for the recording switch: accepts or refuses, and records what was sent.</summary>
internal sealed class SwitchSink : IRaceCommandSink
{
    public bool Refuse { get; set; }
    public List<RaceCommand> Sent { get; } = new();

    public bool TryEnqueue(RaceCommand command)
    {
        Sent.Add(command);
        return !Refuse;
    }
}

/// <summary>
/// UI-09 — the recording status and switch of the window (04 §10, 06 §14, AC-M-20, AC-UX-06), in the three layers of
/// DL-024: (1) the view model without WPF, frames built by hand; (2) the view on an STA thread at a literal size, no
/// window; (3) the real Race Control window, laid out in a hidden presentation source that is never shown
/// (<see cref="CaptureStage"/>). Expected texts are the literals of the task (04 §10, 06 §14, 10 §10); durations are
/// counted by hand in the comments; synthetic ids only.
/// </summary>
public class RecordingStatusTests
{
    // ================================================================== data

    private static readonly Guid TimelineId = new("0b0e0f10-0000-4000-8000-000000000009");

    private static RaceHistoryState History(TimelineStatus status = TimelineStatus.Active, HistoryRuntimeStatus? runtime = null,
        params GapPeriod[] gaps)
    {
        var timeline = new TimelineInfo { TimelineId = TimelineId, RaceKey = RaceKey.LiveOnline(900001, 2), Status = status };
        return RaceHistoryState.Empty(timeline) with
        {
            Gaps = ImmutableList.Create(gaps),
            Runtime = runtime ?? HistoryRuntimeStatus.Initial,
        };
    }

    private static GapPeriod Gap(GapReason reason, double from, double to) => new(reason, from, to, 0, 0, 0, 1, 1);

    private static RaceControlFrame Frame(RaceHistoryState? history, RecordingState state = RecordingState.Off,
        MemoryOnlyReason reason = MemoryOnlyReason.None, params DurabilityState[] marks)
    {
        var obs = ImmutableArray.CreateBuilder<ObservationView>();
        for (int i = 0; i < marks.Length; i++)
            obs.Add(new ObservationView { ObservationId = new Guid(i + 1, 0, 0, new byte[8]), EntryId = 0, VisitNumber = 1, Durability = marks[i] });
        return new RaceControlFrame
        {
            History = history,
            Observations = obs.ToImmutable(),
            Recording = new RecordingData
            {
                Mode = state == RecordingState.Off ? HistoryRecordingMode.Off : HistoryRecordingMode.LiveRaces,
                State = state,
                MemoryOnlyReason = reason,
            },
        };
    }

    // ================================================================== layer 1: the view model

    [Fact]
    [Trait("Test", "AC-M-20")]
    public void Recording_is_off_by_default()
    {
        var shell = new ShellViewModel();
        var vm = shell.Recording;
        Assert.Equal(HistoryRecordingMode.Off, vm.RequestedMode);
        Assert.False(vm.IsRecordingRequested);
        Assert.Equal(RecordingIndicator.Off, vm.Indicator);
        Assert.Equal(RecordingSign.Circle, vm.IndicatorSign);
        Assert.Equal("запись выкл · история только в памяти", vm.StatusText); // 10 §10
        Assert.Equal(RecordingContinuity.None, vm.Continuity);
        Assert.Equal(0, vm.PendingMarks);
        Assert.Equal(0, vm.FailedMarks);

        // The default of the setting (04 §10) is Off as well
        Assert.False(new RecordingStatusViewModel().IsRecordingRequested);
        Assert.Equal(HistoryRecordingMode.Off, new RaceControlSettings().HistoryRecordingMode);
    }

    [Fact]
    public void The_switch_text_says_what_is_written_and_where()
    {
        Assert.Equal("Записывать историю живых гонок на диск", RecordingStatusViewModel.SwitchTitle);
        string d = RecordingStatusViewModel.SwitchDescription;
        Assert.Contains("ваши отметки Pit Wall", d);
        Assert.Contains("в локальную папку ApexHUD на этом компьютере", d);
        Assert.Contains(@"%AppData%\ApexHUD\racecontrol\live", d); // 06 §2
        Assert.Contains("Только живые гонки iRacing", d);
        Assert.Contains("Ничего не отправляется ни в сеть, ни в iRacing", d);
        Assert.Contains("По умолчанию выключено", d);
    }

    [Fact]
    [Trait("Test", "AC-M-20")]
    public void The_switch_sends_the_history_command_and_writes_the_setting_once_accepted()
    {
        var sink = new SwitchSink();
        var persisted = new List<HistoryRecordingMode>();
        var vm = new RecordingStatusViewModel(HistoryRecordingMode.Off, sink, persisted.Add);
        int changed = 0;
        vm.Changed += (_, _) => changed++;

        Assert.True(vm.SetRecording(true));
        var on = Assert.IsType<SetHistoryRecording>(Assert.Single(sink.Sent));
        Assert.Equal(HistoryRecordingMode.LiveRaces, on.Mode);
        Assert.Equal(new[] { HistoryRecordingMode.LiveRaces }, persisted);
        Assert.True(vm.IsRecordingRequested);
        Assert.Null(vm.LastError);
        Assert.Equal(1, changed);

        // The same position again sends nothing
        Assert.True(vm.SetRecording(true));
        Assert.Single(sink.Sent);

        Assert.True(vm.Toggle());
        Assert.Equal(HistoryRecordingMode.Off, Assert.IsType<SetHistoryRecording>(sink.Sent[^1]).Mode);
        Assert.Equal(new[] { HistoryRecordingMode.LiveRaces, HistoryRecordingMode.Off }, persisted);
        Assert.False(vm.IsRecordingRequested);
        // Only the history command: nothing else is sent anywhere
        Assert.All(sink.Sent, c => Assert.IsType<SetHistoryRecording>(c));
    }

    [Fact]
    public void A_refused_switch_stays_as_it_was_and_says_why()
    {
        var sink = new SwitchSink { Refuse = true };
        var persisted = new List<HistoryRecordingMode>();
        var vm = new RecordingStatusViewModel(HistoryRecordingMode.Off, sink, persisted.Add);

        Assert.False(vm.SetRecording(true));
        Assert.Single(sink.Sent);
        Assert.False(vm.IsRecordingRequested);
        Assert.Empty(persisted);
        Assert.Equal("Запись не переключена: история ещё не собирается — повторите, когда появится гонка", vm.LastError);
        Assert.Equal("запись выкл · история только в памяти", vm.StatusText);

        // Without a command path the switch is refused too (never a silent local change)
        var alone = new RecordingStatusViewModel();
        Assert.False(alone.SetRecording(true));
        Assert.False(alone.IsRecordingRequested);
        Assert.NotNull(alone.LastError);

        // Accepted later: the error goes away
        sink.Refuse = false;
        Assert.True(vm.SetRecording(true));
        Assert.Null(vm.LastError);
    }

    [Fact]
    public void Connect_takes_the_setting_without_sending_anything()
    {
        var sink = new SwitchSink();
        var vm = new RecordingStatusViewModel();
        vm.Connect(sink, HistoryRecordingMode.LiveRaces);
        Assert.True(vm.IsRecordingRequested);
        Assert.Empty(sink.Sent);
        Assert.Equal(RecordingIndicator.Waiting, vm.Indicator);
        Assert.Equal("запись вкл · ждём живую гонку", vm.StatusText);
    }

    [Fact]
    public void Wanted_but_not_written_yet_is_not_shown_as_writing()
    {
        var vm = new RecordingStatusViewModel(HistoryRecordingMode.LiveRaces);
        vm.ApplyFrame(null);
        Assert.Equal(RecordingIndicator.Waiting, vm.Indicator);
        Assert.Equal("запись вкл · ждём живую гонку", vm.StatusText);

        // A timeline exists but the history has not taken the mode: no claim that it is written
        vm.ApplyFrame(Frame(History(), RecordingState.Off));
        Assert.Equal(RecordingIndicator.Waiting, vm.Indicator);
        Assert.Equal(RecordingSign.None, vm.IndicatorSign);
        Assert.Equal("запись вкл · на диск ещё не пишется", vm.StatusText);
    }

    [Fact]
    [Trait("Test", "AC-M-20")]
    public void Writing_is_shown_only_from_the_historys_state()
    {
        var vm = new RecordingStatusViewModel(HistoryRecordingMode.LiveRaces);
        vm.ApplyFrame(Frame(History(), RecordingState.Recording));
        Assert.Equal(RecordingIndicator.Recording, vm.Indicator);
        Assert.Equal(RecordingSign.Dot, vm.IndicatorSign);
        Assert.Equal("пишется на диск", vm.StatusText);
        Assert.Equal(ChipTone.Good, vm.Tone);

        // The frame is the truth even when the switch was just turned off and the history has not applied it yet
        var off = new RecordingStatusViewModel(HistoryRecordingMode.Off);
        off.ApplyFrame(Frame(History(), RecordingState.Recording));
        Assert.Equal("пишется на диск", off.StatusText);
    }

    [Theory]
    [Trait("Test", "AC-M-20")]
    [InlineData(MemoryOnlyReason.DiskFull, "только память · нет места на диске")]
    [InlineData(MemoryOnlyReason.AccessDenied, "только память · нет доступа к папке")]
    [InlineData(MemoryOnlyReason.IoError, "только память · ошибка записи")]
    [InlineData(MemoryOnlyReason.SizeLimit, "только память · журнал гонки достиг 2 ГиБ")]
    [InlineData(MemoryOnlyReason.UnsupportedJournalVersion, "только память · журнал новой версии, только просмотр")]
    [InlineData(MemoryOnlyReason.NotLiveSpace, "только память · не живая гонка, не пишется")]
    public void Memory_only_shows_its_reason_with_a_sign(MemoryOnlyReason reason, string expected)
    {
        var vm = new RecordingStatusViewModel(HistoryRecordingMode.LiveRaces);
        vm.ApplyFrame(Frame(History(), RecordingState.MemoryOnly, reason));
        Assert.Equal(RecordingIndicator.MemoryOnly, vm.Indicator);
        Assert.Equal(RecordingSign.Warning, vm.IndicatorSign);
        Assert.Equal(reason, vm.MemoryOnlyReason);
        Assert.Equal(expected, vm.StatusText);
        // A failure is a warning; a non-live race is not written by design (D-13)
        Assert.Equal(reason == MemoryOnlyReason.NotLiveSpace ? ChipTone.Neutral : ChipTone.Warning, vm.Tone);
    }

    [Fact]
    public void A_restored_timeline_waiting_for_its_race_is_shown_restored_with_a_gap()
    {
        var vm = new RecordingStatusViewModel(HistoryRecordingMode.LiveRaces);
        var h = History(TimelineStatus.Recovered, HistoryRuntimeStatus.Initial with { Recording = RecordingState.Recording, Recovered = true });
        vm.ApplyFrame(Frame(h, RecordingState.Recording));
        Assert.Equal(RecordingContinuity.Recovered, vm.Continuity);
        Assert.Equal("восстановлено с разрывом · ждём ту же гонку", vm.ContinuityText);
        Assert.True(double.IsNaN(vm.ContinuationGapSeconds)); // the gap end is the first new frame: not known yet
    }

    [Fact]
    [Trait("Test", "SC-25")]
    public void A_saved_race_continued_after_a_restart_shows_the_gap_length()
    {
        // ProcessRestart from 3 600 s to 25 920 s of session time: 22 320 s = 372 min = 6 h 12 min (by hand)
        var vm = new RecordingStatusViewModel(HistoryRecordingMode.LiveRaces);
        var h = History(TimelineStatus.Active, HistoryRuntimeStatus.Initial with { Recording = RecordingState.Recording, Recovered = true },
            Gap(GapReason.LateJoin, 0, 0), Gap(GapReason.ProcessRestart, 3600, 25920));
        vm.ApplyFrame(Frame(h, RecordingState.Recording));
        Assert.Equal(RecordingContinuity.Continued, vm.Continuity);
        Assert.Equal(GapReason.ProcessRestart, vm.ContinuationReason);
        Assert.Equal(22320, vm.ContinuationGapSeconds, 9);
        Assert.Equal("продолжена сохранённая гонка · разрыв 6 ч 12 мин", vm.ContinuityText);
        Assert.Equal("пишется на диск", vm.StatusText);
        Assert.Contains("после перезапуска ApexHUD", vm.Details);
    }

    [Fact]
    [Trait("Test", "SC-26")]
    public void A_saved_race_continued_without_a_restart_shows_the_gap_length()
    {
        // DL-027: A → B → A in one process; SourceChanged from 5 000 s to 5 420 s: 420 s = 7 min (by hand)
        var vm = new RecordingStatusViewModel(HistoryRecordingMode.LiveRaces);
        var h = History(TimelineStatus.Active, HistoryRuntimeStatus.Initial with { Recording = RecordingState.Recording },
            Gap(GapReason.SourceChanged, 5000, double.NaN), Gap(GapReason.SourceChanged, 5000.5, 5420.5));
        vm.ApplyFrame(Frame(h, RecordingState.Recording));
        Assert.Equal(RecordingContinuity.Continued, vm.Continuity);
        Assert.Equal(GapReason.SourceChanged, vm.ContinuationReason);
        Assert.Equal("продолжена сохранённая гонка · разрыв 7 мин", vm.ContinuityText);
    }

    [Fact]
    public void A_source_switch_marker_or_another_gap_is_not_a_continuation()
    {
        var vm = new RecordingStatusViewModel(HistoryRecordingMode.LiveRaces);
        var h = History(TimelineStatus.Active, null,
            Gap(GapReason.SourceChanged, 5000, double.NaN), Gap(GapReason.SourceLost, 6000, 6030), Gap(GapReason.LateJoin, 0, 0));
        vm.ApplyFrame(Frame(h, RecordingState.Recording));
        Assert.Equal(RecordingContinuity.None, vm.Continuity);
        Assert.Equal("", vm.ContinuityText);
    }

    [Fact]
    [Trait("Test", "SC-26")]
    public void A_closed_race_is_captioned_history_is_kept()
    {
        var vm = new RecordingStatusViewModel(HistoryRecordingMode.LiveRaces);
        vm.ApplyFrame(Frame(History(TimelineStatus.Closed, HistoryRuntimeStatus.Initial with { Recording = RecordingState.Recording, DurableSeq = 840 }),
            RecordingState.Recording));
        Assert.Equal(RecordingContinuity.Closed, vm.Continuity);
        Assert.Equal("гонка закрыта · история сохраняется", vm.ContinuityText);

        // Written earlier, memory only now: what is on disk stays there
        vm.ApplyFrame(Frame(History(TimelineStatus.Closed, HistoryRuntimeStatus.Initial with { DurableSeq = 840 }),
            RecordingState.MemoryOnly, MemoryOnlyReason.DiskFull));
        Assert.Equal("гонка закрыта · история сохраняется", vm.ContinuityText);

        // Never written: the caption does not claim a saved history
        var off = new RecordingStatusViewModel();
        off.ApplyFrame(Frame(History(TimelineStatus.Closed), RecordingState.Off));
        Assert.Equal("гонка закрыта · история только в памяти", off.ContinuityText);
    }

    [Fact]
    [Trait("Test", "AC-UX-06")]
    public void Pending_and_failed_marks_are_counted_with_a_caption_and_never_as_saved()
    {
        var vm = new RecordingStatusViewModel(HistoryRecordingMode.LiveRaces);
        vm.ApplyFrame(Frame(History(), RecordingState.Recording, MemoryOnlyReason.None,
            DurabilityState.Durable, DurabilityState.Pending, DurabilityState.Durable, DurabilityState.Failed,
            DurabilityState.Pending, DurabilityState.Durable, DurabilityState.MemoryOnly));
        Assert.Equal(2, vm.PendingMarks);
        Assert.Equal(1, vm.FailedMarks);
        Assert.Equal("2 отметки не сохранены · ждут записи на диск", vm.PendingText);
        Assert.Equal("1 отметка не записана · ошибка записи, только в памяти", vm.FailedText);
        Assert.Equal(ChipTone.Bad, vm.Tone);
        Assert.Contains("2 отметки не сохранены", vm.Summary);

        // Only durable marks: nothing is unsaved
        vm.ApplyFrame(Frame(History(), RecordingState.Recording, MemoryOnlyReason.None, DurabilityState.Durable, DurabilityState.Durable));
        Assert.Equal(0, vm.PendingMarks + vm.FailedMarks);
        Assert.Equal("", vm.PendingText);
        Assert.Equal("", vm.FailedText);
        Assert.Equal(ChipTone.Good, vm.Tone);

        // Pending only: the chip is not "good" while a mark is not on disk
        vm.ApplyFrame(Frame(History(), RecordingState.Recording, MemoryOnlyReason.None, DurabilityState.Pending));
        Assert.Equal("1 отметка не сохранена · ждут записи на диск", vm.PendingText);
        Assert.Equal(ChipTone.Warning, vm.Tone);
    }

    [Theory]
    [InlineData(5, "5 отметок не сохранены · ждут записи на диск")]
    [InlineData(11, "11 отметок не сохранены · ждут записи на диск")]
    [InlineData(21, "21 отметка не сохранена · ждут записи на диск")]
    [InlineData(22, "22 отметки не сохранены · ждут записи на диск")]
    public void Mark_counts_agree_in_russian(int n, string expected)
    {
        var vm = new RecordingStatusViewModel(HistoryRecordingMode.LiveRaces);
        vm.ApplyFrame(Frame(History(), RecordingState.Recording, MemoryOnlyReason.None, Enumerable.Repeat(DurabilityState.Pending, n).ToArray()));
        Assert.Equal(expected, vm.PendingText);
    }

    [Fact]
    public void With_recording_off_marks_are_memory_only_by_design_not_unsaved()
    {
        var vm = new RecordingStatusViewModel();
        vm.ApplyFrame(Frame(History(), RecordingState.Off, MemoryOnlyReason.None, DurabilityState.Pending, DurabilityState.MemoryOnly));
        Assert.Equal(0, vm.PendingMarks);
        Assert.Equal(0, vm.FailedMarks);
        Assert.Equal("запись выкл · история только в памяти", vm.StatusText);
    }

    [Fact]
    [Trait("Test", "AC-M-20")]
    public void Unsaved_marks_agree_with_the_composer()
    {
        // Independent producer: the composer's own count of Pending/Failed (RecordingStatusView.UnsavedObservations)
        var ids = new[] { new Guid(11, 0, 0, new byte[8]), new Guid(12, 0, 0, new byte[8]), new Guid(13, 0, 0, new byte[8]), new Guid(14, 0, 0, new byte[8]) };
        var durability = ImmutableDictionary<Guid, DurabilityState>.Empty
            .Add(ids[0], DurabilityState.Durable)
            .Add(ids[1], DurabilityState.Failed);
        // ids[2] and ids[3] are missing from the map: Pending (06 §14.2)
        var observations = ids.ToImmutableDictionary(id => id, id => new ManualObservation { ObservationId = id, EntryId = 0, VisitNumber = 1 });
        var h = History(TimelineStatus.Active, HistoryRuntimeStatus.Initial with { Recording = RecordingState.Recording, ObservationDurability = durability })
            with { Observations = observations };
        var frame = RaceControlComposer.ComposeFrame(1, null, h, null, 1);

        var vm = new RecordingStatusViewModel(HistoryRecordingMode.LiveRaces);
        vm.ApplyFrame(frame);
        Assert.Equal(3, frame.Recording.UnsavedObservations);
        Assert.Equal(2, vm.PendingMarks);
        Assert.Equal(1, vm.FailedMarks);
        Assert.Equal(frame.Recording.UnsavedObservations, vm.PendingMarks + vm.FailedMarks);
    }

    [Fact]
    public void The_shell_hands_every_frame_to_the_recording_status()
    {
        var shell = new ShellViewModel(historyRecording: HistoryRecordingMode.LiveRaces);
        Assert.True(shell.Recording.IsRecordingRequested);
        shell.ApplyFrame(Frame(History(), RecordingState.Recording));
        Assert.Equal(RecordingIndicator.Recording, shell.Recording.Indicator);
        shell.ApplyFrame(null);
        Assert.Equal(RecordingIndicator.Waiting, shell.Recording.Indicator);
        Assert.Equal("запись вкл · ждём живую гонку", shell.Recording.StatusText);
    }

    // ================================================================== layer 2: the view (STA, no window, literal size)

    private static StatusView Layout(StatusView view)
    {
        view.Measure(new Size(1600, 40));
        view.Arrange(new Rect(0, 0, 1600, 40));
        view.UpdateLayout();
        return view;
    }

    private static IEnumerable<T> Visuals<T>(DependencyObject root) where T : DependencyObject
    {
        int n = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T t) yield return t;
            foreach (var x in Visuals<T>(child)) yield return x;
        }
    }

    private static bool Shown(DependencyObject e)
    {
        for (var d = e; d != null; d = VisualTreeHelper.GetParent(d))
            if (d is UIElement u && u.Visibility != Visibility.Visible) return false;
        return true;
    }

    private static List<string> ShownTexts(FrameworkElement view) =>
        Visuals<TextBlock>(view).Where(t => Shown(t) && t.ActualWidth > 0).Select(t => t.Text).ToList();

    [Fact]
    [Trait("Test", "AC-UX-06")]
    public void View_shows_unsaved_marks_with_a_sign_and_a_caption() => Sta.Run(() =>
    {
        var vm = new RecordingStatusViewModel(HistoryRecordingMode.LiveRaces);
        vm.ApplyFrame(Frame(History(), RecordingState.Recording, MemoryOnlyReason.None,
            DurabilityState.Pending, DurabilityState.Pending, DurabilityState.Failed, DurabilityState.Durable));
        var view = Layout(new StatusView(null, vm));

        var texts = ShownTexts(view);
        Assert.Contains("пишется на диск", texts);
        Assert.Contains("●", texts);
        Assert.Contains("2 отметки не сохранены · ждут записи на диск", texts);
        Assert.Contains("1 отметка не записана · ошибка записи, только в памяти", texts);

        // The signs are the ⚠ and ✕ geometry of 09 §8, next to the captions — not colour alone
        var paths = Visuals<WpfPath>(view).Where(p => Shown(p) && p.ActualWidth > 0).ToList();
        Assert.Contains(paths, p => ReferenceEquals(p.Data, LabWorkspaceIcons.Warning.Geometry));
        Assert.Contains(paths, p => ReferenceEquals(p.Data, LabWorkspaceIcons.Cross.Geometry));
    });

    [Fact]
    public void View_shows_off_and_a_continued_race() => Sta.Run(() =>
    {
        var vm = new RecordingStatusViewModel();
        var view = Layout(new StatusView(null, vm));
        var texts = ShownTexts(view);
        Assert.Contains("○", texts);
        Assert.Contains("запись выкл · история только в памяти", texts);
        Assert.DoesNotContain(Visuals<WpfPath>(view), p => Shown(p) && p.ActualWidth > 0); // nothing unsaved, no warning

        vm.Connect(null, HistoryRecordingMode.LiveRaces);
        vm.ApplyFrame(Frame(History(TimelineStatus.Active, HistoryRuntimeStatus.Initial with { Recording = RecordingState.Recording, Recovered = true },
            Gap(GapReason.ProcessRestart, 3600, 25920)), RecordingState.Recording));
        view.UpdateLayout();
        texts = ShownTexts(view);
        Assert.Contains("пишется на диск", texts);
        Assert.Contains(" · продолжена сохранённая гонка · разрыв 6 ч 12 мин", texts);

        vm.ApplyFrame(Frame(History(), RecordingState.MemoryOnly, MemoryOnlyReason.DiskFull));
        view.UpdateLayout();
        texts = ShownTexts(view);
        Assert.Contains("только память · нет места на диске", texts);
        Assert.Contains(Visuals<WpfPath>(view), p => Shown(p) && p.ActualWidth > 0 && ReferenceEquals(p.Data, LabWorkspaceIcons.Warning.Geometry));
    });

    [Fact]
    [Trait("Test", "AC-M-20")]
    public void View_switch_goes_through_the_command_path_and_stays_on_refusal() => Sta.Run(() =>
    {
        var sink = new SwitchSink { Refuse = true };
        var vm = new RecordingStatusViewModel(HistoryRecordingMode.Off, sink);
        var view = Layout(new StatusView(null, vm));
        Assert.Equal("Записывать историю живых гонок на диск", view.SwitchTitleText.Text);
        Assert.Contains(@"%AppData%\ApexHUD\racecontrol\live", view.DescriptionText.Text);
        Assert.False(view.RecordSwitch.IsChecked);   // off by default
        Assert.False(view.IsDetailsOpen);            // no dialog on its own (UI-08 is Hardening)

        view.ClickSwitch();
        Assert.False(view.RecordSwitch.IsChecked);   // refused: back to the setting
        Assert.Equal(Visibility.Visible, view.ErrorText.Visibility);
        Assert.StartsWith("Запись не переключена", view.ErrorText.Text);

        sink.Refuse = false;
        view.ClickSwitch();
        Assert.True(view.RecordSwitch.IsChecked);
        Assert.Equal(Visibility.Collapsed, view.ErrorText.Visibility);
        Assert.Equal(new[] { HistoryRecordingMode.LiveRaces, HistoryRecordingMode.LiveRaces },
            sink.Sent.Select(c => Assert.IsType<SetHistoryRecording>(c).Mode));
        Assert.Equal(Visibility.Visible, view.KeepText.Visibility);
        Assert.StartsWith("Закрытие гонки или ApexHUD не удаляет записанную историю", view.KeepText.Text);
    });

    // ================================================================== layer 3: the real window, never shown

    [Fact]
    [Trait("Test", "AC-M-20")]
    public void Install_puts_the_status_into_the_window_status_line_and_writes_the_setting() => Sta.Run(() =>
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ApexHUD.Tests", "ui09-" + Guid.NewGuid().ToString("N"));
        var sink = new SwitchSink();
        var settings = new RaceControlSettings(); // HistoryRecording = Off (04 §10)
        using var stage = new CaptureStage(new CaptureSize(1920, 1080), DensityMode.Comfortable, WorkspaceId.Strategist, sink, new TrackMapStore(dir));
        try
        {
            var view = StatusView.Install(stage.Window, sink, settings);
            Assert.NotNull(view);
            Assert.Same(view, StatusView.Install(stage.Window, sink, settings)); // once per window
            Assert.Same(stage.Shell.Recording, view!.ViewModel);
            stage.Attach(null);

            // In the status line (the S-01 strip) and visible there
            Assert.True(view.IsVisible);
            Assert.True(view.ActualWidth > 0 && view.ActualHeight > 0);
            var strip = stage.Window.OverviewStrip;
            var b = view.TransformToAncestor(strip).TransformBounds(new Rect(view.RenderSize));
            Assert.True(b.Left >= 0 && b.Top >= 0 && b.Right <= strip.ActualWidth + 0.5 && b.Bottom <= strip.ActualHeight + 0.5, b.ToString());
            Assert.Contains("запись выкл · история только в памяти", ShownTexts(view));
            Assert.False(view.IsDetailsOpen);
            Assert.Empty(sink.Sent);

            // The switch: history command, then the setting
            view.ClickSwitch();
            Assert.Equal(HistoryRecordingMode.LiveRaces, Assert.IsType<SetHistoryRecording>(Assert.Single(sink.Sent)).Mode);
            Assert.Equal("LiveRaces", settings.HistoryRecording);

            // Frames reach it through the shell
            stage.Window.ApplyFrame(Frame(History(), RecordingState.Recording));
            stage.Host.UpdateLayout();
            Assert.Contains("пишется на диск", ShownTexts(view));

            // Esc closes the popup through the shell's cascade
            view.ToggleDetails();
            Assert.True(view.IsDetailsOpen);
            Assert.True(stage.Shell.HandleEscape());
            Assert.False(view.IsDetailsOpen);

            // Never shown (DL-024)
            Assert.False(stage.Window.IsVisible);
            Assert.False(Win32.IsWindowVisible(stage.SourceHandle));
        }
        finally
        {
            try { System.IO.Directory.Delete(dir, recursive: true); } catch (System.IO.IOException) { }
        }
    });

    [Fact]
    public void Install_reads_an_enabled_setting_without_sending_a_command() => Sta.Run(() =>
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ApexHUD.Tests", "ui09-" + Guid.NewGuid().ToString("N"));
        var sink = new SwitchSink();
        var settings = new RaceControlSettings { HistoryRecording = "LiveRaces" };
        using var stage = new CaptureStage(new CaptureSize(1920, 1080), DensityMode.Compact, WorkspaceId.Strategist, sink, new TrackMapStore(dir));
        try
        {
            var view = StatusView.Install(stage.Window, sink, settings)!;
            stage.Attach(null);
            Assert.True(view.RecordSwitch.IsChecked);
            Assert.Contains("запись вкл · ждём живую гонку", ShownTexts(view));
            Assert.Empty(sink.Sent);
        }
        finally
        {
            try { System.IO.Directory.Delete(dir, recursive: true); } catch (System.IO.IOException) { }
        }
    });
}

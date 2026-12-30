using System.Collections.Concurrent;
using System.Reflection;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Microsoft.EntityFrameworkCore;
using Xunit;
using AnalogChannel = Daqifi.Desktop.Channel.AnalogChannel;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// #871: START and REC must not keep the UI thread while the devices start. Each device reads its
/// capability document before it starts, which held the window for approximately 0.4 s on every
/// start and 1.5 s on the first start after a connect (bench Nq1, USB).
/// </summary>
/// <remarks>
/// <para>
/// The device here holds its start until the test opens a gate, which is a capability read that
/// takes as long as the test wants. A start that blocked its caller could not return before the
/// gate opens, so the tests need no clock: each one checks the state while the device is still
/// inside its start.
/// </para>
/// <para>
/// The test is the UI thread: <see cref="HandPumpedContext"/> brings the end of the start back to
/// it, as Avalonia's context does in the app. <see cref="LoggingRun.RunDeviceStart"/> is set
/// to the thread pool, because its default goes there only on Avalonia's own context, which a
/// unit test cannot create without an Avalonia dispatcher. With the default, the start runs inline
/// here, and every older test of these commands still sees a synchronous start.
/// </para>
/// </remarks>
[Collection(AppHostCollection.Name)]
public sealed class StartOffUiThreadTests : IDisposable
{
    /// <summary>Only a guard against a hang. No assertion depends on it.</summary>
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    private readonly DaqifiViewModel _viewModel;
    private readonly RecordingStreamingDevice _device = new("Nq1-START");
    private readonly ManualResetEventSlim _readEnds = new(false);
    private readonly ManualResetEventSlim _startEntered = new(false);
    private readonly HandPumpedContext _uiThread = new();
    private int? _startThread;

    public StartOffUiThreadTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        // The shared manager keeps the mode an earlier test set; a new view model starts in Stream to App.
        LoggingManager.Instance.CurrentMode = Daqifi.Desktop.Models.LoggingMode.Stream;
        _viewModel = new DaqifiViewModel(new NullDialogService());
        _viewModel.Run.RunDeviceStart = work => Task.Run(work);
        _viewModel.ConnectedDevices.Add(_device);
        _device.OnCommand = command =>
        {
            if (command is "InitializeStreaming" or "StartSdCardLogging")
            {
                _startThread = Environment.CurrentManagedThreadId;
                _startEntered.Set();
                _readEnds.Wait(HangGuard);
            }
        };
    }

    public void Dispose()
    {
        _readEnds.Set();
        try { _uiThread.PumpUntil(() => !_viewModel.IsStartingRun); } catch { /* best-effort cleanup */ }
        try { _viewModel.IsLogging = false; } catch { /* best-effort cleanup */ }
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
        LoggingManager.Instance.CurrentMode = Daqifi.Desktop.Models.LoggingMode.Stream;
        _viewModel.Dispose();
    }

    private int Count(string command) => _device.Commands.Count(c => c == command);

    /// <summary>Waits until the device is inside its start, which runs on another thread.</summary>
    private void AssertDeviceIsStartingOnAnotherThread()
    {
        Assert.True(_startEntered.Wait(HangGuard), "the device was never told to start");
        Assert.False(_readEnds.IsSet);
        Assert.NotEqual(Environment.CurrentManagedThreadId, _startThread);
    }

    private void FinishTheRead()
    {
        _readEnds.Set();
        _uiThread.PumpUntil(() => !_viewModel.IsStartingRun);
    }

    [Fact]
    public void Start_returns_to_the_ui_thread_while_the_device_reads_its_capabilities()
    {
        using var uiThread = _uiThread.MakeCurrent();
        _viewModel.ToggleStreamCommand.Execute(null);

        AssertDeviceIsStartingOnAnotherThread();
        Assert.True(_viewModel.IsStartingRun);
        Assert.False(_viewModel.CanToggleLogging);
        Assert.Equal(0, Count("InitializeStreaming"));

        FinishTheRead();

        Assert.True(_viewModel.IsPreviewing);
        Assert.True(LoggingManager.Instance.Active);
        Assert.True(_viewModel.CanToggleLogging);
        Assert.Equal(1, Count("InitializeStreaming"));
    }

    [Fact]
    public void Record_from_idle_returns_to_the_ui_thread_while_the_device_reads_its_capabilities()
    {
        using var uiThread = _uiThread.MakeCurrent();
        _viewModel.IsRecording = true;

        AssertDeviceIsStartingOnAnotherThread();
        Assert.True(_viewModel.IsStartingRun);
        Assert.False(_viewModel.CanToggleLogging);

        FinishTheRead();

        Assert.True(_viewModel.IsRecording);
        Assert.True(LoggingManager.Instance.IsRecording);
        Assert.Equal(1, Count("InitializeStreaming"));
    }

    /// <summary>
    /// Review of #882: on the bench board the first REC in a process still held the window for
    /// 75-105 ms, to save the session row. The row is now saved on another thread too, and before
    /// any device starts, so the session exists before the first sample.
    /// </summary>
    [Fact]
    public void Record_from_idle_saves_its_session_on_another_thread_before_any_device_starts()
    {
        using var uiThread = _uiThread.MakeCurrent();
        using var saveEnds = new ManualResetEventSlim(false);
        using var saveEntered = new ManualResetEventSlim(false);
        int? saveThread = null;
        _viewModel.Run.RunSessionSave = work => Task.Run(() =>
        {
            saveThread = Environment.CurrentManagedThreadId;
            saveEntered.Set();
            saveEnds.Wait(HangGuard);
            work();
        });

        _viewModel.IsRecording = true;

        Assert.True(saveEntered.Wait(HangGuard), "the session row was not saved through RunSessionSave");
        Assert.NotEqual(Environment.CurrentManagedThreadId, saveThread);
        Assert.True(_viewModel.IsStartingRun);
        Assert.False(_viewModel.CanToggleLogging);
        // The run reads as on, so the mode buttons and START WITH AI0 refuse until the start ends.
        Assert.True(_viewModel.IsLogging);
        Assert.False(LoggingManager.Instance.Active);
        Assert.Empty(_device.Commands);

        // The rest of the start comes back to the UI thread, which then commands the device.
        saveEnds.Set();
        _uiThread.PumpUntil(() => _startEntered.IsSet);
        AssertDeviceIsStartingOnAnotherThread();
        Assert.True(LoggingManager.Instance.IsRecording);
        FinishTheRead();

        Assert.True(_viewModel.IsRecording);
        Assert.Equal(["InitializeStreaming"], _device.Commands);
    }

    /// <summary>A preview opens no session, so it saves no row.</summary>
    [Fact]
    public void A_preview_start_saves_no_session_row()
    {
        using var uiThread = _uiThread.MakeCurrent();
        var saves = 0;
        _viewModel.Run.RunSessionSave = work =>
        {
            saves++;
            return Task.Run(work);
        };

        _viewModel.ToggleStreamCommand.Execute(null);
        AssertDeviceIsStartingOnAnotherThread();
        FinishTheRead();

        Assert.True(_viewModel.IsPreviewing);
        Assert.Equal(0, saves);
    }

    [Fact]
    public void A_record_start_in_log_to_device_mode_also_returns_while_the_device_starts()
    {
        using var uiThread = _uiThread.MakeCurrent();
        _viewModel.SelectedLoggingMode = "Log to Device";
        Assert.True(_viewModel.IsLogToDeviceMode);
        var saves = 0;
        _viewModel.Run.RunSessionSave = work =>
        {
            saves++;
            return Task.Run(work);
        };

        _viewModel.IsRecording = true;

        AssertDeviceIsStartingOnAnotherThread();
        Assert.True(_viewModel.IsStartingRun);

        FinishTheRead();

        Assert.True(_viewModel.IsLogging);
        Assert.Equal(1, Count("StartSdCardLogging"));
        // The device records to its SD card, so the app saves no session row.
        Assert.Equal(0, saves);
    }

    /// <summary>A second start of the log can take 10 s more, and nothing else tells why (#1641).</summary>
    [Fact]
    public void The_second_start_of_an_SD_card_log_is_shown_until_the_start_ends()
    {
        using var uiThread = _uiThread.MakeCurrent();
        _viewModel.SelectedLoggingMode = "Log to Device";
        _viewModel.IsRecording = true;
        AssertDeviceIsStartingOnAnotherThread();
        Tick();
        Assert.False(_viewModel.IsCardLogRetried);

        _device.IsRetryingSdCardLog = true;
        Tick();

        Assert.True(_viewModel.IsCardLogRetried);
        Assert.Contains("trying once more", _viewModel.CardLogRetryMessage, StringComparison.Ordinal);

        FinishTheRead();

        Assert.False(_viewModel.IsCardLogRetried);
    }

    /// <summary>Raises the elapsed clock's 1 Hz tick through its handler.</summary>
    private void Tick() => typeof(DaqifiViewModel)
        .GetMethod("OnLoggingElapsedTimerTick", BindingFlags.Instance | BindingFlags.NonPublic)!
        .Invoke(_viewModel, [null, EventArgs.Empty]);

    /// <summary>
    /// A stop that comes during the start (the last device dropped, the disk-space hard stop) waits
    /// for the start to end. Sent at once, it could reach the device before the start does and
    /// leave the device streaming with the run shown as ended.
    /// </summary>
    [Fact]
    public void A_stop_during_the_start_is_carried_out_after_the_device_has_started()
    {
        using var uiThread = _uiThread.MakeCurrent();
        _viewModel.ToggleStreamCommand.Execute(null);
        AssertDeviceIsStartingOnAnotherThread();

        _viewModel.IsLogging = false;

        Assert.True(_viewModel.IsLogging);
        Assert.Equal(0, Count("StopStreaming"));

        FinishTheRead();

        Assert.False(_viewModel.IsLogging);
        Assert.False(LoggingManager.Instance.Active);
        Assert.Equal(["InitializeStreaming", "StopStreaming"], _device.Commands);
    }

    /// <summary>A device that refuses the start off the UI thread ends the run as before.</summary>
    [Fact]
    public void A_start_every_device_refuses_ends_the_run_when_the_devices_answer()
    {
        using var uiThread = _uiThread.MakeCurrent();
        _device.Refusals["InitializeStreaming"] = new DeviceBusyException(TimeSpan.FromSeconds(5), new OperationCanceledException());

        _viewModel.ToggleStreamCommand.Execute(null);
        AssertDeviceIsStartingOnAnotherThread();
        Assert.True(_viewModel.IsLogging);

        FinishTheRead();

        Assert.False(_viewModel.IsLogging);
        Assert.False(_viewModel.IsStartingRun);
        Assert.False(LoggingManager.Instance.Active);
    }

    /// <summary>
    /// A stop that waited for a start every device refused has nothing left to stop: the refusal
    /// already ended the run, so no device gets a second stop.
    /// </summary>
    [Fact]
    public void A_stop_during_a_refused_start_sends_no_stop()
    {
        using var uiThread = _uiThread.MakeCurrent();
        _device.Refusals["InitializeStreaming"] = new DeviceBusyException(TimeSpan.FromSeconds(5), new OperationCanceledException());
        _viewModel.ToggleStreamCommand.Execute(null);
        AssertDeviceIsStartingOnAnotherThread();

        _viewModel.IsLogging = false;
        FinishTheRead();

        Assert.False(_viewModel.IsLogging);
        Assert.Empty(_device.Commands);
    }

    /// <summary>
    /// Review of #882, with #870: a channel change while the preview is still starting. The shell
    /// cannot stop a run that is starting, so it must not take the change, and the drawer must not
    /// change an input's mode. Since #1255 the tiles, SELECT ALL and CLEAR ALL keep a click for
    /// when the start ends, with no lock shown, so they stay enabled.
    /// </summary>
    [Fact]
    public void No_channel_change_reaches_the_shell_while_the_preview_is_still_starting()
    {
        using var uiThread = _uiThread.MakeCurrent();
        _viewModel.ToggleStreamCommand.Execute(null);
        AssertDeviceIsStartingOnAnotherThread();
        Assert.True(_viewModel.IsPreviewing);
        using var pane = new ChannelsPaneViewModel(_viewModel);

        var input = new PaneTestChannel("DIO0", Core.Channel.ChannelType.Digital,
            Core.Channel.ChannelDirection.Input, isActive: true);
        pane.SelectedChannel = input;
        Assert.True(pane.IsInputModeLocked);
        pane.SelectedPinIsOutput = true;
        Assert.False(input.IsOutput);
        Assert.False(pane.IsSelectionLocked);
        Assert.False(pane.ShowSelectionLockNotice);
        Assert.True(pane.ToggleChannelCommand.CanExecute(null));
        Assert.True(pane.SelectAllCommand.CanExecute("AI"));
        Assert.True(pane.ClearAllCommand.CanExecute(null));

        var changed = false;
        ((IChannelSelectionHost)_viewModel).RestartPreview(() => changed = true);
        Assert.False(changed);

        // A bound tile asks CanExecute again only when told to, so the end of the start must say so.
        var tilesToldToRefresh = 0;
        pane.ToggleChannelCommand.CanExecuteChanged += (_, _) => tilesToldToRefresh++;
        FinishTheRead();

        Assert.True(tilesToldToRefresh > 0);
        Assert.False(pane.IsInputModeLocked);
        Assert.True(_viewModel.IsPreviewing);
        Assert.Equal(["InitializeStreaming"], _device.Commands);
        Assert.True(pane.ToggleChannelCommand.CanExecute(null));
        Assert.True(pane.SelectAllCommand.CanExecute("AI"));
    }

    /// <summary>
    /// #1255: a recording keeps one channel set, so during its start the pane cannot keep a click
    /// for later. The tiles refuse it, and the pane shows the lock and says that the run starts.
    /// </summary>
    [Fact]
    public void A_record_start_locks_the_channels_and_shows_the_lock()
    {
        using var uiThread = _uiThread.MakeCurrent();
        _viewModel.IsRecording = true;
        AssertDeviceIsStartingOnAnotherThread();
        using var pane = new ChannelsPaneViewModel(_viewModel);

        Assert.True(pane.ShowSelectionLockNotice);
        Assert.Equal("STARTING · SELECTION LOCKED", pane.SelectionLockedText);
        Assert.False(pane.ToggleChannelCommand.CanExecute(null));
        Assert.False(pane.SelectAllCommand.CanExecute("AI"));
        Assert.False(pane.ClearAllCommand.CanExecute(null));

        FinishTheRead();

        Assert.True(_viewModel.IsRecording);
        Assert.True(pane.ShowSelectionLockNotice);
        Assert.Equal("RECORDING · SELECTION LOCKED", pane.SelectionLockedText);
        Assert.False(pane.ToggleChannelCommand.CanExecute(null));
    }

    /// <summary>
    /// Review of #882: the last board goes away during the start, and its start is refused. The
    /// run ends idle with no active input, so START and REC must be disabled again. The end of the
    /// background start enabled them while the run still read on.
    /// </summary>
    [Fact]
    public void A_refused_start_after_the_last_board_went_away_leaves_start_and_rec_disabled()
    {
        using var uiThread = _uiThread.MakeCurrent();
        _device.Refusals["InitializeStreaming"] = new DeviceBusyException(TimeSpan.FromSeconds(5), new OperationCanceledException());
        _viewModel.ToggleStreamCommand.Execute(null);
        AssertDeviceIsStartingOnAnotherThread();

        _viewModel.ConnectedDevices.Remove(_device);
        FinishTheRead();

        Assert.False(_viewModel.IsLogging);
        Assert.Empty(_viewModel.ActiveChannels);
        Assert.False(_viewModel.CanToggleLogging);
    }

    /// <summary>A preview that runs: START, and the devices have answered.</summary>
    private void StartAPreview()
    {
        _viewModel.ToggleStreamCommand.Execute(null);
        AssertDeviceIsStartingOnAnotherThread();
        FinishTheRead();
        Assert.True(_viewModel.IsPreviewing);
    }

    /// <summary>
    /// Makes <see cref="LoggingRun.RunSessionSave"/> save on the thread pool, and hold until
    /// the test sets <paramref name="saveEnds"/>. <paramref name="saveEntered"/> is set when the
    /// save starts. Returns how many saves started, and whether the last one has finished.
    /// </summary>
    private Func<(int Saves, bool Saved, int? Thread)> HoldTheSessionSave(
        ManualResetEventSlim saveEntered, ManualResetEventSlim saveEnds, Action<Action>? around = null)
    {
        var saves = 0;
        var saved = false;
        int? thread = null;
        _viewModel.Run.RunSessionSave = work =>
        {
            Interlocked.Increment(ref saves);
            return Task.Run(() =>
            {
                thread = Environment.CurrentManagedThreadId;
                saveEntered.Set();
                saveEnds.Wait(HangGuard);
                (around ?? (inner => inner()))(work);
                Volatile.Write(ref saved, true);
            });
        };
        return () => (Volatile.Read(ref saves), Volatile.Read(ref saved), thread);
    }

    internal static FieldInfo AppDatabaseField =>
        typeof(LoggingManager).GetField("_loggingContext", BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <summary>The session rows in the database of <see cref="LoggingManager.Instance"/>.</summary>
    private static int SessionRows()
    {
        var contexts = (IDbContextFactory<LoggingContext>)AppDatabaseField.GetValue(LoggingManager.Instance)!;
        using var context = contexts.CreateDbContext();
        return context.Sessions.Count();
    }

    /// <summary>
    /// #897: REC during a live preview saved its session row on the UI thread. The first row in a
    /// process held the window for approximately 70 ms on the bench board. The row is now saved on
    /// another thread, as REC from idle saves it, and the session opens only when the row exists.
    /// </summary>
    [Fact]
    public void Record_during_a_preview_saves_its_session_on_another_thread_before_it_records()
    {
        using var uiThread = _uiThread.MakeCurrent();
        StartAPreview();
        var rowsBefore = SessionRows();
        using var saveEnds = new ManualResetEventSlim(false);
        using var saveEntered = new ManualResetEventSlim(false);
        var save = HoldTheSessionSave(saveEntered, saveEnds);
        var rowSavedWhenRecordingReadTrue = new List<bool>();
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DaqifiViewModel.IsRecording) && _viewModel.IsRecording)
            {
                rowSavedWhenRecordingReadTrue.Add(save().Saved);
            }
        };

        _viewModel.IsRecording = true;

        Assert.True(saveEntered.Wait(HangGuard), "the session row was not saved through RunSessionSave");
        Assert.NotEqual(Environment.CurrentManagedThreadId, save().Thread);
        // The same lock as a start: REC, START and Ctrl/Cmd+L are disabled, and the preview cannot
        // restart for a channel or a rate change (RestartPreview).
        Assert.True(_viewModel.IsStartingRun);
        Assert.False(_viewModel.CanToggleLogging);
        var restarted = false;
        ((IChannelSelectionHost)_viewModel).RestartPreview(() => restarted = true);
        Assert.False(restarted);
        // Nothing records yet, and the preview runs on.
        Assert.False(_viewModel.IsRecording);
        Assert.True(_viewModel.IsPreviewing);
        Assert.False(LoggingManager.Instance.IsRecording);

        // A second REC during the save does nothing.
        _viewModel.IsRecording = true;
        Assert.Equal(1, save().Saves);

        saveEnds.Set();
        _uiThread.PumpUntil(() => !_viewModel.IsStartingRun);

        Assert.True(_viewModel.IsRecording);
        Assert.False(_viewModel.IsPreviewing);
        Assert.True(LoggingManager.Instance.IsRecording);
        Assert.Null(LoggingManager.Instance.SessionStartFailure);
        Assert.True(_viewModel.CanToggleLogging);
        Assert.NotEmpty(rowSavedWhenRecordingReadTrue);
        Assert.All(rowSavedWhenRecordingReadTrue, Assert.True);
        // The session took the row saved on the other thread, and saved no second one.
        Assert.Equal(1, save().Saves);
        Assert.Equal(rowsBefore + 1, SessionRows());
        // The stream was not restarted.
        Assert.Equal(["InitializeStreaming"], _device.Commands);
    }

    /// <summary>
    /// #897: STOP during the save of a REC during a preview. The stop waits for the save, then ends
    /// the run. Nothing is recorded, and the row that was saved is deleted.
    /// </summary>
    [Fact]
    public void A_stop_while_a_rec_during_a_preview_saves_its_row_ends_the_run_and_keeps_no_row()
    {
        using var uiThread = _uiThread.MakeCurrent();
        StartAPreview();
        var rowsBefore = SessionRows();
        using var saveEnds = new ManualResetEventSlim(false);
        using var saveEntered = new ManualResetEventSlim(false);
        HoldTheSessionSave(saveEntered, saveEnds);
        _viewModel.IsRecording = true;
        Assert.True(saveEntered.Wait(HangGuard), "the session row was not saved through RunSessionSave");

        _viewModel.IsLogging = false;

        Assert.True(_viewModel.IsLogging);
        Assert.Equal(0, Count("StopStreaming"));

        saveEnds.Set();
        _uiThread.PumpUntil(() => !_viewModel.IsStartingRun);

        Assert.False(_viewModel.IsLogging);
        Assert.False(_viewModel.IsRecording);
        Assert.False(LoggingManager.Instance.Active);
        Assert.Equal(["InitializeStreaming", "StopStreaming"], _device.Commands);
        Assert.Equal(rowsBefore, SessionRows());
    }

    /// <summary>
    /// #897: a REC during a preview whose row could not be saved on the other thread. The user is
    /// told why, REC goes back to off, and the preview continues.
    /// </summary>
    [Fact]
    public void A_rec_during_a_preview_whose_row_could_not_be_saved_reports_it_and_the_preview_continues()
    {
        using var uiThread = _uiThread.MakeCurrent();
        StartAPreview();
        var directory = Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "rec-preview-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var brokenDatabase = Path.Combine(directory, "DAQiFiDatabase.db");
        // A zero-byte file is an empty SQLite database with no Sessions table (#183).
        File.WriteAllBytes(brokenDatabase, []);
        using var saveEnds = new ManualResetEventSlim(true);
        using var saveEntered = new ManualResetEventSlim(false);
        // Only the save sees the broken database.
        HoldTheSessionSave(saveEntered, saveEnds, work =>
        {
            var appDatabase = AppDatabaseField.GetValue(LoggingManager.Instance);
            AppDatabaseField.SetValue(LoggingManager.Instance, TestDatabase.Contexts(brokenDatabase));
            try { work(); }
            finally { AppDatabaseField.SetValue(LoggingManager.Instance, appDatabase); }
        });
        var noticesBefore = _viewModel.NotificationList.Count;

        try
        {
            _viewModel.IsRecording = true;
            _uiThread.PumpUntil(() => saveEntered.IsSet && !_viewModel.IsStartingRun);

            Assert.NotNull(LoggingManager.Instance.SessionStartFailure);
            Assert.Contains(_viewModel.NotificationList.Skip(noticesBefore),
                n => n.Message == LoggingManager.Instance.SessionStartFailure);
            Assert.False(_viewModel.IsRecording);
            Assert.True(_viewModel.IsPreviewing);
            Assert.True(LoggingManager.Instance.Active);
            Assert.False(LoggingManager.Instance.IsRecording);
            Assert.True(_viewModel.CanToggleLogging);
            Assert.Equal(["InitializeStreaming"], _device.Commands);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    /// <summary>
    /// Review of #914: DELETE ALL is confirmed while a REC during a preview saves its session row.
    /// The purge must not run, because the recording would then record into a deleted session.
    /// </summary>
    /// <remarks>
    /// The Logged Data list runs over the real shell as its host, as in the app. Its purge stops at
    /// its first step, the factory resolver, which counts the call: no file is touched.
    /// </remarks>
    [Fact]
    public void Delete_all_confirmed_while_a_rec_during_a_preview_saves_its_row_deletes_nothing()
    {
        using var uiThread = _uiThread.MakeCurrent();
        StartAPreview();
        ILoggingSessionListHost host = _viewModel.LoggedData;
        var purges = 0;
        var list = new LoggingSessionListViewModel(
            host,
            () =>
            {
                purges++;
                throw new InvalidOperationException("test: the purge stops here");
            },
            Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "rec-delete-all", "DAQiFiDatabase.db"),
            new RecordingAppLogger());
        // DELETE ALL asks only when the list has a session.
        var placeholder = new LoggingSession { ID = int.MaxValue, Name = "placeholder" };
        _viewModel.LoggedData.LoggingSessions.Add(placeholder);
        try
        {
            var rowsBefore = SessionRows();
            var deleteAll = list.DeleteAllSessionsAsync();
            Assert.True(_viewModel.ConfirmOverlay.IsOpen);

            using var saveEnds = new ManualResetEventSlim(false);
            using var saveEntered = new ManualResetEventSlim(false);
            HoldTheSessionSave(saveEntered, saveEnds);
            _viewModel.IsRecording = true;
            Assert.True(saveEntered.Wait(HangGuard), "the session row was not saved through RunSessionSave");
            // DELETE ALL sees the start as logging, so it says why it refuses.
            Assert.True(host.IsLoggingActive);

            _viewModel.ConfirmOverlay.AffirmativeCommand.Execute(null);
            _uiThread.PumpUntil(() => deleteAll.IsCompleted);
            Assert.Equal(0, purges);

            saveEnds.Set();
            _uiThread.PumpUntil(() => !_viewModel.IsStartingRun);

            Assert.True(_viewModel.IsRecording);
            Assert.Equal(rowsBefore + 1, SessionRows());
            using var context = ((IDbContextFactory<LoggingContext>)AppDatabaseField.GetValue(LoggingManager.Instance)!).CreateDbContext();
            Assert.Contains(context.Sessions, row => row.ID == LoggingManager.Instance.Session.ID);
        }
        finally
        {
            _viewModel.LoggedData.LoggingSessions.Remove(placeholder);
        }
    }

    /// <summary>
    /// Review of #914: REC during a preview while DELETE ALL already replaces the database. No
    /// recording starts and no row is saved, and the user is told to wait. REC works again after
    /// the purge.
    /// </summary>
    [Fact]
    public void A_rec_during_a_preview_does_not_start_while_delete_all_runs()
    {
        using var uiThread = _uiThread.MakeCurrent();
        StartAPreview();
        ILoggingSessionListHost host = _viewModel.LoggedData;
        using var saveEnds = new ManualResetEventSlim(true);
        using var saveEntered = new ManualResetEventSlim(false);
        var save = HoldTheSessionSave(saveEntered, saveEnds);

        using (var purge = host.SessionStore.TryBeginPurge())
        {
            Assert.NotNull(purge);

            _viewModel.IsRecording = true;

            Assert.Equal(0, save().Saves);
            Assert.False(_viewModel.IsStartingRun);
            Assert.False(_viewModel.IsRecording);
            Assert.True(_viewModel.IsPreviewing);
            Assert.False(LoggingManager.Instance.IsRecording);
            Assert.Contains(_viewModel.NotificationList, n => n.Message == LoggingRun.RecordingWaitsForDeleteAllMessage);
        }

        _viewModel.IsRecording = true;
        _uiThread.PumpUntil(() => save().Saved && !_viewModel.IsStartingRun);

        Assert.True(_viewModel.IsRecording);
        Assert.True(LoggingManager.Instance.IsRecording);
        // The late save of a sample count needs the gate that DELETE ALL claims (#1676).
        Assert.Same(host.SessionStore, LoggingManager.Instance.SessionStore);
    }

    /// <summary>Review of #914: the same for REC from idle, which saves its row the same way (#882).</summary>
    [Fact]
    public void A_rec_from_idle_does_not_start_while_delete_all_runs()
    {
        using var uiThread = _uiThread.MakeCurrent();
        ILoggingSessionListHost host = _viewModel.LoggedData;
        var saves = 0;
        _viewModel.Run.RunSessionSave = work =>
        {
            saves++;
            return Task.Run(work);
        };

        using (var purge = host.SessionStore.TryBeginPurge())
        {
            Assert.NotNull(purge);

            _viewModel.IsRecording = true;

            Assert.Equal(0, saves);
            Assert.False(_viewModel.IsStartingRun);
            Assert.False(_viewModel.IsLogging);
            Assert.False(LoggingManager.Instance.Active);
            Assert.Empty(_device.Commands);
            Assert.Contains(_viewModel.NotificationList, n => n.Message == LoggingRun.RecordingWaitsForDeleteAllMessage);
        }
    }

    /// <summary>
    /// Review of #1231 (issue #1218): a quit while a REC during a preview saves its session row. The
    /// run reads as a preview until the save ends, so the quit must ask again after it waited for
    /// the start, and Cancel must keep the recording and the device.
    /// </summary>
    [Fact]
    public async Task A_quit_while_a_rec_during_a_preview_saves_its_row_asks_and_cancel_keeps_the_recording()
    {
        using var uiThread = _uiThread.MakeCurrent();
        StartAPreview();
        _viewModel.QuitSessionSave = () => Task.CompletedTask;
        using var saveEnds = new ManualResetEventSlim(false);
        using var saveEntered = new ManualResetEventSlim(false);
        HoldTheSessionSave(saveEntered, saveEnds);
        _viewModel.IsRecording = true;
        Assert.True(saveEntered.Wait(HangGuard), "the session row was not saved through RunSessionSave");
        Assert.True(_viewModel.IsStartingRun);
        Assert.False(_viewModel.IsRecording);

        var questions = new List<string>();
        var quit = _viewModel.PrepareToQuitAsync(question =>
        {
            questions.Add(question);
            return Task.FromResult(false);
        });
        Assert.False(quit.IsCompleted);
        Assert.Empty(questions);

        saveEnds.Set();
        _uiThread.PumpUntil(() => quit.IsCompleted);

        // Already complete: the await does not leave the hand-pumped thread.
        Assert.False(await quit);
        Assert.Equal(["A recording is in progress. Stop the recording and quit?"], questions);
        Assert.True(_viewModel.IsRecording);
        Assert.True(LoggingManager.Instance.IsRecording);
        Assert.DoesNotContain("StopStreaming", _device.Commands);
        Assert.Null(_device.CommandsBeforeDisconnect);
        // Cancel gives the controls back.
        Assert.True(_viewModel.CanToggleLogging);
    }

    /// <summary>
    /// Review of #1231 (issue #1218): after Stop and Quit, the quit waits for the session save
    /// with the window open. START, REC and Ctrl/Cmd+L must not start a new run then, because the
    /// quit would close the window over it without a question or a save.
    /// </summary>
    [Fact]
    public async Task No_run_can_start_while_a_quit_waits_for_the_last_save()
    {
        using var uiThread = _uiThread.MakeCurrent();
        _readEnds.Set();
        _viewModel.ActiveInputChannels.Add(new AnalogChannel(_device, new CoreAnalogChannel(0)));
        _viewModel.IsRecording = true;
        _uiThread.PumpUntil(() => !_viewModel.IsStartingRun);
        Assert.True(_viewModel.IsRecording);

        var save = new TaskCompletionSource();
        _viewModel.QuitSessionSave = () => save.Task;
        var quit = _viewModel.PrepareToQuitAsync(_ => Task.FromResult(true));
        Assert.False(quit.IsCompleted);
        Assert.False(_viewModel.IsLogging);
        Assert.False(_viewModel.CanToggleLogging);
        Assert.False(_viewModel.CanToggleRecording);
        _device.Commands.Clear();

        _viewModel.ToggleStreamCommand.Execute(null);
        _viewModel.StartLiveViewCommand.Execute(null);
        _viewModel.IsRecording = true;
        _viewModel.IsLogging = true;
        _uiThread.PumpUntil(() => !_viewModel.IsStartingRun);

        Assert.False(_viewModel.IsLogging);
        Assert.False(LoggingManager.Instance.Active);
        Assert.Empty(_device.Commands);

        save.SetResult();
        _uiThread.PumpUntil(() => quit.IsCompleted);
        Assert.True(await quit);
        Assert.NotNull(_device.CommandsBeforeDisconnect);
    }

    /// <summary>
    /// The test thread as a UI thread: continuations posted to it wait in a queue until the test
    /// pumps them, as Avalonia's dispatcher runs them in the app.
    /// </summary>
    private sealed class HandPumpedContext : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _posts = new();

        public override void Post(SendOrPostCallback d, object? state) => _posts.Add((d, state));

        /// <summary>Makes this the current thread's context until the result is disposed.</summary>
        public IDisposable MakeCurrent()
        {
            var previous = Current;
            SetSynchronizationContext(this);
            return new Restore(previous);
        }

        private sealed class Restore(SynchronizationContext? previous) : IDisposable
        {
            public void Dispose() => SetSynchronizationContext(previous);
        }

        public void PumpUntil(Func<bool> done)
        {
            var deadline = DateTime.UtcNow + HangGuard;
            while (!done())
            {
                if (_posts.TryTake(out var post, TimeSpan.FromMilliseconds(20)))
                {
                    post.Callback(post.State);
                }
                else if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException("the start never came back to the UI thread");
                }
            }
        }
    }
}

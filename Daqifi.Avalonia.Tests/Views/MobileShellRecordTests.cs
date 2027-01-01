using System.Reflection;
using Avalonia.Platform.Storage;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.DiskSpace;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Capabilities;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.DiskSpace;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #597: the phone could stream but not record, while APP LOGS said that streamed sessions
/// appear there. The shell now has a Record switch for the next stream, and REC on the plot starts
/// and ends a recording during a stream (#1144). These tests drive the shell's real stream commands against the app's device wrapper
/// over a real Core device; only the recorder is replaced, because the real one writes to the
/// database of <c>LoggingManager.Instance</c>.
/// </summary>
/// <remarks>
/// In the <c>ConnectionManager</c> singleton collection because the shell's adopt step registers
/// the device with <c>ConnectionManager.Instance</c>.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MobileShellRecordTests : IDisposable
{
    private const int AnalogPorts = 16;
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);

    private readonly CapturingTransport _transport = new();
    private readonly CoreStreamingDevice _core;
    private readonly ShellTestDevice _device;
    private readonly MobileShellViewModel _shell = new();
    private readonly FakeRecorder _recorder;
    private readonly SerialTestUi _ui = new();
    private readonly FakeDiskSpaceMonitor _storage = new();

    /// <summary>A rate pick is remembered (#770); here, not in the shared settings file.</summary>
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "mobile-record-" + Guid.NewGuid().ToString("N"));

    public MobileShellRecordTests()
    {
        _core = new TestCoreDevice("core", _transport, NullLogger.Instance);
        _core.Connect();
        _core.PopulateChannelsFromStatus(new DaqifiOutMessage
        {
            AnalogInPortNum = AnalogPorts,
            AnalogInRes = 65535
        });

        _device = new ShellTestDevice("Record test device");
        _device.Metadata = _device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 } };
        _device.AttachCore(_core);
        _device.SyncFromCore(_core);

        _recorder = new FakeRecorder(_transport);
        _shell.Recorder = _recorder;
        _shell.CreateStorageMonitor = () => _storage;
        // No dispatcher runs in this project; the outcome banner is posted through this seam.
        _shell.PostToUiThread = action => action();
        _shell.StreamingFrequencyMemory = new DaqifiSettings(Path.Combine(_directory, "DAQifiConfiguration.xml"));
        _device.AdoptInto(_shell);
        Assert.True(_shell.IsConnected);
    }

    public void Dispose()
    {
        _shell.Dispose();
        _transport.CloseStream();
        _core.Dispose();
        _transport.Dispose();
        _ui.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    [Fact]
    public void Without_the_switch_a_stream_is_not_recorded()
    {
        Assert.Equal("Start streaming", _shell.StreamButtonText);
        Assert.False(_shell.ShowRecordStyle);

        StartStream();

        Assert.False(_shell.IsRecording);
        Assert.Equal(0, _recorder.Starts);
        Assert.Equal("Stop streaming", _shell.StreamButtonText);

        _shell.StreamToggleCommand.Execute(null);
        Assert.Equal(0, _recorder.Stops);
        Assert.False(_shell.HasRecordingOutcome);
    }

    [Fact]
    public void The_switch_makes_the_button_say_that_the_tap_records()
    {
        _shell.RecordStream = true;

        Assert.Equal("Start recording", _shell.StreamButtonText);
        Assert.True(_shell.ShowRecordStyle);
    }

    [Fact]
    public void A_recording_opens_before_the_device_streams_and_covers_every_streamed_channel()
    {
        _shell.RecordStream = true;

        StartStream();

        Assert.True(_shell.IsRecording);
        Assert.Equal(1, _recorder.Starts);
        Assert.False(
            _recorder.DeviceWasStreamingAtStart,
            "The session opened after the device was told to stream, so the first samples were not recorded.");
        Assert.Equal(AnalogPorts, _recorder.Channels.Count);
        Assert.All(_recorder.Channels, channel => Assert.True(channel.IsActive));
        Assert.Equal("Stop recording", _shell.StreamButtonText);
        Assert.True(_shell.ShowRecordStyle);
        Assert.True(_shell.IsWaitingForFirstSample);
        Assert.False(_shell.ShowRecordingIndicator);
        Assert.Equal("Waiting for the first sample…", _shell.Status);
        var waiting = _shell.BackgroundActivity;
        Assert.Equal("Waiting for the first sample…", waiting.Title);
        Assert.DoesNotContain("saved", waiting.Text, StringComparison.Ordinal);
        Assert.Equal("Stop recording", waiting.StopLabel);
        Assert.True(waiting.IsRunning);

        PublishFirstSample();
        Assert.True(_shell.ShowRecordingIndicator);
        Assert.False(_shell.IsWaitingForFirstSample);
        Assert.Equal(waiting.RunId, _shell.BackgroundActivity.RunId);
        Assert.StartsWith("Recording from ", _shell.BackgroundActivity.Title, StringComparison.Ordinal);
        Assert.StartsWith("Recording 16 channels @", _shell.Status, StringComparison.Ordinal);
    }

    /// <summary>
    /// #980: the device start can lower the rate the session row was saved with, so the recording
    /// stores the rate again once the device was told to stream. A stream that records nothing
    /// stores nothing.
    /// </summary>
    [Fact]
    public void A_recording_stores_the_rate_after_the_device_started()
    {
        StartStream();
        _shell.StreamToggleCommand.Execute(null);
        Assert.Empty(_recorder.RecordedRates);

        _shell.RecordStream = true;
        StartStream();

        var (rate, deviceWasStreaming) = Assert.Single(_recorder.RecordedRates);
        Assert.True(deviceWasStreaming, "The rate was stored before the device started, so a lowered rate was missed.");
        Assert.Equal(_device.StreamingFrequency, rate);
    }

    /// <summary>
    /// #980: a start that lowers the rate the user set says so beside the rate picker, where the
    /// picker shows the rate asked for. Not in the status: a landscape stream hides the status
    /// (review of PR #1010). The notice takes the place of the "Stop recording" hint, so the rate
    /// row does not grow on a short landscape screen. The device states the cap, and the real start
    /// lowers the rate to it.
    /// </summary>
    [Fact]
    public void A_start_at_a_lowered_rate_says_so_beside_the_rate_picker()
    {
        _shell.RecordStream = true;
        _shell.SampleRate = 1000;
        _core.UpdateMetadataForTest(metadata => metadata.WithCapabilityDocumentForTest(new CapabilityDocument
        {
            SchemaVersion = 2,
            Streaming = new CapabilityStreaming { MaximumSampleRateHz = 1000, CurrentMaximumSampleRateHz = 500 }
        }));

        StartStream();

        Assert.Equal("Limited to 500 Hz by these channels.", _shell.RateNotice);
        PublishFirstSample();
        Assert.Equal("Recording 16 channels @ 500 Hz", _shell.Status);
        Assert.False(_shell.ShowStopToChangeRateHint);
    }

    /// <summary>A start at the rate the user set shows no notice, and clears one a start left.</summary>
    [Fact]
    public void A_start_at_the_rate_set_shows_no_notice()
    {
        _shell.RecordStream = true;
        _shell.SampleRate = 1000;
        _shell.RateNotice = "Limited to 500 Hz by these channels.";

        StartStream();

        Assert.Equal("", _shell.RateNotice);
        PublishFirstSample();
        Assert.Equal("Recording 16 channels @ 1000 Hz", _shell.Status);
        Assert.True(_shell.ShowStopToChangeRateHint);
    }

    /// <summary>
    /// PR #609 review: "saved" must wait for the samples to be committed to SQLite, because APP LOGS
    /// lists only committed sessions. Until the recorder confirms, the banner says "saving".
    /// </summary>
    [Fact]
    public async Task Stop_says_saving_until_the_samples_are_committed_then_names_the_session()
    {
        _shell.RecordStream = true;
        StartStream();

        _shell.StreamToggleCommand.Execute(null);

        Assert.False(_shell.IsStreaming);
        Assert.False(_shell.IsRecording);
        Assert.Equal(1, _recorder.Stops);
        Assert.True(_shell.IsSavingRecording);
        Assert.False(_shell.RecordingSaved);
        Assert.False(_shell.ShowRecordingWarning);
        Assert.Equal("Saving the recording…", _shell.RecordingOutcome);

        _recorder.Complete(new RecordingResult("Session_7", 1_600, null));
        await _shell.RecordingSaveTask.WaitAsync(SendTimeout);

        Assert.False(_shell.IsSavingRecording);
        Assert.True(_shell.RecordingSaved);
        Assert.Equal(
            $"Session_7 saved: {1_600:N0} samples. To see it, open Logged Data, IN THIS APP.",
            _shell.RecordingOutcome);
    }

    /// <summary>
    /// #984: the saved banner stayed above the empty plot card after a disconnect, until the next
    /// stream. Its close button removes it.
    /// </summary>
    [Fact]
    public async Task The_close_button_removes_the_saved_banner()
    {
        _shell.RecordStream = true;
        StartStream();
        _shell.StreamToggleCommand.Execute(null);
        _recorder.Complete(new RecordingResult("Session_7", 1_600, null));
        await _shell.RecordingSaveTask.WaitAsync(SendTimeout);
        Assert.True(_shell.HasRecordingOutcome, "Arrangement: the recording must show its banner.");

        _shell.DismissRecordingOutcomeCommand.Execute(null);

        Assert.False(_shell.HasRecordingOutcome);
        Assert.Equal("", _shell.RecordingOutcome);
    }

    /// <summary>
    /// #1015: a swipe in Recents destroys the activity, and the detach disposes the shell while it
    /// records. The next open has a new shell. It must say that the recording stopped, "saving"
    /// until the old shell has its result, and then where the session is.
    /// </summary>
    [Fact]
    public async Task The_next_shell_says_that_closing_the_app_stopped_the_recording()
    {
        _shell.RecordStream = true;
        StartStream();
        _shell.Dispose();
        Assert.True(_transport.WaitForSentText("SYSTem:StopStreamData", SendTimeout), "Arrangement: the dispose did not stop the stream.");
        using var next = new MobileShellViewModel { PostToUiThread = action => action() };

        var shown = next.ShowWhyTheRecordingStoppedAsync(_shell);

        Assert.True(next.IsSavingRecording);
        Assert.Equal($"{RecordingResultNotice.AppClosedRecordingPrefix} Saving the recording…", next.RecordingOutcome);

        _recorder.Complete(new RecordingResult("Session_32", 364_000, null));
        await shown.WaitAsync(SendTimeout);

        Assert.False(next.IsSavingRecording);
        Assert.True(next.RecordingSaved);
        Assert.False(next.ShowRecordingSuccess, "The user did not stop this recording (#1283).");
        Assert.Equal(
            $"{RecordingResultNotice.AppClosedRecordingPrefix} Session_32 saved: {364_000:N0} samples. To see it, open Logged Data, IN THIS APP.",
            next.RecordingOutcome);
    }

    /// <summary>A stream that did not record, or no stream, leaves nothing to report.</summary>
    [Fact]
    public async Task The_next_shell_says_nothing_when_no_recording_was_running()
    {
        StartStream();
        _shell.Dispose();
        using var next = new MobileShellViewModel { PostToUiThread = action => action() };

        await next.ShowWhyTheRecordingStoppedAsync(_shell).WaitAsync(SendTimeout);

        Assert.False(next.HasRecordingOutcome);
        Assert.False(next.IsSavingRecording);
    }

    /// <summary>
    /// #1181: the process ended during the last recording. The banner says so in its amber state, and
    /// its tap opens Logged Data. It does not take the banner of a stream that started before it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_recording_that_a_crash_cut_shows_on_the_next_start(bool streamStarted)
    {
        if (streamStarted) { StartStream(); }

        _shell.ShowCutRecording("The recording stopped when the app closed.");

        Assert.Equal(streamStarted ? "" : "The recording stopped when the app closed.", _shell.RecordingOutcome);
        Assert.Equal(!streamStarted, _shell.RecordingSaved);
        Assert.False(_shell.ShowRecordingSuccess);
    }

    [Fact]
    public async Task A_recording_that_kept_no_samples_says_so()
    {
        _shell.RecordStream = true;
        StartStream();

        _shell.StreamToggleCommand.Execute(null);
        _recorder.Complete(new RecordingResult("Session_7", 0, null));
        await _shell.RecordingSaveTask.WaitAsync(SendTimeout);

        Assert.False(_shell.RecordingSaved);
        Assert.True(_shell.ShowRecordingWarning);
        Assert.Equal("No samples arrived, so no session was saved.", _shell.RecordingOutcome);
    }

    [Fact]
    public async Task A_save_that_cannot_be_confirmed_is_never_reported_as_saved()
    {
        _shell.RecordStream = true;
        StartStream();

        _shell.StreamToggleCommand.Execute(null);
        _recorder.Complete(new RecordingResult("Session_7", 0, "the samples are not written to the database yet"));
        await _shell.RecordingSaveTask.WaitAsync(SendTimeout);

        Assert.False(_shell.RecordingSaved);
        Assert.True(_shell.ShowRecordingWarning);
        Assert.StartsWith("The recording could not be confirmed as saved", _shell.RecordingOutcome, StringComparison.Ordinal);
    }

    /// <summary>
    /// Issue #1177: a recording stop that threw put the exception's own text in the banner. The
    /// banner says it in plain words, with the next step, and the log keeps the exception.
    /// </summary>
    [Fact]
    public async Task A_save_that_throws_says_so_in_plain_words_with_a_next_step()
    {
        _shell.RecordStream = true;
        StartStream();

        _shell.StreamToggleCommand.Execute(null);
        _recorder.Fail(new InvalidOperationException("internal text"));
        await _shell.RecordingSaveTask.WaitAsync(SendTimeout);

        Assert.False(_shell.RecordingSaved);
        Assert.True(_shell.ShowRecordingWarning);
        Assert.Equal(
            "The recording could not be confirmed as saved: an unexpected error occurred. " +
            "To check it, open Logged Data, IN THIS APP.",
            _shell.RecordingOutcome);
    }

    [Fact]
    public async Task A_late_confirmation_does_not_overwrite_the_next_stream()
    {
        _shell.RecordStream = true;
        StartStream();
        _shell.StreamToggleCommand.Execute(null);   // the save is still being confirmed

        _shell.RecordStream = false;
        StartStream();
        _recorder.Complete(new RecordingResult("Session_7", 1_600, null));
        await _shell.RecordingSaveTask.WaitAsync(SendTimeout);

        Assert.False(_shell.HasRecordingOutcome);
        Assert.False(_shell.IsSavingRecording);
    }

    /// <summary>
    /// Issue #780: the device announces no change when a stream stops, so the shell does. The
    /// Storage pane forwards it to DEVICE LOGS, which lists again a card it could not read while
    /// the stream ran. Raised once per stop, not on the start.
    /// </summary>
    [Fact]
    public void Stopping_a_stream_raises_StreamingStopped_once()
    {
        var stops = 0;
        Action count = () => stops++;
        MobileShellViewModel.StreamingStopped += count;
        try
        {
            StartStream();
            Assert.Equal(0, stops);

            _shell.StreamToggleCommand.Execute(null);

            Assert.False(_shell.IsStreaming);
            Assert.Equal(1, stops);
        }
        finally
        {
            MobileShellViewModel.StreamingStopped -= count;
        }
    }

    /// <summary>
    /// Review of PR #609: the user stops a recording and opens Logged Data while the banner says
    /// "Saving the recording…". That visit reads its APP LOGS snapshot before the writer commits, so
    /// the list did not show the recording until a manual Refresh or another visit. When the save is
    /// confirmed the list must re-read in place, and a session viewer that the user opened meanwhile
    /// must stay open. Wired here exactly as <c>StorageMobileView</c> wires it.
    /// </summary>
    [Fact]
    public async Task APP_LOGS_opened_before_the_commit_shows_the_recording_once_it_is_saved()
    {
        var database = new CommittedSessions(new LoggingSession(6, "Session_6"));
        var appLogs = await OpenAppLogsAsync(database);
        Action refresh = appLogs.RefreshSessions;
        RecordingResultNotice.RecordingCommitted += refresh;
        try
        {
            _shell.RecordStream = true;
            StartStream();
            _shell.StreamToggleCommand.Execute(null);
            Assert.True(_shell.IsSavingRecording, "Arrangement: the save must still be pending.");
            // As in the app, the shell raises the commit on the UI thread.
            _shell.PostToUiThread = _ui.Post;

            // The user enters APP LOGS before the writer commits: the visit's snapshot omits it.
            await _ui.RunAsync(() => appLogs.ReloadCommand.ExecuteAsync(null));
            Assert.Equal(["Session_6"], await ListedAsync(appLogs));
            // ...and opens the older session's viewer while the save is still pending.
            await _ui.Run(() => appLogs.IsViewerOpen = true);

            database.Commit(new LoggingSession(7, "Session_7"));
            _recorder.Complete(new RecordingResult("Session_7", 1_600, null));
            await _shell.RecordingSaveTask.WaitAsync(SendTimeout);

            await WaitUntilListedAsync(appLogs, "Session_7");
            Assert.True(
                await _ui.Get(() => appLogs.IsViewerOpen),
                "The refresh closed the session viewer the user had open.");
        }
        finally
        {
            RecordingResultNotice.RecordingCommitted -= refresh;
        }
    }

    /// <summary>
    /// The same review, at its narrowest: the commit lands while the visit's own load is still
    /// running, and that load read its snapshot before the commit. The refresh must not be dropped
    /// because the list is busy; it runs once the load ends.
    /// </summary>
    [Fact]
    public async Task A_commit_during_the_visits_load_still_reaches_the_list()
    {
        var database = new CommittedSessions();
        var appLogs = await OpenAppLogsAsync(database);
        Action refresh = appLogs.RefreshSessions;
        RecordingResultNotice.RecordingCommitted += refresh;
        try
        {
            _shell.RecordStream = true;
            StartStream();
            _shell.StreamToggleCommand.Execute(null);
            _shell.PostToUiThread = _ui.Post;

            // The visit's load reads the pre-commit snapshot, then is held until after the commit.
            using var release = new SemaphoreSlim(0);
            database.HoldNextRead(release);
            var visit = await _ui.Get(() => appLogs.ReloadCommand.ExecuteAsync(null));
            Assert.True(database.WaitForHeldRead(SendTimeout), "Arrangement: the visit's load never ran.");

            database.Commit(new LoggingSession(7, "Session_7"));
            _recorder.Complete(new RecordingResult("Session_7", 1_600, null));
            await _shell.RecordingSaveTask.WaitAsync(SendTimeout);

            release.Release();
            await visit.WaitAsync(SendTimeout);
            await WaitUntilListedAsync(appLogs, "Session_7");
        }
        finally
        {
            RecordingResultNotice.RecordingCommitted -= refresh;
        }
    }

    /// <summary>
    /// The production half of the wiring the two tests above make by hand. Read off the source:
    /// <c>StorageMobileView</c> builds a view model over the real database, which this project
    /// cannot construct. It must re-read in place (<c>RefreshSessions</c>), not through
    /// <c>Refresh()</c>, which closes an open session viewer.
    /// </summary>
    [Fact]
    public void The_Storage_pane_re_reads_APP_LOGS_when_a_recording_is_committed()
    {
        var host = BindingFacts.CodeOnly(BindingFacts.Source("Daqifi.Avalonia/Views/Mobile/StorageMobileView.axaml.cs"));

        Assert.Contains("RecordingResultNotice.RecordingCommitted += OnRecordingCommitted;", host, StringComparison.Ordinal);
        Assert.Contains("RecordingResultNotice.RecordingCommitted -= OnRecordingCommitted;", host, StringComparison.Ordinal);
        Assert.Contains("vm.RefreshSessions();", host, StringComparison.Ordinal);
    }

    /// <summary>
    /// Review of PR #609: a recording can commit while the APP LOGS export picker is open. The
    /// refresh is queued and runs just after the export writes its result. It used to clear the
    /// status line on success, so the user saw no export error at all. Here the export really
    /// fails: the listed row has no samples in memory and this project has no database, so the
    /// real exporter returns false.
    /// </summary>
    [Fact]
    public async Task A_commit_during_a_failed_export_keeps_the_export_error()
    {
        var database = new CommittedSessions(new LoggingSession(6, "Session_6"));
        var appLogs = await OpenAppLogsAsync(database);
        var directory = Directory.CreateTempSubdirectory("daqifi-applogs-export-");
        try
        {
            var picker = new TaskCompletionSource<IStorageFile?>(TaskCreationOptions.RunContinuationsAsynchronously);
            await _ui.Run(() => appLogs.SaveFileResolver = _ => picker.Task);

            var export = await _ui.Get(() => appLogs.ExportSessionCommand.ExecuteAsync(appLogs.Sessions[0]));
            Assert.True(await _ui.Get(() => appLogs.IsBusy), "Arrangement: the export must hold the list busy.");
            database.Commit(new LoggingSession(7, "Session_7"));
            await _ui.Run(appLogs.RefreshSessions);

            var destination = Path.Combine(directory.FullName, "Session_6.csv");
            File.WriteAllText(destination, string.Empty); // what the Android and iOS pickers leave
            picker.SetResult(LocalStorageFile.Create(destination));
            await export.WaitAsync(SendTimeout);
            await WaitUntilListedAsync(appLogs, "Session_7");

            Assert.Equal("Couldn't export to Session_6.csv. Nothing was saved. Pick a different folder, or free some storage, and try again.",
                await _ui.Get(() => appLogs.StatusMessage));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// The same review, for a successful export: the queued refresh must not erase its
    /// confirmation. The row carries one sample in memory, so the real exporter writes the CSV.
    /// </summary>
    [Fact]
    public async Task A_commit_during_a_successful_export_keeps_the_confirmation()
    {
        var database = new CommittedSessions(SessionWithOneSample(6, "Session_6"));
        var appLogs = await OpenAppLogsAsync(database);
        var directory = Directory.CreateTempSubdirectory("daqifi-applogs-export-");
        try
        {
            var picker = new TaskCompletionSource<IStorageFile?>(TaskCreationOptions.RunContinuationsAsynchronously);
            await _ui.Run(() => appLogs.SaveFileResolver = _ => picker.Task);
            var destination = Path.Combine(directory.FullName, "Session_6.csv");
            File.WriteAllText(destination, string.Empty); // what the Android and iOS pickers leave

            var export = await _ui.Get(() => appLogs.ExportSessionCommand.ExecuteAsync(appLogs.Sessions[0]));
            Assert.True(await _ui.Get(() => appLogs.IsBusy), "Arrangement: the export must hold the list busy.");
            database.Commit(new LoggingSession(7, "Session_7"));
            await _ui.Run(appLogs.RefreshSessions);

            picker.SetResult(LocalStorageFile.Create(destination));
            await export.WaitAsync(SendTimeout);
            await WaitUntilListedAsync(appLogs, "Session_7");

            Assert.True(new FileInfo(destination) is { Exists: true, Length: > 0 }, "Arrangement: the export wrote no CSV.");
            Assert.Equal("Exported 1 session to Session_6.csv.", await _ui.Get(() => appLogs.StatusMessage));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// #984: the busy overlay said "Exporting…", and the status line behind its scrim said it too.
    /// The overlay has its own text now, and the status line keeps only a result.
    /// </summary>
    [Fact]
    public async Task An_export_says_Exporting_once_and_a_cancel_leaves_no_text()
    {
        var database = new CommittedSessions(new LoggingSession(6, "Session_6"));
        var appLogs = await OpenAppLogsAsync(database);
        await _ui.Run(() => appLogs.StatusMessage = "Session deleted.");
        var picker = new TaskCompletionSource<IStorageFile?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await _ui.Run(() => appLogs.SaveFileResolver = _ => picker.Task);

        var export = await _ui.Get(() => appLogs.ExportSessionCommand.ExecuteAsync(appLogs.Sessions[0]));

        Assert.True(await _ui.Get(() => appLogs.IsBusy), "Arrangement: the export must hold the list busy.");
        Assert.Equal("Exporting…", await _ui.Get(() => appLogs.BusyMessage));
        Assert.Equal("", await _ui.Get(() => appLogs.StatusMessage));

        picker.SetResult(null);
        await export.WaitAsync(SendTimeout);

        Assert.False(await _ui.Get(() => appLogs.IsBusy));
        Assert.Equal("", await _ui.Get(() => appLogs.BusyMessage));
        Assert.Equal("", await _ui.Get(() => appLogs.StatusMessage));
    }

    /// <summary>
    /// The same review, for a failed delete. <c>DeleteSession</c> itself is out of reach here (it
    /// works on the app's own <c>LoggingManager.Instance</c>, not on this list), so the
    /// test plays its part: it holds the list busy while the delete runs, writes the line its
    /// catch writes, then releases the list.
    /// </summary>
    [Fact]
    public async Task A_commit_during_a_failed_delete_keeps_the_delete_error()
    {
        const string deleteFailed = "Couldn't delete that session. Tap Refresh and try again.";
        var database = new CommittedSessions(new LoggingSession(6, "Session_6"));
        var appLogs = await OpenAppLogsAsync(database);

        await _ui.Run(() =>
        {
            appLogs.IsBusy = true;
            database.Commit(new LoggingSession(7, "Session_7"));
            appLogs.RefreshSessions();
            Assert.DoesNotContain(appLogs.Sessions, s => s.Name == "Session_7");
            appLogs.StatusMessage = deleteFailed;
            appLogs.IsBusy = false;
        });

        await WaitUntilListedAsync(appLogs, "Session_7");
        Assert.Equal(deleteFailed, await _ui.Get(() => appLogs.StatusMessage));
    }

    /// <summary>
    /// The other half of that review: the refresh keeps an operation result, but it still clears
    /// a load error once a load succeeds, so the list never shows "Couldn't load…" over its rows.
    /// </summary>
    [Fact]
    public async Task A_refresh_that_loads_clears_an_earlier_load_error()
    {
        var database = new CommittedSessions(new LoggingSession(6, "Session_6"));
        var appLogs = await OpenAppLogsAsync(database);

        database.FailNextRead();
        await _ui.RunAsync(() => appLogs.ReloadCommand.ExecuteAsync(null));
        var (failed, message) = await _ui.Get(() => (appLogs.LoadFailed, appLogs.StatusMessage));
        Assert.True(failed, "Arrangement: the visit's load must fail.");
        Assert.NotEqual(string.Empty, message);

        database.Commit(new LoggingSession(7, "Session_7"));
        await _ui.Run(appLogs.RefreshSessions);
        await WaitUntilListedAsync(appLogs, "Session_7");

        (failed, message) = await _ui.Get(() => (appLogs.LoadFailed, appLogs.StatusMessage));
        Assert.False(failed);
        Assert.Equal(string.Empty, message);
    }

    [Fact]
    public void A_recording_that_cannot_start_streams_nothing()
    {
        _shell.RecordStream = true;
        _recorder.StartFailure = "Recording could not start.";

        _shell.StreamToggleCommand.Execute(null);

        Assert.False(_shell.IsStreaming);
        Assert.False(_shell.IsRecording);
        Assert.Equal("Recording could not start. Nothing was streamed.", _shell.Status);
        Assert.DoesNotContain("SYSTem:StartStreamData", _transport.SentText, StringComparison.Ordinal);
        Assert.Equal(0, _recorder.Stops);
    }

    /// <summary>
    /// The lost-connection path (reached from the silent-stream watchdog and from the device's own
    /// IsConnected) closes the recording. Driven straight through <c>HandleConnectionLost</c>, not
    /// by counting watchdog polls: how the watchdog measures silence is #604's business, and this
    /// test must not depend on it.
    /// </summary>
    [Fact]
    public void A_lost_connection_closes_the_recording()
    {
        _shell.RecordStream = true;
        StartStream();

        var lost = typeof(MobileShellViewModel).GetMethod(
            "HandleConnectionLost", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(lost);
        lost.Invoke(_shell, [null]);

        Assert.False(_shell.IsConnected);
        Assert.False(_shell.IsRecording);
        Assert.Equal(1, _recorder.Stops);
        Assert.True(_shell.HasRecordingOutcome, "The user must still see what the recording kept.");
    }

    /// <summary>
    /// #1283: a lost connection during a recording showed the green card of a recording that the
    /// user stopped. The card must say why it stopped, then what is saved, and must be amber. The
    /// text also goes out for the notification: at once, and again with the result.
    /// </summary>
    [Fact]
    public async Task A_recording_that_a_lost_connection_ended_says_so_and_is_not_a_success()
    {
        var reports = new List<(string Text, bool Saving)>();
        void OnEndedEarly(EarlyRecordingEnd end) => reports.Add((end.Text, end.Saving));
        var why = $"Lost connection to {_device.ShortLabel}, so the recording stopped.";
        _shell.RecordStream = true;
        StartStream();
        // The real drop: Core reports it to the device, which reports the end of the stream before
        // the end of the connection (review of PR #1299).
        _core.StateChanged += _device.ForwardCoreStatus;
        BackgroundActivityStatus.RecordingEndedEarly += OnEndedEarly;
        try
        {
            _transport.Disconnect();

            Assert.False(_shell.IsConnected);
            Assert.StartsWith($"Lost connection to {_device.ShortLabel}.", _shell.Status, StringComparison.Ordinal);
            Assert.True(_shell.IsSavingRecording);
            Assert.Equal($"{why} Saving the recording…", _shell.RecordingOutcome);
            Assert.Equal([($"{why} Saving the recording…", true)], reports);

            _recorder.Complete(new RecordingResult("Session 3", 9_536, null));
            await _shell.RecordingSaveTask.WaitAsync(SendTimeout);
        }
        finally { BackgroundActivityStatus.RecordingEndedEarly -= OnEndedEarly; }

        var saved = $"{why} The {9_536:N0} samples up to then are saved in Logged Data as Session 3.";
        Assert.Equal(saved, _shell.RecordingOutcome);
        Assert.Equal((saved, false), reports[^1]);
        Assert.Equal(2, reports.Count);
        Assert.False(_shell.ShowRecordingSuccess);
        Assert.True(_shell.ShowRecordingWarning);
        Assert.True(_shell.RecordingSaved, "A tap on the card must still open the saved session.");
    }

    /// <summary>
    /// A stream that ends while the device stays connected keeps its own reason: the control for the
    /// test above.
    /// </summary>
    [Fact]
    public void A_stream_that_ends_on_a_connected_device_is_not_a_lost_connection()
    {
        _shell.RecordStream = true;
        StartStream();

        _device.IsStreaming = false;
        _device.RaisePropertyChanged(nameof(ShellTestDevice.IsStreaming));

        Assert.True(_shell.IsConnected);
        Assert.StartsWith("The device stopped sending data,", _shell.RecordingOutcome, StringComparison.Ordinal);
    }

    /// <summary>
    /// Review of PR #1299: the save of a recording that ended early can finish after the user starts
    /// a new recording. The app keeps the result in its history, but the alert outside the app must
    /// not say "Recording stopped" then. That holds for a save of an earlier shell too, and for an
    /// alert that waits for its turn on the main thread.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_late_save_is_out_of_date_when_a_new_recording_runs(bool inANewShell)
    {
        var reports = new List<EarlyRecordingEnd>();
        void OnEndedEarly(EarlyRecordingEnd end) => reports.Add(end);
        _shell.RecordStream = true;
        StartStream();
        BackgroundActivityStatus.RecordingEndedEarly += OnEndedEarly;
        try
        {
            Invoke("HandleStreamLost", []);
            Assert.True(Assert.Single(reports).IsLatestRun);
            var save = _shell.RecordingSaveTask;
            var complete = _recorder.HoldLastStop();

            using var next = new MobileShellViewModel { Recorder = _recorder, PostToUiThread = action => action() };
            if (inANewShell)
            {
                next.StreamingFrequencyMemory = _shell.StreamingFrequencyMemory;
                // Both shells listen to this device. The end of the new one closes it on a pool thread, and the
                // earlier shell must not hear of that there, while the test disposes it on this thread.
                _device.UiThread = new TestUiThread { IsThisThread = true };
                _device.AdoptInto(next);
            }
            var shell = inANewShell ? next : _shell;
            shell.RecordStream = true;
            shell.StreamToggleCommand.Execute(null);
            Assert.True(shell.IsRecording, $"Arrangement: no new recording ({shell.Status}).");
            Assert.False(reports[0].IsLatestRun, "An alert that still waits must read that a new run started.");

            complete(new RecordingResult("Session 3", 9_536, null));
            await save.WaitAsync(SendTimeout);

            Assert.Equal(2, reports.Count);
            Assert.Contains("Session 3", reports[1].Text, StringComparison.Ordinal);
            Assert.False(reports[1].IsLatestRun);
            Assert.True(shell.IsRecording);
            Assert.False(shell.HasRecordingOutcome);
        }
        finally { BackgroundActivityStatus.RecordingEndedEarly -= OnEndedEarly; }
    }

    /// <summary>A lost connection with nothing saved keeps the reason in front of the save result.</summary>
    [Fact]
    public async Task A_recording_that_ended_early_with_no_samples_says_both()
    {
        _shell.RecordStream = true;
        StartStream();
        Invoke("HandleStreamLost", []);
        _recorder.Complete(new RecordingResult("Session 3", 0, null));
        await _shell.RecordingSaveTask.WaitAsync(SendTimeout);

        Assert.Equal(
            "The device stopped sending data, so the recording stopped. No samples arrived, so no session was saved.",
            _shell.RecordingOutcome);
        Assert.True(_shell.ShowRecordingWarning);
    }

    /// <summary>
    /// The control for #1283: the user's own Stop, also after a recording that ended early, is a
    /// success, and it sends no alert.
    /// </summary>
    [Fact]
    public async Task A_recording_that_the_user_stopped_is_a_success_with_no_alert()
    {
        var reports = new List<string>();
        void OnEndedEarly(EarlyRecordingEnd end) => reports.Add(end.Text);
        _shell.RecordStream = true;
        _shell.RecordingEndedEarly = true;
        BackgroundActivityStatus.RecordingEndedEarly += OnEndedEarly;
        try
        {
            StartStream();
            Assert.False(_shell.RecordingEndedEarly, "The next recording must not keep the last one's state.");
            _shell.StreamToggleCommand.Execute(null);
            _recorder.Complete(new RecordingResult("Session 3", 9_536, null));
            await _shell.RecordingSaveTask.WaitAsync(SendTimeout);
        }
        finally { BackgroundActivityStatus.RecordingEndedEarly -= OnEndedEarly; }

        Assert.True(_shell.ShowRecordingSuccess);
        Assert.False(_shell.ShowRecordingWarning);
        Assert.StartsWith("Session 3 saved:", _shell.RecordingOutcome, StringComparison.Ordinal);
        Assert.Empty(reports);
    }

    /// <summary>
    /// #1283: after a loss the plot card said "Tap Scan for devices" while the status line said "Tap
    /// Connect". Both give the way back to this device, until the status line says something else.
    /// </summary>
    [Fact]
    public void After_a_lost_connection_the_plot_card_and_the_status_give_one_instruction()
    {
        Assert.NotEqual(MobileShellViewModel.NoDevicePlotDetail, _shell.PlotPlaceholderDetail);

        Invoke("HandleConnectionLost", [null]);

        Assert.Equal($"Lost connection to {_device.ShortLabel}. {_shell.PlotPlaceholderDetail}", _shell.Status);

        _shell.Status = "Enter an IP address.";
        Assert.Equal(MobileShellViewModel.NoDevicePlotDetail, _shell.PlotPlaceholderDetail);
    }

    private void Invoke(string method, object?[] arguments)
    {
        var target = typeof(MobileShellViewModel).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(target);
        target.Invoke(_shell, arguments);
    }

    [Fact]
    public void Leaving_the_screen_closes_the_recording()
    {
        _shell.RecordStream = true;
        StartStream();

        _shell.Dispose();

        Assert.False(_shell.IsRecording);
        Assert.Equal(1, _recorder.Stops);
    }

    [Fact]
    public void The_next_stream_clears_the_last_recording_outcome()
    {
        _shell.RecordStream = true;
        StartStream();
        _shell.StreamToggleCommand.Execute(null);
        Assert.True(_shell.HasRecordingOutcome);

        _shell.RecordStream = false;
        StartStream();

        Assert.False(_shell.HasRecordingOutcome);
    }

    [Theory]
    [InlineData("IsChecked=\"{Binding RecordStream}\"")]
    [InlineData("Classes.record=\"{Binding ShowRecordStyle}\"")]
    [InlineData("Text=\"{Binding StreamButtonText, Converter={x:Static converters:UpperCaseConverter.Instance}}\"")]
    [InlineData("AutomationProperties.Name=\"{Binding StreamButtonText}\"")]
    [InlineData("IsVisible=\"{Binding IsWaitingForFirstSample}\"")]
    [InlineData("Classes.needsInput=\"{Binding ShowChannelSelectionHint}\"")]
    [InlineData("IsVisible=\"{Binding ShowRecordingIndicator}\"")]
    [InlineData("IsVisible=\"{Binding HasRecordingOutcome}\"")]
    [InlineData("Text=\"{Binding RecordingOutcome}\"")]
    [InlineData("Classes.saving=\"{Binding IsSavingRecording}\"")]
    [InlineData("IsVisible=\"{Binding ShowRecordingWarning}\"")]
    [InlineData("IsVisible=\"{Binding ShowRecordingSuccess}\"")]
    [InlineData("Classes.saved=\"{Binding ShowRecordingSuccess}\"")]
    [InlineData("IsVisible=\"{Binding ShowRecordToggle}\"")]
    [InlineData("Command=\"{Binding ToggleRecordingCommand}\"")]
    [InlineData("AutomationProperties.Name=\"{Binding RecordToggleName}\"")]
    [InlineData("Classes.recording=\"{Binding ShowRecordingIndicator}\"")]
    [InlineData("Text=\"{Binding RecordingElapsed}\"")]
    [InlineData("<Button Classes=\"plotPill outcomePill\"")]
    [InlineData("Command=\"{Binding DismissRecordingOutcomeCommand}\"")]
    [InlineData("<Panel Classes=\"recordOutcomeHost\">")]
    [InlineData("<Panel Classes=\"compactOutcome\">")]
    [InlineData("Click=\"OnRecordingOutcomeTapped\"")]
    [InlineData("IsEnabled=\"{Binding CanTapRecordingOutcome}\"")]
    public void The_record_controls_are_bound(string binding) =>
        BindingFacts.AssertBinds("Daqifi.Avalonia/Views/MobileShellView.axaml", binding);

    /// <summary>
    /// The APP LOGS empty state used to promise logging the phone could not do. It must now name
    /// the control that records.
    /// </summary>
    [Fact]
    public void The_APP_LOGS_empty_state_names_the_record_switch()
    {
        // The view binds the text; NoSessionsStateTests has the text during a recording (#1265).
        BindingFacts.AssertBinds("Daqifi.Avalonia/Views/Mobile/LoggedSessionsMobileView.axaml", "Body=\"{Binding NoSessionsText}\"");
        var viewModel = BindingFacts.Source("Daqifi.Avalonia/Views/Mobile/LoggedSessionsMobileViewModel.cs");
        const string label = "Record in this app";
        Assert.Contains($"turn on “{label}” and tap “Start recording”", viewModel, StringComparison.Ordinal);
        BindingFacts.AssertBinds("Daqifi.Avalonia/Views/MobileShellView.axaml", $"Text=\"{label}\"");
        BindingFacts.AssertBinds("Daqifi.Avalonia/Views/MobileShellView.axaml", $"AutomationProperties.Name=\"{label}\"");
    }

    /// <summary>
    /// #876: the rate picker was hidden while the stream ran, so a new rate took a stop and a start
    /// by hand. A pick during a stream that does not record now stops the stream and starts it
    /// again, one time each, at the new rate.
    /// </summary>
    [Fact]
    public void A_rate_pick_during_a_stream_that_does_not_record_restarts_it_at_the_new_rate()
    {
        StartStream();

        _shell.SampleRate = 50;

        Assert.True(_shell.IsStreaming, $"The stream did not start again ({_shell.Status}).");
        Assert.False(_shell.IsRecording);
        Assert.Equal(0, _recorder.Starts);
        Assert.Equal(50, _device.StreamingFrequency);
        Assert.True(
            _transport.WaitForSentText("SYSTem:StartStreamData 50", SendTimeout),
            "The device was never told to stream at the new rate.");
        var sent = _transport.SentText;
        Assert.Equal(1, Occurrences(sent, "SYSTem:StopStreamData"));
        Assert.Equal(1, Occurrences(sent, "SYSTem:StartStreamData"));
        Assert.True(
            sent.IndexOf("SYSTem:StopStreamData", StringComparison.Ordinal)
            < sent.IndexOf("SYSTem:StartStreamData", StringComparison.Ordinal),
            "The stream started at the new rate before the old stream stopped.");
    }

    /// <summary>
    /// Review of #883: when the device refuses the stop it still streams at the old rate and would
    /// ignore the next start. The stream runs on, the picker goes back to the old rate, nothing
    /// new reaches the wire, and the status says the rate did not change.
    /// </summary>
    [Fact]
    public void A_refused_stop_keeps_the_stream_at_the_old_rate_and_says_so()
    {
        StartStream();
        var runningRate = _device.StreamingFrequency;
        var pickerRate = _shell.SampleRate;
        _device.DetachCore();
        try
        {
            _shell.SampleRate = 50;

            Assert.True(_shell.IsStreaming);
            Assert.True(_device.IsStreaming);
            Assert.Equal(runningRate, _device.StreamingFrequency);
            Assert.Equal(pickerRate, _shell.SampleRate);
            Assert.StartsWith("The rate did not change", _shell.Status, StringComparison.Ordinal);
            Assert.False(
                _transport.WaitForSentText("SYSTem:StartStreamData", TimeSpan.FromMilliseconds(500)),
                "A start reached the wire after the refused stop.");
        }
        finally
        {
            _device.AttachCore(_core);
        }

        // The next pick, with the device answering again, is taken: the old rate was kept as the request.
        _shell.SampleRate = 50;

        Assert.True(_transport.WaitForSentText("SYSTem:StartStreamData 50", SendTimeout));
    }

    /// <summary>#876: a recording keeps one rate, so a pick during it neither stops nor restarts the stream.</summary>
    [Fact]
    public void A_rate_pick_during_a_recording_does_not_stop_the_stream()
    {
        _shell.RecordStream = true;
        StartStream();

        _shell.SampleRate = 50;

        Assert.True(_shell.IsStreaming);
        Assert.True(_shell.IsRecording);
        Assert.Equal(1, _recorder.Starts);
        Assert.Equal(0, _recorder.Stops);
        Assert.DoesNotContain("SYSTem:StopStreamData", _transport.SentText, StringComparison.Ordinal);
    }

    /// <summary>
    /// #898: a recording keeps one channel set. The shell does not offer the Channels and Profiles
    /// tabs a restart then, and a restart asked for anyway neither stops the stream nor applies the change.
    /// </summary>
    [Fact]
    public void A_recording_is_not_restarted_for_a_channel_change()
    {
        _shell.RecordStream = true;
        StartStream();
        var host = (Daqifi.Desktop.ViewModels.IChannelSelectionHost)_shell;
        var changed = false;

        host.RestartPreview(() => changed = true);

        Assert.False(host.IsPreviewRunning);
        Assert.False(changed);
        Assert.True(_shell.IsRecording);
        Assert.Equal(0, _recorder.Stops);
        Assert.DoesNotContain("SYSTem:StopStreamData", _transport.SentText, StringComparison.Ordinal);
    }

    /// <summary>#876: the picker shows during a stream, and a recording disables it and says why.</summary>
    [Fact]
    public void The_rate_picker_shows_during_a_stream_and_a_recording_locks_it()
    {
        const string view = "Daqifi.Avalonia/Views/MobileShellView.axaml";

        BindingFacts.AssertBinds(view, "<Grid Classes=\"rateRow\" IsVisible=\"{Binding IsStreaming}\"");
        BindingFacts.AssertBinds(view, "IsEnabled=\"{Binding !IsRecording}\"");
        Assert.Contains("Stop recording to change the rate.", BindingFacts.Source(view), StringComparison.Ordinal);
    }

    private static int Occurrences(string text, string fragment)
    {
        var count = 0;
        for (var at = text.IndexOf(fragment, StringComparison.Ordinal); at >= 0;
             at = text.IndexOf(fragment, at + fragment.Length, StringComparison.Ordinal))
        {
            count++;
        }
        return count;
    }

    /// <summary>
    /// #1018: the Android notification shows what the shell does. A connection names the device;
    /// a recording says so, with its channels and rate, and counts from the start of the stream.
    /// </summary>
    [Fact]
    public void The_notification_state_follows_the_connection_the_recording_and_the_stop()
    {
        var connected = _shell.BackgroundActivity;
        Assert.Equal(BackgroundActivityKind.Connected, connected.Kind);
        Assert.Equal(_shell.ConnectedDeviceName, connected.DeviceName);

        _shell.RecordStream = true;
        var beforeStart = DateTimeOffset.Now;
        StartStream();

        var recording = _shell.BackgroundActivity;
        Assert.Equal(BackgroundActivityKind.Recording, recording.Kind);
        Assert.Equal(AnalogPorts, recording.ChannelCount);
        Assert.Equal(_device.StreamingFrequency, recording.RateHz);
        Assert.InRange(recording.Since, beforeStart, DateTimeOffset.Now);
        // Unchanged state is the same value, so it causes no notification update.
        Assert.Equal(recording, _shell.BackgroundActivity);

        _shell.StreamToggleCommand.Execute(null);

        var stopped = _shell.BackgroundActivity;
        Assert.Equal(BackgroundActivityKind.Connected, stopped.Kind);
        Assert.Equal(0, stopped.ChannelCount);
        Assert.True(stopped.Since >= recording.Since);
    }

    [Fact]
    public void The_notification_state_says_streaming_without_the_record_switch()
    {
        StartStream();

        Assert.Equal(BackgroundActivityKind.Streaming, _shell.BackgroundActivity.Kind);
    }

    [Fact]
    public void Disconnect_clears_the_notification_state()
    {
        _shell.DisconnectCommand.Execute(null);

        Assert.Equal(BackgroundActivity.None, _shell.BackgroundActivity);
    }

    /// <summary>
    /// #1018: Stop in the notification stops the recording through the Stop button's path, so the
    /// session is closed and saved.
    /// </summary>
    [Fact]
    public void Stop_in_the_notification_ends_the_recording_like_the_stop_button()
    {
        _shell.RecordStream = true;
        StartStream();

        _shell.StopRunFromNotification(_shell.BackgroundActivity.RunId);

        Assert.False(_shell.IsStreaming);
        Assert.False(_shell.IsRecording);
        Assert.Equal(1, _recorder.Stops);
        Assert.Equal(BackgroundActivityKind.Connected, _shell.BackgroundActivity.Kind);
    }

    /// <summary>
    /// A Stop tap that comes after the run ended must not start a new run, which the toggle
    /// behind the stream button would do.
    /// </summary>
    [Fact]
    public void Stop_in_the_notification_with_no_run_starts_nothing()
    {
        _shell.RecordStream = true;

        _shell.StopRunFromNotification(_shell.BackgroundActivity.RunId);

        Assert.False(_shell.IsStreaming);
        Assert.False(_shell.IsStartingStream);
        Assert.Equal(0, _recorder.Starts);
        Assert.False(_transport.WaitForSentText("SYSTem:StartStreamData", TimeSpan.FromMilliseconds(200)));
    }

    /// <summary>
    /// Review of PR #1025: a Stop from the notification of an earlier stream, delivered late, must
    /// not end the recording the user started after it.
    /// </summary>
    [Fact]
    public void A_late_stop_from_an_earlier_run_does_not_end_the_next_recording()
    {
        StartStream();
        var previewRun = _shell.BackgroundActivity.RunId;
        _shell.StreamToggleCommand.Execute(null);
        _shell.RecordStream = true;
        StartStream();

        _shell.StopRunFromNotification(previewRun);

        Assert.True(_shell.IsStreaming);
        Assert.True(_shell.IsRecording);
        Assert.Equal(0, _recorder.Stops);
    }

    /// <summary>
    /// Review of PR #1025: a Stop for the run on screen whose callback is still queued while the
    /// user stops and starts a recording must not end that recording.
    /// </summary>
    [Fact]
    public void A_queued_stop_that_crosses_a_restart_does_not_end_the_new_recording()
    {
        StartStream();
        var queued = new List<Action>();
        _shell.PostToUiThread = queued.Add;
        _shell.StopRunFromNotification(_shell.BackgroundActivity.RunId);
        _shell.PostToUiThread = action => action();
        _shell.StreamToggleCommand.Execute(null);
        _shell.RecordStream = true;
        StartStream();

        Assert.Single(queued)();

        Assert.True(_shell.IsStreaming);
        Assert.True(_shell.IsRecording);
        Assert.Equal(0, _recorder.Stops);
    }

    [Fact]
    public async Task Stop_while_waiting_saves_nothing_and_a_new_run_needs_its_own_sample()
    {
        _shell.RecordStream = true;
        StartStream();
        _shell.PollActiveSamples();
        Assert.True(_shell.IsWaitingForFirstSample);

        _shell.StopRunFromNotification(_shell.BackgroundActivity.RunId);
        Assert.False(_shell.IsWaitingForFirstSample);
        Assert.False(_shell.ShowRecordingIndicator);
        _recorder.Complete(new RecordingResult(null, 0, null));
        await _shell.RecordingSaveTask.WaitAsync(SendTimeout);
        Assert.Equal("No samples arrived, so no session was saved.", _shell.RecordingOutcome);

        StartStream();
        PublishFirstSample();
        Assert.True(_shell.ShowRecordingIndicator);
        _shell.StreamToggleCommand.Execute(null);
        Assert.False(_shell.ShowRecordingIndicator);

        StartStream();
        _shell.PollActiveSamples();
        Assert.True(_shell.IsWaitingForFirstSample);
        Assert.False(_shell.ShowRecordingIndicator);
    }

    /// <summary>
    /// #1387: the status is under Start before a stream and at the end of the page during one. A
    /// landscape stream hides the end of the page, so the answer to REC with no input is under Start.
    /// </summary>
    [Fact]
    public void The_status_is_under_Start_except_during_a_stream_that_has_an_input()
    {
        using (var disconnected = new MobileShellViewModel()) { Assert.False(disconnected.ShowStatusUnderStart); }
        Assert.True(_shell.ShowStatusUnderStart);

        StartStream();
        PublishStreamSample();
        Assert.False(_shell.ShowStatusUnderStart);

        // Core refuses a channel change during a stream. Only a status frame can empty the set.
        _core.PopulateChannelsFromStatus(new DaqifiOutMessage
        {
            AnalogInPortNum = AnalogPorts,
            AnalogInRes = 65535,
            AnalogInPortEnabled = Google.Protobuf.ByteString.CopyFrom(0x00, 0x00),
        });
        _shell.ToggleRecordingCommand.Execute(null);
        Assert.True(_shell.IsStreaming);
        Assert.True(_shell.ShowChannelSelectionHint);
        Assert.True(_shell.ShowStatusUnderStart);
    }

    /// <summary>
    /// #1144: REC during a stream records the running stream from the tap. The stream does not stop
    /// or restart: no stop or start goes to the device, and the plot keeps its series.
    /// </summary>
    [Fact]
    public void REC_during_a_stream_records_from_the_tap_and_keeps_the_stream()
    {
        StartStream();
        PublishStreamSample();
        var series = _shell.Series.ToList();
        Assert.True(_shell.ShowRecordToggle);
        Assert.False(_shell.ShowRecordingIndicator);
        Assert.Equal("Start recording", _shell.RecordToggleName);
        Assert.True(((Daqifi.Desktop.ViewModels.IChannelSelectionHost)_shell).IsPreviewRunning);

        _shell.ToggleRecordingCommand.Execute(null);

        Assert.True(_shell.IsStreaming);
        Assert.True(_shell.IsRecording);
        Assert.Equal(1, _recorder.Starts);
        Assert.Equal(AnalogPorts, _recorder.Channels.Count);
        Assert.All(_recorder.Channels, channel => Assert.True(channel.IsActive));
        Assert.DoesNotContain("SYSTem:StopStreamData", _transport.SentText, StringComparison.Ordinal);
        Assert.DoesNotContain("SYSTem:StartStreamData", _transport.SentText, StringComparison.Ordinal);
        Assert.Equal(series, _shell.Series);
        Assert.False(_shell.IsWaitingForFirstSample);
        Assert.True(_shell.ShowRecordingIndicator);
        Assert.True(_shell.ShowRecordToggle);
        Assert.Equal("Stop recording, keep streaming", _shell.RecordToggleName);
        Assert.Equal("Stop streaming", _shell.StreamButtonText);
        Assert.StartsWith("Recording 16 channels @", _shell.Status, StringComparison.Ordinal);
        Assert.Equal(BackgroundActivityKind.Recording, _shell.BackgroundActivity.Kind);
        // A recording keeps one channel set and one rate.
        Assert.False(((Daqifi.Desktop.ViewModels.IChannelSelectionHost)_shell).IsPreviewRunning);
    }

    /// <summary>
    /// #1276 review: a recording that starts while a channel has scaling on with an expression the
    /// app refuses says so in the banner, with the channel's name, for both ways to start it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_recording_with_a_refused_scale_expression_names_the_channel(bool duringStream)
    {
        var channel = _device.DataChannels.First(c => c.Index == 3);
        channel.ScaleExpression = "x**2**3";
        channel.IsScalingActive = true;
        _shell.RecordStream = !duringStream;

        StartStream();
        if (duringStream)
        {
            Assert.False(_shell.HasRecordingOutcome);
            _shell.ToggleRecordingCommand.Execute(null);
        }

        Assert.True(_shell.IsRecording);
        Assert.StartsWith($"{channel.Name}: raw values, not scaled.", _shell.RecordingOutcome, StringComparison.Ordinal);
        Assert.True(_shell.ShowRecordingWarning);
    }

    /// <summary>A notice of low storage, at the start or later, does not hide that a channel is not scaled.</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void Low_storage_and_a_refused_scale_expression_are_both_shown(bool duringStream, bool lowAtStart)
    {
        var channel = _device.DataChannels.First(c => c.Index == 3);
        channel.ScaleExpression = "x**2**3";
        channel.IsScalingActive = true;
        _shell.RecordStream = !duringStream;
        if (lowAtStart)
        {
            _storage.PreLoggingResult = new DiskSpaceCheckResult(300 * Megabyte, DiskSpaceLevel.PreSessionWarning);
        }

        StartStream();
        if (duringStream) { _shell.ToggleRecordingCommand.Execute(null); }

        if (lowAtStart) { AssertNotice(300); }

        _storage.RaiseLow(80 * Megabyte);

        Assert.True(_shell.IsRecording);
        AssertNotice(80);

        // The next result has no tap that shows an old text.
        _shell.ToggleRecordingCommand.Execute(null);
        Assert.Empty(_shell.RecordingOutcomeDetails);

        void AssertNotice(int megabytes)
        {
            Assert.Equal($"{megabytes} MB free. Not scaled: {channel.Name}.", _shell.RecordingOutcome);
            Assert.StartsWith(
                $"Only {megabytes} MB of storage is free. The recording stops at 50 MB.\n\n{channel.Name}: raw values, not scaled.",
                _shell.RecordingOutcomeDetails, StringComparison.Ordinal);
            Assert.True(_shell.CanTapRecordingOutcome);
            Assert.True(_shell.ShowRecordingWarning);
        }
    }

    /// <summary>
    /// On a full phone the database refuses every write. The samples then stayed only in memory and
    /// the screen went on showing REC. The recording now ends while the rest can still be saved, says
    /// why, also outside the app, and the stream continues.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_recording_ends_and_says_so_when_the_storage_is_almost_full(bool duringStream)
    {
        _shell.RecordStream = !duringStream;
        StartStream();
        if (duringStream)
        {
            PublishStreamSample();
            _shell.ToggleRecordingCommand.Execute(null);
        }
        else
        {
            PublishFirstSample();
        }

        Assert.Equal([false], _storage.StartCalls);
        _storage.RaiseLow(80 * Megabyte);
        Assert.True(_shell.IsRecording);
        Assert.Equal("Only 80 MB of storage is free. The recording stops at 50 MB.", _shell.RecordingOutcome);
        Assert.True(_shell.ShowRecordingWarning);

        _storage.RaiseCritical(49 * Megabyte);

        Assert.False(_shell.IsRecording);
        Assert.True(_shell.IsStreaming);
        Assert.Equal(1, _recorder.Stops);
        Assert.Equal(1, _storage.DisposeCalls);
        Assert.StartsWith("Streaming 16 channels @", _shell.Status, StringComparison.Ordinal);

        _recorder.Complete(new RecordingResult("Session_7", 1_600, null));
        await _shell.RecordingSaveTask.WaitAsync(SendTimeout);
        // Whole in the two lines of the banner. The long text was cut there.
        Assert.Equal("Storage full. See Logged Data.", _shell.RecordingOutcome);
        Assert.Equal("Tap to open Logged Data", _shell.RecordingOutcomeTapHelp);
        Assert.True(_shell.ShowRecordingWarning);
    }

    /// <summary>
    /// A storage stop with no recording that is certain to be in Logged Data: the short text says so, and a tap
    /// shows all of it.
    /// </summary>
    [Theory]
    [InlineData("the last samples are still being written", "Storage full. Save not confirmed.",
        "The recording could not be confirmed as saved: the last samples are still being written. "
        + "To check it, open Logged Data, IN THIS APP.")]
    [InlineData(null, "Storage full. No samples saved.", "No samples arrived, so no session was saved.")]
    public async Task A_full_storage_with_no_confirmed_recording_shows_the_whole_text_at_a_tap(
        string? problem, string outcome, string details)
    {
        _shell.RecordStream = true;
        StartStream();
        if (problem is not null) { PublishFirstSample(); }
        _storage.RaiseCritical(49 * Megabyte);
        _recorder.Complete(new RecordingResult("Session_7", 0, problem));
        await _shell.RecordingSaveTask.WaitAsync(SendTimeout);

        Assert.Equal(outcome, _shell.RecordingOutcome);
        Assert.False(_shell.RecordingSaved);
        Assert.True(_shell.CanTapRecordingOutcome);
        Assert.Equal(
            "The storage is almost full, so the recording stopped. " + details, _shell.RecordingOutcomeDetails);
    }

    /// <summary>With almost no storage left, a recording does not start, and the text says why.</summary>
    [Fact]
    public void A_recording_does_not_start_when_the_storage_is_almost_full()
    {
        _storage.PreLoggingResult = new DiskSpaceCheckResult(20 * Megabyte, DiskSpaceLevel.Critical);
        const string Why = "Recording could not start: only 20 MB of storage is free. Free some storage space and try again.";
        _shell.RecordStream = true;

        _shell.StreamToggleCommand.Execute(null);

        Assert.False(_shell.IsStreaming);
        Assert.Equal($"{Why} Nothing was streamed.", _shell.Status);

        _shell.RecordStream = false;
        StartStream();
        _shell.ToggleRecordingCommand.Execute(null);

        Assert.False(_shell.IsRecording);
        Assert.Equal($"{Why} The stream continues.", _shell.RecordingOutcome);
        Assert.Equal(0, _recorder.Starts);
        Assert.Empty(_storage.StartCalls);
    }

    /// <summary>With little storage left, the recording starts with a warning, and the first check does not repeat it.</summary>
    [Fact]
    public void A_recording_that_starts_with_little_storage_warns_once()
    {
        _storage.PreLoggingResult = new DiskSpaceCheckResult(300 * Megabyte, DiskSpaceLevel.PreSessionWarning);
        _shell.RecordStream = true;

        StartStream();

        Assert.True(_shell.IsRecording);
        Assert.Equal("Only 300 MB of storage is free. The recording stops at 50 MB.", _shell.RecordingOutcome);
        Assert.Equal([true], _storage.StartCalls);
    }

    /// <summary>A storage check that lands after its recording ended does not end the next one.</summary>
    [Fact]
    public void A_late_storage_check_does_not_end_the_next_recording()
    {
        StartStream();
        PublishStreamSample();
        _shell.ToggleRecordingCommand.Execute(null);
        _shell.ToggleRecordingCommand.Execute(null);
        _shell.CreateStorageMonitor = () => new FakeDiskSpaceMonitor();
        _shell.ToggleRecordingCommand.Execute(null);

        _storage.RaiseCritical(10 * Megabyte);

        Assert.True(_shell.IsRecording);
        Assert.False(_shell.HasRecordingOutcome);
    }

    /// <summary>The samples can be only in memory for hours before the stop says it.</summary>
    [Fact]
    public void A_recording_that_is_not_saved_says_so_while_it_runs()
    {
        StartStream();
        PublishStreamSample();
        _shell.ToggleRecordingCommand.Execute(null);
        var since = new DateTime(2027, 1, 1, 23, 15, 0);

        _recorder.Tell(new SavingFault(since, new IOException("The file is locked.")));

        Assert.True(_shell.IsRecording);
        Assert.Equal($"Not saved since {since:t}. Tap to read more.", _shell.RecordingOutcome);
        Assert.True(_shell.CanTapRecordingOutcome);
        Assert.Contains("on this phone. (The file is locked.)", _shell.RecordingOutcomeDetails, StringComparison.Ordinal);

        _recorder.Tell(null);
        Assert.Equal("The recording is being saved again. Nothing was lost.", _shell.RecordingOutcome);

        // The stop has its own result.
        _shell.ToggleRecordingCommand.Execute(null);
        _recorder.Tell(new SavingFault(since, new IOException("The file is locked.")));
        Assert.Equal("Saving the recording…", _shell.RecordingOutcome);
    }

    /// <summary>The user must read both, whichever comes first, and what is still wrong stays when the other one ends.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_recording_that_is_not_saved_and_low_storage_do_not_hide_each_other(bool storageFirst)
    {
        StartStream();
        PublishStreamSample();
        _shell.ToggleRecordingCommand.Execute(null);
        var fault = new SavingFault(new DateTime(2027, 1, 1, 23, 15, 0), new IOException("The file is locked."));

        if (storageFirst) { _storage.RaiseLow(80 * Megabyte); }
        _recorder.Tell(fault);
        if (!storageFirst) { _storage.RaiseLow(80 * Megabyte); }

        Assert.Equal($"Not saved since {fault.Since:t}. 80 MB free.", _shell.RecordingOutcome);
        Assert.Contains("The file is locked.", _shell.RecordingOutcomeDetails, StringComparison.Ordinal);
        Assert.Contains("The recording stops at 50 MB.", _shell.RecordingOutcomeDetails, StringComparison.Ordinal);

        _recorder.Tell(null);
        Assert.Equal("Saved again. 80 MB free.", _shell.RecordingOutcome);
        Assert.Contains("The recording stops at 50 MB.", _shell.RecordingOutcomeDetails, StringComparison.Ordinal);

        // The next recording starts without the notices of this one.
        _shell.ToggleRecordingCommand.Execute(null);
        _shell.ToggleRecordingCommand.Execute(null);
        Assert.Equal("", _shell.RecordingOutcome);
    }

    /// <summary>The writer lives longer than a recording and tells a fault one time only.</summary>
    [Fact]
    public void The_next_recording_tells_a_fault_that_goes_on_and_not_the_end_of_an_old_one()
    {
        StartStream();
        PublishStreamSample();
        _shell.ToggleRecordingCommand.Execute(null);
        var fault = new SavingFault(new DateTime(2027, 1, 1, 23, 15, 0), new IOException("The file is locked."));
        _recorder.Tell(fault);

        _shell.ToggleRecordingCommand.Execute(null);
        _shell.ToggleRecordingCommand.Execute(null);

        Assert.True(_shell.IsRecording);
        Assert.Equal($"Not saved since {fault.Since:t}. Tap to read more.", _shell.RecordingOutcome);
        _recorder.Tell(null);
        Assert.Equal("The recording is being saved again. Nothing was lost.", _shell.RecordingOutcome);

        // The fault ends between two recordings, and the news of it comes during the second.
        _recorder.Tell(fault);
        _shell.ToggleRecordingCommand.Execute(null);
        _recorder.SavingFault = null;
        _shell.ToggleRecordingCommand.Execute(null);
        _recorder.Tell(null);
        Assert.Equal("", _shell.RecordingOutcome);
    }

    private const long Megabyte = 1024 * 1024;

    /// <summary>#1144: REC during the recording ends it and saves it. The stream continues.</summary>
    [Fact]
    public async Task REC_off_ends_the_recording_and_keeps_the_stream()
    {
        StartStream();
        PublishStreamSample();
        var series = _shell.Series.ToList();
        _shell.ToggleRecordingCommand.Execute(null);

        _shell.ToggleRecordingCommand.Execute(null);

        Assert.True(_shell.IsStreaming);
        Assert.False(_shell.IsRecording);
        Assert.Equal(1, _recorder.Stops);
        Assert.DoesNotContain("SYSTem:StopStreamData", _transport.SentText, StringComparison.Ordinal);
        Assert.Equal(series, _shell.Series);
        Assert.False(_shell.ShowRecordingIndicator);
        Assert.True(_shell.ShowRecordToggle);
        Assert.Equal("Start recording", _shell.RecordToggleName);
        Assert.Equal("Stop streaming", _shell.StreamButtonText);
        Assert.StartsWith("Streaming 16 channels @", _shell.Status, StringComparison.Ordinal);
        Assert.Equal(BackgroundActivityKind.Streaming, _shell.BackgroundActivity.Kind);
        Assert.True(((Daqifi.Desktop.ViewModels.IChannelSelectionHost)_shell).IsPreviewRunning);
        Assert.Equal("Saving the recording…", _shell.RecordingOutcome);

        _recorder.Complete(new RecordingResult("Session 3", 2_000, null));
        await _shell.RecordingSaveTask.WaitAsync(SendTimeout);
        Assert.True(_shell.RecordingSaved);
        // Short, so that it is whole in the two lines of the portrait banner during a stream, and
        // a tap on it opens Logged Data (#1194). AvaloniaCapture checks the fit.
        Assert.Equal("Session 3 saved. Open Logged Data.", _shell.RecordingOutcome);
        Assert.True(_shell.IsStreaming);

        // A second recording in the same stream opens a new session.
        _shell.ToggleRecordingCommand.Execute(null);
        Assert.True(_shell.IsRecording);
        Assert.Equal(2, _recorder.Starts);
        Assert.False(_shell.HasRecordingOutcome);

        // The stream button stops the stream, and the recording with it.
        _shell.StreamToggleCommand.Execute(null);
        Assert.False(_shell.IsStreaming);
        Assert.False(_shell.IsRecording);
        Assert.Equal(2, _recorder.Stops);
    }

    /// <summary>
    /// #1144: REC ends a recording that started with the stream and keeps the stream too. Only the
    /// stream button, which says "Stop recording" then, stops both.
    /// </summary>
    [Fact]
    public void REC_off_keeps_the_stream_of_a_recording_that_started_with_it()
    {
        _shell.RecordStream = true;
        StartStream();
        PublishFirstSample();
        Assert.Equal("Stop recording", _shell.StreamButtonText);

        _shell.ToggleRecordingCommand.Execute(null);

        Assert.True(_shell.IsStreaming);
        Assert.False(_shell.IsRecording);
        Assert.Equal(1, _recorder.Stops);
        Assert.DoesNotContain("SYSTem:StopStreamData", _transport.SentText, StringComparison.Ordinal);
        Assert.Equal("Stop streaming", _shell.StreamButtonText);
    }

    /// <summary>#1144: the Channels tab's stop ends the recording as REC does, and keeps the stream.</summary>
    [Fact]
    public void The_Channels_tab_stop_ends_the_recording_and_keeps_the_stream()
    {
        _shell.RecordStream = true;
        StartStream();
        PublishFirstSample();

        ((Daqifi.Desktop.ViewModels.IChannelSelectionHost)_shell).StopRecording();

        Assert.True(_shell.IsStreaming);
        Assert.False(_shell.IsRecording);
        Assert.Equal(1, _recorder.Stops);
        Assert.DoesNotContain("SYSTem:StopStreamData", _transport.SentText, StringComparison.Ordinal);
        Assert.True(((Daqifi.Desktop.ViewModels.IChannelSelectionHost)_shell).IsPreviewRunning);
    }

    /// <summary>#1144: a session that cannot open leaves the stream as it was, and says so.</summary>
    [Fact]
    public void REC_that_cannot_open_a_session_keeps_the_stream_and_says_so()
    {
        StartStream();
        PublishStreamSample();
        _recorder.StartFailure = "Recording could not start.";

        _shell.ToggleRecordingCommand.Execute(null);

        Assert.True(_shell.IsStreaming);
        Assert.False(_shell.IsRecording);
        Assert.Equal("Recording could not start. The stream continues.", _shell.Status);
        Assert.Equal(0, _recorder.Stops);
        Assert.DoesNotContain("SYSTem:StopStreamData", _transport.SentText, StringComparison.Ordinal);
        Assert.Equal("Start recording", _shell.RecordToggleName);
        // In the result banner too, which a landscape stream shows beside REC; the status does not show there.
        Assert.Equal("Recording could not start. The stream continues.", _shell.RecordingOutcome);
        Assert.True(_shell.ShowRecordingWarning);
    }

    /// <summary>
    /// Review of PR #1156: a failed REC replaces the last recording's result, and that result's late
    /// confirmation does not cover the failure.
    /// </summary>
    [Fact]
    public async Task A_failed_REC_replaces_the_last_result_and_a_late_save_does_not_cover_it()
    {
        StartStream();
        PublishStreamSample();
        _shell.ToggleRecordingCommand.Execute(null);
        _shell.ToggleRecordingCommand.Execute(null);
        Assert.Equal("Saving the recording…", _shell.RecordingOutcome);
        _recorder.StartFailure = "Recording could not start.";

        _shell.ToggleRecordingCommand.Execute(null);
        _recorder.Complete(new RecordingResult("Session 3", 2_000, null));
        await _shell.RecordingSaveTask.WaitAsync(SendTimeout);

        Assert.Equal("Recording could not start. The stream continues.", _shell.RecordingOutcome);
        Assert.True(_shell.ShowRecordingWarning);
        Assert.True(_shell.IsStreaming);
    }

    /// <summary>
    /// Review of PR #1156: with the Record switch on, REC off and then a rate pick restarted the
    /// stream as a new recording, because the restart read the switch. A restart for a change is a
    /// preview: it records nothing.
    /// </summary>
    [Fact]
    public void A_rate_pick_after_REC_off_restarts_the_stream_without_a_recording()
    {
        _shell.RecordStream = true;
        StartStream();
        PublishFirstSample();
        _shell.ToggleRecordingCommand.Execute(null);

        _shell.SampleRate = 50;

        Assert.True(_shell.IsStreaming, $"The stream did not start again ({_shell.Status}).");
        Assert.False(_shell.IsRecording);
        Assert.Equal(1, _recorder.Starts);
        Assert.True(_transport.WaitForSentText("SYSTem:StartStreamData 50", SendTimeout));
        Assert.True(((Daqifi.Desktop.ViewModels.IChannelSelectionHost)_shell).IsPreviewRunning);
    }

    /// <summary>The same for a channel change after the Channels tab stop (review of PR #1156).</summary>
    [Fact]
    public void A_channel_change_after_the_Channels_tab_stop_restarts_the_stream_without_a_recording()
    {
        _shell.RecordStream = true;
        StartStream();
        PublishFirstSample();
        var host = (Daqifi.Desktop.ViewModels.IChannelSelectionHost)_shell;
        host.StopRecording();
        var changed = false;

        host.RestartPreview(() => changed = true);

        Assert.True(changed);
        Assert.True(_shell.IsStreaming, $"The stream did not start again ({_shell.Status}).");
        Assert.False(_shell.IsRecording);
        Assert.Equal(1, _recorder.Starts);
        // The transport sends after the call returns: wait for the start, which goes after the stop.
        Assert.True(_transport.WaitForSentText("SYSTem:StartStreamData", SendTimeout));
        Assert.Equal(1, Occurrences(_transport.SentText, "SYSTem:StopStreamData"));
        Assert.Equal(1, Occurrences(_transport.SentText, "SYSTem:StartStreamData"));
        // The switch is still on, so the next start from the stream button records again.
        _shell.StreamToggleCommand.Execute(null);
        StartStream();
        Assert.True(_shell.IsRecording);
        Assert.Equal(2, _recorder.Starts);
    }

    /// <summary>
    /// Review of PR #1156: Stop in the notification stops the stream, as the stream button does.
    /// For a recording that REC started during the stream, its label says "Stop streaming", as that
    /// button does, and a Stop from the stream shown before REC does not end the recording.
    /// </summary>
    [Fact]
    public void The_notification_Stop_says_Stop_streaming_for_a_REC_recording_and_stops_both()
    {
        StartStream();
        PublishStreamSample();
        var streamOnly = _shell.BackgroundActivity;
        Assert.Equal("Stop streaming", streamOnly.StopLabel);

        _shell.ToggleRecordingCommand.Execute(null);
        var recording = _shell.BackgroundActivity;
        Assert.Equal(BackgroundActivityKind.Recording, recording.Kind);
        Assert.Equal("Stop streaming", recording.StopLabel);
        Assert.Equal(_shell.StreamButtonText, recording.StopLabel);

        // A late Stop from the stream before REC is stale: it ends nothing.
        _shell.StopRunFromNotification(streamOnly.RunId);
        Assert.True(_shell.IsStreaming);
        Assert.True(_shell.IsRecording);
        Assert.DoesNotContain("SYSTem:StopStreamData", _transport.SentText, StringComparison.Ordinal);

        _shell.StopRunFromNotification(recording.RunId);
        Assert.False(_shell.IsStreaming);
        Assert.False(_shell.IsRecording);
        Assert.Equal(1, _recorder.Stops);
        Assert.True(
            _transport.WaitForSentText("SYSTem:StopStreamData", SendTimeout),
            "The notification Stop did not tell the device to stop streaming.");
    }

    /// <summary>A recording that started with the stream keeps "Stop recording" in the notification.</summary>
    [Fact]
    public void The_notification_Stop_says_Stop_recording_for_a_recording_that_started_with_the_stream()
    {
        _shell.RecordStream = true;
        StartStream();
        PublishFirstSample();

        Assert.Equal("Stop recording", _shell.BackgroundActivity.StopLabel);
        Assert.Equal(_shell.StreamButtonText, _shell.BackgroundActivity.StopLabel);
    }

    /// <summary>The result cannot be closed while it is saved: the result would bring it back.</summary>
    [Fact]
    public void The_result_cannot_be_closed_while_it_is_saved()
    {
        StartStream();
        PublishStreamSample();
        _shell.ToggleRecordingCommand.Execute(null);
        _shell.ToggleRecordingCommand.Execute(null);

        _shell.DismissRecordingOutcomeCommand.Execute(null);

        Assert.Equal("Saving the recording…", _shell.RecordingOutcome);
    }

    /// <summary>
    /// #1144 with #1069: REC before the stream delivered a sample does not light REC until one
    /// arrives. Stop stays available.
    /// </summary>
    [Fact]
    public void REC_before_the_first_sample_waits_for_it()
    {
        StartStream();

        _shell.ToggleRecordingCommand.Execute(null);

        Assert.True(_shell.IsRecording);
        Assert.True(_shell.IsWaitingForFirstSample);
        Assert.False(_shell.ShowRecordingIndicator);
        Assert.False(_shell.ShowRecordToggle);
        Assert.Equal("Waiting for the first sample…", _shell.Status);
        Assert.True(_shell.StreamToggleCommand.CanExecute(null));

        PublishFirstSample();

        Assert.True(_shell.ShowRecordingIndicator);
        Assert.True(_shell.ShowRecordToggle);
    }

    /// <summary>
    /// Review of PR #1191: at 1 or 2 Hz the watchdog waits 23 or 13 s (#1183). A recording that
    /// never gets its first sample said only "Waiting for the first sample…" for all that time, with
    /// no warning and no next step. Now the waiting panel shows the no-data warning before the drop.
    /// </summary>
    [Theory]
    [InlineData(1, 20, 23)]
    [InlineData(2, 10, 13)]
    public void A_recording_that_never_gets_a_first_sample_warns_before_the_drop(int rateHz, int warnS, int dropS)
    {
        var clock = new ManualClock();
        _shell.WatchdogClock = clock;
        _shell.RecordStream = true;
        _device.StreamingFrequency = rateHz;
        StartStream();
        Assert.True(_shell.IsWaitingForFirstSample);

        PollEvery50Ms(clock, TimeSpan.FromSeconds(warnS) - TimeSpan.FromMilliseconds(50));
        Assert.Equal("", _shell.StallWarning);
        PollEvery50Ms(clock, TimeSpan.FromMilliseconds(50));
        Assert.True(_shell.IsConnected, $"Dropped before the warning at {rateHz} Hz ({_shell.Status}).");
        Assert.True(_shell.IsWaitingForFirstSample);
        Assert.StartsWith($"No data for {warnS} s. Check the ", _shell.StallWarning, StringComparison.Ordinal);
        // The status line is hidden while the recording waits; the waiting panel shows the warning.
        Assert.Equal("Waiting for the first sample…", _shell.Status);

        PollEvery50Ms(clock, TimeSpan.FromSeconds(dropS - warnS) - TimeSpan.FromMilliseconds(50));
        Assert.True(_shell.IsConnected, $"Dropped before {dropS} s at {rateHz} Hz ({_shell.Status}).");
        PollEvery50Ms(clock, TimeSpan.FromMilliseconds(50));
        Assert.False(_shell.IsConnected);
    }

    /// <summary>
    /// Review of PR #1191: the first sample comes while the waiting panel shows the no-data warning.
    /// The wait ends, the warning goes, and the status line has the run status, not the warning.
    /// </summary>
    [Fact]
    public void A_first_sample_during_the_no_data_warning_clears_it()
    {
        var clock = new ManualClock();
        _shell.WatchdogClock = clock;
        _shell.RecordStream = true;
        _device.StreamingFrequency = 1;
        StartStream();
        PollEvery50Ms(clock, TimeSpan.FromSeconds(21));
        Assert.StartsWith("No data for 21 s.", _shell.StallWarning, StringComparison.Ordinal);

        clock.Advance(TimeSpan.FromMilliseconds(50));
        PublishFirstSample();

        Assert.False(_shell.IsWaitingForFirstSample);
        Assert.Equal("", _shell.StallWarning);
        Assert.False(_shell.StatusIsStallWarning);
        Assert.StartsWith("Recording ", _shell.Status, StringComparison.Ordinal);
        Assert.True(_shell.IsConnected);
    }

    /// <summary>
    /// Review of PR #1191: REC stops during a stream, and the save is not confirmed. While the stream
    /// runs the banner has two lines, so it gets the short text with the next step.
    /// </summary>
    [Fact]
    public async Task An_unconfirmed_save_during_a_stream_gets_the_short_text()
    {
        StartStream();
        PublishStreamSample();
        _shell.ToggleRecordingCommand.Execute(null);
        Assert.True(_shell.IsRecording);

        _shell.ToggleRecordingCommand.Execute(null);
        _recorder.Complete(new RecordingResult("Session_7", 0, "the database could not be read to confirm it"));
        await _shell.RecordingSaveTask.WaitAsync(SendTimeout);

        Assert.True(_shell.IsStreaming);
        Assert.True(_shell.ShowRecordingWarning);
        Assert.Equal(RecordingResultNotice.UnconfirmedSaveWhileStreaming, _shell.RecordingOutcome);
    }

    private void PollEvery50Ms(ManualClock clock, TimeSpan duration)
    {
        for (var at = TimeSpan.Zero; at < duration; at += TimeSpan.FromMilliseconds(50))
        {
            clock.Advance(TimeSpan.FromMilliseconds(50));
            _shell.PollActiveSamples();
        }
    }

    /// <summary>#1144: the time beside REC counts from the tap, and goes when REC goes out.</summary>
    [Fact]
    public void REC_shows_the_elapsed_time_from_the_tap()
    {
        var clock = new ManualClock();
        _shell.RecordingClock = clock;
        StartStream();
        PublishStreamSample();
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal("", _shell.RecordingElapsed);

        _shell.ToggleRecordingCommand.Execute(null);
        Assert.Equal("00:00:00", _shell.RecordingElapsed);

        clock.Advance(TimeSpan.FromSeconds(65));
        _shell.PollActiveSamples();
        Assert.Equal("00:01:05", _shell.RecordingElapsed);

        clock.Advance(TimeSpan.FromHours(25));
        _shell.PollActiveSamples();
        Assert.Equal("25:01:05", _shell.RecordingElapsed);

        _shell.ToggleRecordingCommand.Execute(null);
        Assert.Equal("", _shell.RecordingElapsed);

        _shell.ToggleRecordingCommand.Execute(null);
        Assert.Equal("00:00:00", _shell.RecordingElapsed);
    }

    /// <summary>The plan of a recording: at an alarm it starts, and after its length it stops. The stream goes on.</summary>
    [Fact]
    public void An_alarm_starts_a_recording_that_stops_after_its_length()
    {
        var clock = new ManualClock();
        _shell.RecordingClock = clock;
        _shell.RecordingPlan.Unit = Daqifi.Desktop.ViewModels.RecordingPlan.Units[0];
        _shell.RecordingPlan.Amount = "10";
        _shell.RecordingPlan.Apply();
        var alarm = new Daqifi.SignalLab.AlarmViewModel(new(new("SN-1", "AI0"), "AI0", Daqifi.SignalLab.Analysis.AlarmKind.Above, 3));
        StartStream();
        PublishStreamSample();
        _shell.StartRecordingAtAlarm(alarm);
        Assert.False(_shell.IsRecording);

        _shell.RecordingPlan.StartsOnAlarm = true;
        _shell.StartRecordingAtAlarm(alarm);
        Assert.True(_shell.IsRecording);
        clock.Advance(TimeSpan.FromSeconds(9));
        _shell.PollActiveSamples();
        Assert.True(_shell.IsRecording);
        clock.Advance(TimeSpan.FromSeconds(1));
        _shell.PollActiveSamples();
        Assert.False(_shell.IsRecording);
        Assert.True(_shell.IsStreaming);
    }

    /// <summary>The next alarm switched REC on again at once, so the user could not switch it off.</summary>
    [Fact]
    public void After_the_user_switched_rec_off_no_alarm_switches_it_on_until_the_next_stream()
    {
        var alarms = _shell.SignalLab.Alarms;
        var alarm = new Daqifi.SignalLab.AlarmViewModel(
            new(new("SN-1", "AI0"), "AI0", Daqifi.SignalLab.Analysis.AlarmKind.Above, 3, StartsRecording: true));
        alarms.Alarms.Add(alarm);
        StartStream();
        PublishStreamSample();
        _shell.StartRecordingAtAlarm(alarm);
        Assert.True(_shell.IsRecording);

        _shell.ToggleRecordingCommand.Execute(null);
        _shell.StartRecordingAtAlarm(alarm);
        Assert.False(_shell.IsRecording);
        Assert.True(_shell.IsStreaming);
        Assert.Contains("record after the next START", alarm.Row);

        // Off and on again: the user wants it now.
        alarms.ToggleCommand.Execute(alarm);
        alarms.ToggleCommand.Execute(alarm);
        _shell.StartRecordingAtAlarm(alarm);
        Assert.True(_shell.IsRecording);

        _shell.ToggleRecordingCommand.Execute(null);
        _shell.StreamToggleCommand.Execute(null);
        StartStream();
        PublishStreamSample();
        _shell.StartRecordingAtAlarm(alarm);
        Assert.True(_shell.IsRecording);
    }

    /// <summary>A recording that started with the stream takes the stream with it, as Stop recording does.</summary>
    [Fact]
    public void A_recording_that_started_the_stream_stops_both_after_its_length()
    {
        var clock = new ManualClock();
        _shell.RecordingClock = clock;
        _shell.RecordingPlan.Amount = "1";
        _shell.RecordingPlan.Apply();
        _shell.RecordStream = true;
        StartStream();
        clock.Advance(TimeSpan.FromMinutes(5));
        _shell.PollActiveSamples();
        Assert.True(_shell.IsRecording);

        PublishFirstSample();
        clock.Advance(TimeSpan.FromMinutes(1));
        _shell.PollActiveSamples();
        Assert.False(_shell.IsRecording);
        Assert.False(_shell.IsStreaming);
    }

    /// <summary>REC is not offered with no stream, and a tap then starts nothing.</summary>
    [Fact]
    public void REC_does_nothing_without_a_stream()
    {
        Assert.False(_shell.ShowRecordToggle);

        _shell.ToggleRecordingCommand.Execute(null);

        Assert.False(_shell.IsRecording);
        Assert.False(_shell.IsStreaming);
        Assert.Equal(0, _recorder.Starts);
        Assert.DoesNotContain("SYSTem:StartStreamData", _transport.SentText, StringComparison.Ordinal);
    }

    /// <summary>A sample on a streamed channel when no recorder channel is known: the stream has no recording.</summary>
    private void PublishStreamSample()
    {
        var channel = _device.DataChannels.ToList().First(c => c.IsActive && c.Type == ChannelType.Analog);
        channel.ActiveSample = new DataSample { Value = 1, TimestampTicks = 1 };
        _shell.PollActiveSamples();
    }

    private void PublishFirstSample()
    {
        _recorder.Channels[0].ActiveSample = new DataSample { Value = 1, TimestampTicks = 1 };
        _shell.PollActiveSamples();
    }

    private void StartStream()
    {
        _shell.StreamToggleCommand.Execute(null);
        Assert.True(_shell.IsStreaming, $"Arrangement: streaming did not start ({_shell.Status}).");
        Assert.True(
            _transport.WaitForSentText("SYSTem:StartStreamData", SendTimeout),
            "Arrangement: the device was never told to stream.");
        _transport.ClearSent();
    }

    /// <summary>
    /// The real APP LOGS view model over a stand-in for SQLite, with the ctor's first load finished.
    /// No dispatcher runs in this project, so <see cref="SerialTestUi"/> plays the UI thread: the
    /// view model is built on it, mutates its list on it, and the test reads the list on it.
    /// </summary>
    private async Task<LoggedSessionsMobileViewModel> OpenAppLogsAsync(CommittedSessions database)
    {
        var appLogs = await _ui.Get(() => new LoggedSessionsMobileViewModel(database.Read, _ui.Run));
        await Eventually.True(
            () => _ui.Get(() => appLogs.Loaded && !appLogs.IsBusy),
            "Arrangement: the first APP LOGS load never finished.");
        var (failed, message) = await _ui.Get(() => (appLogs.LoadFailed, appLogs.StatusMessage));
        Assert.False(failed, message);
        return appLogs;
    }

    /// <summary>The listed session names, read on the UI thread.</summary>
    private Task<List<string>> ListedAsync(LoggedSessionsMobileViewModel appLogs) =>
        _ui.Get(() => appLogs.Sessions.Select(s => s.Name).ToList());

    /// <summary>A session whose one sample is held in memory, so the exporter needs no database.</summary>
    private static LoggingSession SessionWithOneSample(int id, string name)
    {
        var session = new LoggingSession(id, name);
        session.DataSamples.Add(new DataSample
        {
            LoggingSession = session,
            LoggingSessionID = id,
            DeviceName = "Nyquist",
            DeviceSerialNo = "SERIAL-1",
            ChannelName = "AI0",
            Color = "#FFD32F2F",
            Type = ChannelType.Analog,
            TimestampTicks = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks,
            Value = 1.5,
        });
        return session;
    }

    /// <summary>
    /// The refresh is fire-and-forget, so poll for its result rather than await it. Each poll is
    /// one UI-thread read, so it sees a load either before it starts or after it ends: the list,
    /// <c>IsBusy</c> and the status line are written on that thread, and <c>IsBusy</c> goes false
    /// last (and a queued refresh sets it again in the same step).
    /// </summary>
    private async Task WaitUntilListedAsync(LoggedSessionsMobileViewModel appLogs, string session)
    {
        List<string> listed = [];
        await Eventually.True(
            () => _ui.Get(() =>
            {
                listed = appLogs.Sessions.Select(s => s.Name).ToList();
                return !appLogs.IsBusy && listed.Contains(session);
            }),
            $"APP LOGS never listed {session} after the save was confirmed.",
            saw: () => string.Join(", ", listed));
    }

    /// <summary>
    /// Stands in for the session rows in SQLite: a read returns only what was committed when it ran.
    /// </summary>
    private sealed class CommittedSessions(params LoggingSession[] initial)
    {
        private readonly object _sync = new();
        private readonly List<LoggingSession> _committed = [.. initial];
        private readonly ManualResetEventSlim _readHeld = new();
        private SemaphoreSlim? _hold;
        private bool _failNext;

        public void Commit(LoggingSession session)
        {
            lock (_sync) { _committed.Add(session); }
        }

        /// <summary>The next read takes its snapshot, then waits for <paramref name="release"/>.</summary>
        public void HoldNextRead(SemaphoreSlim release)
        {
            lock (_sync) { _hold = release; }
        }

        public bool WaitForHeldRead(TimeSpan timeout) => _readHeld.Wait(timeout);

        /// <summary>The next read throws, as a failed SQLite query would.</summary>
        public void FailNextRead()
        {
            lock (_sync) { _failNext = true; }
        }

        public IReadOnlyList<LoggingSession> Read()
        {
            SemaphoreSlim? hold;
            List<LoggingSession> snapshot;
            lock (_sync)
            {
                if (_failNext)
                {
                    _failNext = false;
                    throw new InvalidOperationException("Test: the session query failed.");
                }
                snapshot = [.. _committed];
                hold = _hold;
                _hold = null;
            }
            if (hold is not null)
            {
                _readHeld.Set();
                hold.Wait(SendTimeout);
            }
            return snapshot;
        }
    }

    private sealed class FakeRecorder(CapturingTransport transport) : IMobileStreamRecorder
    {
        public int Starts { get; private set; }
        public int Stops { get; private set; }
        public IReadOnlyList<IChannel> Channels { get; private set; } = [];
        public bool DeviceWasStreamingAtStart { get; private set; }
        public string? StartFailure { get; set; }
        private TaskCompletionSource<RecordingResult>? _pending;
        public SavingFault? SavingFault { get; set; }
        public event Action? SavingFaultChanged;

        public void Tell(SavingFault? fault)
        {
            SavingFault = fault;
            SavingFaultChanged?.Invoke();
        }

        /// <summary>Plays the writer finishing: the last stopped recording's outcome becomes known.</summary>
        public void Complete(RecordingResult result) => Assert.True(_pending?.TrySetResult(result));

        /// <summary>Finishes the last stopped recording later, also after another one has started.</summary>
        public Action<RecordingResult> HoldLastStop()
        {
            var pending = _pending;
            return result => Assert.True(pending?.TrySetResult(result));
        }

        /// <summary>Plays the writer throwing while it finishes the last stopped recording.</summary>
        public void Fail(Exception error) => Assert.True(_pending?.TrySetException(error));

        public string? Start(IReadOnlyList<IChannel> channels)
        {
            Starts++;
            Channels = channels.ToList();
            DeviceWasStreamingAtStart =
                transport.SentText.Contains("SYSTem:StartStreamData", StringComparison.Ordinal);
            return StartFailure;
        }

        /// <summary>Each rate stored in the session, and whether the device had started to stream by then.</summary>
        public List<(int Rate, bool DeviceWasStreaming)> RecordedRates { get; } = [];

        public void RecordStreamingRate(Daqifi.Desktop.Device.IStreamingDevice device) =>
            RecordedRates.Add((device.StreamingFrequency,
                device is Daqifi.Desktop.Device.AbstractStreamingDevice { IsStreaming: true }));

        public Task<RecordingResult> StopAsync()
        {
            Stops++;
            _pending = new TaskCompletionSource<RecordingResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            return _pending.Task;
        }
    }

    /// <summary>
    /// The file the APP LOGS save picker returns, backed by a local path. Avalonia 12 marks
    /// <see cref="IStorageFile"/> as not implementable by user code (an analyzer rule, enforced at
    /// compile time), and no public Avalonia type makes one from a path without a platform storage
    /// provider, so this double is generated at run time by <see cref="DispatchProxy"/>. It answers
    /// only the members the export writer uses; any other member throws, so a new dependency of the
    /// writer fails these tests instead of reading a silent default.
    /// </summary>
    public class LocalStorageFile : DispatchProxy
    {
        private string _path = string.Empty;

        public static IStorageFile Create(string path)
        {
            var file = Create<IStorageFile, LocalStorageFile>();
            ((LocalStorageFile)(object)file)._path = path;
            return file;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            "get_Name" => Path.GetFileName(_path),
            "OpenWriteAsync" => Task.FromResult<Stream>(new FileStream(_path, FileMode.Create, FileAccess.Write)),
            "OpenReadAsync" => Task.FromResult<Stream>(File.OpenRead(_path)),
            "GetBasicPropertiesAsync" => Task.FromResult(new StorageItemProperties(
                File.Exists(_path) ? (ulong)new FileInfo(_path).Length : null)),
            "DeleteAsync" => Task.Run(() => File.Delete(_path)),
            "Dispose" => null,
            _ => throw new NotSupportedException($"The export test double does not implement {targetMethod?.Name}."),
        };
    }
}

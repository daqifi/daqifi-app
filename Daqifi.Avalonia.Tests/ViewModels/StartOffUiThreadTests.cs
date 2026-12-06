using System.Collections.Concurrent;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Xunit;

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
/// it, as Avalonia's context does in the app. <see cref="DaqifiViewModel.RunDeviceStart"/> is set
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
        _viewModel = new DaqifiViewModel(new NullDialogService())
        {
            RunDeviceStart = work => Task.Run(work)
        };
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
        _viewModel.RunSessionSave = work => Task.Run(() =>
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
        _viewModel.RunSessionSave = work =>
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
        _viewModel.RunSessionSave = work =>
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
    /// cannot stop a run that is starting, so it must not take the change, and the Channels pane
    /// must not offer it until the devices have answered.
    /// </summary>
    [Fact]
    public void No_channel_change_is_taken_while_the_preview_is_still_starting()
    {
        using var uiThread = _uiThread.MakeCurrent();
        _viewModel.ToggleStreamCommand.Execute(null);
        AssertDeviceIsStartingOnAnotherThread();
        Assert.True(_viewModel.IsPreviewing);
        using var pane = new ChannelsPaneViewModel(_viewModel);
        typeof(ChannelsPaneViewModel)
            .GetField("_marshalToUiThread", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(pane, (Action<Action>)(action => action()));

        Assert.False(pane.IsSelectionLocked);
        Assert.False(pane.ToggleChannelCommand.CanExecute(null));
        Assert.False(pane.SelectAllCommand.CanExecute("AI"));
        Assert.False(pane.ClearAllCommand.CanExecute(null));

        var changed = false;
        ((IChannelSelectionHost)_viewModel).RestartPreview(() => changed = true);
        Assert.False(changed);

        // A bound tile asks CanExecute again only when told to, so the end of the start must say so.
        var tilesToldToRefresh = 0;
        pane.ToggleChannelCommand.CanExecuteChanged += (_, _) => tilesToldToRefresh++;
        FinishTheRead();

        Assert.True(tilesToldToRefresh > 0);
        Assert.True(_viewModel.IsPreviewing);
        Assert.Equal(["InitializeStreaming"], _device.Commands);
        Assert.True(pane.ToggleChannelCommand.CanExecute(null));
        Assert.True(pane.SelectAllCommand.CanExecute("AI"));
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

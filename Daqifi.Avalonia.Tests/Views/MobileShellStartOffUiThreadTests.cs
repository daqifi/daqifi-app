using System.Collections.Concurrent;
using System.Reflection;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Capabilities;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// #887: a tap on Start must not keep the phone's UI thread while the device starts. The device
/// reads its capability document before it starts, and on the desktop that read held the UI thread
/// for approximately 1.5 s on the first start after a connect and 0.4 s on every later start (#871).
/// </summary>
/// <remarks>
/// <para>
/// The Core device here holds its capability read until the test opens a gate. That read is the
/// one the real start makes (<c>AbstractStreamingDevice.HoldRateToCurrentConfigurationCap</c>), so
/// the tests go through the shell's real <c>InitializeStreaming</c> call. A start that blocked its
/// caller could not return before the gate opens, so no test depends on a clock.
/// </para>
/// <para>
/// The test thread is the UI thread: <see cref="HandPumpedContext"/> brings the end of the start
/// back to it, as Avalonia's context does in the app. <see cref="MobileShellViewModel.RunDeviceStart"/>
/// is set to the thread pool, because its default goes there only on Avalonia's own context, which
/// a unit test cannot create without an Avalonia dispatcher.
/// </para>
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MobileShellStartOffUiThreadTests : IDisposable
{
    private const int AnalogPorts = 16;

    /// <summary>Only a guard against a hang. No assertion depends on it.</summary>
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    private readonly CapturingTransport _transport = new();
    private readonly GatedCapabilityCoreDevice _core;
    private readonly ShellTestDevice _device;
    private readonly MobileShellViewModel _shell = new() { StreamingFrequencyMemory = TestSettings.Private(), ChannelSets = new() };
    private readonly CountingRecorder _recorder = new();
    private readonly HandPumpedContext _uiThread = new();
    private ProfilesPaneViewModel? _profilesTab;

    public MobileShellStartOffUiThreadTests()
    {
        _core = new GatedCapabilityCoreDevice(_transport);
        _core.Connect();
        _core.PopulateChannelsFromStatus(new DaqifiOutMessage
        {
            AnalogInPortNum = AnalogPorts,
            AnalogInRes = 65535
        });

        _device = new ShellTestDevice("Start test device");
        _device.Metadata = _device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 } };
        _device.AttachCore(_core);
        _device.SyncFromCore(_core);

        _shell.Recorder = _recorder;
        _shell.PostToUiThread = action => action();
        _shell.RunDeviceStart = work => Task.Run(work);
        _device.AdoptInto(_shell);
        Assert.True(_shell.IsConnected);
    }

    public void Dispose()
    {
        _core.ReadEnds.Set();
        try { _uiThread.PumpUntil(() => !_shell.IsStartingStream); } catch { /* best-effort cleanup */ }
        if (_profilesTab is not null)
        {
            // The profiles live in the process-wide LoggingManager; leave none for the next test.
            foreach (var profile in LoggingManager.Instance.SubscribedProfiles.ToList())
            {
                profile.IsProfileActive = false;
                try { LoggingManager.Instance.UnsubscribeProfile(profile); } catch { /* best-effort cleanup */ }
            }
            _profilesTab.Cleanup();
        }
        _shell.Dispose();
        _transport.CloseStream();
        _core.Dispose();
        _transport.Dispose();
    }

    private void AssertTheDeviceIsInsideItsRead()
    {
        Assert.True(_core.ReadEntered.Wait(HangGuard), "the device was never told to start");
        Assert.False(_core.ReadEnds.IsSet);
    }

    private void FinishTheRead()
    {
        _core.ReadEnds.Set();
        _uiThread.PumpUntil(() => !_shell.IsStartingStream);
    }

    /// <summary>
    /// Review of PR #1040 (#1015): the app closes while a recording starts. The recording is open,
    /// but the device is still in its read, so <c>IsStreaming</c> is false. The next shell must get
    /// this recording's result, also when it opens before the start ends.
    /// </summary>
    [Fact]
    public void A_close_during_a_recording_start_gives_the_next_shell_the_result_when_it_opens_before_the_start_ends()
    {
        using var uiThread = _uiThread.MakeCurrent();
        StartARecordingAndCloseInsideTheRead();
        using var next = NextShell();

        var shown = next.ShowWhyTheRecordingStoppedAsync(_shell);
        _uiThread.PumpUntil(() => shown.IsCompleted);

        AssertTheNextShellShowsTheResult(next);
        FinishTheRead();
        Assert.Equal(1, _recorder.Stops);
        AssertTheNextShellShowsTheResult(next);
    }

    /// <summary>The other order: the start ends first, then the app opens again.</summary>
    [Fact]
    public void A_close_during_a_recording_start_gives_the_next_shell_the_result_when_it_opens_after_the_start_ends()
    {
        using var uiThread = _uiThread.MakeCurrent();
        StartARecordingAndCloseInsideTheRead();
        FinishTheRead();
        using var next = NextShell();

        var shown = next.ShowWhyTheRecordingStoppedAsync(_shell);
        _uiThread.PumpUntil(() => shown.IsCompleted);

        Assert.Equal(1, _recorder.Stops);
        AssertTheNextShellShowsTheResult(next);
    }

    private void StartARecordingAndCloseInsideTheRead()
    {
        _shell.RecordStream = true;
        _shell.StreamToggleCommand.Execute(null);
        AssertTheDeviceIsInsideItsRead();
        Assert.True(_shell.IsRecording, "Arrangement: the recording must be open during the read.");
        Assert.False(_shell.IsStreaming);
        _shell.Dispose();
    }

    private static MobileShellViewModel NextShell() =>
        new() { StreamingFrequencyMemory = TestSettings.Private(), PostToUiThread = action => action() };

    private void AssertTheNextShellShowsTheResult(MobileShellViewModel next)
    {
        Assert.False(next.IsSavingRecording);
        Assert.NotEqual("", _shell.RecordingOutcome);
        Assert.Equal($"{MobileShellViewModel.AppClosedRecordingPrefix} {_shell.RecordingOutcome}", next.RecordingOutcome);
    }

    [Fact]
    public void Start_returns_to_the_ui_thread_while_the_device_reads_its_capabilities()
    {
        using var uiThread = _uiThread.MakeCurrent();

        _shell.StreamToggleCommand.Execute(null);

        AssertTheDeviceIsInsideItsRead();
        Assert.True(_shell.IsStartingStream);
        Assert.Equal("Starting…", _shell.StreamButtonText);
        Assert.False(_shell.StreamToggleCommand.CanExecute(null));
        Assert.False(_shell.IsStreaming);
        Assert.DoesNotContain("SYSTem:StartStreamData", _transport.SentText, StringComparison.Ordinal);
        // One instruction while the device starts, not the idle "tap Start" (review of PR #891).
        Assert.Equal("Starting the stream…", _shell.Status);
        Assert.Equal("Starting the stream", _shell.PlotPlaceholderTitle);
        Assert.StartsWith("Waiting for the device.", _shell.PlotPlaceholderDetail, StringComparison.Ordinal);

        FinishTheRead();

        Assert.True(_shell.IsStreaming, _shell.Status);
        Assert.False(_shell.IsStartingStream);
        Assert.True(_shell.StreamToggleCommand.CanExecute(null));
        Assert.Equal("Stop streaming", _shell.StreamButtonText);
        Assert.StartsWith($"Streaming {AnalogPorts} channels @ ", _shell.Status, StringComparison.Ordinal);
        Assert.Equal("No channels streaming", _shell.PlotPlaceholderTitle);
        Assert.True(
            _transport.WaitForSentText("SYSTem:StartStreamData", HangGuard),
            "the device was never told to stream");
    }

    /// <summary>
    /// Review of PR #891: the phone's Channels tab accepted a tile tap while the device started. The
    /// device then streamed 15 inputs while the shell counted and plotted 16. The pane must lock its
    /// selection until the start ends, and say why.
    /// </summary>
    [Fact]
    public void The_channels_pane_locks_its_selection_while_the_device_starts()
    {
        Daqifi.Desktop.App.InitializeMobile();
        using var pane = new ChannelsPaneViewModel();
        typeof(ChannelsPaneViewModel)
            .GetField("_marshalToUiThread", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(pane, (Action<Action>)(action => action()));
        var tile = Assert.Single(pane.AnalogInputs, t => t.Name == "AI0");
        Assert.False(pane.IsSelectionLocked);
        Assert.True(pane.ToggleChannelCommand.CanExecute(tile));

        using (_uiThread.MakeCurrent())
        {
            _shell.StreamToggleCommand.Execute(null);
            AssertTheDeviceIsInsideItsRead();

            Assert.True(pane.IsSelectionLocked);
            Assert.True(pane.IsStreamStarting);
            Assert.Equal("STARTING · SELECTION LOCKED", pane.SelectionLockedText);
            Assert.False(pane.ToggleChannelCommand.CanExecute(tile));
            Assert.False(pane.SelectAllCommand.CanExecute("AI"));
            Assert.False(pane.ClearAllCommand.CanExecute(null));

            FinishTheRead();
        }

        Assert.True(_shell.IsStreaming, _shell.Status);
        Assert.False(pane.IsStreamStarting);
        Assert.False(pane.IsSelectionLocked);
        Assert.False(StreamStartInProgress.IsActive);
    }

    /// <summary>
    /// #1168: with the shell as its host (the phone's Channels tab), the pane takes a tap while a
    /// preview starts. The device keeps streaming the set the shell counts, and the tap restarts the
    /// preview with the new set when the start ends. No lock banner shows during the start.
    /// </summary>
    [Fact]
    public void A_tap_during_a_preview_start_restarts_the_preview_with_it_when_the_start_ends()
    {
        Daqifi.Desktop.App.InitializeMobile();
        using var pane = new ChannelsPaneViewModel(_shell);
        typeof(ChannelsPaneViewModel)
            .GetField("_marshalToUiThread", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(pane, (Action<Action>)(action => action()));
        typeof(ChannelsPaneViewModel)
            .GetField("_postToUiThread", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(pane, (Action<Action>)(action => SynchronizationContext.Current!.Post(_ => action(), null)));
        var tile = Assert.Single(pane.AnalogInputs, t => t.Name == "AI0");
        Assert.True(tile.IsActive, "Arrangement: every input is selected.");

        using (_uiThread.MakeCurrent())
        {
            _shell.StreamToggleCommand.Execute(null);
            AssertTheDeviceIsInsideItsRead();
            Assert.False(_shell.IsRecording, "Arrangement: the start must be a preview.");

            Assert.True(pane.IsSelectionLocked);
            Assert.False(pane.ShowSelectionLockNotice);
            Assert.True(pane.ToggleChannelCommand.CanExecute(tile));
            pane.ToggleChannelCommand.Execute(tile);

            Assert.False(tile.IsActive);
            Assert.True(tile.Channel.IsActive, "The tap reached the device during the start.");
            Assert.Equal(AnalogPorts - 1, pane.ActiveAnalogCount);

            FinishTheRead();
            Assert.StartsWith($"Streaming {AnalogPorts} channels @ ", _shell.Status, StringComparison.Ordinal);
            _uiThread.PumpUntil(() => _shell.IsStreaming && _core.Reads == 2);
        }

        Assert.True(_shell.IsStreaming, _shell.Status);
        Assert.False(tile.Channel.IsActive);
        Assert.False(tile.IsActive);
        Assert.Equal(AnalogPorts - 1, _device.DataChannels.Count(c => c.IsActive));
        Assert.StartsWith($"Streaming {AnalogPorts - 1} channels @ ", _shell.Status, StringComparison.Ordinal);
        Assert.False(pane.IsSelectionLocked);
    }

    /// <summary>
    /// Review of PR #1169: the start has ended and the apply of the kept taps is posted, but has not
    /// run. A second tap on a kept tile then takes it back. The device gets the kept taps less that
    /// one, in one restart.
    /// </summary>
    [Fact]
    public void A_tap_between_the_start_end_and_the_apply_joins_the_kept_taps()
    {
        Daqifi.Desktop.App.InitializeMobile();
        using var pane = new ChannelsPaneViewModel(_shell);
        typeof(ChannelsPaneViewModel)
            .GetField("_marshalToUiThread", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(pane, (Action<Action>)(action => action()));
        typeof(ChannelsPaneViewModel)
            .GetField("_postToUiThread", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(pane, (Action<Action>)(action => SynchronizationContext.Current!.Post(_ => action(), null)));
        var ai0 = Assert.Single(pane.AnalogInputs, t => t.Name == "AI0");
        var ai1 = Assert.Single(pane.AnalogInputs, t => t.Name == "AI1");

        using (_uiThread.MakeCurrent())
        {
            _shell.StreamToggleCommand.Execute(null);
            AssertTheDeviceIsInsideItsRead();
            pane.ToggleChannelCommand.Execute(ai0);
            pane.ToggleChannelCommand.Execute(ai1);

            FinishTheRead();
            Assert.True(_shell.IsStreaming, _shell.Status);
            Assert.False(_uiThread.IsIdle, "Arrangement: the apply must still wait in the queue.");
            pane.ToggleChannelCommand.Execute(ai1);

            _uiThread.PumpUntil(() => _uiThread.IsIdle && _shell.IsStreaming && !_shell.IsStartingStream);
        }

        Assert.False(ai0.Channel.IsActive);
        Assert.True(ai1.Channel.IsActive);
        Assert.True(ai1.IsActive);
        Assert.Equal(AnalogPorts - 1, _device.DataChannels.Count(c => c.IsActive));
        Assert.Equal(2, _core.Reads);
    }

    /// <summary>
    /// #1168: a recording keeps one channel set, so the start of one keeps the tab locked, with its
    /// banner, even with the shell as the host.
    /// </summary>
    [Fact]
    public void A_recording_start_keeps_the_channels_tab_locked_with_its_banner()
    {
        Daqifi.Desktop.App.InitializeMobile();
        using var pane = new ChannelsPaneViewModel(_shell);
        typeof(ChannelsPaneViewModel)
            .GetField("_marshalToUiThread", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(pane, (Action<Action>)(action => action()));
        var tile = Assert.Single(pane.AnalogInputs, t => t.Name == "AI0");
        _shell.RecordStream = true;

        using (_uiThread.MakeCurrent())
        {
            _shell.StreamToggleCommand.Execute(null);
            AssertTheDeviceIsInsideItsRead();
            Assert.True(_shell.IsRecording, "Arrangement: the start must open a recording.");

            Assert.True(pane.IsSelectionLocked);
            Assert.True(pane.ShowSelectionLockNotice);
            Assert.Equal("STARTING · SELECTION LOCKED", pane.SelectionLockedText);
            Assert.False(pane.ToggleChannelCommand.CanExecute(tile));
            Assert.False(pane.ClearAllCommand.CanExecute(null));

            FinishTheRead();
        }

        // The counting recorder here does not open LoggingManager's run, so the lock after the start
        // is ChannelsPanePreviewRestartTests' to show.
        Assert.True(_shell.IsRecording, _shell.Status);
    }

    /// <summary>
    /// Review of PR #891: a saved profile activated from the Profiles tab during the start cleared
    /// two of four inputs and set 10 Hz, while the shell streamed and plotted four at 100 Hz. A phone
    /// stream without a recording does not set <c>LoggingManager.Active</c>, so the pane's guard
    /// must also honour the start.
    /// </summary>
    [Fact]
    public async Task A_profile_cannot_be_activated_while_the_device_starts()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _device.DeviceSerialNo = "9090539562006014104";
        // Save AI0 and AI1 at 10 Hz, then go back to every input at 100 Hz.
        _shell.SelectNoChannelsCommand.Execute(null);
        _shell.Channels[0].IsSelected = true;
        _shell.Channels[1].IsSelected = true;
        _shell.SampleRate = 10;
        var before = LoggingManager.Instance.SubscribedProfiles.ToList();
        _profilesTab = new ProfilesPaneViewModel();
        _profilesTab.NewProfileName = "AI0 and AI1 at 10 Hz";
        _profilesTab.SaveCurrentSettingsCommand.Execute(null);
        var profile = Assert.Single(LoggingManager.Instance.SubscribedProfiles.Except(before));
        _shell.SelectAllChannelsCommand.Execute(null);
        _shell.SampleRate = 100;

        using (_uiThread.MakeCurrent())
        {
            _shell.StreamToggleCommand.Execute(null);
            AssertTheDeviceIsInsideItsRead();

            await _profilesTab.ActivateProfileCommand.ExecuteAsync(profile);

            Assert.False(profile.IsProfileActive);
            Assert.Equal(ProfilesPaneViewModel.StreamStartingNotice, _profilesTab.Notice);
            Assert.Equal(AnalogPorts, _device.DataChannels.Count(c => c.IsActive));

            FinishTheRead();
        }

        Assert.True(_shell.IsStreaming, _shell.Status);
        Assert.Equal($"Streaming {AnalogPorts} channels @ 100 Hz", _shell.Status);
        Assert.Equal(AnalogPorts, _device.DataChannels.Count(c => c.IsActive));
    }

    /// <summary>
    /// #876 / #883: a rate picked during a stream restarts the stream. The restart must go through
    /// the same start off the UI thread, so the pick does not freeze the app either.
    /// </summary>
    [Fact]
    public void A_rate_change_during_a_stream_restarts_it_off_the_ui_thread()
    {
        _shell.SampleRate = 100;
        using var uiThread = _uiThread.MakeCurrent();
        _shell.StreamToggleCommand.Execute(null);
        AssertTheDeviceIsInsideItsRead();
        FinishTheRead();
        Assert.Equal($"Streaming {AnalogPorts} channels @ 100 Hz", _shell.Status);
        _core.ReadEntered.Reset();
        _core.ReadEnds.Reset();

        _shell.SampleRate = 10;

        AssertTheDeviceIsInsideItsRead();
        Assert.True(_shell.IsStartingStream);
        Assert.False(_shell.IsStreaming);
        Assert.Equal(2, _core.Reads);

        FinishTheRead();

        Assert.True(_shell.IsStreaming, _shell.Status);
        Assert.Equal($"Streaming {AnalogPorts} channels @ 10 Hz", _shell.Status);
    }

    /// <summary>
    /// The rate pickers are disabled or hidden during the start, but a rate that arrives anyway must
    /// not reach the device after the start chose its rate: the picker goes back to the start's rate.
    /// </summary>
    [Fact]
    public void A_rate_set_during_the_start_is_not_applied()
    {
        _shell.SampleRate = 100;
        using var uiThread = _uiThread.MakeCurrent();
        _shell.StreamToggleCommand.Execute(null);
        AssertTheDeviceIsInsideItsRead();

        _shell.SampleRate = 10;

        Assert.Equal(1, _core.Reads);
        FinishTheRead();

        Assert.True(_shell.IsStreaming, _shell.Status);
        Assert.Equal(100, _shell.SampleRate);
        Assert.Equal($"Streaming {AnalogPorts} channels @ 100 Hz", _shell.Status);
        Assert.Equal(100, _device.StreamingFrequency);
    }

    /// <summary>
    /// A second tap during the start (the button is disabled, but the connect default can also post
    /// a start) must not start the device a second time.
    /// </summary>
    [Fact]
    public void A_tap_during_the_start_does_not_start_the_device_again()
    {
        using var uiThread = _uiThread.MakeCurrent();
        _shell.StreamToggleCommand.Execute(null);
        AssertTheDeviceIsInsideItsRead();

        _shell.StreamToggleCommand.Execute(null);

        Assert.True(_shell.IsStartingStream);
        FinishTheRead();
        Assert.True(_shell.IsStreaming, _shell.Status);
        Assert.Equal(1, _core.Reads);
    }

    /// <summary>
    /// A disconnect during the start waits for the start, then stops and closes the device. Sent at
    /// once, the close could reach the device before the start does and leave the board streaming
    /// into a closed socket (daqifi-nyquist-firmware#1072).
    /// </summary>
    [Fact]
    public async Task A_disconnect_during_the_start_stops_the_device_after_the_start()
    {
        _shell.RecordStream = true;
        Task release;
        using (_uiThread.MakeCurrent())
        {
            _shell.StreamToggleCommand.Execute(null);
            AssertTheDeviceIsInsideItsRead();
            Assert.Equal(1, _recorder.Starts);

            _shell.DisconnectCommand.Execute(null);

            Assert.False(_shell.IsConnected);
            release = _shell.PendingRelease(MobileShellViewModel.EndpointKey(_device));
            Assert.False(release.IsCompleted);
            Assert.Equal(0, _device.DisconnectCalls);

            FinishTheRead();
        }

        await release.WaitAsync(HangGuard);
        Assert.Equal(1, _device.DisconnectCalls);
        var sent = _transport.SentText;
        var startAt = sent.IndexOf("SYSTem:StartStreamData", StringComparison.Ordinal);
        var stopAt = sent.IndexOf("SYSTem:StopStreamData", StringComparison.Ordinal);
        Assert.True(startAt >= 0, $"the device was never told to stream. Sent: {sent}");
        Assert.True(stopAt > startAt, $"the device was not stopped after its start. Sent: {sent}");

        Assert.False(_shell.IsStreaming);
        Assert.False(_shell.IsRecording);
        Assert.Equal(1, _recorder.Stops);
    }

    /// <summary>
    /// A device that stays busy past the limit of #547 refuses the start. The refusal now arrives
    /// on another thread, and the shell must still say so on the UI thread and give the button back.
    /// </summary>
    [Fact]
    public void A_start_the_busy_device_refuses_is_reported_and_the_button_comes_back()
    {
        using var uiThread = _uiThread.MakeCurrent();
        _core.WaitForCancellation = true;
        _shell.RecordStream = true;

        _shell.StreamToggleCommand.Execute(null);
        AssertTheDeviceIsInsideItsRead();
        Assert.True(_shell.IsRecording);

        // Not opened: the read ends when the device's own 5 s limit cancels it.
        _uiThread.PumpUntil(() => !_shell.IsStartingStream);

        Assert.False(_shell.IsStreaming);
        Assert.False(_shell.IsRecording);
        Assert.Equal(1, _recorder.Stops);
        // The app writes DeviceBusyException for a person, so its words and next step stay (#1177).
        Assert.StartsWith("Could not start the stream. The device did not answer within", _shell.Status, StringComparison.Ordinal);
        Assert.EndsWith("Try again when that operation ends.", _shell.Status, StringComparison.Ordinal);
        Assert.True(_shell.StreamToggleCommand.CanExecute(null));
        Assert.Equal("Start recording", _shell.StreamButtonText);
        Assert.DoesNotContain("SYSTem:StartStreamData", _transport.SentText, StringComparison.Ordinal);
    }

    /// <summary>
    /// A Core device whose capability read waits for the test, on the thread the start runs on.
    /// </summary>
    private sealed class GatedCapabilityCoreDevice(IStreamTransport transport)
        : TestCoreDevice("core", transport, NullLogger.Instance)
    {
        private int _reads;

        public ManualResetEventSlim ReadEntered { get; } = new(false);
        public ManualResetEventSlim ReadEnds { get; } = new(false);
        public int Reads => Volatile.Read(ref _reads);

        /// <summary>When true, the read waits for its own cancellation instead of the gate.</summary>
        public bool WaitForCancellation { get; set; }

        public override async Task<CapabilityDocument?> ReadCapabilityDocumentAsync(
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _reads);
            ReadEntered.Set();
            if (WaitForCancellation)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            ReadEnds.Wait(HangGuard, cancellationToken);
            return null;
        }
    }

    private sealed class CountingRecorder : IMobileStreamRecorder
    {
        public int Starts { get; private set; }
        public int Stops { get; private set; }

        public string? Start(IReadOnlyList<IChannel> channels)
        {
            Starts++;
            return null;
        }

        public void RecordStreamingRate(Daqifi.Desktop.Device.IStreamingDevice device)
        {
        }

        public Task<RecordingResult> StopAsync()
        {
            Stops++;
            return Task.FromResult(new RecordingResult("Session_1", 0, null));
        }
    }

    /// <summary>
    /// The test thread as a UI thread: continuations posted to it wait in a queue until the test
    /// pumps them, as Avalonia's dispatcher runs them in the app.
    /// </summary>
    private sealed class HandPumpedContext : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _posts = new();

        public override void Post(SendOrPostCallback d, object? state) => _posts.Add((d, state));

        /// <summary>No posted callback waits to run.</summary>
        public bool IsIdle => _posts.Count == 0;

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

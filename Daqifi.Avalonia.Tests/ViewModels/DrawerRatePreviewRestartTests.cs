using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// #876: during a live preview (START, REC off) the device drawer locked the FREQUENCY control and
/// said "Stop streaming to change the rate." The device takes the rate only when a stream starts,
/// so in a preview a new rate now stops the stream, writes the rate and starts the preview again,
/// through the restart the Channels pane uses (#859). While a run records, the lock stays.
/// </summary>
/// <remarks>
/// In <see cref="ConnectionManagerSingletonCollection"/>: the drawer reads
/// <c>ConnectionManager.Instance</c>, and the run writes <c>LoggingManager.Instance</c>. An SD-card
/// logging session keeps the lock too; <see cref="FrequencyControlTests"/> covers that path.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class DrawerRatePreviewRestartTests : IDisposable
{
    private readonly RecordingStreamingDevice _device = new("Nq1-876") { StreamingFrequency = 10, MaxStreamingFrequency = 22000 };
    private readonly PaneTestChannel _ai0 = new("AI0", ChannelType.Analog, ChannelDirection.Input, isActive: false);
    private readonly List<IDisposable> _disposables = [];

    /// <summary>The shell remembers each rate the user picks (#770); here, not in the shared settings file.</summary>
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "drawer-rate-" + Guid.NewGuid().ToString("N"));

    /// <summary>Each logging command the device accepted, with the rate it held at that moment.</summary>
    private readonly List<string> _commands = [];

    public DrawerRatePreviewRestartTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _ai0.DeviceSerialNo = _device.DeviceSerialNo;
        _device.DataChannels = [_ai0];
        _device.OnCommand = command => _commands.Add($"{command} @ {_device.StreamingFrequency} Hz");
        ConnectionManager.Instance.RegisterConnectedDevice(_device);
    }

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            try { disposable.Dispose(); } catch { /* best-effort cleanup */ }
        }
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
        try { LoggingManager.Instance.IsPreview = false; } catch { /* best-effort cleanup */ }
        try { LoggingManager.Instance.Unsubscribe(_ai0); } catch { /* best-effort cleanup */ }
        try { ConnectionManager.Instance.UnregisterConnectedDevice(_device); } catch { /* best-effort cleanup */ }
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    /// <summary>
    /// The issue's first check: a new rate in a preview stops the stream at the old rate and starts
    /// it again at the new rate, one time each, and the run is still a preview.
    /// </summary>
    [Fact]
    public void A_new_rate_in_a_preview_stops_writes_the_rate_and_starts_again_once()
    {
        var (shell, pane) = PreviewWithDrawerOpen();

        pane.FrequencyHz = 100;

        Assert.Equal(["StopStreaming @ 10 Hz", "InitializeStreaming @ 100 Hz"], _commands);
        Assert.Equal(100, _device.StreamingFrequency);
        Assert.Equal(100, pane.FrequencyHz);
        Assert.True(shell.IsPreviewing);
        Assert.False(shell.IsRecording);
        Assert.True(LoggingManager.Instance.IsPreview);
    }

    /// <summary>The slider writes back the rate the device holds; that is not a change, so no restart.</summary>
    [Fact]
    public void The_rate_the_device_already_holds_does_not_restart_the_preview()
    {
        var (_, pane) = PreviewWithDrawerOpen();

        pane.FrequencyHz = 10;

        Assert.Empty(_commands);
    }

    /// <summary>The shell refuses these, so the preview must not stop for them.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_rate_below_1_Hz_does_not_restart_the_preview(int rateHz)
    {
        var (_, pane) = PreviewWithDrawerOpen();

        pane.FrequencyHz = rateHz;

        Assert.Empty(_commands);
        Assert.Equal(10, pane.FrequencyHz);
    }

    /// <summary>The device would hold the number to the rate it has, so that is not a change either.</summary>
    [Fact]
    public void A_rate_past_the_limit_of_a_device_at_its_limit_does_not_restart_the_preview()
    {
        var (_, pane) = PreviewWithDrawerOpen();
        _device.StreamingFrequency = _device.MaxStreamingFrequency;

        pane.FrequencyHz = 60000;

        Assert.Empty(_commands);
    }

    /// <summary>
    /// The issue's second check: the control is open in a preview, and locked with the recording
    /// hint while REC is on. Each move is announced, so the bound control follows it.
    /// </summary>
    [Fact]
    public void The_control_is_open_in_a_preview_and_locked_while_recording()
    {
        var (shell, pane) = PreviewWithDrawerOpen();
        Assert.True(pane.CanChangeFrequency);
        Assert.False(pane.IsFrequencyLockedByLogging);
        var announced = new List<string?>();
        pane.PropertyChanged += (_, e) => announced.Add(e.PropertyName);

        shell.IsRecording = true;

        Assert.False(pane.CanChangeFrequency);
        Assert.True(pane.IsFrequencyLockedByLogging);
        Assert.Contains(nameof(DevicesPaneViewModel.CanChangeFrequency), announced);

        announced.Clear();
        shell.IsRecording = false;

        Assert.True(shell.IsPreviewing);
        Assert.True(pane.CanChangeFrequency);
        Assert.False(pane.IsFrequencyLockedByLogging);
        Assert.Contains(nameof(DevicesPaneViewModel.CanChangeFrequency), announced);
    }

    /// <summary>
    /// #871 with #876: the restart's start runs off the UI thread, and the shell cannot restart a
    /// preview that is still starting (<see cref="DaqifiViewModel.RestartPreview"/> returns). So the
    /// control is disabled while STARTING shows, and a rate that reaches the drawer then changes
    /// nothing. When the device has started, the control opens again.
    /// </summary>
    [Fact]
    public void The_control_is_disabled_while_the_restart_waits_for_the_device()
    {
        // No context: the end of the start then runs on the thread that releases the device below.
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            var (shell, pane) = PreviewWithDrawerOpen();
            var deviceAnswers = new TaskCompletionSource<Daqifi.Desktop.Device.FleetCommandResult>();
            Func<Daqifi.Desktop.Device.FleetCommandResult>? deviceStart = null;
            shell.Run.RunDeviceStart = work =>
            {
                deviceStart = work;
                return deviceAnswers.Task;
            };
            var announced = new List<string?>();
            pane.PropertyChanged += (_, e) => announced.Add(e.PropertyName);
            // The pane subscribed to the shell first, so its answer to each shell change comes just
            // before the shell change in this log. Other shell changes (IsLogging) also make the
            // pane announce, so this checks that IsStartingRun itself does.
            var order = new List<string>();
            pane.PropertyChanged += (_, e) => order.Add("pane:" + e.PropertyName);
            shell.PropertyChanged += (_, e) => order.Add("shell:" + e.PropertyName);
            void AssertThePaneAnsweredEachStartingChange()
            {
                var changes = Enumerable.Range(0, order.Count).Where(i => order[i] == "shell:" + nameof(DaqifiViewModel.IsStartingRun)).ToList();
                Assert.NotEmpty(changes);
                Assert.All(changes, i => Assert.Equal("pane:" + nameof(DevicesPaneViewModel.CanChangeFrequency), order[i - 1]));
            }

            pane.FrequencyHz = 100;

            Assert.True(shell.IsStartingRun);
            Assert.False(pane.CanChangeFrequency);
            Assert.False(pane.IsFrequencyLockedByLogging);
            Assert.Contains(nameof(DevicesPaneViewModel.CanChangeFrequency), announced);
            AssertThePaneAnsweredEachStartingChange();

            pane.FrequencyHz = 200;

            Assert.Equal(100, _device.StreamingFrequency);
            Assert.Equal(["StopStreaming @ 10 Hz"], _commands);

            announced.Clear();
            deviceAnswers.SetResult(deviceStart!());

            Assert.False(shell.IsStartingRun);
            Assert.True(shell.IsPreviewing);
            Assert.True(pane.CanChangeFrequency);
            Assert.Contains(nameof(DevicesPaneViewModel.CanChangeFrequency), announced);
            AssertThePaneAnsweredEachStartingChange();
            Assert.Equal(["StopStreaming @ 10 Hz", "InitializeStreaming @ 100 Hz"], _commands);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    /// <summary>A write that reaches the drawer during a recording changes nothing and stops nothing.</summary>
    [Fact]
    public void A_rate_written_during_a_recording_does_not_stop_the_stream()
    {
        var (shell, pane) = PreviewWithDrawerOpen();
        shell.IsRecording = true;

        pane.FrequencyHz = 100;

        Assert.Empty(_commands);
        Assert.Equal(10, _device.StreamingFrequency);
        Assert.True(shell.IsRecording);
    }

    /// <summary>
    /// The issue's third check: when the device refuses the stop it can still stream at the old
    /// rate, so the rate is not written and the preview is not started again.
    /// </summary>
    [Fact]
    public void A_refused_stop_keeps_the_old_rate_and_does_not_restart()
    {
        var (shell, pane) = PreviewWithDrawerOpen();
        _device.Refusals["StopStreaming"] = new InvalidOperationException("the device refused the stop");

        pane.FrequencyHz = 100;

        Assert.Equal(10, _device.StreamingFrequency);
        Assert.DoesNotContain(_commands, c => c.StartsWith("InitializeStreaming", StringComparison.Ordinal));
        Assert.False(shell.IsLogging);
    }

    /// <summary>
    /// A shell with START WITH AI0 running as a preview, and the drawer open on its device. The
    /// commands of the start are cleared, so each test sees only what its own change sends.
    /// </summary>
    private (DaqifiViewModel Shell, DevicesPaneViewModel Pane) PreviewWithDrawerOpen()
    {
        var shell = new DaqifiViewModel(new NullDialogService())
        {
            StreamingFrequencyMemory = new DaqifiSettings(Path.Combine(_directory, "DAQifiConfiguration.xml"))
        };
        _disposables.Add(shell);
        shell.ConnectedDevices.Add(_device);
        var pane = new DevicesPaneViewModel(shell);
        _disposables.Add(pane);
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(_device));

        shell.StartWithFirstChannelCommand.Execute(null);
        Assert.True(shell.IsPreviewing, "Arrangement: START WITH AI0 did not start a preview.");
        Assert.Contains("InitializeStreaming @ 10 Hz", _commands);
        _commands.Clear();
        // Disposed before the shell, so the run ends while the shell can still stop it.
        _disposables.Insert(0, new Cleanup(() => shell.IsLogging = false));
        return (shell, pane);
    }

    private sealed class Cleanup(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}

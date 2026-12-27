using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Desktop.DialogService;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.UpdateVersion;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// #845: the Live Graph header's START/STOP button and REC switch. Each test drives one transition
/// of the state diagram in the issue and checks the shell, <see cref="LoggingManager"/> and the
/// device together:
/// <list type="bullet">
/// <item>Idle → Streaming (START): the device streams, nothing records.</item>
/// <item>Streaming → Recording (REC on): a session opens, the device is not restarted.</item>
/// <item>Recording → Streaming (REC off): the session closes, the device keeps streaming.</item>
/// <item>Streaming or Recording → Idle (STOP): everything stops.</item>
/// <item>Idle → Recording (REC on from idle) and back: what the LOGGING switch always did.</item>
/// </list>
/// That a preview writes no database row is pinned against a real database in
/// <c>StreamPreviewTests</c>.
/// </summary>
/// <remarks>
/// In <see cref="AppHostCollection"/>: the setters write through <c>LoggingManager.Instance</c>,
/// which needs the app host that <c>App.InitializeMobile()</c> stands up.
/// </remarks>
[Collection(AppHostCollection.Name)]
public sealed class StreamPreviewShellTests : IDisposable
{
    private readonly DaqifiViewModel _viewModel;
    private readonly RecordingStreamingDevice _device = new("Nq1-PREVIEW");
    private readonly ManualClock _clock = new();

    public StreamPreviewShellTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _viewModel = new DaqifiViewModel(new NullDialogService()) { LoggingClock = _clock };
        _viewModel.ConnectedDevices.Add(_device);
    }

    public void Dispose()
    {
        try { _viewModel.IsLogging = false; } catch { /* best-effort cleanup */ }
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
        _viewModel.Dispose();
    }

    private int Starts => _device.Commands.Count(c => c == "InitializeStreaming");
    private int Stops => _device.Commands.Count(c => c == "StopStreaming");

    private void Start() => _viewModel.ToggleStreamCommand.Execute(null);

    [Fact]
    public void Start_streams_a_preview_that_records_nothing()
    {
        Start();

        Assert.True(_viewModel.IsLogging);
        Assert.True(_viewModel.IsPreviewing);
        Assert.False(_viewModel.IsRecording);
        Assert.True(LoggingManager.Instance.Active);
        Assert.True(LoggingManager.Instance.IsPreview);
        Assert.False(LoggingManager.Instance.IsRecording);
        Assert.Equal(1, Starts);
    }

    [Fact]
    public void Record_on_during_a_preview_opens_a_session_without_restarting_the_device()
    {
        Start();

        _viewModel.IsRecording = true;

        Assert.True(_viewModel.IsRecording);
        Assert.False(_viewModel.IsPreviewing);
        Assert.True(_viewModel.IsLogging);
        Assert.True(LoggingManager.Instance.IsRecording);
        Assert.Null(LoggingManager.Instance.SessionStartFailure);
        Assert.Equal(1, Starts);
        Assert.Equal(0, Stops);
    }

    [Fact]
    public void Record_off_after_a_preview_goes_back_to_the_preview_and_keeps_streaming()
    {
        Start();
        _viewModel.IsRecording = true;

        _viewModel.IsRecording = false;

        Assert.True(_viewModel.IsLogging);
        Assert.True(_viewModel.IsPreviewing);
        Assert.False(_viewModel.IsRecording);
        Assert.True(LoggingManager.Instance.Active);
        Assert.False(LoggingManager.Instance.IsRecording);
        Assert.Equal(0, Stops);
    }

    [Fact]
    public void Stop_during_a_recording_ends_the_stream_and_the_session()
    {
        Start();
        _viewModel.IsRecording = true;

        Start(); // the same button reads STOP now

        Assert.False(_viewModel.IsLogging);
        Assert.False(_viewModel.IsRecording);
        Assert.False(_viewModel.IsPreviewing);
        Assert.False(LoggingManager.Instance.Active);
        Assert.False(LoggingManager.Instance.IsPreview);
        Assert.Equal(1, Stops);
    }

    [Fact]
    public void Stop_during_a_preview_ends_the_stream()
    {
        Start();

        Start();

        Assert.False(_viewModel.IsLogging);
        Assert.False(_viewModel.IsPreviewing);
        Assert.False(LoggingManager.Instance.Active);
        Assert.False(LoggingManager.Instance.IsPreview);
        Assert.Equal(1, Stops);
    }

    /// <summary>
    /// Existing users: the REC switch from idle is the old LOGGING switch. It starts the stream and
    /// records from the first sample, and switching it off stops the stream as well.
    /// </summary>
    [Fact]
    public void Record_from_idle_starts_and_stops_the_stream_as_the_logging_switch_did()
    {
        _viewModel.IsRecording = true;

        Assert.True(_viewModel.IsLogging);
        Assert.True(_viewModel.IsRecording);
        Assert.False(_viewModel.IsPreviewing);
        Assert.True(LoggingManager.Instance.IsRecording);
        Assert.Equal(1, Starts);

        _viewModel.IsRecording = false;

        Assert.False(_viewModel.IsLogging);
        Assert.False(LoggingManager.Instance.Active);
        Assert.Equal(1, Stops);
    }

    /// <summary>The bench rig and other older writers of IsLogging still start a recording.</summary>
    [Fact]
    public void Writing_IsLogging_still_starts_a_recording()
    {
        _viewModel.IsLogging = true;

        Assert.True(_viewModel.IsRecording);
        Assert.True(LoggingManager.Instance.IsRecording);
    }

    /// <summary>A preview after a stopped preview does not leak into the next REC-from-idle start.</summary>
    [Fact]
    public void A_stopped_preview_does_not_turn_the_next_recording_into_a_preview()
    {
        Start();
        Start();

        _viewModel.IsRecording = true;

        Assert.True(_viewModel.IsRecording);
        Assert.True(LoggingManager.Instance.IsRecording);
    }

    [Fact]
    public void The_shortcut_records_during_a_preview()
    {
        Start();
        Assert.True(_viewModel.CanToggleLogging);

        _viewModel.ToggleLoggingCommand.Execute(null);

        Assert.True(_viewModel.IsRecording);
        Assert.True(_viewModel.IsLogging);
        Assert.Equal(1, Starts);
    }

    [Fact]
    public void An_update_can_install_during_a_preview_but_not_during_a_recording()
    {
        Start();
        Assert.NotEqual(UpdateBlocker.Logging, _viewModel.CurrentUpdateBlocker());

        _viewModel.IsRecording = true;
        Assert.Equal(UpdateBlocker.Logging, _viewModel.CurrentUpdateBlocker());
    }

    [Fact]
    public void Delete_all_is_blocked_by_a_recording_and_not_by_a_preview()
    {
        ILoggingSessionListHost host = _viewModel.LoggedData;
        Start();
        Assert.False(host.IsLoggingActive);

        _viewModel.IsRecording = true;
        Assert.True(host.IsLoggingActive);
    }

    /// <summary>ELAPSED counts the state the header shows: a recording's clock starts at zero.</summary>
    [Fact]
    public void Elapsed_restarts_when_recording_starts_and_stops_during_a_stream()
    {
        using var plot = new LivePlotFeed(_viewModel);
        Start();
        plot.Sample();
        _clock.Advance(TimeSpan.FromSeconds(90));
        Assert.Equal("00:01:30", _viewModel.LoggingElapsed);

        _viewModel.IsRecording = true;
        Assert.Equal("00:00:00", _viewModel.LoggingElapsed);
        _clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal("00:00:05", _viewModel.LoggingElapsed);

        _viewModel.IsRecording = false;
        Assert.Equal("00:00:00", _viewModel.LoggingElapsed);
    }

    [Fact]
    public void The_header_states_are_announced_on_each_transition()
    {
        var announced = new List<string?>();
        _viewModel.PropertyChanged += (_, e) => announced.Add(e.PropertyName);

        Start();
        Assert.Contains(nameof(DaqifiViewModel.IsPreviewing), announced);
        announced.Clear();

        _viewModel.IsRecording = true;
        Assert.Contains(nameof(DaqifiViewModel.IsRecording), announced);
        Assert.Contains(nameof(DaqifiViewModel.IsPreviewing), announced);
        announced.Clear();

        _viewModel.IsRecording = false;
        Assert.Contains(nameof(DaqifiViewModel.IsRecording), announced);
        Assert.Contains(nameof(DaqifiViewModel.IsPreviewing), announced);
    }
}

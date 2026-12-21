using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Daqifi.Avalonia.Views.Mobile;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// #1265: with no session listed, Logged Data said "Turn on REC in Live Graph" while REC was on.
/// The empty state now follows the recording, on the desktop and on the phone.
/// </summary>
/// <remarks>
/// In <see cref="AppHostCollection"/>, as <see cref="RecordingOutcomeNoticeTests"/>: the run setters
/// write through <c>LoggingManager.Instance</c>.
/// </remarks>
[Collection(AppHostCollection.Name)]
public sealed class NoSessionsStateTests : IDisposable
{
    private const string Idle = "NO SESSIONS";
    private const string Recording = "RECORDING IN PROGRESS";

    private readonly DaqifiViewModel _viewModel;
    private readonly RecordingStreamingDevice _device = new("Nq1-EMPTY-1265");

    public NoSessionsStateTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        LoggingManager.Instance.Active = false;
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        _viewModel = new DaqifiViewModel(new NullDialogService());
        _viewModel.ConnectedDevices.Add(_device);
    }

    public void Dispose()
    {
        try { _viewModel.IsLogging = false; } catch { /* best-effort cleanup */ }
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        _viewModel.Dispose();
    }

    [Fact]
    public void With_no_recording_it_says_how_to_record()
    {
        Assert.Equal(Idle, _viewModel.NoSessionsTitle);
        Assert.StartsWith("Turn on REC in Live Graph", _viewModel.NoSessionsText, StringComparison.Ordinal);
    }

    [Fact]
    public void It_follows_the_recording_on_and_off()
    {
        // What a bound TextBlock shows: the value read when the property was last announced.
        var title = _viewModel.NoSessionsTitle;
        var text = _viewModel.NoSessionsText;
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DaqifiViewModel.NoSessionsTitle)) { title = _viewModel.NoSessionsTitle; }
            if (e.PropertyName == nameof(DaqifiViewModel.NoSessionsText)) { text = _viewModel.NoSessionsText; }
        };

        _viewModel.IsRecording = true;
        Assert.Equal(Recording, title);
        Assert.Equal("The session shows here when you stop the recording.", text);

        _viewModel.IsRecording = false;
        Assert.Equal(Idle, title);
        Assert.StartsWith("Turn on REC", text, StringComparison.Ordinal);
    }

    /// <summary>A preview records nothing, so the instruction is right. REC on and off in it changes the state.</summary>
    [Fact]
    public void A_preview_still_says_how_to_record()
    {
        _viewModel.ToggleStreamCommand.Execute(null);
        Assert.True(_viewModel.IsPreviewing);
        Assert.Equal(Idle, _viewModel.NoSessionsTitle);

        _viewModel.IsRecording = true;
        Assert.Equal(Recording, _viewModel.NoSessionsTitle);

        _viewModel.IsRecording = false;
        Assert.True(_viewModel.IsPreviewing);
        Assert.Equal(Idle, _viewModel.NoSessionsTitle);
    }

    /// <summary>
    /// A recording on the SD card is not a session of this app, so the state must not promise one.
    /// Started by this app, or by a device that kept logging across a reconnect.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_sd_card_recording_says_to_import_it(bool startedHere)
    {
        if (startedHere)
        {
            _viewModel.SelectedLoggingMode = "Log to Device";
            Assert.True(_viewModel.IsLogToDeviceMode);
            _viewModel.IsRecording = true;
        }
        else
        {
            _device.StartSdCardLogging();
        }

        Assert.True(_viewModel.IsRecording);
        Assert.Equal(Recording, _viewModel.NoSessionsTitle);
        Assert.EndsWith("import it from DAQiFi SD CARD.", _viewModel.NoSessionsText, StringComparison.Ordinal);
    }

    /// <summary>
    /// The phone lists a running recording once its first samples are committed. Before that its
    /// list is empty, and the state must not tell the user to start a recording.
    /// </summary>
    [Fact]
    public async Task The_phone_state_follows_the_recording_at_each_load()
    {
        LoggingMode? recording = LoggingMode.Stream;
        var appLogs = new LoggedSessionsMobileViewModel(() => [], action => { action(); return Task.CompletedTask; }, () => recording);
        await WaitUntilLoadedAsync(appLogs);

        Assert.True(appLogs.HasNoSessions);
        Assert.Equal(Recording, appLogs.NoSessionsTitle);
        Assert.Equal("The session shows here when you stop the recording.", appLogs.NoSessionsText);

        recording = null;
        appLogs.RefreshSessions();
        await WaitUntilLoadedAsync(appLogs);

        Assert.Equal("NO LOGGED SESSIONS", appLogs.NoSessionsTitle);
        Assert.StartsWith("In Live Graph, turn on", appLogs.NoSessionsText, StringComparison.Ordinal);
    }

    private static async Task WaitUntilLoadedAsync(LoggedSessionsMobileViewModel appLogs)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!appLogs.Loaded || appLogs.IsBusy)
        {
            Assert.True(DateTime.UtcNow < deadline, "the APP LOGS load never finished");
            await Task.Delay(10);
        }
    }
}

using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;
using ConnectionManager = Daqifi.Desktop.ConnectionManager;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// #1318: after a recording to the SD card stops, the Live Graph says that it is saved and opens the
/// card's logs. It says "saved" only when the device confirmed the end of the log.
/// </summary>
/// <remarks>In <see cref="AppHostCollection"/>, as <see cref="RecordingOutcomeNoticeTests"/>.</remarks>
[Collection(AppHostCollection.Name)]
public sealed class SdRecordingOutcomeNoticeTests : IDisposable
{
    private readonly DaqifiViewModel _viewModel;
    private readonly ManualClock _clock = new();
    private readonly RecordingStreamingDevice _device = new("Nq1-SD-1318") { AnnouncesSdCardLogging = true };
    private readonly List<IStreamingDevice> _registered = [];

    public SdRecordingOutcomeNoticeTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        _viewModel = new DaqifiViewModel(new NullDialogService()) { LoggingClock = _clock };
        _viewModel.ConnectedDevices.Add(_device);
    }

    public void Dispose()
    {
        try { _viewModel.IsLogging = false; } catch { /* best-effort cleanup */ }
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        foreach (var device in _registered)
        {
            try { ConnectionManager.Instance.UnregisterConnectedDevice(device); }
            catch { /* best-effort cleanup */ }
        }

        _viewModel.Dispose();
    }

    private void StartSdRun()
    {
        _viewModel.SelectedLoggingMode = "Log to Device";
        _viewModel.IsRecording = true;
        Assert.True(_device.IsLoggingToSdCard);
    }

    [Fact]
    public void Rec_off_says_the_recording_is_saved_on_the_card_with_its_time()
    {
        StartSdRun();
        Assert.False(_viewModel.HasRecordingOutcome);
        _clock.Advance(TimeSpan.FromSeconds(8.6));

        _viewModel.IsRecording = false;

        Assert.False(_viewModel.IsLogging);
        Assert.Equal("Recording saved on the SD card (0:08).", _viewModel.RecordingOutcome);
        Assert.False(_viewModel.IsRecordingOutcomeWarning);
        Assert.True(_viewModel.CanOpenRecordingOutcome);
        Assert.Equal("OPEN SD CARD LOGS", _viewModel.OpenRecordingOutcomeLabel);
    }

    [Fact]
    public void The_notice_does_not_say_saved_until_the_device_answers()
    {
        var answer = new TaskCompletionSource<bool>();
        _device.SdStopConfirmation = _ => answer.Task;
        StartSdRun();

        _viewModel.IsRecording = false;

        Assert.Equal(DaqifiViewModel.SavingOnSdCardNotice, _viewModel.RecordingOutcome);
        Assert.False(_viewModel.CanOpenRecordingOutcome);

        answer.SetResult(true);

        Assert.StartsWith("Recording saved on the SD card", _viewModel.RecordingOutcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_stop_that_the_device_does_not_confirm_is_not_saved(bool throws)
    {
        _device.SdStopConfirmation = _ => throws
            ? Task.FromException<bool>(new IOException("gone"))
            : Task.FromResult(false);
        StartSdRun();

        _viewModel.IsRecording = false;

        Assert.Equal(DaqifiViewModel.SdCardNotConfirmedNotice, _viewModel.RecordingOutcome);
        Assert.True(_viewModel.IsRecordingOutcomeWarning);
        Assert.True(_viewModel.CanOpenRecordingOutcome);
    }

    [Fact]
    public void A_refused_stop_shows_no_notice()
    {
        StartSdRun();
        _device.Refusals["StopSdCardLogging"] = new InvalidOperationException("no answer");

        _viewModel.IsRecording = false;

        Assert.False(_viewModel.IsLogging);
        Assert.False(_viewModel.HasRecordingOutcome);
    }

    [Fact]
    public void One_refused_stop_of_two_shows_no_notice()
    {
        var other = new RecordingStreamingDevice("Nq1-SD-1318-B") { AnnouncesSdCardLogging = true };
        _viewModel.ConnectedDevices.Add(other);
        StartSdRun();
        other.Refusals["StopSdCardLogging"] = new InvalidOperationException("no answer");

        _viewModel.IsRecording = false;

        Assert.False(_viewModel.HasRecordingOutcome);
    }

    [Fact]
    public void Two_cards_are_both_named_and_one_that_does_not_confirm_is_enough_for_the_warning()
    {
        var other = new RecordingStreamingDevice("Nq1-SD-1318-B") { AnnouncesSdCardLogging = true };
        _viewModel.ConnectedDevices.Add(other);
        StartSdRun();
        _viewModel.IsRecording = false;
        Assert.Equal("Recording saved on 2 SD cards (0:00).", _viewModel.RecordingOutcome);

        other.SdStopConfirmation = _ => Task.FromResult(false);
        _viewModel.IsRecording = true;
        _viewModel.IsRecording = false;
        Assert.Equal(DaqifiViewModel.SdCardNotConfirmedNotice, _viewModel.RecordingOutcome);
    }

    /// <summary>An unplug during the run: the device is gone, so the app does not know the result.</summary>
    [Fact]
    public void A_device_that_is_lost_during_the_run_shows_no_notice()
    {
        StartSdRun();
        _device.LoseConnection();
        _viewModel.ConnectedDevices.Remove(_device);

        _viewModel.IsLogging = false;

        Assert.False(_viewModel.HasRecordingOutcome);
    }

    /// <summary>The device ended its log by itself, for example on a full card.</summary>
    [Fact]
    public void A_device_that_already_ended_its_log_shows_no_notice()
    {
        StartSdRun();
        _device.StopSdCardLogging();

        _viewModel.IsLogging = false;

        Assert.False(_viewModel.HasRecordingOutcome);
    }

    /// <summary>A log that ran before the app connected started at a time the app does not know.</summary>
    [Fact]
    public void A_log_that_this_app_did_not_start_gives_no_time()
    {
        var device = new RecordingStreamingDevice("Nq1-SD-EARLIER") { AnnouncesSdCardLogging = true };
        device.SwitchMode(DeviceMode.LogToDevice);
        device.StartSdCardLogging();
        _viewModel.ConnectedDevices.Remove(_device);
        _viewModel.ConnectedDevices.Add(device);
        _clock.Advance(TimeSpan.FromSeconds(30));

        _viewModel.IsLogging = false;

        Assert.Equal("Recording saved on the SD card.", _viewModel.RecordingOutcome);
    }

    [Fact]
    public void The_next_run_ends_the_question_and_an_old_answer_brings_no_notice_back()
    {
        var answer = new TaskCompletionSource<bool>();
        CancellationToken asked = default;
        _device.SdStopConfirmation = token => { asked = token; return answer.Task; };
        StartSdRun();
        _viewModel.IsRecording = false;
        Assert.False(asked.IsCancellationRequested);

        _viewModel.IsRecording = true;
        Assert.True(asked.IsCancellationRequested);
        Assert.False(_viewModel.HasRecordingOutcome);

        answer.SetResult(true);
        Assert.False(_viewModel.HasRecordingOutcome);
    }

    [Fact]
    public async Task Open_shows_the_sd_card_tab_for_the_device_that_recorded_and_reads_the_card_again()
    {
        var first = new RecordingStreamingDevice("Nq1-SD-FIRST");
        foreach (var device in new[] { first, _device })
        {
            ConnectionManager.Instance.RegisterConnectedDevice(device);
            _registered.Add(device);
        }

        using var logs = new DeviceLogsViewModel(null, null, update => update());
        SetDeviceLogs(logs);
        logs.SelectedDevice = first;
        StartSdRun();
        _viewModel.IsRecording = false;
        Assert.Equal(0, _device.SdCardListings);

        _viewModel.OpenRecordingOutcomeCommand.Execute(null);

        Assert.True(_viewModel.IsDeviceLogsTabSelected);
        Assert.Equal(1, _viewModel.SelectedIndex);
        Assert.False(_viewModel.HasRecordingOutcome);
        Assert.Same(_device, logs.SelectedDevice);

        // The pane shows: its view reports it, as DeviceLogsVisibility does.
        logs.SetViewVisible(true);
        await (logs.InitialRefreshTask ?? logs.StaleRefreshTask)!;
        Assert.Equal(1, _device.SdCardListings);
        Assert.Equal(0, first.SdCardListings);
    }

    /// <summary>After a stream recording, the button keeps its text and its place.</summary>
    [Fact]
    public void A_recording_to_the_computer_keeps_its_button()
    {
        _viewModel.ShowRecordingOutcome(new LoggingSession(91318, "Session 13"), Task.FromResult<long?>(12));

        Assert.True(_viewModel.CanOpenRecordingOutcome);
        Assert.Equal("OPEN IN LOGGED DATA", _viewModel.OpenRecordingOutcomeLabel);
    }

    /// <summary>The desktop start makes this view model; <c>InitializeMobile</c> does not.</summary>
    private void SetDeviceLogs(DeviceLogsViewModel logs) =>
        typeof(DaqifiViewModel).GetProperty(nameof(DaqifiViewModel.DeviceLogsViewModel))!.SetValue(_viewModel, logs);
}

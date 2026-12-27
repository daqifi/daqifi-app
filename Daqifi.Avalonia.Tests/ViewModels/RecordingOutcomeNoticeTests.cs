using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// #1224: after REC off, the Live Graph says what the recording saved and opens it in Logged Data.
/// A stopped live preview says nothing.
/// </summary>
/// <remarks>
/// In <see cref="AppHostCollection"/>, as <see cref="StreamPreviewShellTests"/>: the run setters
/// write through <c>LoggingManager.Instance</c>. The test device sends no samples, so a recording
/// that a test stops has none and is deleted. A session WITH samples starts a background count
/// that marshals with <c>Dispatcher.UIThread.Invoke</c>, which never returns without an app
/// lifetime (see <c>DeviceLostNoticeShellTests</c>), so the saved cases give the notice its save
/// task directly.
/// </remarks>
[Collection(AppHostCollection.Name)]
public sealed class RecordingOutcomeNoticeTests : IDisposable
{
    private readonly DaqifiViewModel _viewModel;
    private readonly RecordingStreamingDevice _device = new("Nq1-NOTICE-1224");
    private readonly LoggingSession _session = new(91224, "Session 12");

    public RecordingOutcomeNoticeTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _viewModel = new DaqifiViewModel(new NullDialogService());
        _viewModel.ConnectedDevices.Add(_device);
    }

    public void Dispose()
    {
        try { _viewModel.IsLogging = false; } catch { /* best-effort cleanup */ }
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
        LoggingManager.Instance.LoggingSessions.Remove(_session);
        _viewModel.Dispose();
    }

    private void StartOrStop() => _viewModel.ToggleStreamCommand.Execute(null);

    [Fact]
    public void Nothing_shows_before_a_recording()
    {
        Assert.False(_viewModel.HasRecordingOutcome);
        Assert.False(_viewModel.CanOpenRecordingOutcome);
    }

    [Fact]
    public void A_stopped_preview_shows_no_notice()
    {
        StartOrStop();
        StartOrStop();

        Assert.False(_viewModel.IsLogging);
        Assert.False(_viewModel.HasRecordingOutcome);
    }

    [Fact]
    public void Rec_off_after_rec_from_idle_with_no_samples_says_nothing_was_saved()
    {
        _viewModel.IsRecording = true;
        Assert.True(LoggingManager.Instance.IsRecording);

        _viewModel.IsRecording = false;

        Assert.False(_viewModel.IsLogging);
        Assert.Equal(DaqifiViewModel.NoSamplesRecordedNotice, _viewModel.RecordingOutcome);
        Assert.True(_viewModel.IsRecordingOutcomeWarning);
        Assert.False(_viewModel.CanOpenRecordingOutcome);
    }

    [Fact]
    public void Rec_off_during_a_preview_with_no_samples_says_nothing_was_saved_and_the_preview_continues()
    {
        StartOrStop();
        _viewModel.IsRecording = true;
        Assert.True(LoggingManager.Instance.IsRecording);

        _viewModel.IsRecording = false;

        Assert.True(_viewModel.IsPreviewing);
        Assert.Equal(DaqifiViewModel.NoSamplesRecordedNotice, _viewModel.RecordingOutcome);
    }

    [Fact]
    public void Stop_during_a_recording_also_shows_the_notice()
    {
        StartOrStop();
        _viewModel.IsRecording = true;

        StartOrStop();

        Assert.Equal(DaqifiViewModel.NoSamplesRecordedNotice, _viewModel.RecordingOutcome);
    }

    /// <summary>
    /// #1276 review: a recording that starts while a channel has scaling on with an expression the
    /// app refuses says so, with the channel's name, for both ways to start it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_recording_with_a_refused_scale_expression_names_the_channel(bool duringPreview)
    {
        var channel = new Daqifi.Desktop.Channel.AnalogChannel(_device, new Daqifi.Core.Channel.AnalogChannel(3))
        {
            Name = "Pressure",
            ScaleExpression = "x**2**3",
            IsScalingActive = true
        };
        LoggingManager.Instance.Subscribe(channel);
        try
        {
            if (duringPreview)
            {
                StartOrStop();
                Assert.False(_viewModel.HasRecordingOutcome);
            }

            _viewModel.IsRecording = true;

            Assert.StartsWith("Pressure: raw values, not scaled.", _viewModel.RecordingOutcome, StringComparison.Ordinal);
            Assert.True(_viewModel.IsRecordingOutcomeWarning);
            Assert.False(_viewModel.CanOpenRecordingOutcome);
        }
        finally
        {
            _viewModel.IsLogging = false;
            LoggingManager.Instance.Unsubscribe(channel);
        }
    }

    [Fact]
    public void The_notice_says_saving_then_the_committed_count_and_offers_open()
    {
        var save = new TaskCompletionSource<long?>();

        _viewModel.ShowRecordingOutcome(_session, save.Task);

        Assert.Equal("Saving Session 12…", _viewModel.RecordingOutcome);
        Assert.False(_viewModel.IsRecordingOutcomeWarning);
        Assert.False(_viewModel.CanOpenRecordingOutcome);

        save.SetResult(3824);

        Assert.Equal("Session 12 saved: 3,824 samples.", _viewModel.RecordingOutcome);
        Assert.False(_viewModel.IsRecordingOutcomeWarning);
        Assert.Same(_session, _viewModel.RecordingOutcomeSession);
        Assert.True(_viewModel.CanOpenRecordingOutcome);
    }

    [Fact]
    public void A_save_that_is_not_confirmed_warns_and_still_offers_open()
    {
        _viewModel.ShowRecordingOutcome(_session, Task.FromResult<long?>(null));

        Assert.Equal(
            "Session 12 could not be confirmed as saved. To check it, open it in Logged Data.",
            _viewModel.RecordingOutcome);
        Assert.True(_viewModel.IsRecordingOutcomeWarning);
        Assert.True(_viewModel.CanOpenRecordingOutcome);
    }

    [Fact]
    public void A_save_that_throws_is_reported_as_not_confirmed()
    {
        _viewModel.ShowRecordingOutcome(_session, Task.FromException<long?>(new InvalidOperationException("disk")));

        Assert.True(_viewModel.IsRecordingOutcomeWarning);
        Assert.StartsWith("Session 12 could not be confirmed as saved.", _viewModel.RecordingOutcome);
    }

    [Fact]
    public void Open_shows_logged_data_with_the_session_selected_and_closes_the_notice()
    {
        LoggingManager.Instance.LoggingSessions.Add(_session);
        _viewModel.SelectedIndex = DaqifiViewModel.LiveGraphTabIndex;
        _viewModel.LoggedData.SessionSearchText = "no such session";
        _viewModel.ShowRecordingOutcome(_session, Task.FromResult<long?>(12));

        _viewModel.OpenRecordingOutcomeCommand.Execute(null);

        Assert.Equal(DaqifiViewModel.LoggedDataTabIndex, _viewModel.SelectedIndex);
        Assert.Same(_session, _viewModel.LoggedData.SelectedLoggingSession);
        Assert.Equal(string.Empty, _viewModel.LoggedData.SessionSearchText);
        Assert.False(_viewModel.HasRecordingOutcome);
    }

    /// <summary>
    /// Review of PR #1244: the user left Logged Data on its SD card tab. OPEN shows ON THIS
    /// COMPUTER, which lists the recording.
    /// </summary>
    [Fact]
    public void Open_shows_the_computer_tab_after_the_sd_card_tab()
    {
        _viewModel.IsDeviceLogsTabSelected = true;
        Assert.False(_viewModel.IsComputerLogsTabSelected);
        _viewModel.ShowRecordingOutcome(_session, Task.FromResult<long?>(12));

        _viewModel.OpenRecordingOutcomeCommand.Execute(null);

        Assert.True(_viewModel.IsComputerLogsTabSelected);
        Assert.False(_viewModel.IsDeviceLogsTabSelected);
        Assert.Equal(DaqifiViewModel.LoggedDataTabIndex, _viewModel.SelectedIndex);
    }

    /// <summary>
    /// Review of PR #1244: while Logged Data loads another session, OPEN is disabled and keeps the
    /// notice. Before, it closed the notice and loaded nothing. It is enabled again after the load.
    /// </summary>
    [Fact]
    public void Open_is_disabled_while_logged_data_is_busy_and_keeps_the_notice()
    {
        LoggingManager.Instance.LoggingSessions.Add(_session);
        _viewModel.SelectedIndex = DaqifiViewModel.LiveGraphTabIndex;
        _viewModel.ShowRecordingOutcome(_session, Task.FromResult<long?>(12));
        var changes = 0;
        _viewModel.OpenRecordingOutcomeCommand.CanExecuteChanged += (_, _) => changes++;

        _viewModel.LoggedData.IsLoggedDataBusy = true;

        Assert.False(_viewModel.OpenRecordingOutcomeCommand.CanExecute(null));
        _viewModel.OpenRecordingOutcomeCommand.Execute(null);
        Assert.True(_viewModel.HasRecordingOutcome);
        Assert.Equal(DaqifiViewModel.LiveGraphTabIndex, _viewModel.SelectedIndex);
        Assert.NotSame(_session, _viewModel.LoggedData.SelectedLoggingSession);

        _viewModel.LoggedData.IsLoggedDataBusy = false;

        Assert.Equal(2, changes);
        Assert.True(_viewModel.OpenRecordingOutcomeCommand.CanExecute(null));
    }

    [Fact]
    public void Open_is_disabled_while_the_notice_saves_or_after_no_samples()
    {
        _viewModel.ShowRecordingOutcome(_session, new TaskCompletionSource<long?>().Task);
        Assert.False(_viewModel.OpenRecordingOutcomeCommand.CanExecute(null));

        _viewModel.ShowRecordingOutcome(_session, null);
        Assert.False(_viewModel.OpenRecordingOutcomeCommand.CanExecute(null));
    }

    [Fact]
    public void Open_after_the_session_was_deleted_only_shows_logged_data()
    {
        _viewModel.ShowRecordingOutcome(_session, Task.FromResult<long?>(12));

        _viewModel.OpenRecordingOutcomeCommand.Execute(null);

        Assert.Equal(DaqifiViewModel.LoggedDataTabIndex, _viewModel.SelectedIndex);
        Assert.NotSame(_session, _viewModel.LoggedData.SelectedLoggingSession);
        Assert.False(_viewModel.HasRecordingOutcome);
    }

    [Fact]
    public void A_closed_notice_does_not_come_back_when_its_save_ends()
    {
        var save = new TaskCompletionSource<long?>();
        _viewModel.ShowRecordingOutcome(_session, save.Task);

        _viewModel.DismissRecordingOutcomeCommand.Execute(null);
        save.SetResult(10);

        Assert.False(_viewModel.HasRecordingOutcome);
        Assert.Null(_viewModel.RecordingOutcomeSession);
    }

    [Fact]
    public void The_next_start_removes_the_notice()
    {
        _viewModel.ShowRecordingOutcome(_session, Task.FromResult<long?>(12));

        StartOrStop();

        Assert.True(_viewModel.IsPreviewing);
        Assert.False(_viewModel.HasRecordingOutcome);
    }

    [Fact]
    public void Rec_on_during_a_preview_removes_the_notice()
    {
        StartOrStop();
        _viewModel.ShowRecordingOutcome(_session, Task.FromResult<long?>(12));

        _viewModel.IsRecording = true;

        Assert.True(_viewModel.IsRecording);
        Assert.False(_viewModel.HasRecordingOutcome);
    }
}

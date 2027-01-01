using System.Collections.Specialized;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.Services;
using Daqifi.Desktop.ViewModels;
using Xunit;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;
using IStreamingDevice = Daqifi.Desktop.Device.IStreamingDevice;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #1286: the delete button of a row in the DAQiFi SD card list. It asks first, it deletes by
/// the device path, and the row stays until the device confirms the delete.
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class DeviceLogsDeleteTests : IDisposable
{
    private const string TheName = "log_20261221_101500.bin";

    private readonly SdCardFile _first = new() { FileName = TheName, RelativePath = "P001/" + TheName, SizeInBytes = 1_468_006 };
    private readonly SdCardFile _second = new() { FileName = TheName, RelativePath = "P002/" + TheName, SizeInBytes = 10_752 };

    private readonly List<IStreamingDevice> _registered = [];
    private readonly List<DeviceLogsViewModel> _panes = [];
    private readonly List<string> _deleted = [];
    private readonly RecordingMessageBox _dialogs = new();

    public void Dispose()
    {
        foreach (var pane in _panes) { pane.Dispose(); }
        foreach (var device in _registered)
        {
            try { ConnectionManager.Instance.UnregisterConnectedDevice(device); }
            catch { /* best-effort cleanup */ }
        }
    }

    #region The question
    [Fact]
    public async Task It_asks_first_and_says_which_log_its_size_and_that_it_is_final()
    {
        var (vm, _) = await Pane();

        var delete = vm.DeleteFileCommand.ExecuteAsync(_first);

        Assert.True(vm.ConfirmOverlay.IsOpen);
        Assert.True(vm.ConfirmOverlay.AffirmativeIsDestructive);
        Assert.Equal("DELETE", vm.ConfirmOverlay.AffirmativeLabel);
        Assert.Equal("Delete log from the SD card?", vm.ConfirmOverlay.Title);
        Assert.Equal(
            $"{TheName} (P001)\nSize: 1.4 MB\n\nYou cannot undo this. The app does not show this log as imported. If you need the data, import the log first.",
            vm.ConfirmOverlay.Message);
        Assert.Empty(_deleted);

        vm.ConfirmOverlay.NegativeCommand.Execute(null);
        await delete;

        Assert.Empty(_deleted);
        Assert.Equal([_first, _second], vm.DeviceFiles);
        Assert.False(vm.HasImportOutcome);
    }

    [Fact]
    public void A_log_with_no_known_size_says_so() =>
        Assert.StartsWith("a.bin\nSize: unknown\n", DeviceLogsViewModel.DeleteQuestion(new SdCardFile { FileName = "a.bin" }));

    /// <summary>The desktop shell shares one overlay, so an open question is never replaced.</summary>
    [Fact]
    public async Task A_second_delete_does_not_replace_an_open_question()
    {
        var (vm, _) = await Pane();
        var first = vm.DeleteFileCommand.ExecuteAsync(_first);

        // Around the command, which refuses a second run by itself while the first one waits.
        var other = vm.ConfirmOverlay.ShowAsync("Other", "question");
        Assert.True((await Task.WhenAny(first, Task.Delay(5000))) == first);
        await vm.DeleteFileCommand.ExecuteAsync(_second).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("Other", vm.ConfirmOverlay.Title);
        Assert.False(other.IsCompleted);
        Assert.Empty(_deleted);
    }
    #endregion

    #region A delete that succeeds
    /// <summary>#1085: two folders hold the same name. Only the path says which log to delete.</summary>
    [Fact]
    public async Task The_device_is_given_the_path_of_the_row_and_the_other_log_stays()
    {
        var (vm, device) = await Pane();

        await DeleteAndConfirm(vm, _second);

        Assert.Equal(["P002/" + TheName], _deleted);
        Assert.Equal([_first], vm.DeviceFiles);
        Assert.Equal(2, device.SdCardListings);
        Assert.Equal(SdCardState.Ok, vm.SdCardState);
        AssertSaysDeleted(vm, "P002");
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task The_row_stays_until_the_device_confirms_and_the_overlay_has_no_cancel()
    {
        var (vm, device) = await Pane();
        var started = new TaskCompletionSource();
        var confirm = new TaskCompletionSource();
        device.OnDelete = async path =>
        {
            started.SetResult();
            await confirm.Task;
            Remove(device, path);
        };

        var delete = DeleteAndConfirm(vm, _first);
        await started.Task;

        Assert.Equal([_first, _second], vm.DeviceFiles);
        Assert.True(vm.IsBusy);
        Assert.Equal($"Deleting {TheName} (P001)...", vm.BusyMessage);
        Assert.False(vm.CanCancelBusyOperation);
        Assert.False(vm.DeleteFileCommand.CanExecute(_second));

        confirm.SetResult();
        await delete;

        Assert.Equal([_second], vm.DeviceFiles);
        Assert.True(vm.DeleteFileCommand.CanExecute(_second));
    }

    [Fact]
    public async Task A_disconnect_right_after_the_device_confirmed_sends_no_listing()
    {
        var (vm, device) = await Pane();
        device.OnDelete = _ =>
        {
            device.DisconnectByUser();
            return Task.CompletedTask;
        };

        await DeleteAndConfirm(vm, _first);

        Assert.Equal(1, device.SdCardListings);
        Assert.Equal(SdCardState.Unknown, vm.SdCardState);
        Assert.False(vm.HasImportOutcome);
    }

    [Fact]
    public async Task Deleting_the_last_log_shows_the_empty_state()
    {
        var (vm, _) = await Pane(_first);

        await DeleteAndConfirm(vm, _first);

        Assert.Empty(vm.DeviceFiles);
        Assert.True(vm.HasNoFiles);
    }
    #endregion

    #region A delete that fails
    /// <summary>The device refused. The reformat advice must not show: it erases every other log.</summary>
    [Fact]
    public async Task A_refused_delete_keeps_the_row_and_says_why()
    {
        var (vm, device) = await Pane();
        device.OnDelete = _ => throw new SdCardOperationException(
            "The SD card delete operation failed: -200,\"Execution error\"", [], "-200,\"Execution error\"");

        await DeleteAndConfirm(vm, _first);

        Assert.Equal([_first, _second], vm.DeviceFiles);
        Assert.Equal(SdCardState.Ok, vm.SdCardState);
        Assert.StartsWith($"Could not delete {TheName} (P001). It is still on the SD card.\n\n", vm.ImportOutcomeMessage);
        Assert.Contains("Execution error", vm.ImportOutcomeMessage);
        Assert.DoesNotContain("format", vm.ImportOutcomeMessage);
        Assert.True(vm.ImportOutcomeIsFailure);
        Assert.Equal("Delete Failed", vm.ImportOutcomeTitle);
        Assert.Equal([("Delete Failed", vm.ImportOutcomeMessage)], _dialogs.Shown);
        Assert.False(vm.IsBusy);
    }

    /// <summary>Core completes when the device gave no error, also if the log is still listed.</summary>
    [Fact]
    public async Task A_log_that_is_still_there_with_no_error_is_reported()
    {
        var (vm, device) = await Pane();
        device.OnDelete = _ => Task.CompletedTask;

        await DeleteAndConfirm(vm, _first);

        Assert.Equal([_first, _second], vm.DeviceFiles);
        Assert.Equal(
            $"Could not delete {TheName} (P001). It is still on the SD card. The device reported no error.",
            vm.ImportOutcomeMessage);
        Assert.Equal("Delete Failed", vm.ImportOutcomeTitle);
        Assert.Single(_dialogs.Shown);
    }

    /// <summary>
    /// The rows stay on the screen while the card is listed again, so a user at the end of a long list
    /// keeps the place (#1347). A failed listing then removes them.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_rows_stay_during_a_new_listing(bool delete)
    {
        var (vm, device) = await Pane();
        device.OnDelete = path =>
        {
            Remove(device, path);
            return Task.CompletedTask;
        };
        bool? shown = null;
        var rows = 0;
        device.OnSdListing = () => (shown, rows) = (vm.HasFiles, vm.DeviceFiles.Count);

        await (delete ? DeleteAndConfirm(vm, _first) : vm.RefreshFilesCommand.ExecuteAsync(null));

        Assert.True(shown);
        Assert.Equal(2, rows);
        Assert.Equal(device.SdCardFiles, vm.DeviceFiles);

        device.SdListingRefusal = new SdCardListIncompleteException([]);
        await vm.RefreshFilesCommand.ExecuteAsync(null);

        Assert.True(vm.HasSdCardError);
        Assert.Empty(vm.DeviceFiles);
    }

    /// <summary>The delete is confirmed but the new listing fails: the pane says that, and only that.</summary>
    [Fact]
    public async Task A_listing_that_fails_after_the_delete_is_not_a_failed_delete()
    {
        var (vm, device) = await Pane();
        device.OnDelete = _ => Task.CompletedTask;
        device.SdListingRefusal = new SdCardListIncompleteException([]);

        await DeleteAndConfirm(vm, _first);

        Assert.True(vm.HasSdCardError);
        Assert.Empty(vm.DeviceFiles);
        Assert.False(vm.HasImportOutcome);
    }

    /// <summary>The device deleted the log and the reply was lost. The card has the last word.</summary>
    [Fact]
    public async Task A_log_that_is_gone_after_an_error_is_not_reported_as_a_failure()
    {
        var (vm, device) = await Pane();
        device.OnDelete = path =>
        {
            Remove(device, path);
            throw new SdCardListIncompleteException([]);
        };

        await DeleteAndConfirm(vm, _first);

        Assert.Equal([_second], vm.DeviceFiles);
        AssertSaysDeleted(vm, "P001");
    }

    /// <summary>A log that is missing from a list of a part of the card can still be on it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_log_that_is_missing_from_a_partial_list_is_not_reported_as_deleted(bool deleteThrows)
    {
        var (vm, device) = await Pane();
        device.OnDelete = path =>
        {
            Remove(device, path);
            device.IsSdCardListPartial = true;
            return deleteThrows ? throw new SdCardListIncompleteException([]) : Task.CompletedTask;
        };

        await DeleteAndConfirm(vm, _first);

        Assert.StartsWith($"The app could not confirm that {TheName} (P001) was deleted.", vm.ImportOutcomeMessage);
    }

    [Fact]
    public async Task With_no_answer_at_all_the_rows_stay_and_the_result_is_not_known()
    {
        var (vm, device) = await Pane();
        device.OnDelete = _ => throw new SdCardListIncompleteException([]);
        device.SdListingRefusal = new SdCardListIncompleteException([]);

        await DeleteAndConfirm(vm, _first);

        Assert.Equal([_first, _second], vm.DeviceFiles);
        Assert.StartsWith($"The app could not confirm that {TheName} (P001) was deleted.\n\n", vm.ImportOutcomeMessage);
        Assert.EndsWith("To see if the log is still on the SD card, refresh the file list.", vm.ImportOutcomeMessage);
        Assert.Single(_dialogs.Shown);
    }

    [Fact]
    public async Task A_disconnect_during_the_delete_says_that_the_result_is_not_known()
    {
        var (vm, device) = await Pane();
        device.OnDelete = _ =>
        {
            device.DisconnectByUser();
            throw new Daqifi.Core.Device.DeviceNotConnectedException();
        };

        await DeleteAndConfirm(vm, _first);

        Assert.Equal(1, device.SdCardListings);
        Assert.Empty(vm.DeviceFiles);
        Assert.StartsWith($"The app could not confirm that {TheName} (P001) was deleted.", vm.ImportOutcomeMessage);
        Assert.Contains("Reconnect", vm.ImportOutcomeMessage);
        Assert.Single(_dialogs.Shown);
        Assert.False(vm.IsBusy);
    }

    /// <summary>A stream started while the question was open: nothing was sent, so nothing is listed.</summary>
    [Fact]
    public async Task A_delete_that_the_app_did_not_send_keeps_the_rows_and_sends_no_listing()
    {
        var (vm, device) = await Pane();
        device.OnDelete = _ => throw new SdOperationBlockedException(SdOperationBlockedReason.Streaming);

        await DeleteAndConfirm(vm, _first);

        Assert.Equal(1, device.SdCardListings);
        Assert.Equal([_first, _second], vm.DeviceFiles);
        Assert.StartsWith($"{TheName} (P001) was not deleted.\n\n", vm.ImportOutcomeMessage);
        Assert.Single(_dialogs.Shown);
    }

    /// <summary>The card can go after the delete and before the listing, so the result is not known.</summary>
    [Fact]
    public async Task With_no_card_the_pane_shows_that_and_the_result_is_not_known()
    {
        var (vm, device) = await Pane();
        device.OnDelete = path =>
        {
            Remove(device, path);
            throw new SdCardNotPresentException(rawDeviceResponse: []);
        };

        await DeleteAndConfirm(vm, _first);

        Assert.True(vm.HasSdCardNotPresent);
        Assert.Equal(1, device.SdCardListings);
        Assert.StartsWith($"The app could not confirm that {TheName} (P001) was deleted.", vm.ImportOutcomeMessage);
        Assert.EndsWith("put the same card back and refresh the file list.", vm.ImportOutcomeMessage);
    }

    /// <summary>The device went away while its card was read again: its old rows must not come back.</summary>
    [Fact]
    public async Task A_disconnect_during_the_second_look_leaves_no_rows()
    {
        var (vm, device) = await Pane();
        device.OnDelete = _ => throw new SdCardListIncompleteException([]);
        device.OnSdListing = device.DisconnectByUser;

        await DeleteAndConfirm(vm, _first);

        Assert.Empty(vm.DeviceFiles);
        Assert.Equal(SdCardState.Unknown, vm.SdCardState);
    }

    /// <summary>
    /// The end of a delete must not change the pane of the device selected since. That one is on
    /// WiFi, which the app does not list by itself, so nothing would put a wrong pane right.
    /// </summary>
    [Theory]
    [InlineData("deleted")]
    [InlineData("no card")]
    [InlineData("no answer")]
    public async Task The_end_of_a_delete_leaves_the_pane_of_another_device_alone(string end)
    {
        var (vm, device) = await Pane();
        var other = new RecordingStreamingDevice("OTHER", ConnectionType.Wifi) { SupportsSdOverWifi = true };
        Register(other);
        device.OnDelete = async _ =>
        {
            await Task.Yield();
            vm.SelectedDevice = other;
            if (end == "no card") { throw new SdCardNotPresentException(rawDeviceResponse: []); }
            if (end == "no answer") { throw new SdCardListIncompleteException([]); }
        };

        await DeleteAndConfirm(vm, _first);

        Assert.Empty(vm.DeviceFiles);
        Assert.Equal(SdCardState.Unknown, vm.SdCardState);
        Assert.True(vm.HasWifiRefreshPrompt);
        // Only "no answer" has a reason to read the first card again.
        Assert.Equal(end == "no answer" ? 2 : 1, device.SdCardListings);
    }

    #endregion

    #region The rows that stay
    /// <summary>
    /// A list that is cleared scrolls to its start. So a delete takes away its row only, also when the
    /// listing has new objects for the other logs, as the device gives.
    /// </summary>
    [Fact]
    public async Task A_delete_takes_away_its_row_and_does_not_clear_the_list()
    {
        var (vm, device) = await Pane();
        var changes = new List<NotifyCollectionChangedAction>();
        vm.DeviceFiles.CollectionChanged += (_, e) => changes.Add(e.Action);
        device.OnDelete = path =>
        {
            device.SdCardFiles = [.. device.SdCardFiles.Where(f => f.RelativePath != path).Select(f => Copy(f, f.SizeInBytes))];
            return Task.CompletedTask;
        };

        await DeleteAndConfirm(vm, _first);

        Assert.Equal([NotifyCollectionChangedAction.Remove], changes);
        Assert.Same(_second, Assert.Single(vm.DeviceFiles));
    }

    /// <summary>The new listing has the last word: a log with another size, or a new log, shows.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_listing_with_other_logs_replaces_the_rows(bool newLog)
    {
        var (vm, device) = await Pane();
        device.SdCardFiles = newLog
            ? [.. device.SdCardFiles, new SdCardFile { FileName = "log_new.bin", SizeInBytes = 7 }]
            : [Copy(_first, 7), _second];

        await vm.RefreshFilesCommand.ExecuteAsync(null);

        Assert.Equal(device.SdCardFiles.Select(f => (f.RelativePath, f.SizeInBytes)).Order(),
            vm.DeviceFiles.Select(f => (f.RelativePath, f.SizeInBytes)).Order());
    }

    private static SdCardFile Copy(SdCardFile file, long? size) => new()
    {
        FileName = file.FileName, RelativePath = file.RelativePath, CreatedDate = file.CreatedDate, SizeInBytes = size,
    };
    #endregion

    #region What closes the question
    [Theory]
    [InlineData("disconnect")]
    [InlineData("hide")]
    [InlineData("other device")]
    [InlineData("refresh")]
    public async Task The_question_closes_when_its_row_goes_away(string how)
    {
        var (vm, device) = await Pane();
        var delete = vm.DeleteFileCommand.ExecuteAsync(_first);
        Assert.True(vm.ConfirmOverlay.IsOpen);

        switch (how)
        {
            case "disconnect": device.DisconnectByUser(); break;
            case "hide": vm.SetViewVisible(false); break;
            case "other device":
                var other = new RecordingStreamingDevice("OTHER");
                Register(other);
                vm.SelectedDevice = other;
                break;
            default: await vm.RefreshFilesCommand.ExecuteAsync(null); break;
        }

        Assert.False(vm.ConfirmOverlay.IsOpen);
        await delete;
        Assert.Empty(_deleted);
    }

    /// <summary>The desktop shares the overlay: a question of the other half is not ours to close.</summary>
    [Fact]
    public async Task A_question_of_another_pane_stays_open_when_the_list_changes()
    {
        var (vm, _) = await Pane();
        var other = vm.ConfirmOverlay.ShowAsync("Delete session?", "x");

        vm.SetViewVisible(false);
        vm.DeviceFiles.Clear();

        Assert.True(vm.ConfirmOverlay.IsOpen);
        Assert.False(other.IsCompleted);
    }

    [Fact]
    public async Task A_yes_is_dropped_when_another_operation_started_behind_the_question()
    {
        var (vm, _) = await Pane();
        var delete = vm.DeleteFileCommand.ExecuteAsync(_first);
        vm.IsBusy = true;

        vm.ConfirmOverlay.AffirmativeCommand.Execute(null);
        await delete;

        Assert.Empty(_deleted);
    }

    /// <summary>
    /// The answer reaches the command one turn after the click. A row that went away in that turn
    /// must not be deleted.
    /// </summary>
    [Fact]
    public async Task A_yes_is_dropped_when_the_row_went_away_before_the_delete_starts()
    {
        var (vm, _) = await Pane();
        var context = new QueueingContext();
        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        Task delete;
        try { delete = vm.DeleteFileCommand.ExecuteAsync(_first); }
        finally { SynchronizationContext.SetSynchronizationContext(before); }

        vm.ConfirmOverlay.AffirmativeCommand.Execute(null);
        vm.DeviceFiles.Clear();
        await context.RunUntil(delete);

        Assert.Empty(_deleted);
        Assert.False(vm.HasImportOutcome);
    }
    #endregion

    #region When the button is off
    [Fact]
    public async Task The_button_is_off_during_a_recording_and_on_after_it()
    {
        var (vm, device) = await Pane();
        var changes = 0;
        vm.DeleteFileCommand.CanExecuteChanged += (_, _) => changes++;
        Assert.True(vm.DeleteFileCommand.CanExecute(_first));

        device.StartSdCardLogging();
        Assert.False(vm.DeleteFileCommand.CanExecute(_first));
        Assert.True(changes > 0);

        changes = 0;
        device.StopSdCardLogging();
        Assert.True(vm.StaleRefreshTask is not null);
        await vm.StaleRefreshTask!;
        Assert.True(vm.DeleteFileCommand.CanExecute(_first));
        Assert.True(changes > 0);
    }

    /// <summary>The real device announces a stream start only through its running rate.</summary>
    [Fact]
    public async Task The_button_is_off_during_a_stream()
    {
        var device = new DroppableTestDevice("STREAMS", ConnectionType.Usb) { PretendConnectSucceeds = true };
        device.Connect();
        Register(device);
        var vm = Open();
        await vm.InitialRefreshTask!;
        Assert.True(vm.DeleteFileCommand.CanExecute(_first));
        var changes = 0;
        vm.DeleteFileCommand.CanExecuteChanged += (_, _) => changes++;

        device.IsStreaming = true;
        device.Announce(nameof(IStreamingDevice.RunningStreamingFrequency));

        Assert.False(vm.DeleteFileCommand.CanExecute(_first));
        Assert.Equal(1, changes);
    }

    [Fact]
    public async Task The_button_is_off_during_another_operation_and_with_no_card_access()
    {
        var (vm, device) = await Pane();

        vm.IsBusy = true;
        Assert.False(vm.DeleteFileCommand.CanExecute(_first));
        vm.IsBusy = false;
        Assert.True(vm.DeleteFileCommand.CanExecute(_first));

        device.DisconnectByUser();
        Assert.False(vm.DeleteFileCommand.CanExecute(_first));
    }
    #endregion

    #region Helpers
    /// <summary>A good delete says so (on the phone the row can be out of sight), with no dialog.</summary>
    private void AssertSaysDeleted(DeviceLogsViewModel vm, string folder)
    {
        Assert.Equal($"{TheName} ({folder}) was deleted from the SD card.", vm.ImportOutcomeMessage);
        Assert.Equal("Log Deleted", vm.ImportOutcomeTitle);
        Assert.False(vm.ImportOutcomeIsFailure);
        Assert.Empty(_dialogs.Shown);
    }

    private async Task DeleteAndConfirm(DeviceLogsViewModel vm, SdCardFile file)
    {
        var delete = vm.DeleteFileCommand.ExecuteAsync(file);
        Assert.True(vm.ConfirmOverlay.IsOpen);
        vm.ConfirmOverlay.AffirmativeCommand.Execute(null);
        await delete;
    }

    private async Task<(DeviceLogsViewModel, RecordingStreamingDevice)> Pane(params SdCardFile[] files)
    {
        var device = new RecordingStreamingDevice("1286")
        {
            AnnouncesSdCardLogging = true,
            SdCardFiles = files.Length > 0 ? files : [_first, _second],
        };
        device.OnDelete = path =>
        {
            _deleted.Add(path);
            Remove(device, path);
            return Task.CompletedTask;
        };
        Register(device);
        var vm = Open();
        await vm.InitialRefreshTask!;
        Assert.Equal(device.SdCardFiles, vm.DeviceFiles);
        return (vm, device);
    }

    private DeviceLogsViewModel Open()
    {
        var vm = new DeviceLogsViewModel(new RecordingAppLogger(), null, _dialogs);
        _panes.Add(vm);
        vm.SetViewVisible(true);
        return vm;
    }

    private void Register(IStreamingDevice device)
    {
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
    }

    private static void Remove(RecordingStreamingDevice device, string path) =>
        device.SdCardFiles = [.. device.SdCardFiles.Where(file => file.RelativePath != path)];

    /// <summary>Holds what a UI thread would run later, until the test runs it.</summary>
    private sealed class QueueingContext : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _work = new();

        public override void Post(SendOrPostCallback d, object? state) => _work.Enqueue(() => d(state));

        internal async Task RunUntil(Task task)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!task.IsCompleted && DateTime.UtcNow < deadline)
            {
                if (_work.TryDequeue(out var work)) { work(); } else { await Task.Delay(5); }
            }

            await task.WaitAsync(TimeSpan.FromSeconds(1));
        }
    }

    private sealed class RecordingMessageBox : IMessageBoxService
    {
        internal List<(string Caption, string Text)> Shown { get; } = [];

        public Task<MessageBoxResult> ShowAsync(
            string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon)
        {
            Shown.Add((caption, messageBoxText));
            return Task.FromResult(MessageBoxResult.OK);
        }
    }
    #endregion
}

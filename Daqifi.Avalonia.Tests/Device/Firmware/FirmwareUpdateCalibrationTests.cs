using Daqifi.Core.Device;
using Daqifi.Core.Device.Network;
using Daqifi.Core.Firmware;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Device.SerialDevice;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device.Firmware;

/// <summary>
/// An update over an old bootloader erases the calibration of the board, the one of the factory too. The
/// app saves it to a file before the write and puts it back after it. The board here is a fake one of Core's
/// interface; what Core sends to a board is tested in Core.
/// </summary>
public sealed class FirmwareUpdateCalibrationTests : IDisposable
{
    private const string Serial = "1234";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly IReadOnlyList<AdcChannelCalibration> Factory = Bank(1.0021);
    private static readonly IReadOnlyList<AdcChannelCalibration> User = Bank(1.5);

    private readonly FakeFirmwareUpdateHost _host = new();
    private readonly FakeFirmwareUpdateService _updates = new();
    private readonly RecordingAppLogger _logger = new();
    private readonly FakeBoard _board = new();
    private readonly CapturingTransport _transport = new();
    private readonly TestCoreDevice _core;
    private readonly SerialStreamingDevice _device;
    private readonly string _directory = Directory.CreateTempSubdirectory("daqifi-calibration-tests").FullName;

    public FirmwareUpdateCalibrationTests()
    {
        _core = new TestCoreDevice("core", _transport, NullLogger.Instance);
        _core.Connect();
        _device = new SerialStreamingDevice("COM-TEST", _core) { NetworkRestartWaitEnd = _transport.LanApplySent };
        _device.Metadata = _device.Metadata with { PartNumber = "Nq1" };
        _device.DeviceType = DeviceType.Nyquist1;
        _device.DeviceSerialNo = Serial;
        _host.SelectedDevice = _device;
        _host.SetConnectedDevices(_device);
    }

    public void Dispose()
    {
        _transport.CloseStream();
        _core.Dispose();
        _transport.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task An_erased_calibration_is_restored_and_the_user_is_told()
    {
        _board.Factory = Factory;
        _board.User = User;
        var fileWasThere = false;
        _updates.OnPic32Flash = () =>
        {
            fileWasThere = Files().Length == 1;
            _board.Erase();
        };

        await UpdateAsync();

        Assert.True(fileWasThere);
        Assert.Equal(Factory, _board.Factory);
        Assert.Equal(User, _board.User);
        Assert.Contains("The app restored it", Assert.Single(_host.SuccessMessages), StringComparison.Ordinal);
        Assert.DoesNotContain("Calibrate it again", _host.SuccessMessages[0], StringComparison.Ordinal);
        Assert.Empty(Files());
        Assert.Empty(CalibrationNotices());
        Assert.Contains(FirmwareUpdateCoordinator.SavingCalibrationStatus, _host.StatusWrites);
    }

    [Fact]
    public async Task A_calibration_that_the_update_kept_is_not_mentioned()
    {
        _board.Factory = Factory;

        await UpdateAsync();

        Assert.DoesNotContain("calibration", Assert.Single(_host.SuccessMessages), StringComparison.Ordinal);
        Assert.Empty(Files());
    }

    [Fact]
    public async Task A_board_with_no_calibration_leaves_no_file_and_no_text()
    {
        await UpdateAsync();

        Assert.DoesNotContain("calibration", Assert.Single(_host.SuccessMessages), StringComparison.Ordinal);
        Assert.Equal(0, _board.Restores);
        Assert.Empty(Files());
    }

    [Fact]
    public async Task A_calibration_that_differs_after_the_update_stays_and_the_file_is_kept_aside()
    {
        _board.Factory = Factory;
        _updates.OnPic32Flash = () => _board.Factory = Bank(1.7);

        await UpdateAsync();

        Assert.Equal(Bank(1.7), _board.Factory);
        Assert.Contains("another calibration", Assert.Single(_host.SuccessMessages), StringComparison.Ordinal);
        Assert.Contains(".not-used-", Assert.Single(Files()), StringComparison.Ordinal);
        Assert.Empty(CalibrationNotices());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task When_the_calibration_cannot_be_read_the_user_decides(bool yes)
    {
        _board.ReadFailure = new InvalidOperationException("No answer.");
        _host.Answer = true;
        var coordinator = Coordinator(new AnsweringHost(yes));

        await coordinator.UploadFirmwareAsync().WaitAsync(Timeout);

        var host = (AnsweringHost)_usedHost!;
        Assert.Contains("could not save the calibration", host.LastMessage, StringComparison.Ordinal);
        Assert.Equal(yes ? 1 : 0, _updates.Pic32FlashCount);
        Assert.False(host.IsFirmwareUploading);
        Assert.Equal(0, _board.Restores);
    }

    [Fact]
    public async Task After_a_failed_restore_the_notification_restores_it()
    {
        _board.Factory = Factory;
        _updates.OnPic32Flash = _board.Erase;
        _board.RestoreFailure = new InvalidOperationException("No answer.");

        await UpdateAsync();

        Assert.Contains("could not restore the calibration", Assert.Single(_host.ErrorMessages), StringComparison.Ordinal);
        Assert.Null(_board.Factory);
        var notice = Assert.Single(CalibrationNotices());
        Assert.Equal(FirmwareUpdateMessages.RestoreCalibrationActionText, notice.ActionText);

        _board.RestoreFailure = null;
        await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)notice.Action!).ExecuteAsync(null).WaitAsync(Timeout);

        Assert.Equal(Factory, _board.Factory);
        Assert.Contains("The app restored it", _host.SuccessMessages.Last(), StringComparison.Ordinal);
        Assert.Empty(CalibrationNotices());
        Assert.Empty(Files());
    }

    /// <summary>The app closes, or the write fails, after the erase. The file is what is left.</summary>
    [Fact]
    public async Task After_an_update_that_failed_the_next_connect_offers_the_calibration()
    {
        _board.Factory = Factory;
        _updates.OnPic32Flash = _board.Erase;
        _updates.Pic32Failure = new IOException("The link broke.");
        await UpdateAsync();
        _host.Notifications.Clear();

        var next = Coordinator(_host);
        next.OfferCalibrationRestore(_device);
        next.OfferCalibrationRestore(_device);

        Assert.Single(CalibrationNotices());
        await next.RestoreSavedCalibrationAsync(_device).WaitAsync(Timeout);
        Assert.Equal(Factory, _board.Factory);
        next.OfferCalibrationRestore(_device);
        Assert.Empty(CalibrationNotices());
    }

    /// <summary>The second update finds an empty board. It must not lose what the first one saved.</summary>
    [Fact]
    public async Task A_second_update_restores_what_the_first_one_saved()
    {
        _board.Factory = Factory;
        _updates.OnPic32Flash = _board.Erase;
        _updates.Pic32Failure = new IOException("The link broke.");
        await UpdateAsync();
        // Calibrated by the user in the meantime.
        _board.User = User;

        _updates.Pic32Failure = null;
        await UpdateAsync();

        Assert.Equal(Factory, _board.Factory);
        Assert.Equal(User, _board.User);
        Assert.Empty(Files());
    }

    /// <summary>A file that was renamed or copied has the values of another board.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_of_another_board_is_never_used(bool boardHasUserCalibration)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_directory, "CalibrationBackups")).FullName;
        var file = Path.Combine(directory, $"{Serial}.json");
        await File.WriteAllTextAsync(file, System.Text.Json.JsonSerializer.Serialize(
            new AdcCalibrationBackup { SerialNumber = "5678", Factory = Bank(1.9), User = Bank(1.8) }));
        _board.User = boardHasUserCalibration ? User : null;
        _updates.OnPic32Flash = _board.Erase;

        await UpdateAsync();

        Assert.Null(_board.Factory);
        Assert.Equal(boardHasUserCalibration ? User : null, _board.User);
        Assert.Contains(".other-device-", Assert.Single(Files()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_restore_does_not_send_the_file_of_another_board()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_directory, "CalibrationBackups")).FullName;
        await File.WriteAllTextAsync(Path.Combine(directory, $"{Serial}.json"), System.Text.Json.JsonSerializer.Serialize(
            new AdcCalibrationBackup { SerialNumber = "5678", Factory = Bank(1.9) }));

        await Coordinator(_host).RestoreSavedCalibrationAsync(_device).WaitAsync(Timeout);

        Assert.Equal(0, _board.Restores);
        Assert.Null(_board.Factory);
        Assert.Contains("could not restore the calibration", Assert.Single(_host.ErrorMessages), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Pic32FlashCondition.NotChanged, false)]
    [InlineData(Pic32FlashCondition.CleanBootloader, true)]
    public async Task A_cancel_keeps_the_file_only_when_the_board_was_erased(Pic32FlashCondition condition, bool keepsFile)
    {
        _board.Factory = Factory;
        var coordinator = Coordinator(_host);
        _updates.CancelPic32FlashWith(condition, coordinator.CancelUpload);

        await UpdateAsync(coordinator);

        Assert.Equal(keepsFile ? 1 : 0, Files().Length);
        Assert.Equal(keepsFile ? 1 : 0, CalibrationNotices().Count);
    }

    private FakeFirmwareUpdateHost? _usedHost;

    private FirmwareUpdateCoordinator Coordinator(FakeFirmwareUpdateHost host)
    {
        _usedHost = host;
        host.SelectedDevice = _device;
        host.FirmwareFilePath = FirmwareFile();
        return new FirmwareUpdateCoordinator(
            host, _updates, new FakeFirmwareDownloadService(), NullLogger<FirmwareUpdateService>.Instance, _logger, _directory,
            wifiUpdateModeSettleDelay: TimeSpan.Zero, canFlashWifiModule: false,
            readPostRestartVersion: (_, _) => Task.FromResult<string?>("3.10.0"),
            readPostRestartNetworkSettings: (_, _) =>
                Task.FromResult<ReportedNetworkSettings?>(new ReportedNetworkSettings(WifiMode.SelfHosted, "DAQiFi-95AC", null)))
        {
            AskOtherProgramUse = (_, _) => Task.FromResult(Daqifi.Desktop.Device.OtherProgramUse.None),
            CalibrationOf = _ => _board,
        };
    }

    private Task UpdateAsync(FirmwareUpdateCoordinator? coordinator = null) =>
        (coordinator ?? Coordinator(_host)).UploadFirmwareAsync().WaitAsync(Timeout);

    private string FirmwareFile()
    {
        var path = Path.Combine(_directory, "firmware.hex");
        File.WriteAllText(path, ":00000001FF\n");
        return path;
    }

    private string[] Files()
    {
        var directory = Path.Combine(_directory, "CalibrationBackups");
        return Directory.Exists(directory) ? Directory.GetFiles(directory) : [];
    }

    private List<Daqifi.Desktop.Models.Notifications> CalibrationNotices() =>
        [.. _host.Notifications.Where(notice => notice.IsCalibrationToRestore)];

    private static IReadOnlyList<AdcChannelCalibration> Bank(double slope) =>
        [new() { ChannelNumber = 0, Slope = slope, Offset = 0.001 }, new() { ChannelNumber = 248, Slope = 1, Offset = -0.02 }];

    /// <summary>Says yes to the update, and gives its answer to the question after that.</summary>
    private sealed class AnsweringHost(bool answer) : FakeFirmwareUpdateHost
    {
        public override Task<bool> ConfirmFirmwareUpdateAsync(string title, string message, CancellationToken cancellationToken)
        {
            Answer = PromptCount == 0 || answer;
            return base.ConfirmFirmwareUpdateAsync(title, message, cancellationToken);
        }
    }

    private sealed class FakeBoard : IAdcCalibrationBackup
    {
        public IReadOnlyList<AdcChannelCalibration>? Factory { get; set; }

        public IReadOnlyList<AdcChannelCalibration>? User { get; set; }

        public Exception? ReadFailure { get; set; }

        public Exception? RestoreFailure { get; set; }

        public int Restores { get; private set; }

        public void Erase() => Factory = User = null;

        public Task<AdcCalibrationBackup> ReadAdcCalibrationAsync(CancellationToken cancellationToken = default) =>
            ReadFailure != null
                ? Task.FromException<AdcCalibrationBackup>(ReadFailure)
                : Task.FromResult(new AdcCalibrationBackup { SerialNumber = Serial, Factory = Factory, User = User });

        public Task<AdcCalibrationRestoreResult> RestoreAdcCalibrationAsync(
            AdcCalibrationBackup backup, CancellationToken cancellationToken = default)
        {
            Restores++;
            if (RestoreFailure != null)
            {
                return Task.FromException<AdcCalibrationRestoreResult>(RestoreFailure);
            }

            var result = new AdcCalibrationRestoreResult { Factory = Decide(backup.Factory, Factory), User = Decide(backup.User, User) };
            Factory ??= backup.Factory;
            User ??= backup.User;
            return Task.FromResult(result);
        }

        private static AdcCalibrationRestoreOutcome Decide(
            IReadOnlyList<AdcChannelCalibration>? saved, IReadOnlyList<AdcChannelCalibration>? stored) =>
            saved == null ? AdcCalibrationRestoreOutcome.NotInBackup
            : stored == null ? AdcCalibrationRestoreOutcome.Restored
            : saved.SequenceEqual(stored) ? AdcCalibrationRestoreOutcome.AlreadyPresent
            : AdcCalibrationRestoreOutcome.KeptOther;
    }
}

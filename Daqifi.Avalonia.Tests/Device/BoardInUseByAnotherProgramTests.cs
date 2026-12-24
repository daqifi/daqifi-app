using System.Text;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Services;
using Daqifi.Avalonia.Tests.Device.Firmware;
using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Firmware;
using Daqifi.Desktop;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Another program streams on the board, or logs to its SD card. Firmware 3.10.0 then refuses REBOOT
/// and the step into the bootloader. The app showed a restart that did not occur, and an update
/// failed with the advice to pull the cable.
/// </summary>
/// <remarks>
/// The app's real commands, over a scripted board that counts sample times as the real one does. In
/// the <c>ConnectionManager</c> collection, because the commands use that singleton.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class BoardInUseByAnotherProgramTests : IDisposable
{
    private const string InUse =
        "It streams or logs data now, probably for another program. Stop that first, then try again. " +
        "If no other program uses the device, disconnect it here and connect it again.";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly ScriptedReplyTransport _transport;
    private readonly TestCoreDevice _core;
    private readonly string _directory = Directory.CreateTempSubdirectory("daqifi-board-in-use-").FullName;

    /// <summary>How many sample times the board counted since its last start.</summary>
    private long _ticks = 5000;

    /// <summary>The count goes on between two questions: the board streams.</summary>
    private bool _streams;

    /// <summary>Runs when the app asks the board.</summary>
    private Action? _onQuestion;

    public BoardInUseByAnotherProgramTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        var board = ScriptedReplyTransport.Board(null);
        var statsQuery = ScpiMessageProducer.GetStreamStats.Data.Trim();
        _transport = new ScriptedReplyTransport(command =>
        {
            if (command != statsQuery) { return board.ReplyFor(command); }
            _onQuestion?.Invoke();
            if (_streams) { _ticks += 150; }
            return Encoding.ASCII.GetBytes($"TotalSamplesStreamed=1\r\nTimerISRCalls={_ticks}\r\nSampleLossPercent=0\r\n");
        })
        {
            IsUsbConnection = true,
        };
        _core = new TestCoreDevice("board-in-use", _transport);
        _core.Connect();
        _core.PopulateChannelsFromStatus(new DaqifiOutMessage { AnalogInPortNum = 1, AnalogInRes = 65535 });
    }

    public void Dispose()
    {
        _core.Dispose();
        _transport.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reboot_on_the_computer_is_refused_only_while_the_board_streams(bool streams)
    {
        _streams = streams;
        var device = new SerialStreamingDevice("COM-TEST-IN-USE", _core) { DeviceSerialNo = "" };
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        try
        {
            var messages = new MessageBoxes();
            var shell = new DaqifiViewModel(new NullDialogService()) { MessageBox = messages, SelectedDevice = device };

            await RunAsync(shell.RebootDeviceCommand, device);

            Assert.Equal(streams, ConnectionManager.Instance.ConnectedDevices.Contains(device));
            Assert.Equal(streams, ReferenceEquals(device, shell.SelectedDevice));
            Assert.Equal(!streams, RebootSent());
            Assert.Equal(streams ? [$"The device did not reboot. {InUse}"] : [], messages.Shown);
        }
        finally
        {
            ConnectionManager.Instance.UnregisterConnectedDevice(device);
        }
    }

    /// <summary>The user presses DISCONNECT while the app waits for the answer of the board.</summary>
    [Fact]
    public async Task A_device_that_leaves_during_the_question_gets_no_reboot()
    {
        var device = new SerialStreamingDevice("COM-TEST-IN-USE", _core) { DeviceSerialNo = "" };
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _onQuestion = () => ConnectionManager.Instance.UnregisterConnectedDevice(device);
        var shell = new DaqifiViewModel(new NullDialogService()) { MessageBox = new MessageBoxes() };

        await RunAsync(shell.RebootDeviceCommand, device);

        Assert.DoesNotContain(device, ConnectionManager.Instance.ConnectedDevices);
        Assert.False(RebootSent());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reboot_on_the_phone_is_refused_only_while_the_board_streams(bool streams)
    {
        _streams = streams;
        var device = new ShellTestDevice("DAQiFi-TEST") { IpAddress = "192.168.4.1" };
        device.AttachCore(_core);
        device.SyncFromCore(_core);
        using var shell = new MobileShellViewModel { ChannelSets = new(), PostToUiThread = action => action() };
        device.AdoptInto(shell);
        shell.OpenDeviceSheetCommand.Execute(null);
        var sheet = shell.DeviceSheet!;

        sheet.RebootCommand.Execute(null);
        await RunAsync(sheet.ConfirmRebootCommand, null);

        Assert.Equal(streams, shell.IsConnected);
        Assert.Equal(streams ? $"The device did not reboot. {InUse}" : null, sheet.RebootError);
        await shell.PendingRelease("192.168.4.1").WaitAsync(Patience);
        Assert.Equal(!streams, device.Sent.Contains(ScpiMessageProducer.RebootDevice.Data));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_firmware_update_does_not_start_while_the_board_streams(bool streams)
    {
        _streams = streams;
        var file = Path.Combine(_directory, "firmware.hex");
        await File.WriteAllTextAsync(file, ":00000001FF");
        var host = new FakeFirmwareUpdateHost
        {
            SelectedDevice = new SerialStreamingDevice("COM-TEST-IN-USE", _core),
            FirmwareFilePath = file,
        };
        var updates = new FakeFirmwareUpdateService();
        var coordinator = new FirmwareUpdateCoordinator(
            host, updates, new FakeFirmwareDownloadService(), NullLogger<FirmwareUpdateService>.Instance,
            new RecordingAppLogger(), _directory, wifiUpdateModeSettleDelay: TimeSpan.Zero, canFlashWifiModule: false,
            readPostRestartVersion: (_, _) => Task.FromResult<string?>("3.10.0"),
            readPostRestartNetworkSettings: (_, _) => Task.FromResult<ReportedNetworkSettings?>(null));

        await coordinator.UploadFirmwareAsync().WaitAsync(Patience);

        Assert.Equal(streams ? 0 : 1, updates.Pic32FlashCount);
        Assert.Equal(streams ? [$"The firmware update did not start. {InUse}"] : [], host.ErrorMessages);
        Assert.Equal(streams, host.HasErrorOccured);
        Assert.False(host.IsFirmwareUploading);
        Assert.Null(host.DeviceBeingUpdated);
        Assert.True(_core.IsConnected);
    }

    private bool RebootSent() => _transport.Commands.Contains(ScpiMessageProducer.RebootDevice.Data.Trim());

    private static async Task RunAsync(ICommand command, object? parameter)
    {
        command.Execute(parameter);
        if (command is IAsyncRelayCommand { ExecutionTask: { } run })
        {
            await run.WaitAsync(Patience);
        }
    }

    private sealed class MessageBoxes : IMessageBoxService
    {
        internal List<string> Shown { get; } = [];

        public Task<MessageBoxResult> ShowAsync(string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon)
        {
            Shown.Add(messageBoxText);
            return Task.FromResult(MessageBoxResult.OK);
        }
    }
}

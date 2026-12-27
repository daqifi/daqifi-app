using System.ComponentModel;
using System.Xml.Linq;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.Device.Firmware;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// The logging mode and the SD card format that the connected devices share. What a refusal does is
/// in <see cref="DeviceRefusalCrashTests"/>, a change during a run in
/// <see cref="LoggingModeMidSessionTests"/> and a new device in <see cref="LoggingModeOnConnectTests"/>.
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class LoggingDevicesTests : IDisposable
{
    private readonly DaqifiViewModel _shell;
    private readonly List<RecordingStreamingDevice> _registered = [];

    public LoggingDevicesTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        LoggingManager.Instance.Active = false;
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        _shell = new DaqifiViewModel(new NullDialogService(), firmwareDownloadService: new FakeFirmwareDownloadService());
    }

    public void Dispose()
    {
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        foreach (var device in _registered) { ConnectionManager.Instance.UnregisterConnectedDevice(device); }
        _shell.Dispose();
    }

    /// <summary>
    /// The buttons, the header chip and START each read their value when it is announced, so the
    /// order and the state behind each announcement are part of the mode change.
    /// </summary>
    [Fact]
    public void AModeChange_AnnouncesItsPartsInThisOrder()
    {
        Connect("Nq1-A");

        var seen = Announced(() => _shell.SelectedLoggingMode = "Log to Device");

        Assert.Equal(
            [
                "IsLogToDeviceMode: True, Log to Device, manager Stream",
                "CanToggleLogging: True, Log to Device, manager Stream",
                "CanToggleRecording: True, Log to Device, manager Stream",
                "SelectedLoggingMode: True, Log to Device, manager SdCard",
            ],
            seen);
        Assert.Empty(Announced(() => _shell.SelectedLoggingMode = "Log to Device"));
    }

    /// <summary>The buttons moved themselves with the click, so a refusal announces both values again.</summary>
    [Fact]
    public void ARefusedModeChange_AnnouncesTheOldMode()
    {
        Connect("Nq1-A").Refusals["SwitchMode(LogToDevice)"] = new InvalidOperationException("no card");

        var seen = Announced(() => _shell.SelectedLoggingMode = "Log to Device");

        Assert.Equal(
            [
                "SelectedLoggingMode: False, Stream to App, manager Stream",
                "IsLogToDeviceMode: False, Stream to App, manager Stream",
            ],
            seen.Take(2));
        Assert.DoesNotContain(seen, line => line.StartsWith("CanToggle", StringComparison.Ordinal));
    }

    /// <summary>
    /// The format of the drawer goes to each device: to those that are connected, and to one that
    /// connects later. A device with the old format would log in it with no message.
    /// </summary>
    [Fact]
    public void TheSdCardFormat_GoesToEachDevice_AlsoToOneThatConnectsLater()
    {
        var first = Connect("Nq1-A");
        var second = Connect("Nq1-B");

        var seen = Announced(() => _shell.SelectedSdCardLogFormat = SdCardLogFormat.Csv);
        var later = Connect("Nq1-C");

        Assert.Equal(SdCardLogFormat.Csv, _shell.SelectedSdCardLogFormat);
        Assert.All(new[] { first, second, later }, device => Assert.Equal(SdCardLogFormat.Csv, device.SdCardLogFormat));
        Assert.StartsWith("SelectedSdCardLogFormat", Assert.Single(seen), StringComparison.Ordinal);
        Assert.Empty(Announced(() => _shell.SelectedSdCardLogFormat = SdCardLogFormat.Csv));
    }

    /// <summary>
    /// The Logging to Device panel shows <see cref="DaqifiViewModel.SelectedSdCardLogFormat"/>, and a
    /// device reads the format only when its log starts. So a change during the log made the panel name
    /// a format that the file does not have. After the stop the format can change again.
    /// </summary>
    [Fact]
    public void DuringALog_TheFormatStaysTheFormatOfTheFile()
    {
        var device = Connect("Nq1-A");
        _shell.SelectedLoggingMode = "Log to Device";
        SdCardLogFormat? file = null;
        device.OnCommand = command => { if (command == "StartSdCardLogging") { file = device.SdCardLogFormat; } };
        _shell.IsRecording = true;
        Assert.True(_shell.IsSdCardLoggingActive);
        Assert.Equal(SdCardLogFormat.Protobuf, file);

        var seen = Announced(() => _shell.SelectedSdCardLogFormat = SdCardLogFormat.Csv);

        Assert.Equal(file, _shell.SelectedSdCardLogFormat);
        Assert.StartsWith("SelectedSdCardLogFormat", Assert.Single(seen), StringComparison.Ordinal);

        _shell.IsRecording = false;
        _shell.SelectedSdCardLogFormat = SdCardLogFormat.Csv;
        Assert.Equal(SdCardLogFormat.Csv, _shell.SelectedSdCardLogFormat);
        Assert.Equal(SdCardLogFormat.Csv, device.SdCardLogFormat);
    }

    [Fact]
    public void TheFormatBox_IsLockedDuringALog()
    {
        var box = XDocument.Parse(BindingFacts.Source("Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/DevicesPanePrototype.axaml"))
            .Descendants().Single(e => e.Attributes().Any(a => a.Value == "SdCardFormatSelector"));

        Assert.Equal("{Binding !Shell.IsLogging}", (string?)box.Attribute("IsEnabled"));
    }

    private RecordingStreamingDevice Connect(string serial)
    {
        var device = new RecordingStreamingDevice(serial);
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
        // Direct, because the view model subscribes to the manager only in the desktop app.
        _shell.UpdateUi(ConnectionManager.Instance, new PropertyChangedEventArgs(nameof(ConnectionManager.ConnectedDevices)));
        return device;
    }

    /// <summary>Each announcement, with the mode that a reader finds at that moment.</summary>
    private List<string> Announced(Action act)
    {
        var seen = new List<string>();
        void Read(object? sender, PropertyChangedEventArgs e) => seen.Add(
            $"{e.PropertyName}: {_shell.IsLogToDeviceMode}, {_shell.SelectedLoggingMode}, manager {LoggingManager.Instance.CurrentMode}");
        _shell.PropertyChanged += Read;
        try { act(); }
        finally { _shell.PropertyChanged -= Read; }
        return seen;
    }
}

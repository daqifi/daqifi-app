using System.Net;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Core.Device.Network;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #1457: after APPLY over USB, the phone did not say if the device joined the network. These
/// tests apply through the real sheet of the real shell; only the device's answers are scripted. The
/// states and the limits are in <c>WifiStatusMonitorTests</c>.
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MobileDeviceSheetWifiTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "mobile-sheet-wifi-" + Guid.NewGuid().ToString("N"));
    private readonly MobileShellViewModel _shell = new() { ChannelSets = new() };
    private readonly ShellTestDevice _device = new("DAQiFi-TEST") { Connection = ConnectionType.Usb, Connected = true };
    private WifiLinkState _state = WifiLinkState.NoLink;
    private int _reads;

    public MobileDeviceSheetWifiTests()
    {
        _shell.PostToUiThread = action => action();
        _shell.StreamingFrequencyMemory = new DaqifiSettings(Path.Combine(_directory, "DAQifiConfiguration.xml"));
        _device.DeviceSerialNo = "9090539562006014104";
        _device.IpAddress = "192.168.1.50";
        _device.NetworkConfiguration = new NetworkConfiguration
        {
            Mode = WifiMode.ExistingNetwork, SecurityType = WifiSecurityType.WpaPskPhrase, Ssid = "Lab B", Password = "site-pass",
        };
        _device.ReportsWifiLink = () =>
        {
            Interlocked.Increment(ref _reads);
            return _state;
        };
    }

    public void Dispose()
    {
        _shell.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private MobileDeviceSheetViewModel OpenSheet(TimeSpan? duration = null)
    {
        _device.AdoptInto(_shell);
        _shell.OpenDeviceSheetCommand.Execute(null);
        var sheet = Assert.IsType<MobileDeviceSheetViewModel>(_shell.DeviceSheet);
        sheet.NetworkSettings.Send = _ => Task.FromResult<string?>(null);
        sheet.WifiStatus.Interval = TimeSpan.FromMilliseconds(1);
        sheet.WifiStatus.Duration = duration ?? TimeSpan.FromSeconds(60);
        sheet.WifiStatus.ProbeReachableAsync = static (_, _) => Task.FromResult<int?>(9760);
        return sheet;
    }

    [Fact]
    public void The_sheet_reads_the_state_one_time_when_it_opens()
    {
        var sheet = OpenSheet();

        Assert.Equal(1, _reads);
        Assert.Equal("Not connected to WiFi", sheet.WifiStatus.Text);
        Assert.Null(sheet.WifiStatus.JoinText);
    }

    /// <summary>The address that this phone found also goes to its recent devices, so the next scan asks it (#1132).</summary>
    [Fact]
    public async Task After_apply_the_sheet_shows_the_join_and_the_address()
    {
        var sheet = OpenSheet();

        await sheet.NetworkSettings.ApplyCommand.ExecuteAsync(null);
        Assert.Equal(WifiStatusMonitor.JoiningText, sheet.WifiStatus.JoinText);
        _state = WifiLinkState.Connected;

        await Eventually.True(
            () => sheet.WifiStatus.JoinText == "Joined WiFi · 192.168.1.50 · Found by WiFi discovery from this phone",
            "The sheet must show the address.");
        Assert.True(sheet.WifiStatus.IsJoined);
        Assert.Null(sheet.WifiStatus.ApplyNote);
        await Eventually.True(
            () => _shell.StreamingFrequencyMemory.RecentWifiDevices is [{ IpAddress: "192.168.1.50" }],
            "The phone must remember the address.");
    }

    [Fact]
    public async Task A_device_that_does_not_join_says_what_to_check_on_the_sheet()
    {
        var sheet = OpenSheet(duration: TimeSpan.FromMilliseconds(50));

        await sheet.NetworkSettings.ApplyCommand.ExecuteAsync(null);

        await Eventually.True(() => sheet.WifiStatus.IsJoinFailed, "The time is over with no link.");
        Assert.Equal(WifiStatusMonitor.JoinFailedText, sheet.WifiStatus.JoinText);
    }

    /// <summary>
    /// The result is about the network of its own apply. After an edit it is not next to the new name, and
    /// an apply that runs or fails does not bring it back (review of PR #1472).
    /// </summary>
    [Fact]
    public async Task A_failed_second_apply_does_not_show_the_result_of_the_first()
    {
        var sheet = OpenSheet();
        await sheet.NetworkSettings.ApplyCommand.ExecuteAsync(null);
        _state = WifiLinkState.Connected;
        await Eventually.True(() => sheet.WifiStatus.JoinText?.StartsWith("Joined", StringComparison.Ordinal) == true);

        sheet.NetworkSettings.Ssid = "Lab C";
        Assert.Null(sheet.WifiStatus.JoinText);
        Assert.False(sheet.WifiStatus.IsJoined);

        var send = new TaskCompletionSource<string?>();
        sheet.NetworkSettings.Send = _ => send.Task;
        var apply = sheet.NetworkSettings.ApplyCommand.ExecuteAsync(null);
        send.SetResult("The device refused the settings.");
        await apply;

        Assert.Equal("The device refused the settings.", sheet.NetworkSettings.Error);
        Assert.Null(sheet.WifiStatus.JoinText);
        Assert.StartsWith("Joined WiFi", sheet.WifiStatus.Text, StringComparison.Ordinal);
    }

    /// <summary>The reads of a join stop while the next apply runs. When it fails, one read follows.</summary>
    [Fact]
    public async Task The_next_apply_stops_the_reads_of_the_join()
    {
        var sheet = OpenSheet();
        await sheet.NetworkSettings.ApplyCommand.ExecuteAsync(null);
        await Eventually.True(() => Volatile.Read(ref _reads) > 3, "The queries must run.");

        var send = new TaskCompletionSource<string?>();
        sheet.NetworkSettings.Send = _ => send.Task;
        var apply = sheet.NetworkSettings.ApplyCommand.ExecuteAsync(null);
        await Task.Delay(TimeSpan.FromMilliseconds(50)); // One read may already be on its way.
        var reads = Volatile.Read(ref _reads);
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.Equal(reads, Volatile.Read(ref _reads));

        send.SetResult("The device refused the settings.");
        await apply;
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.Equal(reads + 1, Volatile.Read(ref _reads));
        Assert.Equal("Not connected to WiFi", sheet.WifiStatus.Text);
    }

    /// <summary>The close button and a pulled cable both end the queries. A new sheet has no old result.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_sheet_that_goes_ends_the_queries(bool cablePulled)
    {
        var sheet = OpenSheet();
        await sheet.NetworkSettings.ApplyCommand.ExecuteAsync(null);
        await Eventually.True(() => Volatile.Read(ref _reads) > 3, "The queries must run.");

        if (cablePulled)
        {
            _device.Connected = false;
            _device.RaisePropertyChanged(nameof(AbstractStreamingDevice.IsConnected));
        }
        else { sheet.CloseCommand.Execute(null); }
        Assert.Null(_shell.DeviceSheet);
        var reads = Volatile.Read(ref _reads);
        await Task.Delay(TimeSpan.FromMilliseconds(100));

        // One read may already be on its way.
        Assert.InRange(Volatile.Read(ref _reads), reads, reads + 1);
        if (!cablePulled) { Assert.Null(OpenSheet().WifiStatus.JoinText); }
    }
}

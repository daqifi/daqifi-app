using System.Net;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Device.Network;
using Daqifi.Desktop;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// The WiFi line of the device drawer (issue #775) over the real <see cref="WifiStatusMonitor"/>:
/// which device it shows, and when it reads. The states, the texts and the limits are in
/// <see cref="WifiStatusMonitorTests"/>.
/// </summary>
/// <remarks>
/// In <see cref="ConnectionManagerSingletonCollection"/> because <see cref="DevicesPaneViewModel"/>
/// rebuilds its tiles when <c>ConnectionManager.Instance</c> changes, and a rebuild closes a drawer
/// whose device is not connected.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public class DrawerWifiStatusTests
{
    private const string Address = "192.168.1.50";
    private const string Joined = "Joined WiFi · " + Address + " (reported by the device)";

    [Fact]
    public void Opening_the_drawer_reads_the_state_and_shows_it()
    {
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink);
        using var pane = new DevicesPaneViewModel(shell: null) { WifiStatus = { ProbeReachableAsync = NoAnswer } };

        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));

        Assert.Equal(1, device.Reads);
        Assert.Equal("Not connected to WiFi", pane.WifiStatus.Text);
    }

    /// <summary>
    /// After APPLY NETWORK SETTINGS the device restarts its WiFi and needs some seconds to join.
    /// The drawer reads the state again until the link has settled (two reads in a row with the
    /// same address), so the line ends on the result and not on the state from before the apply.
    /// </summary>
    [Fact]
    public async Task After_apply_the_drawer_reads_again_until_the_link_settles()
    {
        var shell = new DaqifiViewModel(new NullDialogService());
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink) { IpAddress = Address };
        using var pane = new DevicesPaneViewModel(shell)
        {
            WifiStatus = { ProbeReachableAsync = NoAnswer, Interval = TimeSpan.FromMilliseconds(1) },
        };
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));
        Assert.Equal(1, device.Reads);

        device.Script.Enqueue(WifiLinkState.Initializing);
        device.Script.Enqueue(WifiLinkState.NoLink);
        device.Script.Enqueue(WifiLinkState.Connected);
        shell.NetworkSettings.Applied = true;

        await Eventually.True(() => device.WifiLinkState == WifiLinkState.Connected, "The poll must reach the link.");
        Assert.Equal(Joined, pane.WifiStatus.Text);

        // It stops on the second Connected read with the same address. The script holds
        // Connected, so a poll that went on would read again.
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.Equal(5, device.Reads);
    }

    /// <summary>
    /// Review of PR #1383: the result of an apply belongs to the device that got the settings. When
    /// the drawer shows a different device at the end of the apply, that device must not say
    /// "Settings applied" or show the failure, and its WiFi did not restart.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("The device refused the settings.")]
    public async Task An_apply_that_ends_after_a_change_of_device_shows_nothing_for_the_new_device(string? failure)
    {
        var shell = new DaqifiViewModel(new NullDialogService());
        var first = new ScriptedWifiDevice(WifiLinkState.NoLink) { Connected = true };
        var second = new ScriptedWifiDevice(WifiLinkState.NoLink) { Connected = true };
        using var pane = new DevicesPaneViewModel(shell)
        {
            WifiStatus = { ProbeReachableAsync = NoAnswer, Interval = TimeSpan.FromMilliseconds(1) },
        };
        Daqifi.Desktop.Device.IStreamingDevice? sentTo = null;
        var send = new TaskCompletionSource<string?>();
        shell.NetworkSettings.Send = device =>
        {
            sentTo = device;
            return send.Task;
        };
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(first));
        var apply = shell.NetworkSettings.ApplyCommand.ExecuteAsync(null);
        Assert.Same(first, sentTo);

        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(second));
        send.SetResult(failure);
        await apply;

        Assert.False(shell.NetworkSettings.Applied);
        Assert.Null(shell.NetworkSettings.Note);
        Assert.Null(shell.NetworkSettings.Error);
        Assert.False(shell.NetworkSettings.IsApplying);
        await Task.Delay(TimeSpan.FromMilliseconds(50));
        Assert.Equal(1, second.Reads);
    }

    [Fact]
    public async Task The_result_of_an_apply_goes_when_the_drawer_shows_a_different_device()
    {
        var shell = new DaqifiViewModel(new NullDialogService())
        {
            SelectedDevice = new ScriptedWifiDevice(WifiLinkState.NoLink) { Connected = true },
        };
        shell.NetworkSettings.Send = _ => Task.FromResult<string?>("The device refused the settings.");
        await shell.NetworkSettings.ApplyCommand.ExecuteAsync(null);
        Assert.Equal("The device refused the settings.", shell.NetworkSettings.Error);

        shell.SelectedDevice = new ScriptedWifiDevice(WifiLinkState.NoLink);

        Assert.Null(shell.NetworkSettings.Error);
    }

    [Fact]
    public async Task The_drawer_opens_with_no_result_of_an_earlier_apply()
    {
        var shell = new DaqifiViewModel(new NullDialogService());
        using var pane = new DevicesPaneViewModel(shell) { WifiStatus = { ProbeReachableAsync = NoAnswer } };
        shell.NetworkSettings.Send = _ => Task.FromResult<string?>(null);
        var tile = new DeviceTileViewModel(new ScriptedWifiDevice(WifiLinkState.NoLink) { Connected = true });
        pane.OpenSettingsCommand.Execute(tile);
        await shell.NetworkSettings.ApplyCommand.ExecuteAsync(null);
        Assert.Equal(NetworkSettingsEditor.NotConfirmedText, shell.NetworkSettings.Note);

        pane.CloseSettingsCommand.Execute(null);
        pane.OpenSettingsCommand.Execute(tile);

        Assert.Null(shell.NetworkSettings.Note);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closing_the_drawer_or_its_pane_stops_the_poll(bool disposePane)
    {
        var shell = new DaqifiViewModel(new NullDialogService());
        var device = new ScriptedWifiDevice(WifiLinkState.NoLink);
        using var pane = new DevicesPaneViewModel(shell)
        {
            WifiStatus = { ProbeReachableAsync = NoAnswer, Interval = TimeSpan.FromMilliseconds(1) },
        };
        pane.OpenSettingsCommand.Execute(new DeviceTileViewModel(device));
        shell.NetworkSettings.Applied = true;
        await Eventually.True(() => device.Reads > 3, "The poll must start.");

        if (disposePane) { pane.Dispose(); }
        else { pane.CloseSettingsCommand.Execute(null); }
        var readsAtClose = device.Reads;
        await Task.Delay(TimeSpan.FromMilliseconds(200));

        // One read may already be in flight when the drawer closes.
        Assert.InRange(device.Reads, readsAtClose, readsAtClose + 1);
    }

    /// <summary>A probe that never answers, so the tests above send no packet.</summary>
    private static Task<int?> NoAnswer(IPAddress address, CancellationToken token) =>
        Task.FromException<int?>(new InvalidOperationException("No network in unit tests."));
}

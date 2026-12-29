using Daqifi.Avalonia.Tests.Device.Firmware;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Services;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #899: the drawer's DISCONNECT and REBOOT released only the channels that were already
/// active. Core 2.0 records a channel as enabled only when its command goes out, so a channel whose
/// enable is still parked behind another operation is subscribed but not active, and it stayed in
/// the logger. The two commands now release by the rule of the drop teardown: every entry the
/// logger holds for the device.
/// </summary>
/// <remarks>
/// <para>The logger is read right after the command. The <c>"ConnectedDevices"</c> pass of the
/// view model, which removes channels by serial number later, does not run here:
/// <c>DaqifiViewModel</c> listens to the manager only when <c>App.IsStarted</c>, and
/// <c>App.InitializeMobile</c> does not set it. That pass also cannot tell apart two boards with
/// no serial number, so the board with no serial number is a case of its own.</para>
/// <para>In <see cref="ConnectionManagerSingletonCollection"/> because the commands use the
/// <c>ConnectionManager</c> and <c>LoggingManager</c> singletons.</para>
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class DrawerReleasesParkedChannelTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>A bench device whose disconnect touches no transport.</summary>
    /// <remarks>
    /// <c>Disconnect</c> clears the channels, as the production one does. REBOOT sends its command
    /// to the capturing transport, and the manager then calls this <c>Disconnect</c>, so no board reboots.
    /// </remarks>
    private sealed class DrawerBenchDevice() : CoreBackedBenchDevice(analogInputs: 2)
    {
        public override bool Disconnect()
        {
            DataChannels.Clear();
            return true;
        }
    }

    private sealed class SaysYes : IMessageBoxService
    {
        public Task<MessageBoxResult> ShowAsync(string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon) =>
            Task.FromResult(MessageBoxResult.Yes);
    }

    [Theory]
    [InlineData("disconnect", "SN-899-DISCONNECT")]
    [InlineData("reboot", "SN-899-REBOOT")]
    [InlineData("disconnect", "")]
    [InlineData("reboot", "")]
    public async Task The_drawer_command_releases_a_channel_whose_enable_is_parked(string command, string serial)
    {
        Daqifi.Desktop.App.InitializeMobile();
        var viewModel = new DaqifiViewModel(
            new NullDialogService(),
            firmwareDownloadService: new FakeFirmwareDownloadService())
        {
            // Core holds the device, so it cannot say whether it streams, and the user is asked.
            MessageBox = new SaysYes(),
        };

        // Built in the test, not in a constructor: see ParkedChannelChangeTests.
        using var device = new DrawerBenchDevice { Name = "Nq1-899", DeviceSerialNo = serial, MacAddress = "" };
        var active = device.AddAnalogInput(0, "AI0");
        var parked = device.AddAnalogInput(1, "AI1");
        IChannel[] channels = [active, parked];
        Func<Task>? release = null;
        try
        {
            device.AddChannel(active);
            LoggingManager.Instance.Subscribe(active);
            Assert.True(active.IsActive);

            // Core holds the device, as a status read or an SD listing does right after a connect.
            release = await HoldAsync(device);
            device.AddChannel(parked);
            LoggingManager.Instance.Subscribe(parked);

            // The premise: the enable of AI1 waits, so AI1 is subscribed but not active.
            Assert.False(parked.IsActive, "The enable went out at once, so nothing was parked.");
            Assert.Contains(LoggingManager.Instance.SubscribedChannels, c => ReferenceEquals(c, parked));

            if (command == "reboot")
            {
                var reboot = viewModel.RebootDeviceCommand.ExecuteAsync(device);
                // The reboot waits for the operation of Core, and the parked enable goes out first.
                await Task.Delay(200);
                Assert.False(reboot.IsCompleted);
                await release();
                release = null;
                await reboot.WaitAsync(Patience);
            }
            else
            {
                viewModel.DisconnectDeviceCommand.Execute(device);
            }

            Assert.DoesNotContain(LoggingManager.Instance.SubscribedChannels, c => ReferenceEquals(c, parked));
            Assert.DoesNotContain(LoggingManager.Instance.SubscribedChannels, c => ReferenceEquals(c, active));
        }
        finally
        {
            if (release != null)
            {
                await release();
            }

            // The logger is a singleton, so nothing is left for the next test in this collection.
            foreach (var channel in channels)
            {
                try { LoggingManager.Instance.Unsubscribe(channel); } catch { /* best-effort cleanup */ }
            }
        }
    }

    /// <summary>
    /// Holds the device with a Core exclusive operation, so Core parks a channel command until the
    /// returned release runs.
    /// </summary>
    private static async Task<Func<Task>> HoldAsync(CoreBackedBenchDevice device)
    {
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = device.Core.RunExclusiveAsync(async _ =>
        {
            holding.TrySetResult();
            await release.Task.ConfigureAwait(false);
        });
        await holding.Task.WaitAsync(Patience);

        return async () =>
        {
            release.TrySetResult();
            await operation.WaitAsync(Patience);
        };
    }
}

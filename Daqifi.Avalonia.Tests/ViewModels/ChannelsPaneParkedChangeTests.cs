using System.Reflection;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// The Channels pane while Core 2.0 holds a channel change. Core parks a channel command that is
/// sent while another operation holds the device, and records the new state only when the command
/// goes out. Until then the tile shows the old state.
/// </summary>
/// <remarks>
/// <para>CLEAR ALL and SELECT ALL picked their tiles from <c>IsActive</c> alone. A tile whose
/// opposite change was still parked was skipped, and that change then went out after the bulk
/// command. So a channel came on after CLEAR ALL, or went off after SELECT ALL.</para>
/// <para>A single tap acts on the state that the tile shows, and that does not change: a second tap
/// on a tile that still shows off asks for on again. The test of that rule is here so that it is a
/// decision, not an accident.</para>
/// <para>The pane is the one the desktop Channels pane and the mobile Channels tab both use. The
/// device is held with Core's own <c>RunExclusiveAsync</c>, as in
/// <see cref="ParkedChannelChangeTests"/>. In <see cref="ConnectionManagerSingletonCollection"/>
/// because the pane walks <c>ConnectionManager.Instance</c> and the logger is a singleton.</para>
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class ChannelsPaneParkedChangeTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Clear_all_turns_off_a_channel_whose_enable_is_parked()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 2) { Name = "Nq1-parked" };
        var ai0 = device.AddAnalogInput(0, "AI0");
        var ai1 = device.AddAnalogInput(1, "AI1");
        await WithPaneAsync(device, async pane =>
        {
            pane.ToggleChannelCommand.Execute(Tile(pane, "AI0"));
            Assert.True(ai0.IsActive);

            var release = await HoldAsync(device);
            pane.ToggleChannelCommand.Execute(Tile(pane, "AI1"));
            Assert.False(ai1.IsActive, "The enable went out at once, so nothing was parked.");

            pane.ClearAllCommand.Execute(null);
            await release();
            await SettleAsync(device);

            Assert.False(ai0.IsActive);
            Assert.False(ai1.IsActive, "AI1 came on after CLEAR ALL: its parked enable went out last.");
            Assert.DoesNotContain(LoggingManager.Instance.SubscribedChannels, c => ReferenceEquals(c, ai1));
            Assert.Equal("0", device.LastAdcMask());
        });
    }

    [Fact]
    public async Task Select_all_turns_on_a_channel_whose_disable_is_parked()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 2) { Name = "Nq1-parked" };
        var ai0 = device.AddAnalogInput(0, "AI0");
        var ai1 = device.AddAnalogInput(1, "AI1");
        await WithPaneAsync(device, async pane =>
        {
            pane.ToggleChannelCommand.Execute(Tile(pane, "AI0"));
            Assert.True(ai0.IsActive);

            var release = await HoldAsync(device);
            pane.ToggleChannelCommand.Execute(Tile(pane, "AI0"));
            Assert.True(ai0.IsActive, "The disable went out at once, so nothing was parked.");

            pane.SelectAllCommand.Execute("AI");
            await release();
            await SettleAsync(device);

            Assert.True(ai0.IsActive, "AI0 went off after SELECT ALL: its parked disable went out last.");
            Assert.True(ai1.IsActive);
            Assert.Contains(LoggingManager.Instance.SubscribedChannels, c => ReferenceEquals(c, ai0));
            Assert.Equal("3", device.LastAdcMask()); // AI0 | AI1
        });
    }

    [Fact]
    public async Task Clear_all_with_nothing_on_and_nothing_parked_sends_nothing()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 2) { Name = "Nq1-parked" };
        device.AddAnalogInput(0, "AI0");
        device.AddAnalogInput(1, "AI1");
        await WithPaneAsync(device, pane =>
        {
            var sentBefore = device.Sent.Count;

            pane.ClearAllCommand.Execute(null);

            Assert.Equal(sentBefore, device.Sent.Count);
            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// The tile shows only the state that Core recorded, so a tap on a tile that shows off is a
    /// request for on, also when an earlier request for on is still parked. Thus a second tap, made
    /// because nothing seemed to occur, does not cancel the first.
    /// </summary>
    [Fact]
    public async Task A_second_tap_on_a_tile_that_still_shows_off_asks_for_on_again()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 2) { Name = "Nq1-parked" };
        var ai1 = device.AddAnalogInput(1, "AI1");
        await WithPaneAsync(device, async pane =>
        {
            var release = await HoldAsync(device);
            pane.ToggleChannelCommand.Execute(Tile(pane, "AI1"));
            Assert.False(Tile(pane, "AI1").IsActive, "The enable went out at once, so nothing was parked.");

            pane.ToggleChannelCommand.Execute(Tile(pane, "AI1"));
            await release();
            await SettleAsync(device);

            Assert.True(ai1.IsActive);
            Assert.Contains(LoggingManager.Instance.SubscribedChannels, c => ReferenceEquals(c, ai1));
        });
    }

    #region Helpers

    /// <summary>
    /// Registers <paramref name="device"/>, opens a pane on it, runs <paramref name="test"/>, and
    /// leaves nothing in the singletons for the next test.
    /// </summary>
    private static async Task WithPaneAsync(CoreBackedBenchDevice device, Func<ChannelsPaneViewModel, Task> test)
    {
        Daqifi.Desktop.App.InitializeMobile();
        device.DeviceSerialNo = "SN-PARKED";
        device.MacAddress = "";
        foreach (var channel in device.DataChannels)
        {
            channel.DeviceSerialNo = device.DeviceSerialNo;
        }

        ConnectionManager.Instance.RegisterConnectedDevice(device);
        var pane = new ChannelsPaneViewModel(null);
        try
        {
            // The test project pumps no dispatcher, so a posted update would never run.
            var field = typeof(ChannelsPaneViewModel).GetField(
                "_marshalToUiThread", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(field);
            field.SetValue(pane, (Action<Action>)(action => action()));

            await test(pane);
        }
        finally
        {
            pane.Dispose();
            foreach (var channel in device.DataChannels)
            {
                try { LoggingManager.Instance.Unsubscribe(channel); } catch { /* best-effort cleanup */ }
            }
            try { ConnectionManager.Instance.UnregisterConnectedDevice(device); } catch { /* best-effort cleanup */ }
        }
    }

    private static ChannelTileViewModel Tile(ChannelsPaneViewModel pane, string name) =>
        pane.AnalogInputs.Single(t => t.Name == name);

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

    /// <summary>
    /// Runs empty exclusive operations, each of which ends with a release that sends what Core
    /// parked, so every parked command has gone out when this returns.
    /// </summary>
    private static async Task SettleAsync(CoreBackedBenchDevice device)
    {
        for (var i = 0; i < 3; i++)
        {
            await device.Core.RunExclusiveAsync(_ => Task.CompletedTask).WaitAsync(Patience);
        }
    }

    #endregion
}

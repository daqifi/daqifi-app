using System.ComponentModel;
using Daqifi.Desktop.Channel;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// A channel switched while another operation holds the device must still be announced when the
/// switch lands.
/// </summary>
/// <remarks>
/// Core 2.0 sends a command at once unless another operation holds the device, and then it parks
/// the command until that operation ends. It records the channel's new state only when the command
/// goes out, and raises nothing then. On the bench Nq1 (fw 3.9.1) a channel switched on right after
/// a connect went out about 1 s later, behind the connect's own status read, and the Channels pane
/// went on showing the channel off. Here the test holds the device with Core's own
/// <c>RunExclusiveAsync</c>, the kind of operation Core parks other senders behind.
/// </remarks>
public sealed class ParkedChannelChangeTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task A_channel_switched_on_behind_another_operation_is_announced_when_it_goes_out()
    {
        // Built in the test, not in the constructor: the Core device it connects then runs under
        // the test's own context, which xUnit keeps serving until the test ends.
        using var device = new CoreBackedBenchDevice(analogInputs: 2);
        var channel = device.AddAnalogInput(0, "AI0");
        var announcedActive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ((INotifyPropertyChanged)channel).PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AbstractChannel.IsActive) && channel.IsActive)
            {
                announcedActive.TrySetResult();
            }
        };

        var releaseTheDevice = await HoldTheDeviceAsync(device);
        device.AddChannel(channel);

        // The premise: the enable waited behind the refresh. Without it this test would pass on the
        // immediate announcement and say nothing about a parked one.
        Assert.False(channel.IsActive, "The enable went out at once, so nothing was parked.");

        await releaseTheDevice();
        await announcedActive.Task.WaitAsync(Patience);
        Assert.True(channel.IsActive);
    }

    [Fact]
    public async Task A_channel_switched_off_behind_another_operation_is_announced_when_it_goes_out()
    {
        // Built in the test, not in the constructor: the Core device it connects then runs under
        // the test's own context, which xUnit keeps serving until the test ends.
        using var device = new CoreBackedBenchDevice(analogInputs: 2);
        var channel = device.AddAnalogInput(0, "AI0");
        device.AddChannel(channel);
        Assert.True(channel.IsActive);
        var announcedInactive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ((INotifyPropertyChanged)channel).PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AbstractChannel.IsActive) && !channel.IsActive)
            {
                announcedInactive.TrySetResult();
            }
        };

        var releaseTheDevice = await HoldTheDeviceAsync(device);
        device.RemoveChannel(channel);
        Assert.True(channel.IsActive, "The disable went out at once, so nothing was parked.");

        await releaseTheDevice();
        await announcedInactive.Task.WaitAsync(Patience);
        Assert.False(channel.IsActive);
    }

    /// <summary>
    /// Starts an exclusive operation on the Core device, the kind Core parks other senders behind,
    /// and returns once it holds the device. The returned task releases it and waits for it to end.
    /// </summary>
    private static async Task<Func<Task>> HoldTheDeviceAsync(CoreBackedBenchDevice device)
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

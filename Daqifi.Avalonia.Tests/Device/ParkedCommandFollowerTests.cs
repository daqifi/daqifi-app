using System.Collections.Concurrent;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Desktop.Device;
using Xunit;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// The rules of <see cref="ParkedCommandFollower"/> that a test through the device cannot hold
/// still: the ways a follow-up ends without its command, and its faults.
/// <see cref="ParkedChannelChangeTests"/> covers it with real channel commands.
/// </summary>
public sealed class ParkedCommandFollowerTests
{
    private const string Property = "Level";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly RecordingAppLogger _logger = new();

    [Fact]
    public void A_change_that_went_out_at_once_is_not_followed()
    {
        using var device = new CoreBackedBenchDevice();
        var follower = Follower(() => device.Core);

        follower.Follow(["pin"], Property, _ => Assert.Fail("Announced a change that was not parked."));

        Assert.True(follower.WhenSentAsync(Property).IsCompleted);
    }

    /// <summary>The wait covers both changes, and the end of the first must not take the entry of the second with it.</summary>
    [Fact]
    public async Task Two_changes_of_one_target_at_the_same_time_are_announced_in_order_before_the_wait_ends()
    {
        using var device = new CoreBackedBenchDevice();
        var follower = Follower(() => device.Core);
        var releaseTheDevice = await HoldWithAParkedCommandAsync(device);
        var announced = new ConcurrentQueue<string>();
        bool? endedBeforeTheSecond = null;

        follower.Follow(["pin"], Property, _ => announced.Enqueue("first"));
        follower.Follow(["pin"], Property, _ =>
        {
            endedBeforeTheSecond = follower.WhenSentAsync(Property).IsCompleted;
            announced.Enqueue("second");
        });
        var wait = follower.WhenSentAsync(Property);
        Assert.False(wait.IsCompleted, "The wait ended with both changes parked.");

        await releaseTheDevice();
        await wait.WaitAsync(Patience);

        Assert.Equal(["first", "second"], announced);
        Assert.False(endedBeforeTheSecond);
        Assert.True(follower.WhenSentAsync(Property).IsCompleted, "A follow-up stayed behind.");
    }

    /// <summary>
    /// Review of PR #1362: the first command has gone out, but the first follow-up has not announced it
    /// yet. The second one must wait for that, also when Core parked nothing for it.
    /// </summary>
    [Fact]
    public async Task A_second_change_waits_for_the_announcement_of_the_first()
    {
        using var device = new CoreBackedBenchDevice();
        var follower = Follower(() => device.Core);
        var releaseTheDevice = await HoldWithAParkedCommandAsync(device);
        var announcing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseTheAnnouncement = new ManualResetEventSlim();
        var announced = new ConcurrentQueue<string>();

        follower.Follow(["pin"], Property, _ =>
        {
            announcing.TrySetResult();
            releaseTheAnnouncement.Wait(Patience);
            announced.Enqueue("first");
        });
        await releaseTheDevice();
        await announcing.Task.WaitAsync(Patience);
        follower.Follow(["pin"], Property, _ => announced.Enqueue("second"));
        var wait = follower.WhenSentAsync(Property);

        // A follow-up that does not wait ends in some milliseconds, because nothing holds the device.
        var endedEarly = await Task.WhenAny(wait, Task.Delay(250)) == wait;
        releaseTheAnnouncement.Set();
        await wait.WaitAsync(Patience);

        Assert.False(endedEarly, "The wait ended while the first announcement was still open.");
        Assert.Equal(["first", "second"], announced);
    }

    /// <summary>
    /// A follow-up on a Core device that was replaced by a reconnect can stay open until its window
    /// ends. A change on the new device must not wait for it.
    /// </summary>
    [Fact]
    public async Task A_change_after_a_reconnect_does_not_wait_for_a_follow_up_on_the_old_device()
    {
        using var oldDevice = new CoreBackedBenchDevice();
        using var newDevice = new CoreBackedBenchDevice();
        var current = oldDevice.Core;
        var follower = Follower(() => current);
        var releaseTheOldDevice = await HoldWithAParkedCommandAsync(oldDevice);
        follower.Follow(["pin"], Property, _ => { });

        current = newDevice.Core;
        var announced = false;
        follower.Follow(["pin"], Property, _ => announced = true);
        await follower.WhenSentAsync(Property).WaitAsync(Patience);   // the old device is held all this time

        Assert.True(announced);
        await releaseTheOldDevice();
    }

    [Fact]
    public async Task A_target_that_is_in_the_list_twice_is_followed_once()
    {
        using var device = new CoreBackedBenchDevice();
        var follower = Follower(() => device.Core);
        var releaseTheDevice = await HoldWithAParkedCommandAsync(device);
        IReadOnlyList<string>? announced = null;

        follower.Follow(["pin", "pin"], Property, pins => announced = pins);
        var wait = follower.WhenSentAsync(Property);
        await releaseTheDevice();
        await wait.WaitAsync(Patience);

        Assert.Equal(["pin"], announced);
    }

    [Fact]
    public async Task The_wait_is_still_open_while_the_announcement_runs()
    {
        using var device = new CoreBackedBenchDevice();
        var follower = Follower(() => device.Core);
        var releaseTheDevice = await HoldWithAParkedCommandAsync(device);
        bool? endedBeforeTheAnnouncement = null;

        follower.Follow(["pin"], Property,
            _ => endedBeforeTheAnnouncement = follower.WhenSentAsync(Property).IsCompleted);
        var wait = follower.WhenSentAsync(Property);
        await releaseTheDevice();
        await wait.WaitAsync(Patience);

        Assert.False(endedBeforeTheAnnouncement);
    }

    /// <summary>The app lets go of the Core device in the wait. The follow-up ends with the operation that held it.</summary>
    [Fact]
    public async Task A_disconnect_during_the_wait_ends_the_follow_up_at_the_next_release()
    {
        using var device = new CoreBackedBenchDevice();
        CoreStreamingDevice? current = device.Core;
        var follower = Follower(() => Volatile.Read(ref current));
        var releaseTheDevice = await HoldWithAParkedCommandAsync(device);
        var announced = false;

        follower.Follow(["pin"], Property, _ => announced = true);
        var wait = follower.WhenSentAsync(Property);
        Volatile.Write(ref current, null);
        await releaseTheDevice();
        await wait.WaitAsync(Patience);

        Assert.True(announced, "The views were not told to read again.");
    }

    /// <summary>A caller that holds the device itself has nothing parked, and must not get an exception.</summary>
    [Fact]
    public async Task A_change_inside_an_own_operation_is_not_followed()
    {
        using var device = new CoreBackedBenchDevice();
        var follower = Follower(() => device.Core);

        await device.Core.RunExclusiveAsync(_ =>
        {
            // Another caller, so Core parks its command. A plain task would inherit the claim on the device.
            var other = new Thread(() => device.Core.Send(ScpiMessageProducer.GetDeviceInfo));
            other.UnsafeStart();
            other.Join();

            follower.Follow(["pin"], Property, _ => Assert.Fail("Announced a change that was not parked."));
            return Task.CompletedTask;
        }).WaitAsync(Patience);

        Assert.True(follower.WhenSentAsync(Property).IsCompleted);
    }

    [Fact]
    public async Task A_follow_up_gives_up_and_announces_when_its_window_ends()
    {
        using var device = new CoreBackedBenchDevice();
        var follower = Follower(() => device.Core, window: TimeSpan.FromMilliseconds(50));
        var releaseTheDevice = await HoldWithAParkedCommandAsync(device);
        var announced = false;

        follower.Follow(["pin"], Property, _ => announced = true);
        await follower.WhenSentAsync(Property).WaitAsync(Patience);   // the device is held all this time

        Assert.True(announced);
        Assert.Empty(_logger.Warnings);
        await releaseTheDevice();
    }

    [Fact]
    public async Task Disposing_the_Core_device_during_the_wait_ends_the_follow_up_without_a_warning()
    {
        using var device = new CoreBackedBenchDevice();
        var follower = Follower(() => device.Core);
        var releaseTheDevice = await HoldWithAParkedCommandAsync(device);
        var announced = false;

        follower.Follow(["pin"], Property, _ => announced = true);
        var wait = follower.WhenSentAsync(Property);
        var dispose = Task.Run(device.Core.Dispose);   // waits for the operation that holds the device
        await releaseTheDevice();
        await dispose.WaitAsync(Patience);
        await wait.WaitAsync(Patience);

        Assert.True(announced);
        Assert.Empty(_logger.Warnings);
    }

    /// <summary>Nothing awaits a follow-up, so its faults must reach the log and must not hold the wait.</summary>
    [Fact]
    public async Task A_fault_in_an_announcement_is_logged_and_ends_the_wait()
    {
        using var device = new CoreBackedBenchDevice();
        var follower = Follower(() => device.Core);
        var releaseTheDevice = await HoldWithAParkedCommandAsync(device);

        follower.Follow(["pin"], Property, _ => throw new InvalidOperationException());
        var wait = follower.WhenSentAsync(Property);
        await releaseTheDevice();
        await wait.WaitAsync(Patience);

        Assert.Equal(["Could not announce a channel change on device Bench."], _logger.Warnings);
    }

    /// <summary>Holds the device for another operation, with one command of the caller parked behind it.</summary>
    private static async Task<Func<Task>> HoldWithAParkedCommandAsync(CoreBackedBenchDevice device)
    {
        var release = await ParkedChannelChangeTests.HoldTheDeviceAsync(device);
        device.Core.Send(ScpiMessageProducer.GetDeviceInfo);
        return release;
    }

    private ParkedCommandFollower Follower(Func<CoreStreamingDevice?> currentDevice, TimeSpan? window = null) =>
        new(currentDevice, notify => notify(), _logger, () => "Bench", window);
}

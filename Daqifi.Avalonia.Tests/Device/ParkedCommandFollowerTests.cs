using System.Collections.Concurrent;
using System.Reflection;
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

        follower.Follow(["pin"], Property, _ => true, _ => Assert.Fail("Announced a change that was not parked."));

        Assert.True(follower.WhenSentAsync(Property).IsCompleted);
    }

    /// <summary>
    /// The second change already reads as done, but the first one is still parked and can undo what
    /// is read now. So the second is followed too, and the wait covers both.
    /// </summary>
    [Fact]
    public async Task Two_changes_of_one_target_at_the_same_time_are_announced_in_order_before_the_wait_ends()
    {
        using var device = new CoreBackedBenchDevice();
        using var bothWait = new CountdownEvent(4);   // each change reads the device at the follow, and before it waits
        var follower = Follower(() =>
        {
            if (!bothWait.IsSet)
            {
                bothWait.Signal();
            }

            return device.Core;
        });
        var releaseTheDevice = await ParkedChannelChangeTests.HoldTheDeviceAsync(device);
        var firstLanded = false;
        var announced = new ConcurrentQueue<string>();
        bool? endedBeforeTheSecond = null;
        var readTooSoon = false;

        follower.Follow(["pin"], Property, _ => Volatile.Read(ref firstLanded), _ => announced.Enqueue("first"));
        follower.Follow(["pin"], Property, _ =>
        {
            readTooSoon |= announced.IsEmpty;
            return true;
        }, _ =>
        {
            // The end of the first follow-up must not take the second one's entry with it.
            endedBeforeTheSecond = follower.WhenSentAsync(Property).IsCompleted;
            announced.Enqueue("second");
        });
        var wait = follower.WhenSentAsync(Property);
        Assert.False(wait.IsCompleted, "The wait ended with both changes parked.");

        Assert.True(bothWait.Wait(Patience), "The follow-ups did not start.");
        Volatile.Write(ref firstLanded, true);
        await releaseTheDevice();
        await wait.WaitAsync(Patience);

        Assert.Equal(["first", "second"], announced);
        Assert.False(readTooSoon, "The state of the target counted while the first change was open.");
        Assert.False(endedBeforeTheSecond);
        Assert.True(follower.WhenSentAsync(Property).IsCompleted, "A follow-up stayed behind.");
    }

    /// <summary>
    /// Review of PR #1362: the releases that empty Core's backlog prove that the first command went
    /// out, not that the first follow-up has announced it. The second one must wait for that.
    /// </summary>
    [Fact]
    public async Task A_second_change_waits_for_the_announcement_of_the_first()
    {
        using var device = new CoreBackedBenchDevice();
        var follower = Follower(() => device.Core);
        var announcing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseTheAnnouncement = new ManualResetEventSlim();
        var announced = new ConcurrentQueue<string>();

        follower.Follow(["pin"], Property, _ => false, _ =>
        {
            announcing.TrySetResult();
            releaseTheAnnouncement.Wait(Patience);
            announced.Enqueue("first");
        });
        await announcing.Task.WaitAsync(Patience);
        follower.Follow(["pin"], Property, _ => true, _ => announced.Enqueue("second"));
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
        CoreStreamingDevice current = oldDevice.Core;
        var reads = 0;
        var isWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var follower = Follower(() =>
        {
            var device = Volatile.Read(ref current);
            if (Interlocked.Increment(ref reads) == 2)   // at the follow, then before the first operation
            {
                isWaiting.TrySetResult();
            }

            return device;
        });
        var releaseTheOldDevice = await ParkedChannelChangeTests.HoldTheDeviceAsync(oldDevice);
        follower.Follow(["pin"], Property, _ => false, _ => { });
        await isWaiting.Task.WaitAsync(Patience);

        Volatile.Write(ref current, newDevice.Core);
        var announced = false;
        follower.Follow(["pin"], Property, _ => true, _ => announced = true);
        await follower.WhenSentAsync(Property).WaitAsync(Patience);   // the old device is held all this time

        Assert.True(announced);
        await releaseTheOldDevice();
    }

    [Fact]
    public async Task A_target_that_is_in_the_list_twice_is_followed_once()
    {
        using var device = new CoreBackedBenchDevice();
        var follower = Follower(() => device.Core);
        IReadOnlyList<string>? announced = null;

        follower.Follow(["pin", "pin"], Property, _ => false, pins => announced = pins);
        await follower.WhenSentAsync(Property).WaitAsync(Patience);

        Assert.Equal(["pin"], announced);
    }

    [Fact]
    public async Task The_wait_is_still_open_while_the_announcement_runs()
    {
        using var device = new CoreBackedBenchDevice();
        var follower = Follower(() => device.Core);
        var releaseTheDevice = await ParkedChannelChangeTests.HoldTheDeviceAsync(device);
        bool? endedBeforeTheAnnouncement = null;

        follower.Follow(["pin"], Property, _ => false,
            _ => endedBeforeTheAnnouncement = follower.WhenSentAsync(Property).IsCompleted);
        var wait = follower.WhenSentAsync(Property);
        await releaseTheDevice();
        await wait.WaitAsync(Patience);

        Assert.False(endedBeforeTheAnnouncement);
    }

    /// <summary>
    /// The app lets go of the Core device in the wait. The follow-up must stop there, not run the
    /// 17 operations that prove Core's backlog is empty on a device the app no longer uses.
    /// </summary>
    [Fact]
    public async Task A_disconnect_during_the_wait_ends_the_follow_up_at_the_next_release()
    {
        using var device = new CoreBackedBenchDevice();
        CoreStreamingDevice? current = device.Core;
        var follower = Follower(() => Volatile.Read(ref current));
        var releaseTheDevice = await ParkedChannelChangeTests.HoldTheDeviceAsync(device);
        var checks = 0;
        var announced = false;

        follower.Follow(["pin"], Property,
            _ =>
            {
                Interlocked.Increment(ref checks);
                return false;
            },
            _ => announced = true);
        var wait = follower.WhenSentAsync(Property);

        Volatile.Write(ref current, null);
        await releaseTheDevice();
        await wait.WaitAsync(Patience);

        Assert.True(announced, "The views were not told to read again.");
        Assert.InRange(checks, 2, 3);   // at the follow, before the held operation, and after it
    }

    /// <summary>
    /// Nothing can show that a command went out when its effect never shows. The follow-up then ends
    /// after the releases that send the largest backlog Core keeps, and one more.
    /// </summary>
    [Fact]
    public async Task A_change_whose_effect_never_shows_is_followed_until_the_backlog_must_be_empty()
    {
        using var device = new CoreBackedBenchDevice();
        var follower = Follower(() => device.Core);
        var checks = 0;

        follower.Follow(["pin"], Property,
            _ =>
            {
                Interlocked.Increment(ref checks);
                return false;
            },
            _ => { });
        await follower.WhenSentAsync(Property).WaitAsync(Patience);

        var releases = checks - 1;   // the first check is at the follow, the others before each release
        Assert.Equal((DaqifiDevice.DefaultMaximumDeferredSends / ParkedCommandFollower.CoreParkedSendsPerRelease) + 1, releases);
    }

    /// <summary>A Core that sends fewer commands per release would end a follow-up too soon.</summary>
    [Fact]
    public void The_number_of_commands_per_release_is_the_one_in_Core()
    {
        var constant = typeof(DaqifiDevice).Assembly
            .GetType("Daqifi.Core.Device.Internal.OperationSerializer", throwOnError: true)!
            .GetField("MaxDeferredSendsPerFlush", BindingFlags.NonPublic | BindingFlags.Static);

        Assert.True(constant is not null, "Core has no MaxDeferredSendsPerFlush now; read how it sends parked commands.");
        Assert.Equal(constant.GetRawConstantValue(), ParkedCommandFollower.CoreParkedSendsPerRelease);
    }

    [Fact]
    public async Task A_follow_up_gives_up_and_announces_when_its_window_ends()
    {
        using var device = new CoreBackedBenchDevice();
        var follower = Follower(() => device.Core, window: TimeSpan.FromMilliseconds(50));
        var releaseTheDevice = await ParkedChannelChangeTests.HoldTheDeviceAsync(device);
        var announced = false;

        follower.Follow(["pin"], Property, _ => false, _ => announced = true);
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
        var releaseTheDevice = await ParkedChannelChangeTests.HoldTheDeviceAsync(device);
        var announced = false;

        follower.Follow(["pin"], Property, _ => false, _ => announced = true);
        var wait = follower.WhenSentAsync(Property);
        var dispose = Task.Run(device.Core.Dispose);   // waits for the operation that holds the device
        await releaseTheDevice();
        await dispose.WaitAsync(Patience);
        await wait.WaitAsync(Patience);

        Assert.True(announced);
        Assert.Empty(_logger.Warnings);
    }

    /// <summary>Nothing awaits a follow-up, so its faults must reach the log and must not hold the wait.</summary>
    [Theory]
    [InlineData(true, "Could not follow a channel change on device Bench.")]
    [InlineData(false, "Could not announce a channel change on device Bench.")]
    public async Task A_fault_in_a_follow_up_is_logged_and_ends_the_wait(bool inTheCheck, string expected)
    {
        using var device = new CoreBackedBenchDevice();
        var follower = Follower(() => device.Core);
        var releaseTheDevice = await ParkedChannelChangeTests.HoldTheDeviceAsync(device);
        var checks = 0;
        var announced = false;

        follower.Follow(["pin"], Property,
            _ => inTheCheck && Interlocked.Increment(ref checks) > 1 ? throw new InvalidOperationException() : false,
            _ => announced = inTheCheck ? true : throw new InvalidOperationException());
        var wait = follower.WhenSentAsync(Property);
        await releaseTheDevice();
        await wait.WaitAsync(Patience);

        Assert.Equal([expected], _logger.Warnings);
        Assert.Equal(inTheCheck, announced);
    }

    private ParkedCommandFollower Follower(Func<CoreStreamingDevice?> currentDevice, TimeSpan? window = null) =>
        new(currentDevice, notify => notify(), _logger, () => "Bench", window);
}

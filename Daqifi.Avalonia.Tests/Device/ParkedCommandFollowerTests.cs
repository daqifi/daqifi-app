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
    public async Task Two_changes_of_one_target_at_the_same_time_are_both_announced_before_the_wait_ends()
    {
        using var device = new CoreBackedBenchDevice();
        var follower = Follower(() => device.Core);
        var releaseTheDevice = await ParkedChannelChangeTests.HoldTheDeviceAsync(device);
        var firstLanded = false;
        var announced = 0;
        bool? endedBeforeTheSecond = null;

        follower.Follow(["pin"], Property, _ => Volatile.Read(ref firstLanded), _ => Interlocked.Increment(ref announced));
        follower.Follow(["pin"], Property, _ => true, _ =>
        {
            // The end of the first follow-up must not take the second one's entry with it.
            endedBeforeTheSecond = follower.WhenSentAsync(Property).IsCompleted;
            Interlocked.Increment(ref announced);
        });
        var wait = follower.WhenSentAsync(Property);
        Assert.False(wait.IsCompleted, "The wait ended with both changes parked.");

        Volatile.Write(ref firstLanded, true);
        await releaseTheDevice();
        await wait.WaitAsync(Patience);

        Assert.Equal(2, Volatile.Read(ref announced));
        Assert.False(endedBeforeTheSecond);
        Assert.True(follower.WhenSentAsync(Property).IsCompleted, "A follow-up stayed behind.");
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

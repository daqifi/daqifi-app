using System.Collections.Concurrent;
using System.Diagnostics;
using Daqifi.Desktop.Device;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

public class StartTogetherTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    /// <summary>No device gets its start command before the last one is ready for it.</summary>
    [Fact]
    public void The_start_commands_wait_for_the_slowest_device()
    {
        var log = new ConcurrentQueue<string>();
        using var othersAreReady = new CountdownEvent(2);

        var failures = StartTogether.Run(["slow", "a", "b"], (device, waitForOthers) =>
        {
            if (device == "slow") { Assert.True(othersAreReady.Wait(HangGuard)); }
            log.Enqueue("ready");
            if (device != "slow") { othersAreReady.Signal(); }
            waitForOthers(() => log.Enqueue("asked again"));
            log.Enqueue("start");
        });

        Assert.All(failures, Assert.Null);
        Assert.Equal(["ready", "ready", "ready", "asked again", "asked again", "asked again", "start", "start", "start"], log);
    }

    [Fact]
    public void A_single_device_does_not_ask_again()
    {
        var failures = StartTogether.Run(["only"], (_, waitForOthers) => waitForOthers(() => Assert.Fail("It waited for nobody.")));

        Assert.All(failures, Assert.Null);
    }

    /// <summary>A device that fails before, during or after the wait is named, and the others start at once.</summary>
    [Fact]
    public void A_device_that_fails_does_not_hold_up_the_others()
    {
        var started = new ConcurrentBag<string>();
        var clock = Stopwatch.StartNew();

        var failures = StartTogether.Run(["early", "taken", "good", "late"], (device, waitForOthers) =>
        {
            if (device == "early") { throw new InvalidOperationException(device); }
            waitForOthers(() => { if (device == "taken") { throw new InvalidOperationException(device); } });
            if (device == "late") { throw new InvalidOperationException(device); }
            started.Add(device);
        });

        Assert.Equal(["early", "taken", null, "late"], failures.Select(failure => failure?.Message));
        Assert.Equal(["good"], started);
        Assert.True(clock.Elapsed < StartTogether.LongestWait, $"It took {clock.Elapsed}.");
    }

    /// <summary>A device that gives no answer fails after seconds. The others start before that, and only it is refused.</summary>
    [Fact]
    public void A_ready_device_does_not_wait_forever()
    {
        using var isStarted = new ManualResetEventSlim();

        var failures = StartTogether.Run(["silent", "good"], (device, waitForOthers) =>
        {
            if (device == "silent")
            {
                Assert.True(isStarted.Wait(HangGuard));
                throw new TimeoutException(device);
            }

            waitForOthers(static () => { });
            isStarted.Set();
        });

        Assert.Equal(["silent", null], failures.Select(failure => failure?.Message));
    }
}

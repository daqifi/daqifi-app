using System.ComponentModel;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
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

    /// <summary>Run numbers for a test that repeats to catch a race.</summary>
    public static TheoryData<int> Runs(int count) => new(Enumerable.Range(1, count));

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
    /// The wait that the phone's stream restart uses (#898) ends when a parked enable goes out, and
    /// not before.
    /// </summary>
    [Fact]
    public async Task The_wait_for_a_parked_enable_ends_when_it_goes_out()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 1);
        var channel = device.AddAnalogInput(0, "AI0");
        Assert.True(device.WhenChannelChangesSentAsync().IsCompleted, "A wait is open with nothing parked.");

        var releaseTheDevice = await HoldTheDeviceAsync(device);
        device.AddChannel(channel);
        var wait = device.WhenChannelChangesSentAsync();
        Assert.False(channel.IsActive, "The enable went out at once, so nothing was parked.");
        Assert.False(wait.IsCompleted, "The wait ended before the parked enable went out.");

        await releaseTheDevice();
        await wait.WaitAsync(Patience);
        Assert.True(channel.IsActive);
    }

    /// <summary>
    /// The wait is for channel enables and disables only. A parked direction change has its own
    /// follow-up, which must not hold the phone's stream restart.
    /// </summary>
    [Fact]
    public async Task A_parked_direction_change_does_not_hold_the_wait_for_channel_changes()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 0, digitalChannels: 1);
        var dio = device.AddDigitalChannel(0, "DIO0");

        var releaseTheDevice = await HoldTheDeviceAsync(device);
        dio.Direction = ChannelDirection.Output;
        Assert.False(dio.IsOutput, "The direction went out at once, so nothing was parked.");
        Assert.True(device.WhenChannelChangesSentAsync().IsCompleted, "The direction change holds the wait.");

        await releaseTheDevice();
    }

    /// <summary>
    /// A disconnect while an enable is parked must end the wait. The phone's stream restart would
    /// otherwise stay open for the ten minutes of the follow-up window.
    /// </summary>
    [Fact]
    public async Task The_wait_ends_when_the_device_is_disconnected_during_it()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 1);
        var channel = device.AddAnalogInput(0, "AI0");

        var releaseTheDevice = await HoldTheDeviceAsync(device);
        device.AddChannel(channel);
        var wait = device.WhenChannelChangesSentAsync();
        Assert.False(wait.IsCompleted, "The enable went out at once, so nothing was parked.");

        var disconnect = Task.Run(device.Disconnect);   // waits for the operation that holds the device
        await releaseTheDevice();

        Assert.True(await disconnect.WaitAsync(Patience));
        await wait.WaitAsync(Patience);
    }

    /// <summary>
    /// Review of PR #706: an SD log started while an input's enable is still parked must log that
    /// input. The start used to resend the analog mask from a snapshot taken before the parked
    /// enable went out, so the board ended on AI0 alone.
    /// </summary>
    [Fact]
    public async Task An_SD_log_started_behind_a_parked_enable_logs_the_parked_input_too()
    {
        // Core 2.1.0 empties the device's error queue before an SD log start (daqifi-core#1131).
        using var device = new CoreBackedBenchDevice(analogInputs: 2, usb: true, answersErrorQueue: true);
        var ai0 = device.AddAnalogInput(0, "AI0");
        var ai1 = device.AddAnalogInput(1, "AI1");
        device.AddChannel(ai0);
        device.SwitchMode(DeviceMode.LogToDevice);

        var releaseTheDevice = await HoldTheDeviceAsync(device);
        device.AddChannel(ai1);
        Assert.False(ai1.IsActive, "The enable went out at once, so nothing was parked.");

        var start = Task.Run(device.StartSdCardLogging);
        await releaseTheDevice();
        await start.WaitAsync(Patience);

        Assert.True(ai1.IsActive);
        Assert.Equal("3", device.LastAdcMask()); // AI0 | AI1
    }

    /// <summary>
    /// Review of PR #706: a pin's direction set while the device is held reads the old direction
    /// until the command goes out, and must show the new one when it does.
    /// </summary>
    [Fact]
    public async Task A_direction_set_behind_another_operation_is_shown_when_it_goes_out()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 0, digitalChannels: 2);
        var dio = device.AddDigitalChannel(0, "DIO0");
        Assert.False(dio.IsOutput);
        var shownAsOutput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ((INotifyPropertyChanged)dio).PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DigitalChannel.Direction) && dio.IsOutput)
            {
                shownAsOutput.TrySetResult();
            }
        };

        var releaseTheDevice = await HoldTheDeviceAsync(device);
        dio.Direction = ChannelDirection.Output;
        Assert.False(dio.IsOutput, "The direction went out at once, so nothing was parked.");

        await releaseTheDevice();
        await shownAsOutput.Task.WaitAsync(Patience);
        Assert.Equal(ChannelDirection.Output, dio.Direction);
    }

    /// <summary>
    /// Independent review of PR #706: profile activation parks "disable all" and then "enable the
    /// profile's channels". The follow-up of the first used to wait for every channel it switched
    /// off to read off, which a channel in the profile never does, so the channels that did go off
    /// were not announced for up to ten minutes. They must be announced once the commands go out.
    /// </summary>
    [Fact]
    public async Task Channels_a_parked_profile_switch_turns_off_are_announced_when_it_goes_out()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 3);
        var ai0 = device.AddAnalogInput(0, "AI0");
        var ai1 = device.AddAnalogInput(1, "AI1");
        var ai2 = device.AddAnalogInput(2, "AI2");
        device.AddChannels([ai0, ai1, ai2]);
        Assert.True(ai1.IsActive && ai2.IsActive);
        var ai1Off = AnnouncedInactive(ai1);
        var ai2Off = AnnouncedInactive(ai2);

        var releaseTheDevice = await HoldTheDeviceAsync(device);
        device.RemoveAllChannels();   // what ProfilesPaneViewModel.ClearDevice sends
        device.AddChannels([ai0]);    // then the profile's channels
        Assert.True(ai1.IsActive, "The disable went out at once, so nothing was parked.");

        await releaseTheDevice();

        // Only stops a hang. AI0 never reads off, so an announcement that waits for it comes after
        // the ten minutes of the follow-up window (#1315).
        await Task.WhenAll(ai1Off, ai2Off).WaitAsync(Patience);

        Assert.True(ai0.IsActive);
        Assert.Equal("1", device.LastAdcMask());
    }

    /// <summary>
    /// Third review of PR #706: Core replays at most 64 parked commands when an operation ends and
    /// hands the rest to a background drain, so one empty operation is not proof that a command
    /// queued behind a long backlog has gone out. The enable must be announced once it has.
    /// </summary>
    [Fact]
    public async Task An_enable_parked_behind_more_than_one_replay_batch_is_announced_when_it_goes_out()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 1, digitalChannels: 1);
        var ai0 = device.AddAnalogInput(0, "AI0");
        var dio = device.AddDigitalChannel(0, "DIO0");
        var announcedOn = AnnouncedActive(ai0);

        var releaseTheDevice = await HoldTheDeviceAsync(device);
        for (var i = 0; i < 200; i++)
        {
            device.SetChannelOutputValue(dio, i % 2);   // three replay batches of backlog
        }

        device.AddChannel(ai0);
        Assert.False(ai0.IsActive, "The enable went out at once, so nothing was parked.");

        await releaseTheDevice();
        await announcedOn.WaitAsync(Patience);
        Assert.True(ai0.IsActive);
    }

    /// <summary>
    /// Third review of PR #706: the command lands while a handler of the first announcement runs.
    /// Which channels were still pending used to be read after that announcement, so a channel
    /// that had landed by then got no follow-up, and a handler that had read it off kept it off.
    /// </summary>
    [Fact]
    public async Task An_enable_that_lands_during_the_first_announcement_is_announced_again()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 1);
        var ai0 = device.AddAnalogInput(0, "AI0");
        var releaseTheDevice = await HoldTheDeviceAsync(device);

        var announcements = 0;
        var announcedOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ((INotifyPropertyChanged)ai0).PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(AbstractChannel.IsActive))
            {
                return;
            }

            if (++announcements == 1)
            {
                // The tile reads OFF here; the device comes free before the handler returns.
                Assert.False(ai0.IsActive);
                releaseTheDevice().GetAwaiter().GetResult();
                Assert.True(SpinWait.SpinUntil(() => ai0.IsActive, Patience), "The enable never went out.");
            }
            else if (ai0.IsActive)
            {
                announcedOn.TrySetResult();
            }
        };

        device.AddChannel(ai0);

        await announcedOn.Task.WaitAsync(Patience);
        Assert.True(announcements >= 2);
    }

    /// <summary>
    /// Fourth review of PR #706: a profile that keeps an active input parks "disable all" and then
    /// "enable AI0", and a backlog puts them in separate replay batches. AI0 read on when the enable
    /// was queued, so it was not followed; the disable's follow-up then announced AI0 OFF between
    /// the batches, and nothing announced it again once the enable went out. The tile's last read
    /// must be ON.
    /// </summary>
    [Fact]
    public async Task An_input_a_profile_keeps_is_announced_on_after_a_disable_in_an_earlier_batch()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 2, digitalChannels: 1);
        var ai0 = device.AddAnalogInput(0, "AI0");
        var ai1 = device.AddAnalogInput(1, "AI1");
        var dio = device.AddDigitalChannel(0, "DIO0");
        device.AddChannels([ai0, ai1]);
        Assert.True(ai0.IsActive && ai1.IsActive);

        var seen = new List<bool>();
        ((INotifyPropertyChanged)ai0).PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AbstractChannel.IsActive))
            {
                lock (seen)
                {
                    seen.Add(ai0.IsActive);
                }
            }
        };

        var releaseTheDevice = await HoldTheDeviceAsync(device);
        for (var i = 0; i < 127; i++)
        {
            device.SetChannelOutputValue(dio, i % 2);   // the disable ends the second batch
        }

        device.RemoveAllChannels();   // what ProfilesPaneViewModel.ClearDevice sends
        device.AddChannels([ai0]);    // then the profile's channels
        Assert.True(ai1.IsActive, "The disable went out at once, so nothing was parked.");

        // Only what the follow-ups announce counts: the immediate announcements above read AI0 ON
        // before the disable went out (#1179 review).
        lock (seen)
        {
            seen.Clear();
        }

        await releaseTheDevice();

        // Await the follow-ups; do not spin for them (#1179, as #1170 did for the test below). Each
        // follow-up announces before it finishes, and finishes only once its command has gone out,
        // so the last announcement is in `seen` once this returns. A spin of this pool thread could
        // also end before the follow-ups had announced, and so assert nothing about them.
        await device.WhenChannelChangesSentAsync().WaitAsync(Patience);
        Assert.True(ai0.IsActive && !ai1.IsActive, "The profile switch never went out.");
        lock (seen)
        {
            Assert.True(seen.Count > 0 && seen[^1], $"The tile last read AI0 as [{string.Join(", ", seen)}].");
        }

        Assert.Equal("1", device.LastAdcMask());
    }

    /// <summary>
    /// Fifth review of PR #706: as above, but AI0 is the only active input. The disable's only
    /// pending input was superseded, so its follow-up finished before the disable went out, and the
    /// re-enable read AI0 as already on. Both posted their UI callbacks early; run after the disable
    /// and before the re-enable, both read OFF, and no callback was left to show ON. Here the UI
    /// callbacks are queued, the replay is paused right after the disable to run them, and the rest
    /// run once the re-enable has gone out. The early finish was a race (a follow-up's first check
    /// against the next command), so the test runs repeatedly: it failed 41 of 60 runs before the fix.
    /// </summary>
    [Theory]
    [MemberData(nameof(Runs), 20)]
    public async Task The_only_input_a_profile_keeps_is_announced_on_when_the_ui_runs_between_batches(int run)
    {
        _ = run;
        using var device = new CoreBackedBenchDevice(analogInputs: 2, digitalChannels: 1);
        var ai0 = device.AddAnalogInput(0, "AI0");
        device.AddAnalogInput(1, "AI1");
        var dio = device.AddDigitalChannel(0, "DIO0");
        device.AddChannel(ai0);
        Assert.True(ai0.IsActive);

        var uiQueue = new List<Action>();
        device.MarshalChannelNotification = notify =>
        {
            lock (uiQueue)
            {
                uiQueue.Add(notify);
            }
        };

        void RunTheUi()
        {
            while (true)
            {
                Action[] batch;
                lock (uiQueue)
                {
                    batch = [.. uiQueue];
                    uiQueue.Clear();
                }

                if (batch.Length == 0)
                {
                    return;
                }

                foreach (var notify in batch)
                {
                    notify();
                }
            }
        }

        var seen = new List<bool>();
        ((INotifyPropertyChanged)ai0).PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AbstractChannel.IsActive))
            {
                seen.Add(ai0.IsActive);
            }
        };

        // The first hold parks everything below. Each further hold waits on the device ahead of the
        // follow-ups, and each one's end replays one more batch of 64: the fourth batch ends with
        // the disable, and the fifth hold keeps the re-enable parked behind it.
        var releaseFirst = await HoldTheDeviceAsync(device);
        var holds = Enumerable.Range(0, 4).Select(_ => QueueAHold(device)).ToList();

        for (var i = 0; i < 255; i++)
        {
            device.SetChannelOutputValue(dio, i % 2);
        }

        device.RemoveAllChannels();   // what ProfilesPaneViewModel.ClearDevice sends
        device.AddChannels([ai0]);    // then the profile's channels

        await releaseFirst();
        for (var i = 0; i < 3; i++)
        {
            await holds[i].Holding.WaitAsync(Patience);
            await holds[i].Release();
        }

        await holds[3].Holding.WaitAsync(Patience);
        Assert.False(ai0.IsActive, "The replay did not stop between the disable and the re-enable.");
        RunTheUi();

        await holds[3].Release();

        // Await the follow-ups; do not spin for them (#1170). This test runs on a thread-pool
        // thread, and the release of the hold above queues the next follow-up step from it. A spin
        // keeps the thread, and on a busy pool (the full suite on CI) that step can wait behind it:
        // with the pool kept busy, the follow-ups did not finish in 30 s while this thread spun, and
        // finished within 2 ms once it awaited. Each follow-up queues its announcement before it
        // finishes, so the queue holds the last one once this returns. A follow-up finishes only
        // once its command has gone out, so the re-enable has gone out too (#1179).
        await device.WhenChannelChangesSentAsync().WaitAsync(Patience);
        Assert.True(ai0.IsActive, "The re-enable never went out.");
        RunTheUi();
        Assert.True(seen.Count > 0 && seen[^1], $"The tile last read AI0 as [{string.Join(", ", seen)}].");
        Assert.Equal("1", device.LastAdcMask());
    }

    /// <summary>
    /// Review of PR #971: an enable, a disable and a second enable of AI0 are parked, and the
    /// replay stops after the disable. The first enable reads the same as the last request, but it
    /// must not end the wait: AI0 is off and its last enable has not gone out. The phone's restart
    /// would read the wrong set of active channels (#898).
    /// </summary>
    [Fact]
    public async Task The_wait_stays_open_until_the_last_parked_enable_goes_out()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 1, digitalChannels: 1);
        var ai0 = device.AddAnalogInput(0, "AI0");
        var dio = device.AddDigitalChannel(0, "DIO0");

        var releaseFirst = await HoldTheDeviceAsync(device);
        var secondHold = QueueAHold(device);

        device.AddChannel(ai0);                     // 1
        for (var i = 0; i < 62; i++)
        {
            device.SetChannelOutputValue(dio, i % 2);   // 62 more
        }

        device.RemoveAllChannels();                 // 64: the first replay batch ends here
        device.AddChannels([ai0]);                  // the second batch
        var wait = device.WhenChannelChangesSentAsync();
        Assert.False(wait.IsCompleted, "The changes went out at once, so nothing was parked.");

        await releaseFirst();
        await secondHold.Holding.WaitAsync(Patience);
        Assert.False(ai0.IsActive, "The replay did not stop between the disable and the last enable.");
        Assert.False(wait.IsCompleted, "The wait ended while the last enable of AI0 was still parked.");

        await secondHold.Release();
        await wait.WaitAsync(Patience);
        Assert.True(ai0.IsActive);
        Assert.Equal("1", device.LastAdcMask());
    }

    /// <summary>
    /// Second review of PR #971: Core keeps at most 1,024 parked commands and drops the oldest.
    /// Here it drops the first enable and the disable of AI0, so they raise nothing. The wait
    /// must still end when the last enable goes out, not at its ten-minute limit.
    /// </summary>
    [Fact]
    public async Task The_wait_ends_when_the_last_enable_goes_out_after_Core_dropped_earlier_changes()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 1, digitalChannels: 1);
        var ai0 = device.AddAnalogInput(0, "AI0");
        var dio = device.AddDigitalChannel(0, "DIO0");

        var releaseTheDevice = await HoldTheDeviceAsync(device);
        device.AddChannel(ai0);
        device.RemoveAllChannels();
        for (var i = 0; i < 1025; i++)
        {
            device.SetChannelOutputValue(dio, i % 2);   // overflows the backlog
        }

        device.AddChannels([ai0]);
        var wait = device.WhenChannelChangesSentAsync();
        Assert.True(device.Core.DroppedDeferredSendCount > 0, "Core dropped no parked command.");
        Assert.False(ai0.IsActive, "The enable went out at once, so nothing was parked.");

        await releaseTheDevice();
        await wait.WaitAsync(Patience);
        Assert.True(ai0.IsActive, "The last enable never went out.");
        Assert.Equal("1", device.LastAdcMask());
    }

    /// <summary>
    /// As above, with AI0 on at the start. Core drops the parked disable, so the last enable
    /// changes nothing and raises nothing. The wait must still end once the backlog has gone out,
    /// not at its ten-minute limit.
    /// </summary>
    [Fact]
    public async Task The_wait_ends_when_Core_dropped_a_disable_that_the_last_enable_undoes()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 1, digitalChannels: 1);
        var ai0 = device.AddAnalogInput(0, "AI0");
        var dio = device.AddDigitalChannel(0, "DIO0");
        device.AddChannel(ai0);
        Assert.True(ai0.IsActive);

        var releaseTheDevice = await HoldTheDeviceAsync(device);
        device.RemoveAllChannels();
        for (var i = 0; i < 1025; i++)
        {
            device.SetChannelOutputValue(dio, i % 2);   // overflows the backlog
        }

        device.AddChannels([ai0]);
        var wait = device.WhenChannelChangesSentAsync();
        Assert.True(device.Core.DroppedDeferredSendCount > 0, "Core dropped no parked command.");

        await releaseTheDevice();
        await wait.WaitAsync(Patience);
        Assert.True(ai0.IsActive);
        Assert.Equal("1", device.LastAdcMask());
    }

    /// <summary>
    /// Third review of PR #971: Core drops one parked command, an output write that is older than
    /// every AI0 change. All three AI0 changes go out, and the replay stops after the disable.
    /// The drop must not let the first enable end the wait while AI0 is off and its last enable is
    /// still parked.
    /// </summary>
    [Fact]
    public async Task One_dropped_output_write_does_not_end_the_wait_between_replay_batches()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 1, digitalChannels: 1);
        var ai0 = device.AddAnalogInput(0, "AI0");
        var dio = device.AddDigitalChannel(0, "DIO0");
        device.SetChannelOutputValue(dio, 0);       // sent now: makes DIO0 an output

        var releaseFirst = await HoldTheDeviceAsync(device);
        var secondHold = QueueAHold(device);

        device.SetChannelOutputValue(dio, 1);       // the one Core drops
        device.AddChannel(ai0);                     // 1
        for (var i = 0; i < 62; i++)
        {
            device.SetChannelOutputValue(dio, i % 2);   // 62 more
        }

        device.RemoveAllChannels();                 // 64: the first replay batch ends here
        device.AddChannels([ai0]);
        for (var i = 0; i < 958; i++)
        {
            device.SetChannelOutputValue(dio, i % 2);   // until Core drops exactly one
        }

        var wait = device.WhenChannelChangesSentAsync();
        Assert.Equal(1, device.Core.DroppedDeferredSendCount);
        Assert.False(wait.IsCompleted, "The changes went out at once, so nothing was parked.");

        await releaseFirst();
        await secondHold.Holding.WaitAsync(Patience);
        Assert.False(ai0.IsActive, "The replay did not stop between the disable and the last enable.");
        Assert.False(wait.IsCompleted, "The wait ended while the last enable of AI0 was still parked.");

        await secondHold.Release();
        await wait.WaitAsync(Patience);
        Assert.True(ai0.IsActive, "The last enable never went out.");
        Assert.Equal("1", device.LastAdcMask());
    }

    /// <summary>
    /// Starts an exclusive operation that waits for the device behind whatever holds it now, and
    /// returns at once. <c>Holding</c> completes once it has the device; <c>Release</c> ends it.
    /// </summary>
    private static (Task Holding, Func<Task> Release) QueueAHold(CoreBackedBenchDevice device)
    {
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = device.Core.RunExclusiveAsync(async _ =>
        {
            holding.TrySetResult();
            await release.Task.ConfigureAwait(false);
        });

        return (holding.Task, async () =>
        {
            release.TrySetResult();
            await operation.WaitAsync(Patience);
        });
    }

    private static Task AnnouncedActive(AbstractChannel channel)
    {
        var announced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ((INotifyPropertyChanged)channel).PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AbstractChannel.IsActive) && channel.IsActive)
            {
                announced.TrySetResult();
            }
        };
        return announced.Task;
    }

    private static Task AnnouncedInactive(AbstractChannel channel)
    {
        var announced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ((INotifyPropertyChanged)channel).PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AbstractChannel.IsActive) && !channel.IsActive)
            {
                announced.TrySetResult();
            }
        };
        return announced.Task;
    }

    /// <summary>
    /// Second review of PR #706: PWM enabled behind another operation, then disabled at once. The
    /// delayed enable showed the pin as an output (Core reads a PWM pin as one); the immediate
    /// disable did not re-derive it, so the drawer stayed on OUTPUT for a pin back on input.
    /// </summary>
    [Fact]
    public async Task A_PWM_disable_after_a_parked_enable_shows_the_pin_back_on_input()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 0, digitalChannels: 2);
        var dio = device.AddDigitalChannel(0, "DIO0");
        Assert.True(dio.IsPwmCapable);
        var enableShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ((INotifyPropertyChanged)dio).PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DigitalChannel.IsPwmEnabled) && dio.IsPwmEnabled)
            {
                enableShown.TrySetResult();
            }
        };

        var releaseTheDevice = await HoldTheDeviceAsync(device);
        dio.IsPwmEnabled = true;
        Assert.False(dio.IsPwmEnabled, "The PWM enable went out at once, so nothing was parked.");
        await releaseTheDevice();
        await enableShown.Task.WaitAsync(Patience);
        Assert.True(dio.IsOutput, "Arrangement: a running PWM pin reads as an output.");

        dio.IsPwmEnabled = false;

        Assert.False(dio.IsPwmEnabled);
        Assert.Equal(ChannelDirection.Input, dio.Direction);
        Assert.False(dio.IsOutput, "The drawer still shows OUTPUT for a pin that went back to input.");
    }

    /// <summary>
    /// Sixth review of PR #706: PWM disabled behind another operation, then HIGH picked in the
    /// drawer. Core sends the disable and then the HIGH. The disable's follow-up cleared the
    /// commanded level for the firmware's PWM-off reset, which belongs to the disable, not to the
    /// later HIGH, so the tile showed LOW while the pin was driven HIGH.
    /// </summary>
    [Fact]
    public async Task A_HIGH_picked_after_a_parked_PWM_disable_stays_HIGH()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 0, digitalChannels: 2);
        var dio = device.AddDigitalChannel(0, "DIO0");
        dio.Direction = ChannelDirection.Output;
        dio.IsPwmEnabled = true;
        Assert.True(dio.IsPwmEnabled, "Arrangement: PWM is running.");
        var disableShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ((INotifyPropertyChanged)dio).PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DigitalChannel.IsPwmEnabled) && !dio.IsPwmEnabled)
            {
                disableShown.TrySetResult();
            }
        };

        var releaseTheDevice = await HoldTheDeviceAsync(device);
        dio.IsPwmEnabled = false;
        Assert.True(dio.IsPwmEnabled, "The PWM disable went out at once, so nothing was parked.");
        dio.IsDigitalOn = true;       // HIGH, picked while the disable is still parked

        await releaseTheDevice();
        await disableShown.Task.WaitAsync(Patience);

        Assert.Equal("DIO:PORt:STATe 0,1", device.Sent.Last(c => c.StartsWith("DIO:PORt:STATe", StringComparison.Ordinal)));
        Assert.True(dio.IsDigitalOn, "The tile shows LOW for a pin the device drives HIGH.");
    }

    /// <summary>
    /// Second review of PR #706: an SD start against a device another operation holds is refused
    /// within the one busy-device limit (#547), not after waiting it out twice. It runs on the UI
    /// thread, so every extra second is a frozen window.
    /// </summary>
    [Fact]
    public async Task An_SD_start_against_a_held_device_is_refused_within_the_busy_limit()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 1, usb: true);
        device.AddChannel(device.AddAnalogInput(0, "AI0"));
        device.SwitchMode(DeviceMode.LogToDevice);

        var limit = AbstractStreamingDevice.CapabilityRefreshTimeout;
        var releaseTheDevice = await HoldTheDeviceAsync(device);
        try
        {
            // The start blocks its thread, as it blocks the UI thread in the app, so give it a
            // thread of its own, not a pool thread (#1251). The start queues its waits from that
            // thread, and a pool thread queues them to its own local queue, where a busy pool can
            // leave them behind the blocked thread.
            var waited = System.Diagnostics.Stopwatch.StartNew();
            var refusal = await Assert.ThrowsAsync<DeviceBusyException>(() => Task.Factory.StartNew(
                device.StartSdCardLogging, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
            waited.Stop();

            Assert.NotNull(refusal);

            // One limit, not two. A busy runner only adds time: it measured 6.7 s for one limit
            // (#1251). A start that waits out the limit two times cannot be refused before two
            // limits, 10 s. So the upper bound is just below two limits, not just above one.
            Assert.InRange(waited.Elapsed, limit - TimeSpan.FromMilliseconds(100), (2 * limit) - TimeSpan.FromSeconds(1));
        }
        finally
        {
            await releaseTheDevice();
        }
    }

    /// <summary>
    /// Review of PR #706: a channel subscribed while its enable is still parked, and switched off
    /// before the enable lands, must still be unsubscribed. Unsubscribe used to find only an
    /// active channel, so this one stayed in the active-channel list for good.
    /// </summary>
    [Fact]
    public async Task A_channel_turned_off_before_its_parked_enable_lands_is_unsubscribed()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 1);
        var channel = device.AddAnalogInput(0, "AI0");
        var manager = new LoggingManager(new NoDatabase());

        var releaseTheDevice = await HoldTheDeviceAsync(device);
        device.AddChannel(channel);
        manager.Subscribe(channel);
        Assert.False(channel.IsActive, "The enable went out at once, so nothing was parked.");

        manager.Unsubscribe(channel);
        device.RemoveChannel(channel);
        await releaseTheDevice();

        Assert.Empty(manager.SubscribedChannels);
    }

    /// <summary>Nothing on the subscribe path may touch the database.</summary>
    private sealed class NoDatabase : IDbContextFactory<LoggingContext>
    {
        public LoggingContext CreateDbContext() =>
            throw new InvalidOperationException("Channel subscription must not touch the database.");
    }

    /// <summary>
    /// Starts an exclusive operation on the Core device, the kind Core parks other senders behind,
    /// and returns once it holds the device. The returned task releases it and waits for it to end.
    /// </summary>
    internal static async Task<Func<Task>> HoldTheDeviceAsync(CoreBackedBenchDevice device)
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

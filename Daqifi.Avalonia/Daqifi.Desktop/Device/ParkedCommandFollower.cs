using Daqifi.Core.Device;
using Daqifi.Desktop.Common.Loggers;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Desktop.Device;

/// <summary>
/// Follows the commands that Core parked behind another operation, and announces each change once
/// its command has gone out.
/// </summary>
/// <remarks>
/// Core's <see cref="CoreStreamingDevice.ChannelStateChanged"/> (daqifi-core#1107) cannot replace this
/// class. Core raises it only for a real change. A parked command that Core drops, that the device
/// refuses, or that changes nothing raises nothing, so <see cref="WhenSentAsync"/> could end too early
/// or not at all. PR #971 tried it: <c>ParkedChannelChangeTests</c> has the three cases that failed.
/// This class can go when Core tells when its parked commands are done (daqifi-core#1226).
/// </remarks>
/// <param name="currentDevice">The Core device in use now, or null. A follow-up ends when it changes.</param>
/// <param name="marshal">Runs an announcement on the UI thread.</param>
/// <param name="window">How long a command is followed; ten minutes when null.</param>
internal sealed class ParkedCommandFollower(
    Func<CoreStreamingDevice?> currentDevice,
    Action<Action> marshal,
    IAppLogger logger,
    Func<string> deviceName,
    TimeSpan? window = null)
{
    /// <summary>Generous on purpose: a command can wait behind an SD card download, which takes minutes.</summary>
    private static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How many parked commands Core sends when an exclusive operation ends: Core's private
    /// <c>OperationSerializer.MaxDeferredSendsPerFlush</c>. A test compares the two.
    /// </summary>
    internal const int CoreParkedSendsPerRelease = 64;

    /// <summary>
    /// How many empty exclusive operations prove that every command parked before the first of
    /// them has gone out. Core parks a limited number of commands, sends them in order and drops the
    /// oldest on overflow, so the commands ahead of a followed one only shrink.
    /// </summary>
    private const int ReleasesThatDrainCore =
        DaqifiDevice.DefaultMaximumDeferredSends / CoreParkedSendsPerRelease + 1;

    private readonly record struct FollowUp(Task Ended, CoreStreamingDevice Device);

    private readonly TimeSpan _window = window ?? DefaultWindow;

    /// <summary>
    /// The latest open follow-up of each (target, property) pair. A follow-up removes its entries
    /// before its task completes, so each task in here is still open. Guarded by itself.
    /// </summary>
    private readonly Dictionary<(object Target, string Property), FollowUp> _followUps = [];

    /// <summary>
    /// Completes when every followed command for <paramref name="property"/> has gone out, or its
    /// follow-up gave up. Already complete when none is followed. Never faults.
    /// </summary>
    public Task WhenSentAsync(string property)
    {
        lock (_followUps)
        {
            return Task.WhenAll(_followUps
                .Where(followUp => followUp.Key.Property == property)
                .Select(followUp => followUp.Value.Ended));
        }
    }

    /// <summary>
    /// Follows a command that was just handed to Core for each of <paramref name="targets"/>, if
    /// Core may have parked it behind another operation. Once it has gone out, the device is gone,
    /// or the window has passed, runs <paramref name="announce"/> with the followed targets on the
    /// UI thread.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Call it right after the command and before the first announcement of the change, so a
    /// command that lands while that announcement's handlers run is still followed.
    /// </para>
    /// <para>
    /// Core records a change only when its command goes out. It sends parked commands when the
    /// operation holding the device ends. So the follow-up runs empty exclusive operations, each of
    /// which ends with another release, until it knows the command has gone out.
    /// </para>
    /// <para>
    /// It knows in one of two ways. The target reads the requested state (<paramref name="landed"/>)
    /// when it did not before. Or <see cref="ReleasesThatDrainCore"/> releases have passed. The second
    /// covers a command whose effect never shows: profile activation parks "disable all" and then
    /// "enable the profile's channels", and a channel in the profile can read on throughout.
    /// </para>
    /// <para>
    /// While an earlier follow-up of the target is open, what the target reads proves nothing: in
    /// that profile switch, the two commands can go out in different releases, and the channel reads
    /// off in between. So the target is followed even when it already reads the requested state, and
    /// its state counts only once the earlier follow-up has ended. The announcement then waits for the
    /// earlier one too: releases prove that a command went out, not that it was announced. Thus the
    /// last announcement for a target comes after the last command for it.
    /// </para>
    /// </remarks>
    public void Follow<T>(
        IEnumerable<T> targets, string property, Func<T, bool> landed, Action<IReadOnlyList<T>> announce)
        where T : notnull
    {
        if (currentDevice() is not { IsConnected: true } coreDevice)
        {
            return;
        }

        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var earlier = new List<FollowUp>();
        var pending = new List<T>();
        lock (_followUps)
        {
            foreach (var target in targets)
            {
                if (_followUps.TryGetValue((target, property), out var followUp))
                {
                    if (followUp.Ended == finished.Task)
                    {
                        continue;   // the target is in the list twice
                    }

                    earlier.Add(followUp);
                }
                else if (landed(target))
                {
                    continue;
                }

                pending.Add(target);
                _followUps[(target, property)] = new FollowUp(finished.Task, coreDevice);
            }
        }

        if (pending.Count == 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await WaitUntilSentAsync(coreDevice, earlier, () => pending.All(landed)).ConfigureAwait(false);

            try
            {
                marshal(() => announce(pending));
            }
            catch (Exception ex)
            {
                logger.Warning(ex, $"Could not announce a channel change on device {deviceName()}.");
            }
            finally
            {
                // After the announcement is raised or posted, so a later follow-up waiting on this
                // one announces after it.
                lock (_followUps)
                {
                    foreach (var target in pending)
                    {
                        // A later follow-up may have taken the entry over.
                        if (_followUps.GetValueOrDefault((target, property)).Ended == finished.Task)
                        {
                            _followUps.Remove((target, property));
                        }
                    }
                }

                finished.TrySetResult();
            }
        });
    }

    private async Task WaitUntilSentAsync(
        CoreStreamingDevice coreDevice, List<FollowUp> earlier, Func<bool> landed)
    {
        bool InUse() => ReferenceEquals(currentDevice(), coreDevice) && coreDevice.IsConnected;

        using var limit = new CancellationTokenSource(_window);
        try
        {
            for (var releases = 0;
                 releases < ReleasesThatDrainCore
                 && !(earlier.All(followUp => followUp.Ended.IsCompleted) && landed()) && InUse();
                 releases++)
            {
                // Waits for the operation holding the device; its end, and this one's, each send
                // the next batch Core parked.
                await coreDevice.RunExclusiveAsync(_ => Task.CompletedTask, limit.Token).ConfigureAwait(false);
            }

            if (InUse())
            {
                // Not a follow-up on a Core device from before a reconnect: it can stay open until its
                // window ends, and what it follows went away with that connection.
                await Task.WhenAll(earlier.Where(followUp => followUp.Device == coreDevice).Select(followUp => followUp.Ended))
                    .WaitAsync(limit.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or DeviceNotConnectedException or ObjectDisposedException)
        {
            // Given up, or the device is gone. The views still read whatever Core recorded.
        }
        catch (Exception ex)
        {
            // Nothing awaits a follow-up, so a fault must end here, in the log.
            logger.Warning(ex, $"Could not follow a channel change on device {deviceName()}.");
        }
    }
}

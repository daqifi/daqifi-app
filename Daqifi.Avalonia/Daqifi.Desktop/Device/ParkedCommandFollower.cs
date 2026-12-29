using Daqifi.Core.Device;
using Daqifi.Desktop.Common.Loggers;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Desktop.Device;

/// <summary>
/// Follows the commands that Core parked behind another operation, and announces each change once
/// its command has gone out.
/// </summary>
/// <remarks>
/// Core's <see cref="CoreStreamingDevice.ChannelStateChanged"/> cannot replace this class. Core raises it
/// only for a real change, and says nothing about a parked command that it drops, that the device refuses
/// or that changes nothing. PR #971 tried it: <c>ParkedChannelChangeTests</c> has the three cases that
/// failed. <see cref="DaqifiDevice.WhenHeldBackSendsSettledAsync"/> knows when those are done too.
/// </remarks>
/// <param name="currentDevice">The Core device in use now, or null.</param>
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
    /// While an earlier follow-up of a target is open, the target is followed also when Core parked
    /// nothing, and the announcement waits for the earlier one. Thus the last announcement for a target
    /// comes after the last command for it.
    /// </para>
    /// </remarks>
    public void Follow<T>(IEnumerable<T> targets, string property, Action<IReadOnlyList<T>> announce)
        where T : notnull
    {
        if (currentDevice() is not { IsConnected: true } coreDevice)
        {
            return;
        }

        var limit = new CancellationTokenSource(_window);
        var sent = WhenSentByCoreAsync(coreDevice, limit.Token);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var earlier = new List<Task>();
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

                    // Not one on a Core device from before a reconnect: it can stay open until its
                    // window ends, and what it follows went away with that connection.
                    if (followUp.Device == coreDevice)
                    {
                        earlier.Add(followUp.Ended);
                    }
                }
                else if (sent.IsCompleted)
                {
                    continue;
                }

                pending.Add(target);
                _followUps[(target, property)] = new FollowUp(finished.Task, coreDevice);
            }
        }

        if (pending.Count == 0)
        {
            limit.Dispose();
            return;
        }

        _ = Task.Run(async () =>
        {
            using (limit)
            {
                await WaitAsync(Task.WhenAll([sent, .. earlier]), limit.Token).ConfigureAwait(false);
            }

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

    private static Task WhenSentByCoreAsync(CoreStreamingDevice coreDevice, CancellationToken limit)
    {
        try
        {
            return coreDevice.WhenHeldBackSendsSettledAsync(limit);
        }
        catch (InvalidOperationException)
        {
            // The caller is inside its own exclusive operation. Core parks nothing of that caller.
            return Task.CompletedTask;
        }
    }

    private async Task WaitAsync(Task done, CancellationToken limit)
    {
        try
        {
            await done.WaitAsync(limit).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Given up. The views still read whatever Core recorded.
        }
        catch (Exception ex)
        {
            // Nothing awaits a follow-up, so a fault must end here, in the log.
            logger.Warning(ex, $"Could not follow a channel change on device {deviceName()}.");
        }
    }
}

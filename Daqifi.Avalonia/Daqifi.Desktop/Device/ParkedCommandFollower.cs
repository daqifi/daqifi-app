using Daqifi.Core.Device;
using Daqifi.Desktop.Common.Loggers;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Desktop.Device;

/// <summary>
/// Follows the commands that Core parked behind another operation, and announces each change once
/// its command has gone out.
/// </summary>
/// <param name="currentDevice">The Core device in use now, or null. A follow-up ends when it changes.</param>
/// <param name="marshal">Runs an announcement on the UI thread.</param>
/// <param name="logger">Gets the faults of a follow-up, which nothing awaits.</param>
/// <param name="deviceName">The name of the device for the log.</param>
/// <param name="window">How long a command is followed; ten minutes when null.</param>
internal sealed class ParkedCommandFollower(
    Func<CoreStreamingDevice?> currentDevice,
    Action<Action> marshal,
    IAppLogger logger,
    Func<string> deviceName,
    TimeSpan? window = null)
{
    /// <summary>
    /// How long a parked command is followed. Generous on purpose: the operation it waits behind
    /// can be an SD card download, which takes minutes.
    /// </summary>
    private static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(10);

    private readonly TimeSpan _window = window ?? DefaultWindow;

    /// <summary>
    /// For each (target, property) pair being followed, the latest follow-up that follows it; it
    /// completes once that follow-up has announced. Guarded by itself.
    /// </summary>
    private readonly Dictionary<(object Target, string Property), Task> _followUps = [];

    /// <summary>
    /// Completes when every followed command for <paramref name="property"/> has gone out, or its
    /// follow-up gave up. Already complete when none is followed. Never faults.
    /// </summary>
    public Task WhenSentAsync(string property)
    {
        lock (_followUps)
        {
            var pending = _followUps
                .Where(followUp => followUp.Key.Property == property && !followUp.Value.IsCompleted)
                .Select(followUp => followUp.Value)
                .Distinct()
                .ToList();
            return pending.Count == 0 ? Task.CompletedTask : Task.WhenAll(pending);
        }
    }

    /// <summary>
    /// How many parked commands Core sends when an exclusive operation ends. Core 2.0.0's private
    /// <c>OperationSerializer.MaxDeferredSendsPerFlush</c>; re-check it on a Core uptake.
    /// </summary>
    private const int CoreParkedSendsPerRelease = 64;

    /// <summary>
    /// How many empty exclusive operations prove that every command parked before the first of
    /// them has gone out. Core keeps at most <see cref="Daqifi.Core.Device.DaqifiDevice.DefaultMaximumDeferredSends"/>
    /// parked commands, sends them in order, drops the oldest on overflow, and sends the next
    /// <see cref="CoreParkedSendsPerRelease"/> (or all that are left) as each operation ends. So
    /// the commands ahead of a followed one only shrink, and this many releases send them all.
    /// </summary>
    private const int ReleasesThatDrainCore =
        Daqifi.Core.Device.DaqifiDevice.DefaultMaximumDeferredSends / CoreParkedSendsPerRelease + 1;

    /// <summary>
    /// Follows a command that was just handed to Core for each of <paramref name="targets"/>, if
    /// Core may have parked it behind another operation. Once it has gone out, the device is gone,
    /// or <see cref="DefaultWindow"/> has passed, runs <paramref name="announce"/> with
    /// the followed targets on the UI thread.
    /// </summary>
    /// <returns>The targets being followed, empty when Core applied the command at once.</returns>
    /// <remarks>
    /// <para>
    /// Core records a channel, direction or PWM change only when its command goes out, and raises
    /// nothing then. It sends parked commands in order when the operation holding the device ends,
    /// at most 64 per release, and hands the rest to a background drain. So the follow-up runs
    /// empty exclusive operations, each of which ends with another release, until it knows the
    /// command has gone out.
    /// </para>
    /// <para>
    /// It knows in one of two ways. The target reads the requested state, when it did not before
    /// and no earlier follow-up for it is still waiting: then this command is what changed it.
    /// Or <see cref="ReleasesThatDrainCore"/> releases have passed, which send everything parked
    /// ahead of it. The second covers a command whose effect never shows: profile activation parks
    /// "disable all" and then "enable the profile's channels", and a channel in the profile can
    /// read on throughout.
    /// </para>
    /// <para>
    /// A target an earlier follow-up is still waiting on is followed even when it already reads
    /// the requested state, and its state counts only once that follow-up has finished. A profile
    /// that keeps an active input re-enables it behind a "disable all" that has not gone out. When
    /// the two go out in different releases, the input reads off in between, and a view refreshed
    /// then must be refreshed again once the re-enable has gone out (fourth and fifth reviews of
    /// PR #706). Each follow-up announces only after its own command went out, so the last
    /// announcement for a target comes after the last command for it.
    /// </para>
    /// <para>
    /// Call it right after the command and before the first announcement of the change, so a
    /// command that lands while that announcement's handlers run is still followed.
    /// </para>
    /// </remarks>
    public List<T> Follow<T>(
        IEnumerable<T> targets, string property, Func<T, bool> landed, Action<IReadOnlyList<T>> announce)
        where T : notnull
    {
        var coreDevice = currentDevice() is { IsConnected: true } connected ? connected : null;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var earlier = new Dictionary<T, Task>();
        var pending = new List<T>();
        lock (_followUps)
        {
            foreach (var target in targets)
            {
                var key = ((object)target, property);
                if (_followUps.TryGetValue(key, out var followUp) && !followUp.IsCompleted)
                {
                    earlier[target] = followUp;
                }

                if (earlier.ContainsKey(target) || !landed(target))
                {
                    pending.Add(target);
                    if (coreDevice != null)
                    {
                        _followUps[key] = finished.Task;
                    }
                }
            }
        }

        if (pending.Count == 0 || coreDevice == null)
        {
            return pending;
        }

        bool Landed(T target) =>
            (!earlier.TryGetValue(target, out var followUp) || followUp.IsCompleted) && landed(target);

        void Finish()
        {
            lock (_followUps)
            {
                foreach (var target in pending)
                {
                    if (_followUps.TryGetValue((target, property), out var followUp) && followUp == finished.Task)
                    {
                        _followUps.Remove((target, property));
                    }
                }
            }

            finished.TrySetResult();
        }

        _ = Task.Run(() => FollowAsync(
            coreDevice, () => pending.All(Landed), () => announce(pending), Finish));

        return pending;
    }

    private async Task FollowAsync(
        CoreStreamingDevice coreDevice, Func<bool> landed, Action announce, Action finished)
    {
        using var window = new CancellationTokenSource(_window);
        try
        {
            for (var releases = 0;
                 releases < ReleasesThatDrainCore && !landed()
                 && ReferenceEquals(currentDevice(), coreDevice) && coreDevice.IsConnected;
                 releases++)
            {
                // Waits for the operation holding the device; its end, and this one's, each send
                // the next batch Core parked.
                await coreDevice.RunExclusiveAsync(_ => Task.CompletedTask, window.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or DeviceNotConnectedException or ObjectDisposedException)
        {
            // Given up, or the device is gone. The views still read whatever Core recorded.
        }
        catch (Exception ex)
        {
            // Fire-and-forget: nothing awaits this, so a fault must end here, in the log.
            logger.Warning(ex, $"Could not follow a channel change on device {deviceName()}.");
        }

        try
        {
            marshal(announce);
        }
        catch (Exception ex)
        {
            logger.Warning(ex, $"Could not announce a channel change on device {deviceName()}.");
        }
        finally
        {
            // After the announcement is raised or posted, so a later follow-up waiting on this one
            // announces after it.
            finished();
        }
    }
}

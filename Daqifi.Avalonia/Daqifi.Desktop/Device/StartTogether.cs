namespace Daqifi.Desktop.Device;

/// <summary>Starts several devices so that their first samples come at nearly the same time.</summary>
/// <remarks>
/// Before a device can stream, it answers questions for 0.6 s over USB and up to 1.7 s over a slow WiFi link. So the
/// devices prepare at the same time, and each one waits until the others are ready too. Another program can take a device
/// during that wait. So each one then asks again whose it is, and starts at once if it is free. A second wait
/// after that question would let another program in again, so the devices can be as far apart as their answers.
/// </remarks>
internal static class StartTogether
{
    /// <summary>
    /// How long a ready device waits for the others. A device that does not answer, is busy or wakes from standby needs
    /// longer. The others then start without it.
    /// </summary>
    internal static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Runs <paramref name="start"/> for each device, and returns why each one did not start, or null, in the order of
    /// <paramref name="devices"/>. It blocks until all have ended, so call it off the UI thread.
    /// </summary>
    /// <param name="devices">The devices.</param>
    /// <param name="start">Starts one device. It calls its second argument when it is ready. If that returns true, it has
    /// waited, and must make sure again that the device is free before the start command. A device that fails before that does
    /// not hold up the others.</param>
    internal static IReadOnlyList<Exception?> Run<T>(IReadOnlyList<T> devices, Action<T, Func<bool>> start)
    {
        if (devices.Count < 2) { return [.. devices.Select(device => Start(device, static () => false))]; }

        using var notReady = new CountdownEvent(devices.Count);
        // A thread for each: they block, and the thread pool has only a few at once.
        var starts = devices.Select(device => Task.Factory.StartNew(
            () => StartWithOthers(device), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        Task.WaitAll(starts);
        return [.. starts.Select(done => done.Result)];

        Exception? StartWithOthers(T device)
        {
            var isCounted = false;
            var failure = Start(device, () =>
            {
                if (Count()) { notReady.Wait(LongestWait); }
                return true;
            });
            Count();
            return failure;

            bool Count()
            {
                if (isCounted) { return false; }
                isCounted = true;
                notReady.Signal();
                return true;
            }
        }

        Exception? Start(T device, Func<bool> waitForOthers)
        {
            try
            {
                start(device, waitForOthers);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }
    }
}

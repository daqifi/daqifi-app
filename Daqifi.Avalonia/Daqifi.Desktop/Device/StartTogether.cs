namespace Daqifi.Desktop.Device;

/// <summary>Starts several devices so that their first samples come at nearly the same time.</summary>
/// <remarks>
/// Before a device can stream, it answers questions for 0.6 s over USB and up to 1.7 s over a slow WiFi link. So the
/// devices prepare at the same time, and each one waits until the others are ready too. Another program can take a device
/// during that wait. So each one then asks again whose it is, waits a short time for the others that ask, and starts.
/// </remarks>
internal static class StartTogether
{
    /// <summary>
    /// How long a ready device waits for the others. A device that does not answer, is busy or wakes from standby needs
    /// longer. The others then start without it.
    /// </summary>
    internal static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(2);

    /// <summary>How long a device waits for the others that ask again. That is one question, 0.3 s over USB.</summary>
    internal static readonly TimeSpan LongestSecondWait = TimeSpan.FromSeconds(0.5);

    /// <summary>
    /// Runs <paramref name="start"/> for each device, and returns why each one did not start, or null, in the order of
    /// <paramref name="devices"/>. It blocks until all have ended, so call it off the UI thread.
    /// </summary>
    /// <param name="devices">The devices.</param>
    /// <param name="start">Starts one device. It calls its second argument directly before the start command, with what it must
    /// do again after a wait. A single device does not wait, and that does not run. A device that fails before its start
    /// command does not hold up the others.</param>
    internal static IReadOnlyList<Exception?> Run<T>(IReadOnlyList<T> devices, Action<T, Action<Action>> start)
    {
        if (devices.Count < 2) { return [.. devices.Select(device => Start(device, static _ => { }))]; }

        using var notReady = new CountdownEvent(devices.Count);
        using var notAskedAgain = new CountdownEvent(devices.Count);
        // A thread for each: they block, and the thread pool has only a few at once.
        var starts = devices.Select(device => Task.Factory.StartNew(
            () => StartWithOthers(device), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        Task.WaitAll(starts);
        return [.. starts.Select(done => done.Result)];

        Exception? StartWithOthers(T device)
        {
            var toSignal = new Queue<CountdownEvent>([notReady, notAskedAgain]);
            var failure = Start(device, askAgain =>
            {
                WaitAtNext(LongestWait);
                askAgain();
                WaitAtNext(LongestSecondWait);
            });
            // A device that failed holds up nobody.
            while (toSignal.TryDequeue(out var missed)) { missed.Signal(); }
            return failure;

            void WaitAtNext(TimeSpan longest)
            {
                var all = toSignal.Dequeue();
                all.Signal();
                all.Wait(longest);
            }
        }

        Exception? Start(T device, Action<Action> waitForOthers)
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

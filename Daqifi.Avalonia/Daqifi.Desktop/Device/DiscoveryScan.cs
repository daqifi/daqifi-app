using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Desktop.Device;

/// <summary>
/// The device search of one transport, started and stopped as often as its owner needs. It owns the
/// running <see cref="ContinuousDeviceFinder"/> and gives up when passes keep failing.
/// </summary>
/// <remarks>
/// The callbacks run on Core's scan thread. A stop cannot call back an event that Core is raising at
/// that moment, so a handler can still run after its scan was stopped and replaced. A handler that
/// marshals must ask <see cref="IsCurrent"/> after the marshal, not before it.
/// </remarks>
internal sealed class DiscoveryScan
{
    /// <summary>
    /// How many passes in a row can fail before the scan stops. One failure is a bad pass, not a
    /// broken finder. Core scans through failed passes for ever, which is right for a library and
    /// wrong for a dialog that would show "Scanning…" over a finder that never works (issue #290).
    /// </summary>
    public const int MaxConsecutiveFaults = 3;

    private ContinuousDeviceFinder? _finder;
    private TimeSpan _passTimeout;

    /// <summary>The transport, for the log.</summary>
    public required string Name { get; init; }

    /// <summary>The key that makes two reports the same device (<see cref="ContinuousDiscoveryOptions.IdentitySelector"/>).</summary>
    public required Func<IDeviceInfo, string> IdentitySelector { get; init; }

    /// <summary>A device was found. The sender is the finder, for <see cref="IsCurrent"/>.</summary>
    public required EventHandler<DeviceDiscoveredEventArgs> DeviceDiscovered { get; init; }

    /// <summary>A device did not answer for some passes. The sender is as for <see cref="DeviceDiscovered"/>.</summary>
    public required EventHandler<DeviceLostEventArgs> DeviceLost { get; init; }

    /// <summary>A pass of the current scan ended without a failure.</summary>
    public required Action<DiscoveryPassReport> PassCompleted { get; init; }

    /// <summary>
    /// The scan gave up after <see cref="MaxConsecutiveFaults"/> and is stopped. A handler that
    /// marshals must ask <see cref="IsRunning"/> after the marshal: the scan can be started again.
    /// </summary>
    public required Action GaveUp { get; init; }

    /// <summary>The running finder, or null while stopped.</summary>
    public ContinuousDeviceFinder? Finder => _finder;

    public bool IsRunning => _finder is not null;

    /// <summary>Passes that failed since the start or the last good pass.</summary>
    public int ConsecutiveFaults { get; private set; }

    /// <summary>Whether <paramref name="finder"/>, the sender of an event, is the running one.</summary>
    public bool IsCurrent(object? finder) => finder is not null && ReferenceEquals(finder, _finder);

    /// <summary>Starts to scan with <paramref name="inner"/>, which the scan then owns. Call it only while stopped.</summary>
    public void Start(IDeviceFinder inner, TimeSpan interval, TimeSpan passTimeout)
    {
        ConsecutiveFaults = 0;
        _passTimeout = passTimeout;

        // The pass report resets the fault count, not the finder's DiscoveryCompleted: Core raises
        // that for a failed pass too, before its ScanError, so the count could never go past 1.
        ContinuousDeviceFinder? finder = null;
        finder = new ContinuousDeviceFinder(inner, new ContinuousDiscoveryOptions
        {
            Interval = interval,
            PassTimeout = passTimeout,
            IdentitySelector = IdentitySelector,
            Progress = new PassReportSink(report =>
            {
                // A pass that outlived its stop still reports. It must not clear the count of the
                // scan that replaced it.
                if (report.Outcome != DiscoveryPassOutcome.Completed || !IsCurrent(finder)) { return; }

                ConsecutiveFaults = 0;
                PassCompleted(report);
            }),
        });

        finder.DeviceDiscovered += DeviceDiscovered;
        finder.DeviceLost += DeviceLost;
        finder.ScanError += OnScanError;
        _finder = finder;
        finder.Start();
    }

    /// <summary>
    /// Stops the scan. The finder is retired at once, so a new <see cref="Start"/> is accepted before
    /// the returned task ends. The task ends when the scan loop has exited, so no new probe opens a
    /// port, or when the bounded wait runs out, because the dialog must not hang on a wedged port.
    /// </summary>
    /// <remarks>
    /// A probe that was in progress can still have its port open for a moment after the task ends: the
    /// cancelled pass does not wait for it. Core's connect waits for that probe before it opens the
    /// port (daqifi-core#1219, app #1331).
    /// </remarks>
    public async Task StopAsync()
    {
        // Atomic take: the give-up takes the finder too, from the scan thread. Only one may stop it.
        if (Interlocked.Exchange(ref _finder, null) is { } finder) { await StopAsync(finder); }
    }

    private async Task StopAsync(ContinuousDeviceFinder finder)
    {
        finder.DeviceDiscovered -= DeviceDiscovered;
        finder.DeviceLost -= DeviceLost;
        finder.ScanError -= OnScanError;

        try
        {
            // The loop can be mid-pass, so allow the full budget of a pass, plus slack to unwind.
            await finder.StopAsync().WaitAsync(_passTimeout + TimeSpan.FromSeconds(2));
        }
        catch (TimeoutException)
        {
            AppLogger.Instance.Warning($"{Name} discovery did not stop within timeout");
        }
        catch (OperationCanceledException)
        {
            // Expected on cancellation.
        }
        catch (ObjectDisposedException)
        {
            // Expected during shutdown.
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error(ex, $"Unexpected error while stopping {Name} discovery");
        }
        finally
        {
            // Also after a timeout: this is what releases the ports and sockets of the inner finder.
            // Dispose would then block for up to one more pass timeout, often on the UI thread.
            await finder.DisposeAsync();
        }
    }

    private void OnScanError(object? sender, ContinuousDiscoveryErrorEventArgs e)
    {
        if (!IsCurrent(sender)) { return; }

        var faults = ++ConsecutiveFaults;
        AppLogger.Instance.Error(e.Error, $"{Name} discovery pass failed (fault {faults}/{MaxConsecutiveFaults}).");
        if (faults < MaxConsecutiveFaults) { return; }

        // Take only the finder that failed, and before GaveUp: that can wait for the UI thread, which
        // can start the next scan in the meantime.
        var failed = (ContinuousDeviceFinder)sender!;
        if (Interlocked.CompareExchange(ref _finder, null, failed) != failed) { return; }

        // Not awaited: this is Core's scan thread, and the stop waits for the loop on it to exit.
        _ = StopAsync(failed);
        GaveUp();
    }

    /// <summary>
    /// Hands each pass report on, on the thread that reports it. Not <see cref="Progress{T}"/>, which
    /// posts to the captured context and could deliver a report after the ScanError of the next pass.
    /// </summary>
    private sealed class PassReportSink(Action<DiscoveryPassReport> onReport) : IProgress<DiscoveryPassReport>
    {
        public void Report(DiscoveryPassReport value) => onReport(value);
    }
}

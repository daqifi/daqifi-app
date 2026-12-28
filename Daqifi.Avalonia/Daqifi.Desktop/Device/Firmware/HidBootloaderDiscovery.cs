using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Desktop.Device.Firmware;

/// <summary>
/// Default <see cref="IBootloaderDiscovery"/> implementation: wraps Core's <see cref="HidDeviceFinder"/> in a
/// <see cref="ContinuousDeviceFinder"/> and forwards every discovered HID bootloader as a
/// <see cref="BootloaderDiscoveredEventArgs"/>. Unlike the connection dialog's old one-shot discovery,
/// this keeps polling so additional hot-plugged bootloaders are surfaced too; the watcher holds each one
/// exclusively the moment it appears, so the finder's per-pass open attempts on an already-held device
/// fail harmlessly (a refused exclusive open sends no I/O to the device).
/// </summary>
public sealed class HidBootloaderDiscovery : IBootloaderDiscovery, IDisposable
{
    #region Constants
    /// <summary>Default pause between discovery passes.</summary>
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(2);

    // Bound for Stop()'s wait on the scan loop's exit. Matches ContinuousDiscoveryOptions' default
    // PassTimeout — the longest a single in-flight pass is ever allowed to run — plus slack for the
    // loop to observe cancellation and unwind.
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);
    #endregion

    #region Private Fields
    private readonly IAppLogger _logger;
    private readonly object _sync = new();

    private ContinuousDeviceFinder? _finder;
    private IDeviceFinder? _passFinder;
    private bool _disposed;
    #endregion

    /// <summary>Makes the finder that lists the bootloaders of one pass. A test gives its own.</summary>
    internal Func<IDeviceFinder> CreateFinder { get; init; } = () => new HidDeviceFinder();

    /// <summary>The pause between passes. A test makes it shorter.</summary>
    internal TimeSpan PollInterval { get; init; } = DefaultPollInterval;

    /// <inheritdoc />
    public event EventHandler<BootloaderDiscoveredEventArgs>? BootloaderDiscovered;

    /// <inheritdoc />
    public event EventHandler<string>? BootloaderLost;

    /// <summary>Creates the discovery source.</summary>
    /// <param name="logger">Application logger for diagnostics.</param>
    public HidBootloaderDiscovery(IAppLogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public void Start()
    {
        lock (_sync)
        {
            if (_disposed || _finder != null)
            {
                return;
            }

            // The event of the finder inside: it comes on each pass for each board that is plugged in.
            // ContinuousDeviceFinder reports a board once, so a board that the watcher could not open
            // at that moment was not reported again until somebody unplugged it.
            var passFinder = CreateFinder();
            passFinder.DeviceDiscovered += OnDeviceDiscovered;
            var finder = new ContinuousDeviceFinder(
                passFinder,
                new ContinuousDiscoveryOptions { Interval = PollInterval });
            finder.DeviceLost += OnDeviceLost;
            finder.ScanError += OnScanError;
            _finder = finder;
            _passFinder = passFinder;
            finder.Start();
        }
    }

    /// <inheritdoc />
    public void Stop()
    {
        ContinuousDeviceFinder? finder;
        IDeviceFinder? passFinder;
        lock (_sync)
        {
            finder = _finder;
            passFinder = _passFinder;
            _finder = null;
            _passFinder = null;
        }

        if (finder == null || passFinder == null)
        {
            return;
        }

        passFinder.DeviceDiscovered -= OnDeviceDiscovered;
        finder.DeviceLost -= OnDeviceLost;
        finder.ScanError -= OnScanError;

        // Block (bounded by the finder's own pass timeout) until the scan loop has actually exited — not
        // just cancellation requested — so BootloaderWatcher's use of Stop() to pause discovery around a
        // flash can rely on discovery being fully quiesced before handing HID I/O to the flasher.
        // StopAsync is ConfigureAwait(false) throughout, so waiting on it here cannot deadlock even when
        // Stop() runs on the UI thread.
        try
        {
            if (!finder.StopAsync().Wait(StopTimeout))
            {
                _logger.Warning("Timed out waiting for bootloader discovery to stop.");
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Error stopping bootloader discovery");
        }
        finally
        {
            finder.Dispose();
        }
    }

    private void OnDeviceDiscovered(object? sender, DeviceDiscoveredEventArgs e)
    {
        try
        {
            var info = e.DeviceInfo;
            if (string.IsNullOrWhiteSpace(info.DevicePath))
            {
                return;
            }

            BootloaderDiscovered?.Invoke(this, new BootloaderDiscoveredEventArgs(info.DevicePath, info.Name, info.LocationKey));
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Error handling bootloader discovery");
        }
    }

    private void OnDeviceLost(object? sender, DeviceLostEventArgs e)
    {
        if (e.DeviceInfo.DevicePath is { Length: > 0 } path)
        {
            BootloaderLost?.Invoke(this, path);
        }
    }

    private void OnScanError(object? sender, ContinuousDiscoveryErrorEventArgs e)
    {
        _logger.Error(e.Error, "Error in bootloader discovery loop");
    }

    /// <summary>Stops discovery and releases the finder.</summary>
    public void Dispose()
    {
        // Mark disposed atomically with the same lock Start() gates on, before tearing down the finder.
        // Setting _disposed after Stop() (as opposed to before) would leave a window where a concurrent
        // Start() could observe _disposed == false and _finder == null and spin up a new finder that
        // outlives this Dispose() call.
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        Stop();
    }
}

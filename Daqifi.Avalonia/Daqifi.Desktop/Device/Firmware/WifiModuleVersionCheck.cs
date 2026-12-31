using Daqifi.Core.Device.Network;
using Daqifi.Core.Firmware;
using Microsoft.Extensions.Logging;

namespace Daqifi.Desktop.Device.Firmware;

/// <summary>
/// Asks a board for the firmware version of its WiFi module, and lets a module that is restarting
/// finish first (#1635). The check at a connect and the check during a firmware update both use it.
/// </summary>
/// <remarks>
/// Firmware 3.10.0 restarts a module that failed to start: after 2 s, then after twice as long each
/// time, up to 60 s. The module gives no version during that time, which looks the same as a module
/// that needs a flash, and a flash that meets a restart can fail (daqifi-nyquist-firmware#1610).
/// </remarks>
internal static class WifiModuleVersionCheck
{
    /// <summary>The pause between two questions about the state of the module.</summary>
    internal static readonly TimeSpan DefaultPause = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How often the state is asked: 3 minutes, which has seven restarts. A module that has not
    /// started by then can have blank or wrong firmware, and only a flash helps it.
    /// </summary>
    internal const int MAX_QUESTIONS = 36;

    /// <summary>
    /// Reads the version with <paramref name="retry"/>. When nothing was read and the board says that
    /// the module is starting or failed to start, waits for it and reads one more time, also when it
    /// has not started by then.
    /// </summary>
    /// <param name="device">The board, for the state of its module. Firmware before 3.9.0 does not
    /// report one, and the board is then not waited for.</param>
    /// <param name="module">The same board, for the version.</param>
    /// <param name="retry">How the version is read.</param>
    /// <param name="logger">Takes Core's record of each attempt.</param>
    /// <param name="pause">The pause between two questions about the state.</param>
    /// <param name="waiting">Runs once, when the wait begins.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    public static async Task<WifiChipInfoProbeResult> ReadAsync(
        IStreamingDevice device,
        IWifiChipInfoProvider module,
        WifiChipInfoRetryOptions retry,
        ILogger logger,
        TimeSpan pause,
        Action waiting,
        CancellationToken cancellationToken)
    {
        var probe = await module.GetWifiChipInfoWithRetryAsync(retry, logger, cancellationToken);
        if (probe.ChipInfo != null || !await IsRestartingAsync(device, cancellationToken))
        {
            return probe;
        }

        waiting();
        for (var question = 1; question < MAX_QUESTIONS; question++)
        {
            await Task.Delay(pause, cancellationToken);
            if (!await IsRestartingAsync(device, cancellationToken)) { break; }
        }

        // Also when the time is up: the first answer is minutes old, and a module that starts now does
        // not need a flash.
        return await module.GetWifiChipInfoWithRetryAsync(retry, logger, cancellationToken);
    }

    private static async Task<bool> IsRestartingAsync(IStreamingDevice device, CancellationToken cancellationToken)
    {
        await device.RefreshWifiLinkStateAsync(cancellationToken);
        return device.WifiLinkState is WifiLinkState.Initializing or WifiLinkState.InitializationFault;
    }
}

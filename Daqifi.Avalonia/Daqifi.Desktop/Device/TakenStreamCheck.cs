using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Desktop.Device;

/// <summary>
/// Finds out whether another program took the stream of a silent device (#1645). The board has one stream for all
/// its connections, and it does not tell this app when a start from another one takes it: the frames only stop.
/// </summary>
/// <remarks>
/// <para>
/// One question for each silence. The board answers it in about 0.3 s. When no answer comes, the usual advice stays.
/// </para>
/// <para>
/// Only over USB. A silence over WiFi is mostly a link that is mute for some seconds and then goes on. The question would
/// take frames that come in that time, and with no answer the next start is refused until a new connect.
/// </para>
/// <para>Call it from one thread (the UI thread).</para>
/// </remarks>
// Downstream-only: no upstream counterpart.
internal sealed class TakenStreamCheck
{
    private readonly Dictionary<IStreamingDevice, Task<bool>> _asked = new(ReferenceEqualityComparer.Instance);

    /// <summary>Asks the board. A seam for the tests.</summary>
    internal Func<IStreamingDevice, Task<bool>> Ask { get; init; } = static device =>
        device is AbstractStreamingDevice board ? board.IsTakenByAnotherProgramAsync() : Task.FromResult(false);

    /// <summary>
    /// Whether the board said that another program has the stream of <paramref name="device"/>, which is silent now.
    /// The first call of a silence asks, so it is false until the answer is there.
    /// </summary>
    internal bool IsTaken(IStreamingDevice device)
    {
        if (device.ConnectionType != ConnectionType.Usb) { return false; }

        if (!_asked.TryGetValue(device, out var answer))
        {
            _asked[device] = answer = AskSafelyAsync(device);
        }

        return answer is { IsCompletedSuccessfully: true, Result: true };
    }

    /// <summary>Data came again, so the next silence gets its own question.</summary>
    internal void Forget(IStreamingDevice device) => _asked.Remove(device);

    private async Task<bool> AskSafelyAsync(IStreamingDevice device)
    {
        try
        {
            var taken = await Ask(device).ConfigureAwait(false);
            if (taken) { AppLogger.Instance.Warning($"Another program took the stream of device {device.DeviceSerialNo}."); }
            return taken;
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Information($"Device {device.DeviceSerialNo} did not say who has its stream: {ex.Message}");
            return false;
        }
    }
}

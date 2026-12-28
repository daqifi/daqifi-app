using System.Runtime.CompilerServices;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Desktop.Device;

/// <summary>
/// Finds out whether another program took the stream of a silent device (#1645). The board has one stream for all
/// its connections, and it does not tell this app when a start from another one takes it: the frames only stop.
/// </summary>
/// <remarks>
/// <para>
/// Call <see cref="Judge"/> only when the app would treat the connection as lost. The question uses the reader of the
/// stream, so it takes frames that come at the same time. Earlier, that could cost samples of a recording whose stream
/// only paused. At this point the alternative is to disconnect, which ends the recording.
/// </para>
/// <para>
/// Only over USB: a silent WiFi link would have to carry the question too. One question for each silence.
/// Call it from one thread (the UI thread).
/// </para>
/// </remarks>
// Downstream-only: no upstream counterpart.
internal sealed class TakenStreamCheck
{
    /// <summary>What is known about a silent device.</summary>
    internal enum Verdict
    {
        /// <summary>The board has not answered yet.</summary>
        Asking,

        /// <summary>The board says that another program has the stream.</summary>
        Taken,

        /// <summary>The board says something else, or nothing.</summary>
        NotTaken,
    }

    // Weak: a lost device never gets a Forget, and its entry must not keep it in memory (review of PR #1664).
    private readonly ConditionalWeakTable<IStreamingDevice, Task<bool>> _asked = [];

    /// <summary>Asks the board, which takes 10 s at most. A seam for the tests.</summary>
    internal Func<IStreamingDevice, Task<bool>> Ask { get; init; } = static device =>
        device is AbstractStreamingDevice board ? board.IsTakenByAnotherProgramAsync() : Task.FromResult(false);

    /// <summary>Whether another program has the stream of <paramref name="device"/>. The first call of a silence asks.</summary>
    internal Verdict Judge(IStreamingDevice device)
    {
        if (device.ConnectionType != ConnectionType.Usb) { return Verdict.NotTaken; }

        if (!_asked.TryGetValue(device, out var answer))
        {
            answer = AskSafelyAsync(device);
            _asked.Add(device, answer);
        }

        return answer switch
        {
            { IsCompletedSuccessfully: true, Result: true } => Verdict.Taken,
            { IsCompleted: false } => Verdict.Asking,
            _ => Verdict.NotTaken,
        };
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

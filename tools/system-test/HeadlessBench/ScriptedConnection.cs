using Daqifi.Desktop;
using Daqifi.Desktop.ViewModels;

// How a --scripted state connects its ScriptedDevice to the app.

internal static partial class HeadlessBench
{
    /// <summary>Serial number the two device states give their <see cref="ScriptedDevice"/>. It
    /// reaches the UI — the drop notification names the device by it — so the rows assert against
    /// this constant rather than against whatever string happened to be passed.</summary>
    private const string ScriptedSerial = "SCRIPTED-DEV-1";

    /// <summary>
    /// Puts <paramref name="device"/> in front of the app the way the desktop puts a real one
    /// there: <c>ConnectionManager.Connect</c>, which every desktop connect path ends in —
    /// <c>ConnectionDialogViewModel.ConnectManualSerialCommand</c> included. The only layer above
    /// it that these rows skip is the one that opens a serial port, and replacing that layer is
    /// what a device double is for.
    /// </summary>
    /// <remarks>
    /// <c>RegisterConnectedDevice</c> is the wrong door, and choosing it would quietly gut
    /// CONN-LOST rather than fail visibly: it is the MOBILE entry point and wires diagnostics only,
    /// deliberately leaving <c>IDevice.ConnectionLost</c> unsubscribed because the mobile shell
    /// owns its own drop teardown. A device registered that way can be dropped all day and
    /// <c>ConnectionManager.OnDeviceConnectionLost</c> never runs — the row would pass by
    /// exercising nothing.
    /// </remarks>
    private static void ConnectScripted(DaqifiViewModel shell, ScriptedDevice device)
    {
        // Never block on it: headless, Dispatcher.UIThread IS this thread, and Connect marshals
        // its continuation after the awaited device.Connect() back onto it.
        var connecting = ConnectionManager.Instance.Connect(device);
        if (!PumpUntil(() => connecting.IsCompleted, TimeSpan.FromSeconds(30)))
        {
            throw new InvalidOperationException(
                "ConnectionManager.Connect had not returned 30 s after the scripted device was offered");
        }

        var result = connecting.GetAwaiter().GetResult();
        if (!result.IsConnected)
        {
            throw new InvalidOperationException(
                $"the scripted device was not accepted by ConnectionManager: status={result.Status}");
        }

        // The shell's own list follows from ConnectionManager's "ConnectedDevices" notification, so
        // wait for the app to have caught up rather than assuming the manager and the shell agree.
        if (!PumpUntil(() => shell.ConnectedDevices.Contains(device), TimeSpan.FromSeconds(10)))
        {
            throw new InvalidOperationException(
                "the scripted device was accepted by ConnectionManager but never reached the shell's " +
                "ConnectedDevices");
        }
    }
}

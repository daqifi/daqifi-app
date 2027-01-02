namespace Daqifi.Desktop.Device;

/// <summary>
/// How the user restarts a device whose own program has to start again.
/// </summary>
/// <remarks>
/// <para>
/// Neither half is enough alone. A device with a battery runs on when its cable comes out, so "unplug and replug" left
/// it as it was. With the cable in, the power button switches off the supplies of WiFi, the SD card and the inputs, and
/// the processor runs on (firmware <c>Power_Down</c> and <c>Button_Tasks</c>).
/// </para>
/// <para>
/// 6 seconds: the firmware switches off after 1 s, but the bootloader only after 5 s
/// (<c>BOOTLOADER_POWER_OFF_DURATION</c>), and a stopped update leaves the device there.
/// </para>
/// <para>For WiFi that gives no answer the button alone is enough: <c>WifiNoAnswer.Recovery</c>.</para>
/// </remarks>
// Downstream-only: no upstream counterpart.
internal static class DeviceRestart
{
    internal const string Steps =
        "To restart the device, unplug its USB cable. If its white light still blinks, it runs on its battery: hold the "
        + "power button for 6 seconds. Then plug it in or switch it on, and connect to it again.";
}

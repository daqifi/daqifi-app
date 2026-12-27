using Android.Content;
using Android.Hardware.Usb;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Device;

// NOTE: inside a `Daqifi.Avalonia.Android` namespace the root `Android.*`
// namespace is shadowed — reference Android types UNqualified via the usings
// above, never as `Android.Content.Context` (see MainActivity.cs).
namespace Daqifi.Avalonia.Android.Usb;

/// <summary>
/// Android implementation of <see cref="IMobileUsbConnector"/>: enumerates the
/// attached DAQiFi over the USB host API and connects it through
/// <see cref="UsbDeviceConnector"/>. Registered on <see cref="MobileUsbConnector"/>
/// by MainActivity at startup. EXPERIMENTAL — see AndroidUsbStreamTransport.
/// </summary>
public sealed class AndroidUsbConnector : IMobileUsbConnector
{
    private readonly Context _context;
    private readonly UsbManager? _usbManager;

    public AndroidUsbConnector(Context context)
    {
        // ApplicationContext — the UsbManager (a system service) outlives the activity.
        _context = context.ApplicationContext ?? context;
        _usbManager = _context.GetSystemService(Context.UsbService) as UsbManager;
    }

    public bool IsDeviceAttached =>
        _usbManager is not null && UsbDeviceConnector.FindDaqifiDevice(_usbManager) is not null;

    public async Task<UsbConnectResult> ConnectAsync(
        Func<TakeOverQuestion, CancellationToken, Task<bool>> askToTakeOver)
    {
        if (_usbManager is null)
        {
            return new UsbConnectResult(null, "This phone cannot connect to a USB device.");
        }

        var device = UsbDeviceConnector.FindDaqifiDevice(_usbManager);
        if (device is null)
        {
            return new UsbConnectResult(null,
                "No DAQiFi USB device found — attach it via a USB-C OTG cable and grant permission.");
        }

        return await UsbDeviceConnector
            .BuildConnectedDeviceAsync(_context, _usbManager, device, askToTakeOver)
            .ConfigureAwait(false);
    }
}

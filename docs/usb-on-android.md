# USB on Android

An Android phone can connect to a board with a USB-C cable and an OTG adapter. Live Graph, recording and the
SD card use the same code as for a board on USB at a computer. The first run on a phone was on 2026-07-17,
with a Samsung Galaxy A16. iOS gives third-party apps no USB host for a device without MFi certification, so the app has no
USB there.

## The parts

| Part | Class |
| --- | --- |
| Find the board, ask Android for permission, connect | `UsbDeviceConnector` in `Daqifi.Avalonia.Android/Usb/` |
| The link (USB CDC-ACM through `UsbManager`) | `AndroidUsbStreamTransport`, `UsbCdcStream` |
| The device that the app sees | `UsbStreamingDevice` in the shared library |
| The hook that the phone shell calls | `IMobileUsbConnector`. A head without USB registers none, and the button is hidden |

Everything above `IStreamTransport` is the same code as for the other links.

## Facts about the board

- It is a virtual serial port (CDC-ACM), VID `0x04D8`, PID `0xF794` (`DaqifiUsbIds` in Core). It is never a
  mass-storage drive.
- It has two interfaces: communications with an interrupt endpoint (`0x81`), and data with bulk out `0x02`
  and bulk in `0x82`. The packet size is 512 bytes, so the link is USB 2.0 High-Speed.
- **It sends nothing until DTR is set** (`SET_CONTROL_LINE_STATE`).
- It gives no serial number in the USB descriptor, so Android can't tell two boards apart. The app learns the
  serial number after it connects.

## Traps

- `System.IO.Ports` throws on Android. Nothing on this path may touch it.
- The connector must be registered before Avalonia builds the first view. A one-way binding reads
  `MobileUsbConnector.IsAvailable` once, and in 2026 that hid the button for three months (#460).
- In the Android head, the namespace `Daqifi.Avalonia.Android` hides `Android.*`. Use the types without
  a prefix.
- The app does not start when a board is plugged in. For that, put a `USB_DEVICE_ATTACHED` intent filter on
  `MainActivity` as an attribute. Do not write it in the manifest by hand: the generated Java name of the
  activity changes with the SDK, and the launcher then breaks.

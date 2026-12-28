using Daqifi.Desktop.Device;
using System.Collections.ObjectModel;
using System.Globalization;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// Groups legend items by device for compact display in the legend panel.
/// </summary>
public class DeviceLegendGroup
{
    /// <summary>
    /// Full device serial number.
    /// </summary>
    public string DeviceSerialNo { get; }

    /// <summary>
    /// The device label the legend group's header shows ("Nyquist 1 E898"), the rule the live
    /// screens use (<see cref="DeviceLabels.ForStored"/>, issue #836).
    /// </summary>
    // Replaces the upstream TruncatedSerialNo ("...4104", the decimal serial's tail).
    public string DeviceLabel { get; }

    /// <summary>The serial in the hex form the app shows, for the header's tooltip. Null, so no tooltip, when it is not known.</summary>
    // Downstream-only (issue #836).
    public string? SerialDisplay => DeviceSerials.NamesADevice(DeviceSerialNo) ? DeviceSerials.ToDisplay(DeviceSerialNo) : null;

    /// <summary>
    /// Channel legend items belonging to this device.
    /// </summary>
    public ObservableCollection<LoggedSeriesLegendItem> Channels { get; } = new();

    /// <summary>
    /// Initializes a new device legend group.
    /// </summary>
    /// <param name="deviceSerialNo">The device serial number for this group.</param>
    /// <param name="deviceLabel">
    /// The header label, normally the channels' <see cref="LoggedSeriesLegendItem.DeviceLabel"/>.
    /// Null makes it from the serial alone.
    /// </param>
    public DeviceLegendGroup(string deviceSerialNo, string? deviceLabel = null)
    {
        DeviceSerialNo = deviceSerialNo;
        DeviceLabel = deviceLabel ?? DeviceLabels.ForStored(null, deviceSerialNo);
    }

    /// <summary>
    /// Formats a frequency value in Hz as a compact, user-friendly string.
    /// </summary>
    /// <param name="frequencyHz">Frequency in Hz, or null if unknown.</param>
    /// <returns>
    /// A formatted string like "100 Hz", "1 kHz", "1.5 kHz", or "2 MHz".
    /// Returns an empty string when <paramref name="frequencyHz"/> is null or non-positive.
    /// </returns>
    public static string FormatFrequency(int? frequencyHz)
    {
        if (!frequencyHz.HasValue || frequencyHz.Value <= 0)
        {
            return string.Empty;
        }

        var hz = frequencyHz.Value;

        // "0.##" already drops the decimal point for a whole number, so there is no separate
        // whole-number format to choose between: 1.0 renders as "1" under it, not "1.00".
        if (hz >= 1_000_000)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:0.##} MHz", hz / 1_000_000.0);
        }

        if (hz >= 1_000)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:0.##} kHz", hz / 1_000.0);
        }

        return string.Format(CultureInfo.InvariantCulture, "{0} Hz", hz);
    }
}

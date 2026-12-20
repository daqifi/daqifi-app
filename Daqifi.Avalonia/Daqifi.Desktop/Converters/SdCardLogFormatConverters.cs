// Avalonia-only: no upstream counterpart, so no @port marker.

using Avalonia.Data.Converters;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Models;

namespace Daqifi.Desktop.Converters;

/// <summary>
/// The user-facing text of an <see cref="SdCardLogFormat"/> (issue #1226).
/// </summary>
/// <remarks>
/// The enum comes from Daqifi.Core, so a bare binding shows its member name ("Protobuf",
/// "Json"). These converters are bound with <c>x:Static</c> from <c>DevicesPanePrototype.axaml</c>
/// (the DATA FORMAT picker) and <c>LiveGraphPane.axaml</c> (the recording FORMAT readout). The
/// text lives in <see cref="SdCardLogFormatInfo"/>, beside the SD file list's labels.
/// </remarks>
public static class SdCardLogFormatConverters
{
    /// <summary>"Binary", "JSON", "CSV" — the same names as the SD file list.</summary>
    public static readonly IValueConverter DisplayName =
        new FuncValueConverter<SdCardLogFormat, string>(SdCardLogFormatInfo.DisplayNameFor);

    /// <summary>"Binary (smallest files)", "JSON", "CSV" — the DATA FORMAT picker items.</summary>
    public static readonly IValueConverter ChoiceLabel =
        new FuncValueConverter<SdCardLogFormat, string>(SdCardLogFormatInfo.ChoiceLabelFor);
}

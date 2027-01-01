using CommunityToolkit.Mvvm.ComponentModel;

namespace Daqifi.Desktop.Models;

public partial class SdCardFile : ObservableObject
{
    private readonly string? _relativePath;

    /// <summary>
    /// The name of the file on the SD card, without the folder it is in. For display, for the
    /// format, and for a suggested local file name. Never the name to send to the device: two
    /// bucket folders can hold the same name. Use <see cref="RelativePath"/> for that.
    /// </summary>
    public string FileName { get; init; }

    /// <summary>
    /// The device's identifier for the file: its path inside the log folder, as Core lists it
    /// (<c>Daqifi.Core.Device.SdCard.SdCardFileInfo.RelativePath</c>). That is the name for a file
    /// at the top of the folder, and <c>P001/log_….bin</c> for a file in a bucket folder, which the
    /// firmware uses once the folder holds about 65 logs. The device finds a bucket file only by
    /// this path (#1085, daqifi-core#1174). Import, CSV export and delete must pass this value, not
    /// <see cref="FileName"/>. Equal to <see cref="FileName"/> when not set.
    /// </summary>
    public string RelativePath
    {
        get => _relativePath ?? FileName;
        init => _relativePath = value;
    }

    /// <summary>
    /// The bucket folder the file is in, such as <c>P001</c>, or <c>null</c> for a file at the top
    /// of the log folder.
    /// </summary>
    public string? Folder => RelativePath.LastIndexOf('/') is > 0 and var slash ? RelativePath[..slash] : null;

    /// <summary>
    /// The user-facing label of the file: its name, and its bucket folder when it has one, so two
    /// files with the same name in two folders read differently (#1085). Display only: never sent to
    /// the device and never used as a local file name.
    /// </summary>
    public string DisplayName => Folder is { } folder ? $"{FileName} ({folder})" : FileName;

    /// <summary>
    /// The created date of the file
    /// </summary>
    public DateTime CreatedDate { get; set; }

    /// <summary>
    /// A user-facing display value for CreatedDate.
    /// </summary>
    public string CreatedDateDisplay => CreatedDate == DateTime.MinValue
        ? "Unknown"
        : CreatedDate.ToString("g");

    /// <summary>
    /// The size the device's directory listing reported for the file, or <c>null</c> when the
    /// listing entry carried no size token.
    /// </summary>
    /// <remarks>
    /// Nullable rather than defaulted to zero, because the two are different facts and the
    /// difference is the whole point of showing this: 0 is a log the device really did write with
    /// nothing in it (an interrupted recording), while "unknown" is a listing this app could not
    /// read a size out of. Collapsing them would have the list assert that a file is empty on the
    /// strength of a missing token. Core draws the same distinction for the same reason — see
    /// <c>Daqifi.Core.Device.SdCard.SdCardFileInfo.SizeInBytes</c>.
    /// </remarks>
    public long? SizeInBytes { get; init; }

    /// <summary>
    /// A user-facing size label. Says "Empty" rather than "0 B" for a zero-byte log, which is the
    /// fact a user needs in front of them: an empty log is the one file on a card that cannot
    /// import, and before this the list gave no sign of it at all (issue #521).
    /// </summary>
    public string SizeDisplay => SizeInBytes switch
    {
        null => "Size unknown",
        0 => "Empty",
        { } bytes => SizeText(bytes),
    };

    /// <summary>A size as the list of logs shows it.</summary>
    internal static string SizeText(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024L * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };

    /// <summary>
    /// True when the device reported this log as zero bytes. Drives the warning styling on the
    /// size chip: nothing can be imported from it, so it is worth more than a neutral chip.
    /// </summary>
    public bool IsEmpty => SizeInBytes == 0;

    /// <summary>
    /// True when the app has a complete imported session of this log (#1286). It changes while the row
    /// is on the screen: after an import, and after the user deletes the session.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOnlyPartlyImported))]
    private bool _isImported;

    /// <summary>
    /// The app has all of this log that an import can use, but not all of the log, such as the last record that was
    /// cut. IMPORT ALL does not import it a second time.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOnlyPartlyImported))]
    private bool _isImportedWithDataLeftOut;

    /// <summary>
    /// The row then has the amber mark of the recordings list, not the one of an imported log: the user keeps this file.
    /// Without a mark it looked like a log that the app does not have, and a second import made a second recording.
    /// </summary>
    public bool IsOnlyPartlyImported => IsImportedWithDataLeftOut && !IsImported;

    /// <summary>What <see cref="IsOnlyPartlyImported"/> means for the file.</summary>
    public const string PartlyImportedHelp = "The app has only a part of this log. The rest is only on the card, so keep this file. IMPORT ALL skips it.";

    /// <summary>
    /// Gets a user-facing format label based on the file extension.
    /// </summary>
    public string FormatDisplay => SdCardLogFormatInfo.DisplayNameFor(FileName);
}

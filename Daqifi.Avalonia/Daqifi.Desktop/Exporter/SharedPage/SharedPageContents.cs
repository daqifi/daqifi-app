// Avalonia-only: no upstream counterpart, so no @port marker.

using Daqifi.Core.Export;
using Daqifi.Desktop.Device;

namespace Daqifi.Desktop.Exporter.SharedPage;

/// <summary>A board of the recording: the label the app shows, and the name and the serial number that the recording stores.</summary>
public sealed record SharedPageBoard(string Label, string StoredName, string StoredSerial)
{
    /// <summary>The serial number as the app and the page show it. Empty when it is not known.</summary>
    public string Serial => DeviceSerials.NamesADevice(StoredSerial) ? DeviceSerials.ToDisplay(StoredSerial) : string.Empty;

    /// <summary>The texts that name this board. None for a board of which nothing is known: its label is only "Device".</summary>
    internal string[] Names => Serial.Length > 0 ? [Label, StoredName, Serial, StoredSerial] : string.IsNullOrEmpty(StoredName) ? [] : [Label, StoredName];
}

/// <summary>What a shared page will tell the person who gets it. The export dialog shows it before the export.</summary>
/// <param name="Title">The name of the recording.</param>
/// <param name="Start">The recorded clock at the first sample.</param>
/// <param name="UtcOffset">The UTC offset the page gives for that clock.</param>
/// <param name="Channels">The channels. Two boards can both have an AI0.</param>
/// <param name="Boards">The boards. Only in the file when the user asks for it.</param>
/// <param name="EstimatedBytes">The size of the file, from the first part of the recording.</param>
/// <param name="MaxBytes">The largest file the exporter writes.</param>
public sealed record SharedPageContents(
    string Title, DateTime Start, TimeSpan UtcOffset, IReadOnlyList<ChannelDescriptor> Channels,
    IReadOnlyList<SharedPageBoard> Boards, long? EstimatedBytes, long MaxBytes)
{
    /// <summary>The names of the channels, each one time.</summary>
    public IReadOnlyList<string> ChannelNames { get; } = [.. Channels.Select(c => c.ChannelName).Distinct(StringComparer.Ordinal)];

    /// <summary>Whether this names all that a file with this title and these channels says.</summary>
    internal bool Covers(string title, IEnumerable<ChannelDescriptor> channels) =>
        string.Equals(title, Title, StringComparison.Ordinal)
        && !channels.Select(c => c.Key).Except(Channels.Select(c => c.Key), StringComparer.Ordinal).Any();

    /// <summary>
    /// True when the export is not worth a try. The estimate is from the first part, and a quieter rest makes the
    /// file smaller, so a file that is only estimated over the limit can still fit. The writer holds the limit.
    /// </summary>
    public bool IsTooLong => EstimatedBytes > 2 * MaxBytes;

    /// <summary>
    /// A text that the file always has and that gives a board away: a user can put the serial number in the
    /// name of the recording or of a channel. Null when there is none.
    /// </summary>
    public string? TextThatNamesABoard()
    {
        var facts = Boards.SelectMany(b => b.Names)
            // A short text such as "1" is in too many names to mean the board.
            .Where(fact => fact?.Length >= 4)
            .ToList();
        return ChannelNames.Prepend(Title)
            .FirstOrDefault(text => text != null && facts.Exists(fact => text.Contains(fact, StringComparison.OrdinalIgnoreCase)));
    }
}

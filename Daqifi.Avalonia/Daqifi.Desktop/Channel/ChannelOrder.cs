using System.Globalization;
using Daqifi.Core.Export;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Channel;

/// <summary>
/// The one order of the channels of a device on every screen and in the CSV export (issue #1038):
/// the hardware place. Analog inputs come before digital channels, then the input number. The
/// name never sets the order: the user can change it, and a renamed AI0 ("Temp") must stay first.
/// </summary>
/// <remarks>
/// Before, the Channels pane, the desktop live legend, the profile editor, Logged Data and the CSV
/// export sorted by the name. That gives the hardware order only while every channel has its
/// default name. The phone Live Graph sorted by the input number, so the two disagreed as soon as
/// a channel had a name (#1006 keeps the name across a reconnect and a restart).
/// </remarks>
// Downstream-only: no upstream counterpart.
internal static class ChannelOrder
{
    /// <summary>The rank of a channel type: analog first. Core declares <see cref="ChannelType.Digital"/> first.</summary>
    internal static int TypeRank(ChannelType type) => type == ChannelType.Analog ? 0 : 1;

    /// <summary>Live channels in hardware order. Channels with the same place keep their order.</summary>
    internal static IOrderedEnumerable<T> ByHardwarePlace<T>(IEnumerable<T> channels) where T : IChannel =>
        channels.OrderBy(c => TypeRank(c.Type)).ThenBy(c => c.Index);

    /// <summary>
    /// Recorded channels in hardware order. The samples of a session store the name and the type,
    /// not the input number, so the number comes from the input that the session's channel list
    /// stores for the name (<c>RecordedChannel.Input</c>, "AI5"). A channel that the list does not
    /// name (an older session, or an import) comes after the others of its type, in the natural
    /// order of its name, which is the hardware order for the default names.
    /// </summary>
    /// <param name="channels">The channels.</param>
    /// <param name="type">The type of a channel.</param>
    /// <param name="input">The stored input of a channel, or <see langword="null"/>.</param>
    /// <param name="name">The recorded name of a channel.</param>
    internal static IOrderedEnumerable<T> ByRecordedPlace<T>(
        IEnumerable<T> channels, Func<T, ChannelType> type, Func<T, string?> input, Func<T, string> name) =>
        ThenByRecordedPlace(channels.OrderBy(_ => 0), type, input, name);

    /// <summary>
    /// <see cref="ByRecordedPlace"/> after the keys of <paramref name="ordered"/>, for example the
    /// device of each CSV column.
    /// </summary>
    internal static IOrderedEnumerable<T> ThenByRecordedPlace<T>(
        IOrderedEnumerable<T> ordered, Func<T, ChannelType> type, Func<T, string?> input, Func<T, string> name) =>
        ordered
            .ThenBy(c => TypeRank(type(c)))
            .ThenBy(c => InputNumber(input(c)) ?? int.MaxValue)
            .ThenBy(name, ChannelNameComparer.Default);

    /// <summary>
    /// The input number at the end of an input label ("AI5" gives 5, "DIO10" gives 10), or
    /// <see langword="null"/> when the label has none.
    /// </summary>
    internal static int? InputNumber(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return null;
        }

        var start = input.Length;
        while (start > 0 && char.IsAsciiDigit(input[start - 1]))
        {
            start--;
        }

        return start < input.Length
               && int.TryParse(input.AsSpan(start), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;
    }
}

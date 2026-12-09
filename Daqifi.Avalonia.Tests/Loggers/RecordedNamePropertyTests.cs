using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Xunit;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Pins <see cref="LoggingManager.FixRecordedNames"/> over random channel sets: within each group
/// of channels that share a stored serial number, no two record under the same name, and the
/// function returns.
/// </summary>
/// <remarks>
/// <para>
/// The database, Logged Data and the live plot key a sample by serial number and recorded name, so
/// two channels of one group under one recorded name share one column for ever (#670). The group is
/// the serial number compared without case, with a missing serial in the same group as the empty
/// one — which is how two boards that reported no serial stay apart.
/// </para>
/// <para>
/// The names and serials come from small pools so that collisions are the common case, not the rare
/// one: names that differ only by case, a name that is already another input's label (<c>AI3</c>),
/// a name that is already a suffixed name (<c>Temp (AI3)</c>, <c>Temp (AI3 2)</c>), blank and
/// missing names and serials, serials that differ only by case, and the same input number twice in
/// one group, as two boards without a serial give. The hand-rolled generator and fixed seed follow
/// <c>MinMaxDownsamplerTests</c>. Termination is shown by the test finishing: the counter loop is
/// the only loop that could run on, and every set here ends.
/// </para>
/// </remarks>
public sealed class RecordedNamePropertyTests
{
    private const int Seed = 20261130;
    private const int Sets = 2000;

    private static readonly string?[] Names =
    [
        null, "", " ", "\t", "Temp", "temp", "TEMP", "Temp ", "Temp (AI3)", "Temp (AI3 2)", "Temp (AI3 3)",
        "Temp (DIO3)", "Temp (AI0)", "AI0", "AI3", "ai3", "DIO0", "DIO3", "AI3 (AI3)", "AI0 (AI0)", "AI0 (AI0 2)",
    ];

    private static readonly string?[] Serials = [null, "", " ", "abc", "ABC", "Abc", "xyz"];

    /// <summary>A channel whose name, serial, type and input number the test sets.</summary>
    private sealed class TestChannel(string? name, ChannelType type, int index) : AbstractChannel
    {
        public override string Name { get; set; } = name!;
        public override ChannelDirection Direction { get; set; } = ChannelDirection.Input;
        public override int Index { get; } = index;
        public override string PhysicalName => Daqifi.Avalonia.Tests.Channels.TestChannelNames.Physical(Type, Index);
        public override ChannelType Type { get; } = type;
        public override bool IsActive => true;
        public override bool IsDigital => Type == ChannelType.Digital;
        public override bool IsAnalog => Type == ChannelType.Analog;
    }

    private static List<TestChannel> RandomChannels(Random random) =>
        [.. Enumerable.Range(0, random.Next(1, 25)).Select(_ => new TestChannel(
            Names[random.Next(Names.Length)],
            random.Next(2) == 0 ? ChannelType.Analog : ChannelType.Digital,
            random.Next(0, 5))
        {
            DeviceSerialNo = Serials[random.Next(Serials.Length)]!,
        })];

    [Fact]
    public void Recorded_names_are_unique_within_each_serial_group_for_any_channel_set()
    {
        var random = new Random(Seed);
        for (var set = 0; set < Sets; set++)
        {
            var channels = RandomChannels(random);

            LoggingManager.FixRecordedNames(channels);

            foreach (var group in channels.GroupBy(c => c.DeviceSerialNo ?? string.Empty, StringComparer.OrdinalIgnoreCase))
            {
                var recorded = group.Select(c => c.RecordedName).ToList();
                Assert.True(
                    recorded.Distinct(StringComparer.Ordinal).Count() == recorded.Count,
                    $"set {set}, serial group '{group.Key}': {string.Join(" | ", group.Select(c => $"{c.Type}{c.Index} '{c.Name}' -> '{c.RecordedName}'"))}");
            }

            foreach (var channel in channels)
            {
                // Each recorded name is the channel's own name, or its input's label for a blank one,
                // with at most a suffix after it — the user can still recognise it.
                var label = (channel.Type == ChannelType.Digital ? "DIO" : "AI") + channel.Index;
                var expectedStart = string.IsNullOrWhiteSpace(channel.Name) ? label : channel.Name;
                Assert.False(string.IsNullOrWhiteSpace(channel.RecordedName), $"set {set}: blank recorded name");
                Assert.StartsWith(expectedStart, channel.RecordedName, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>
    /// The first channel of a group, in input order, keeps its own name — the property that keeps
    /// the common case (no duplicates) recording exactly what the user typed.
    /// </summary>
    [Fact]
    public void The_first_channel_of_each_group_keeps_its_name()
    {
        var random = new Random(Seed + 1);
        for (var set = 0; set < Sets; set++)
        {
            var channels = RandomChannels(random);

            LoggingManager.FixRecordedNames(channels);

            foreach (var group in channels.GroupBy(c => c.DeviceSerialNo ?? string.Empty, StringComparer.OrdinalIgnoreCase))
            {
                var first = group.OrderBy(c => c.Type).ThenBy(c => c.Index).First();
                var label = (first.Type == ChannelType.Digital ? "DIO" : "AI") + first.Index;
                Assert.Equal(string.IsNullOrWhiteSpace(first.Name) ? label : first.Name, first.RecordedName);
            }
        }
    }
}

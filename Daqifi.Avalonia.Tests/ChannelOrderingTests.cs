using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Logger;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;
// Both assemblies declare a DataSample. This file always means the app's EF entity, which is
// what LoggingSessionSampleSource's in-memory constructor takes.
using DataSample = Daqifi.Desktop.Channel.DataSample;

namespace Daqifi.Avalonia.Tests;

/// <summary>
/// Pins the one rule this app orders channel names by.
///
/// <para>
/// Channel names are a prefix plus an index — <c>AI0</c>…<c>AI15</c>, <c>DIO0</c>…, <c>DI0</c>… —
/// and byte-wise ordering puts <c>AI10</c> and <c>AI11</c> between <c>AI1</c> and <c>AI2</c>. On a
/// board with fewer than ten channels that is invisible; the moment one has ten or more it is
/// wrong everywhere the order is visible, and in an exported CSV it is wrong *silently*: every
/// column holds correct values, they are just not in the columns a reader expects.
/// </para>
///
/// <para>
/// These tests exist because the app stated that rule three separate times — a local
/// <c>NaturalSortHelper</c> for the panes and the plot, <see cref="StringComparer.Ordinal"/> on the
/// exporter's database path, and no comparer at all on its in-memory path — and only the first of
/// the three was right. They assert the ORDER, never which comparer produced it, which is what let
/// them go on holding when the three were collapsed onto one, and again when that one was deleted
/// in favour of Daqifi.Core's <c>ChannelNameComparer</c> / <c>ChannelDescriptorComparer</c> (Core
/// 1.8.0). The rule now lives in Core; these tests pin that this app still gets that rule's answer.
/// </para>
/// </summary>
public class ChannelOrderingTests
{
    private const string DeviceName = "Nq1";
    private const string Serial = "SERIAL-A";

    /// <summary>
    /// Ten or more channels of one prefix — the smallest input on which byte-wise and numeric
    /// ordering disagree, and the shape a 16-channel Nq1 actually presents.
    /// </summary>
    private static readonly string[] SixteenAnalogInputs =
        [.. Enumerable.Range(0, 16).Select(i => $"AI{i}")];

    private static DataSample Sample(string channelName, string device = DeviceName, string serial = Serial, ChannelType type = ChannelType.Analog) =>
        new()
        {
            DeviceName = device,
            DeviceSerialNo = serial,
            ChannelName = channelName,
            Type = type,
            Color = "#FF000000",
        };

    private static LoggingSessionSampleSource InMemorySource(params DataSample[] samples) =>
        new(new LoggingSession { ID = 1 }, samples);

    #region The exporter's channel (i.e. CSV column) order

    /// <summary>
    /// The case the whole file is about: <c>AI2</c> must precede <c>AI10</c> in the exported
    /// column order. Both of <see cref="LoggingSessionSampleSource"/>'s paths feed
    /// <c>CsvExporter</c>, so both have to agree with Core's documented column order.
    /// </summary>
    [Fact]
    public void GetChannels_orders_a_two_digit_channel_index_numerically()
    {
        // Shuffled into the order a byte-wise sort would produce, so a test that passes cannot
        // be passing because the input happened to arrive sorted.
        var source = InMemorySource([.. new[] { "AI0", "AI1", "AI10", "AI11", "AI2", "AI9" }.Select(n => Sample(n))]);

        Assert.Equal(
            ["AI0", "AI1", "AI2", "AI9", "AI10", "AI11"],
            source.Channels.Select(c => c.ChannelName));
    }

    [Fact]
    public void GetChannels_orders_a_full_sixteen_channel_board()
    {
        var source = InMemorySource([.. SixteenAnalogInputs.Reverse().Select(n => Sample(n))]);

        Assert.Equal(SixteenAnalogInputs, source.Channels.Select(c => c.ChannelName));
    }

    /// <summary>
    /// Device name, then serial number, then channel name — Core's stated column order. Two
    /// boards both expose <c>AI0</c>, so the channel name alone cannot order the set.
    /// </summary>
    [Fact]
    public void GetChannels_orders_by_device_then_serial_then_channel()
    {
        var source = InMemorySource(
            Sample("AI10", device: "Nq2", serial: "SERIAL-B"),
            Sample("AI2", device: "Nq2", serial: "SERIAL-B"),
            Sample("AI10", device: "Nq1", serial: "SERIAL-B"),
            Sample("AI2", device: "Nq1", serial: "SERIAL-B"),
            Sample("AI10", device: "Nq1", serial: "SERIAL-A"),
            Sample("AI2", device: "Nq1", serial: "SERIAL-A"));

        Assert.Equal(
            [
                "Nq1:SERIAL-A:AI2", "Nq1:SERIAL-A:AI10",
                "Nq1:SERIAL-B:AI2", "Nq1:SERIAL-B:AI10",
                "Nq2:SERIAL-B:AI2", "Nq2:SERIAL-B:AI10",
            ],
            source.Channels.Select(c => c.Key));
    }

    /// <summary>
    /// Digital and analog channels sort by their prefix, so a board's DIO block stays contiguous
    /// and follows its AI block rather than interleaving with it.
    /// </summary>
    [Fact]
    public void GetChannels_keeps_each_prefix_contiguous()
    {
        var source = InMemorySource(
            [.. new[] { "DIO10", "AI10", "DIO2", "AI2", "DI10", "DI2" }.Select(n => Sample(n))]);

        Assert.Equal(
            ["AI2", "AI10", "DI2", "DI10", "DIO2", "DIO10"],
            source.Channels.Select(c => c.ChannelName));
    }

    /// <summary>
    /// The device name and serial number are compared ORDINALLY, not by the running machine's
    /// culture. <c>CsvExporter</c> writes columns in the order this method returns, and the
    /// database path orders inside SQLite under BINARY collation — so a culture-sensitive
    /// comparison here would make a session's exported bytes depend on the exporting machine's
    /// locale, and would make the two paths disagree with each other.
    ///
    /// <para>
    /// <c>"a"</c> vs <c>"B"</c> is the discriminating pair: ordinal puts uppercase first
    /// (<c>'B'</c> is 0x42, <c>'a'</c> is 0x61), every common culture puts <c>a</c> first.
    /// </para>
    /// </summary>
    [Fact]
    public void GetChannels_compares_device_identity_ordinally_not_by_culture()
    {
        var source = InMemorySource(
            Sample("AI0", device: "aardvark", serial: Serial),
            Sample("AI0", device: "Bison", serial: Serial));

        Assert.Equal(["Bison", "aardvark"], source.Channels.Select(c => c.DeviceName));
    }

    /// <summary>
    /// The CHANNEL name is compared ordinally too, not just the device identity above.
    ///
    /// <para>
    /// This is the one property the move to Core's comparer actually changed. The local helper
    /// compared a name's non-numeric part with
    /// <see cref="StringComparison.InvariantCultureIgnoreCase"/>, so it called <c>AI0</c> and
    /// <c>ai0</c> equal — two distinct columns collapsing to "same", which leaves their relative
    /// order down to whatever order the input arrived in. It also disagreed with the BINARY
    /// collation the database path reads its rows under, the very agreement
    /// <c>LoggingSessionSampleSource</c> exists to guarantee. Core's comparer is ordinal on the
    /// prefix, so the two paths now genuinely match.
    /// </para>
    /// </summary>
    [Fact]
    public void GetChannels_compares_the_channel_name_ordinally_not_case_insensitively()
    {
        var source = InMemorySource(Sample("ai0"), Sample("AI0"));

        // Ordinal: 'A' is 0x41, 'a' is 0x61, so the uppercase name sorts first — and, crucially,
        // the two are ordered at all rather than compared equal.
        Assert.Equal(["AI0", "ai0"], source.Channels.Select(c => c.ChannelName));
    }

    [Fact]
    public void GetChannels_collapses_repeated_samples_to_one_channel_each()
    {
        var source = InMemorySource(Sample("AI0"), Sample("AI0"), Sample("AI1"));

        Assert.Equal(["AI0", "AI1"], source.Channels.Select(c => c.ChannelName));
    }

    #endregion

    #region The plot/legend channel order

    /// <summary>
    /// <c>SessionDataRepository.DeduplicateChannelInfo</c> orders the series and legend entries a
    /// reopened session is plotted with. It reaches the same rule as the exporter and must give
    /// the same answer — a session whose legend and whose CSV disagree about which channel is
    /// second is worse than either order on its own.
    /// </summary>
    [Fact]
    public void DeduplicateChannelInfo_orders_a_two_digit_channel_index_numerically()
    {
        var rows = new[] { "AI0", "AI1", "AI10", "AI11", "AI2", "AI9" }
            .Select(n => new SessionChannelInfo(n, Serial, ChannelType.Analog, "#FF000000"));

        Assert.Equal(
            ["AI0", "AI1", "AI2", "AI9", "AI10", "AI11"],
            SessionDataRepository.DeduplicateChannelInfo(rows).Select(r => r.ChannelName));
    }

    [Fact]
    public void DeduplicateChannelInfo_orders_a_full_sixteen_channel_board()
    {
        var rows = SixteenAnalogInputs.Reverse()
            .Select(n => new SessionChannelInfo(n, Serial, ChannelType.Analog, "#FF000000"));

        Assert.Equal(
            SixteenAnalogInputs,
            SessionDataRepository.DeduplicateChannelInfo(rows).Select(r => r.ChannelName));
    }

    /// <summary>
    /// Two boards each expose <c>AI0</c>. Dedup is keyed on (serial, name), so both survive —
    /// dropping one would silently delete a channel's series from a two-board session's plot.
    /// </summary>
    [Fact]
    public void DeduplicateChannelInfo_keeps_the_same_channel_name_from_two_devices()
    {
        var rows = new[]
        {
            new SessionChannelInfo("AI0", "SERIAL-B", ChannelType.Analog, "#FF000000"),
            new SessionChannelInfo("AI0", "SERIAL-A", ChannelType.Analog, "#FF00FF00"),
            new SessionChannelInfo("AI0", "SERIAL-A", ChannelType.Analog, "#FF0000FF"),
        };

        var result = SessionDataRepository.DeduplicateChannelInfo(rows);

        Assert.Equal(2, result.Count);
        Assert.Equal(["SERIAL-B", "SERIAL-A"], result.Select(r => r.DeviceSerialNo));
        // First occurrence wins: the duplicate SERIAL-A row's colour must not replace it, or a
        // channel's plotted colour would depend on how many duplicate rows a session happened to
        // contain.
        Assert.Equal("#FF00FF00", result.Single(r => r.DeviceSerialNo == "SERIAL-A").Color);
    }

    [Fact]
    public void DeduplicateChannelInfo_keeps_each_prefix_contiguous()
    {
        var rows = new[] { "DIO10", "AI10", "DIO2", "AI2", "DI10", "DI2" }
            .Select(n => new SessionChannelInfo(n, Serial, ChannelType.Analog, "#FF000000"));

        Assert.Equal(
            ["AI2", "AI10", "DI2", "DI10", "DIO2", "DIO10"],
            SessionDataRepository.DeduplicateChannelInfo(rows).Select(r => r.ChannelName));
    }

    #endregion

    #region The two orders agree

    /// <summary>
    /// The property that motivated collapsing the three rules into one: for any channel set, the
    /// exporter's column order and the plot's series order are the same sequence. Asserted
    /// directly rather than left to be inferred from the two blocks above, so a future change to
    /// either one alone fails here.
    /// </summary>
    [Fact]
    public void The_exporter_and_the_plot_order_the_same_channel_set_identically()
    {
        string[] names = ["DIO2", "AI10", "AI2", "DIO10", "AI0", "DI3"];

        var exported = InMemorySource([.. names.Select(n => Sample(n))])
            .Channels
            .Select(c => c.ChannelName);

        var plotted = SessionDataRepository
            .DeduplicateChannelInfo(names.Select(n => new SessionChannelInfo(n, Serial, ChannelType.Analog, "#FF000000")))
            .Select(r => r.ChannelName);

        Assert.Equal(plotted, exported);
    }

    #endregion

    #region A renamed channel keeps its hardware place (#1038)

    /// <summary>The names of a session where AI2 is "Zeta" and AI10 is "Alpha", in byte-wise order.</summary>
    private static readonly string[] RenamedNames = ["AI0", "AI5", "Alpha", "DIO0", "DIO1", "Zeta"];

    /// <summary>The channel list such a session stores (<see cref="SessionDeviceMetadata.Channels"/>).</summary>
    private static SessionDeviceMetadata RenamedSessionList() => new()
    {
        DeviceSerialNo = Serial,
        DeviceName = DeviceName,
        Channels = SessionDeviceMetadata.SerializeChannels(
        [
            new RecordedChannel("AI0", "AI0", false), new RecordedChannel("Zeta", "AI2", false),
            new RecordedChannel("AI5", "AI5", false), new RecordedChannel("Alpha", "AI10", false),
            new RecordedChannel("DIO0", "DIO0", false), new RecordedChannel("DIO1", "DIO1", false),
        ]),
    };

    private static ChannelType TypeOf(string name) => name.StartsWith("DIO", StringComparison.Ordinal)
        ? ChannelType.Digital
        : ChannelType.Analog;

    [Fact]
    public void The_CSV_columns_follow_the_stored_input_and_not_the_name()
    {
        var session = new LoggingSession { ID = 1, DeviceMetadata = [RenamedSessionList()] };
        var source = new LoggingSessionSampleSource(
            session, Enumerable.Reverse(RenamedNames).Select(n => Sample(n, type: TypeOf(n))).ToList());

        Assert.Equal(["AI0", "Zeta", "AI5", "Alpha", "DIO0", "DIO1"], source.Channels.Select(c => c.ChannelName));
    }

    [Fact]
    public void The_Logged_Data_series_follow_the_stored_input_and_not_the_name()
    {
        var recorded = RenamedSessionList().ReadChannels()
            .ToDictionary(c => (Serial, c.Name));

        var rows = RenamedNames.Select(n => new SessionChannelInfo(n, Serial, TypeOf(n), "#FF000000"));

        Assert.Equal(
            ["AI0", "Zeta", "AI5", "Alpha", "DIO0", "DIO1"],
            SessionDataRepository.DeduplicateChannelInfo(rows, recorded).Select(r => r.ChannelName));
    }

    [Theory]
    [InlineData("AI5", 5)]
    [InlineData("DIO10", 10)]
    [InlineData("AI", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void The_input_number_is_the_number_at_the_end_of_the_input(string? input, int? expected) =>
        Assert.Equal(expected, Daqifi.Desktop.Channel.ChannelOrder.InputNumber(input));

    #endregion
}

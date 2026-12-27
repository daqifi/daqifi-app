using Daqifi.Core.Communication.Messages;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Xunit;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;
using CoreAnalogOutputChannel = Daqifi.Core.Channel.AnalogOutputChannel;
using CoreChannel = Daqifi.Core.Channel.IChannel;
using CoreChannelType = Daqifi.Core.Channel.ChannelType;
using CoreDigitalChannel = Daqifi.Core.Channel.DigitalChannel;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// The channel-sync invariant: (type, index) is unique among a device's
/// <see cref="AbstractStreamingDevice.DataChannels"/>, and a channel object stays the same object
/// for as long as its (type, index) stays on the device.
/// </summary>
/// <remarks>
/// Core 2.0.0 gives each (type, index) only once, so these lists with duplicates cannot come from
/// a real device. Before this was enforced, a list with a duplicate put both copies into
/// <c>DataChannels</c>, and the next sync threw <see cref="ArgumentException"/> from
/// <c>ToDictionary</c> on Core's status thread.
/// </remarks>
public class ChannelSyncInvariantTests
{
    [Fact]
    public void A_duplicate_channel_does_not_make_the_next_sync_throw()
    {
        var device = new SyncTestDevice();
        var first = new CoreAnalogChannel(0);

        device.SyncChannelsFromCore([first, new CoreAnalogChannel(0)]);
        var tile = Assert.Single(device.DataChannels);

        device.SyncChannelsFromCore([new CoreAnalogChannel(0)]);

        Assert.Same(tile, Assert.Single(device.DataChannels));
    }

    [Fact]
    public void The_first_channel_for_a_key_wins_when_the_tile_already_exists()
    {
        var device = new SyncTestDevice();
        device.SyncChannelsFromCore([new CoreAnalogChannel(0)]);
        var tile = (AnalogChannel)Assert.Single(device.DataChannels);

        var first = new CoreAnalogChannel(0);
        device.SyncChannelsFromCore([first, new CoreAnalogChannel(0)]);

        Assert.Same(tile, Assert.Single(device.DataChannels));
        Assert.Same(first, tile.CoreChannel);
    }

    [Fact]
    public void A_duplicate_already_in_DataChannels_does_not_make_the_sync_throw()
    {
        // DataChannels has a public setter, so a duplicate can also arrive from outside the sync.
        var device = new SyncTestDevice();
        device.SyncChannelsFromCore([new CoreAnalogChannel(0)]);
        var tile = Assert.Single(device.DataChannels);
        device.DataChannels.Add(tile);

        device.SyncChannelsFromCore([new CoreAnalogChannel(0)]);

        Assert.Same(tile, Assert.Single(device.DataChannels));
    }

    /// <summary>
    /// The UI thread reads the list with no lock while Core syncs on its own thread. So a list that a
    /// reader has must never change.
    /// </summary>
    [Fact]
    public void A_list_that_a_reader_has_does_not_change_in_a_sync_or_a_disconnect()
    {
        var device = new SyncTestDevice();
        device.SyncChannelsFromCore([new CoreAnalogChannel(0), new CoreAnalogChannel(1)]);
        var read = device.DataChannels;
        var before = read.ToList();

        device.SyncChannelsFromCore([new CoreAnalogChannel(0)]);
        Assert.Equal(before, read);
        Assert.Single(device.DataChannels);

        read = device.DataChannels;
        device.Disconnect();
        Assert.Single(read);
        Assert.Empty(device.DataChannels);
    }

    [Fact]
    public void Core_rebuilding_its_channel_list_during_a_sync_does_not_make_the_sync_throw()
    {
        // Core rebuilds its list on its consumer thread and on the capability-read thread. Here
        // the rebuild runs inside the sync instead, at a fixed point: ReplaceCoreChannel raises
        // PropertyChanged on a tile while the sync walks Core's channels.
        var core = new TestCoreDevice("Core");
        core.PopulateChannelsFromStatus(new DaqifiOutMessage { AnalogInPortNum = 4, AnalogInRes = 65535 });
        var device = new SyncTestDevice();
        device.SyncFromCore(core);
        Assert.Equal(4, device.DataChannels.Count);

        var rebuilt = false;
        ((AnalogChannel)device.DataChannels[0]).PropertyChanged += (_, _) =>
        {
            if (rebuilt)
            {
                return;
            }

            rebuilt = true;
            core.PopulateChannelsFromStatus(new DaqifiOutMessage { AnalogInPortNum = 8, AnalogInRes = 65535 });
        };

        var thrown = Record.Exception(() => device.SyncFromCore(core));

        Assert.True(rebuilt, "the rebuild did not run during the sync");
        Assert.Null(thrown);
        // The sync used the list as it was when the sync started.
        Assert.Equal(4, device.DataChannels.Count);
        Assert.Equal(8, core.Channels.Count);
    }

    /// <summary>
    /// Random lists of Core channels, synced one after another: duplicates (the same Core object
    /// and a new one), channels that go and come back, an index that changes type, the order
    /// changing, and analog outputs, which get no tile.
    /// </summary>
    [Theory]
    [InlineData(20261129)]
    [InlineData(20261130)]
    [InlineData(20261201)]
    [InlineData(20261202)]
    [InlineData(20261203)]
    public void Repeated_syncs_keep_keys_unique_and_reuse_surviving_channels(int seed)
    {
        const int syncCount = 200;
        var random = new Random(seed);
        var device = new SyncTestDevice();

        // Core reuses its channel objects across status messages, so a list sometimes gives an
        // object it gave before.
        var pool = new List<CoreChannel>();

        for (var step = 0; step < syncCount; step++)
        {
            var input = RandomChannelList(random, pool);
            var before = device.DataChannels.ToDictionary(Key);

            var thrown = Record.Exception(() => device.SyncChannelsFromCore(input));
            Assert.True(thrown == null, $"seed {seed}, sync {step}: threw {thrown}\ninput: {Describe(input)}");

            var after = device.DataChannels;
            var expected = Dedupe(input);
            var context = $"seed {seed}, sync {step}, input: {Describe(input)}";

            // Keys are unique, and the set is the input without duplicates, in input order.
            Assert.True(after.Select(Key).Distinct().Count() == after.Count, $"duplicate key; {context}");
            Assert.True(
                expected.Select(Key).SequenceEqual(after.Select(Key)),
                $"expected [{Describe(expected)}] but got [{string.Join(", ", after.Select(Key))}]; {context}");

            for (var i = 0; i < after.Count; i++)
            {
                // Each app channel reads the first Core channel given for its key.
                Assert.True(ReferenceEquals(expected[i], CoreOf(after[i])), $"{Key(after[i])} is not the first Core channel; {context}");

                // A channel whose key survives is the same object; a new key is a new object.
                if (before.TryGetValue(Key(after[i]), out var previous))
                {
                    Assert.True(ReferenceEquals(previous, after[i]), $"{Key(after[i])} was not reused; {context}");
                }
                else
                {
                    Assert.DoesNotContain(after[i], before.Values);
                }
            }
        }
    }

    private static List<CoreChannel> RandomChannelList(Random random, List<CoreChannel> pool)
    {
        var list = new List<CoreChannel>();
        var length = random.Next(0, 10);

        for (var i = 0; i < length; i++)
        {
            if (list.Count > 0 && random.Next(5) == 0)
            {
                // The same Core object again.
                list.Add(list[random.Next(list.Count)]);
            }
            else if (pool.Count > 0 && random.Next(2) == 0)
            {
                list.Add(pool[random.Next(pool.Count)]);
            }
            else
            {
                // Only four indexes, so keys collide often; each index can be any type.
                var index = random.Next(4);
                CoreChannel channel = random.Next(5) switch
                {
                    0 or 1 => new CoreAnalogChannel(index),
                    2 or 3 => new CoreDigitalChannel(index),
                    _ => new CoreAnalogOutputChannel(index)
                };
                pool.Add(channel);
                list.Add(channel);
            }
        }

        return list;
    }

    /// <summary>The input as the device should hold it: the first channel for each key, no analog outputs.</summary>
    private static List<CoreChannel> Dedupe(IEnumerable<CoreChannel> input) =>
        input.Where(c => c.Type != CoreChannelType.AnalogOutput).DistinctBy(Key).ToList();

    private static string Key(CoreChannel channel) => $"{channel.Type}:{channel.ChannelNumber}";

    private static string Key(IChannel channel) => $"{channel.Type}:{channel.Index}";

    private static CoreChannel? CoreOf(IChannel channel) => channel switch
    {
        AnalogChannel analog => analog.CoreChannel,
        DigitalChannel digital => digital.CoreChannel,
        _ => null
    };

    private static string Describe(IEnumerable<CoreChannel> channels) =>
        string.Join(", ", channels.Select(Key));

    /// <summary>
    /// Core syncs on its own thread while the UI reads. A list that the UI is reading must not
    /// change: a copy of a list that is cleared and filled can be empty or hold a null entry.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_list_that_a_reader_holds_does_not_change(bool disconnect)
    {
        var device = new SyncTestDevice();
        device.SyncChannelsFromCore([new CoreAnalogChannel(0), new CoreAnalogChannel(1)]);
        var held = device.DataChannels;
        var channels = held.ToList();

        if (disconnect) { device.Disconnect(); }
        else { device.SyncChannelsFromCore([new CoreAnalogChannel(1)]); }

        Assert.Equal(channels, held);
        Assert.Equal(disconnect ? [] : [channels[1]], device.DataChannels);
    }

    private sealed class SyncTestDevice : AbstractStreamingDevice
    {
        public override ConnectionType ConnectionType => ConnectionType.Usb;

        protected override void SendMessage(IOutboundMessage<string> message) =>
            throw new NotSupportedException();

        public void SyncFromCore(Daqifi.Core.Device.DaqifiDevice coreDevice) => SyncFromCoreDevice(coreDevice);
    }
}

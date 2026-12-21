using Avalonia.Media;
using Avalonia.Media.Immutable;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Models;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using IStreamingDevice = Daqifi.Desktop.Device.IStreamingDevice;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Issue #999: the name, the scaling and the colour that the user gave a channel were lost when the
/// board disconnected and connected again, and also when the app started again. The app now
/// records them for each (serial number, input) when the user changes them, and gives them back
/// when the same board connects.
/// </summary>
/// <remarks>
/// A reconnect makes a new device object for the same board, so each test connects a second board
/// with the same serial number. A new <see cref="ConnectionManager"/> and a new
/// <see cref="DaqifiSettings"/> on the same file are a restart of the app.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class ReconnectChannelSettingsTests : IDisposable
{
    private static readonly IBrush Purple = new ImmutableSolidColorBrush(Color.Parse(MaterialColors.Purple700));

    private readonly List<CoreBackedBenchDevice> _created = [];

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "channel-settings-" + Guid.NewGuid().ToString("N"));

    private string SettingsPath => Path.Combine(_directory, "DAQifiConfiguration.xml");

    public ReconnectChannelSettingsTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        foreach (var device in _created)
        {
            device.Dispose();
        }

        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    /// <summary>A bench device whose connect and disconnect touch no transport.</summary>
    private sealed class ReconnectingBenchDevice(int analogInputs) : CoreBackedBenchDevice(analogInputs)
    {
        public override bool Connect() => true;

        public override bool Disconnect()
        {
            DataChannels.Clear();
            return true;
        }
    }

    private static ConnectionManager NewRun(DaqifiSettings settings) =>
        new(() => [], _ => { }, action => action(), settings: settings);

    private DaqifiSettings NewSettings() => new(SettingsPath);

    /// <summary>A board with four analog inputs that have the default names, as Core gives them.</summary>
    private CoreBackedBenchDevice Board(string serial)
    {
        var device = new ReconnectingBenchDevice(4) { Name = serial, DeviceSerialNo = serial, MacAddress = "" };
        _created.Add(device);
        device.Metadata = device.Metadata with { Capabilities = new Daqifi.Core.Device.DeviceCapabilities { MaximumSampleRateHz = 1000 } };
        for (var i = 0; i < 4; i++)
        {
            var channel = device.AddAnalogInput(i, "");
            channel.Name = channel.PhysicalName;
        }
        return device;
    }

    private static async Task Connect(ConnectionManager manager, IStreamingDevice device)
    {
        var result = await manager.Connect(device);
        Assert.True(result.IsConnected);
    }

    private static IChannel Input(IStreamingDevice device, int index) =>
        device.DataChannels.Single(c => c.Type == ChannelType.Analog && c.Index == index);

    /// <summary>What the user does in the AI1 settings drawer, in the test of the issue.</summary>
    private static void SetUpTempProbe(IChannel channel)
    {
        channel.Name = "Temp probe";
        channel.ScaleExpression = "x^2 * 100";
        channel.IsScalingActive = true;
        channel.ChannelColorBrush = Purple;
    }

    private static void AssertTempProbe(IChannel channel)
    {
        Assert.Equal("Temp probe", channel.Name);
        Assert.Equal("x^2 * 100", channel.ScaleExpression);
        Assert.True(channel.IsScalingActive);
        Assert.True(channel.HasValidExpression);
        Assert.Equal(DataSample.FormatColor(Purple), DataSample.FormatColor(channel.ChannelColorBrush));
    }

    private static void AssertDefaults(IChannel channel)
    {
        Assert.Equal(channel.PhysicalName, channel.Name);
        Assert.False(channel.IsScalingActive);
        Assert.Equal(
            DataSample.FormatColor(ChannelColorManager.Instance.ColorFor(channel.Type, channel.Index)),
            DataSample.FormatColor(channel.ChannelColorBrush));
    }

    [Fact]
    public async Task The_same_board_connected_again_gets_the_name_scaling_and_colour_back()
    {
        var manager = NewRun(NewSettings());
        var first = Board("SN-999-SAME");
        await Connect(manager, first);
        SetUpTempProbe(Input(first, 1));

        manager.Disconnect(first);
        var again = Board("SN-999-SAME");
        await Connect(manager, again);

        AssertTempProbe(Input(again, 1));
        AssertDefaults(Input(again, 0)); // an input the user did not change keeps its defaults
    }

    /// <summary>
    /// The app can quit with the board still connected, so the settings must be in the file before
    /// anything disconnects.
    /// </summary>
    [Fact]
    public async Task The_settings_come_back_after_a_restart_with_the_board_still_connected()
    {
        var firstRun = NewRun(NewSettings());
        var first = Board("SN-999-RESTART");
        await Connect(firstRun, first);
        SetUpTempProbe(Input(first, 1));

        var secondRun = NewRun(NewSettings());
        var again = Board("SN-999-RESTART");
        await Connect(secondRun, again);

        AssertTempProbe(Input(again, 1));
    }

    /// <summary>
    /// #1276 review: a text that an earlier version accepted and this one refuses comes back as the
    /// user typed it, scales nothing, and the recording notice names the channel.
    /// </summary>
    [Fact]
    public async Task A_saved_expression_that_is_refused_now_comes_back_as_raw_and_is_named_in_the_notice()
    {
        var firstRun = NewRun(NewSettings());
        var first = Board("SN-1276-REFUSED");
        await Connect(firstRun, first);
        SetUpTempProbe(Input(first, 1));
        Input(first, 1).ScaleExpression = "x**2**3";

        var again = Board("SN-1276-REFUSED");
        await Connect(NewRun(NewSettings()), again);

        var restored = Input(again, 1);
        Assert.Equal("x**2**3", restored.ScaleExpression);
        Assert.True(restored.IsScalingActive);
        Assert.False(restored.AppliesScaling);
        Assert.StartsWith(
            "Temp probe: raw values, not scaled.",
            Daqifi.Desktop.Logger.LoggingManager.RefusedScalingNotice(again.DataChannels),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Another_board_keeps_the_defaults()
    {
        var manager = NewRun(NewSettings());
        var first = Board("SN-999-A");
        await Connect(manager, first);
        SetUpTempProbe(Input(first, 1));

        var other = Board("SN-999-B");
        await Connect(manager, other);

        AssertDefaults(Input(other, 1));
    }

    /// <summary>
    /// The phone and the Android USB connector list a device through
    /// <see cref="ConnectionManager.RegisterConnectedDevice"/>, not <see cref="ConnectionManager.Connect"/>.
    /// </summary>
    [Fact]
    public async Task A_board_that_the_phone_registers_gets_the_settings_back()
    {
        var manager = NewRun(NewSettings());
        var first = Board("SN-999-PHONE");
        await Connect(manager, first);
        SetUpTempProbe(Input(first, 1));
        manager.Disconnect(first);

        var again = Board("SN-999-PHONE");
        manager.RegisterConnectedDevice(again);

        AssertTempProbe(Input(again, 1));
    }

    [Fact]
    public async Task Settings_put_back_to_the_defaults_are_forgotten()
    {
        var settings = NewSettings();
        var manager = NewRun(settings);
        var first = Board("SN-999-RESET");
        await Connect(manager, first);
        var channel = Input(first, 1);
        SetUpTempProbe(channel);

        channel.Name = channel.PhysicalName;
        channel.IsScalingActive = false;
        channel.ScaleExpression = "";
        channel.ChannelColorBrush = ChannelColorManager.Instance.ColorFor(ChannelType.Analog, 1);

        Assert.Null(settings.RememberedChannelSettings("SN-999-RESET", ChannelType.Analog, 1));
        Assert.Null(NewSettings().RememberedChannelSettings("SN-999-RESET", ChannelType.Analog, 1));
    }

    /// <summary>
    /// A colour the user did not pick is not stored, so the input follows the default palette when
    /// that changes. A colour the user picked is stored, and wins over the default.
    /// </summary>
    [Fact]
    public async Task Only_a_colour_that_the_user_picked_is_stored()
    {
        var settings = NewSettings();
        var manager = NewRun(settings);
        var board = Board("SN-999-COLOUR");
        await Connect(manager, board);

        Input(board, 0).Name = "Pressure";
        Input(board, 1).ChannelColorBrush = Purple;

        Assert.Null(settings.RememberedChannelSettings("SN-999-COLOUR", ChannelType.Analog, 0)!.Color);
        Assert.Equal(
            DataSample.FormatColor(Purple),
            settings.RememberedChannelSettings("SN-999-COLOUR", ChannelType.Analog, 1)!.Color);
    }

    /// <summary>
    /// A channel of a board that has left is not followed any more, so a change to it cannot
    /// replace what the next connect gives back.
    /// </summary>
    [Fact]
    public async Task A_change_to_a_channel_of_a_board_that_left_is_not_recorded()
    {
        var settings = NewSettings();
        var manager = NewRun(settings);
        var first = Board("SN-999-LEFT");
        await Connect(manager, first);
        var channel = Input(first, 1);
        SetUpTempProbe(channel);

        manager.Disconnect(first);
        channel.Name = "Stale";

        Assert.Equal("Temp probe", settings.RememberedChannelSettings("SN-999-LEFT", ChannelType.Analog, 1)!.Name);
    }

    [Fact]
    public void A_stored_colour_that_is_not_a_colour_leaves_the_default()
    {
        var board = Board("SN-999-BADCOLOUR");
        var channel = Input(board, 2);

        ConnectionManager.ApplyChannelSettings(channel, new ChannelUserSettings("Flow", null, false, "not-a-colour"));

        Assert.Equal("Flow", channel.Name);
        Assert.Equal(
            DataSample.FormatColor(ChannelColorManager.Instance.ColorFor(ChannelType.Analog, 2)),
            DataSample.FormatColor(channel.ChannelColorBrush));
    }
}

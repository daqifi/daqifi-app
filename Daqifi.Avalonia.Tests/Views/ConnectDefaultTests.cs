using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Views;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;
using CoreDigitalChannel = Daqifi.Core.Channel.DigitalChannel;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// <see cref="ConnectDefault"/> alone, on a device that turns no channel on by itself: the test says
/// when each channel lands. The shell tests (<c>MobileShellOneChannelSelectionTests</c> and
/// <c>MobileShellReconnectChannelSetTests</c>) use it with a real Core device.
/// </summary>
/// <remarks>In this collection because it reads the active profiles of the process-wide LoggingManager.</remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class ConnectDefaultTests
{
    private readonly ManualClock _clock = new();
    private readonly Queue<Action> _posted = new();
    private readonly List<IStreamingDevice> _started = [];
    private readonly ChannelSetMemory _memory = new();
    private readonly ConnectDefault _connectDefault;
    // By reference: two channels with one number are equal.
    private readonly Dictionary<AbstractChannel, Daqifi.Core.Channel.IChannel> _core = new(ReferenceEqualityComparer.Instance);

    public ConnectDefaultTests()
    {
        _connectDefault = new ConnectDefault(() => _clock, _posted.Enqueue, _started.Add);
    }

    [Fact]
    public void A_start_waits_for_every_channel_and_then_runs_once_in_a_posted_callback()
    {
        var device = NewDevice(analog: 2);
        Apply(device);

        Assert.True(_connectDefault.TryQueueStart());
        Land(device, 0);
        Assert.Empty(_posted);
        Assert.Equal(1, _clock.LiveTimers);

        Land(device, 1);
        Assert.Empty(_started);   // posted, not run inside the notification of the channel

        RunPosted();
        Assert.Empty(_connectDefault.Pending);
        Assert.Equal(0, _clock.LiveTimers);
        Land(device, 1);
        RunPosted();
        Assert.Same(device, Assert.Single(_started));
    }

    [Fact]
    public void Channels_that_land_with_no_start_queued_start_nothing()
    {
        var device = NewDevice(analog: 1);
        Apply(device);

        Land(device, 0);
        RunPosted();

        Assert.Empty(_started);
        Assert.Empty(_connectDefault.Pending);
        Assert.Equal(0, _clock.LiveTimers);
        Assert.False(_connectDefault.TryQueueStart());
    }

    [Fact]
    public void With_every_channel_on_at_the_connect_there_is_nothing_to_wait_for()
    {
        var device = NewDevice(analog: 1);
        Land(device, 0);

        Apply(device);

        Assert.False(_connectDefault.TryQueueStart());
        Assert.Equal(0, _clock.LiveTimers);
    }

    /// <summary>The end of the window runs a queued Start with what did land, and only a queued one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_end_of_the_window_runs_a_queued_start_only(bool queued)
    {
        var device = NewDevice(analog: 2);
        Apply(device);
        if (queued) { Assert.True(_connectDefault.TryQueueStart()); }
        Land(device, 0);

        EndWindow();

        Assert.Equal(queued ? 1 : 0, _started.Count);
        Assert.Empty(_connectDefault.Pending);
        Assert.False(_connectDefault.TryQueueStart());
    }

    [Fact]
    public void A_start_after_the_window_does_not_wait_for_a_late_timer()
    {
        Apply(NewDevice(analog: 1));
        _clock.Advance(ConnectDefault.Window - TimeSpan.FromTicks(1));
        Assert.True(_connectDefault.TryQueueStart());

        _clock.Advance(TimeSpan.FromTicks(1));

        Assert.False(_connectDefault.TryQueueStart());
        EndWindow();
        Assert.Empty(_started);   // the caller starts by itself after a false
    }

    [Fact]
    public void A_cancel_drops_the_queued_start_and_lets_go_of_the_channels()
    {
        var device = NewDevice(analog: 1);
        Apply(device);
        _connectDefault.TryQueueStart();

        _connectDefault.Cancel();
        Land(device, 0);
        EndWindow();

        Assert.Empty(_started);
        Assert.Empty(_connectDefault.Pending);
        Assert.Equal(0, _clock.LiveTimers);
    }

    /// <summary>Review of PR #1363: a Start that is posted and has not run yet can still be cancelled.</summary>
    [Fact]
    public void A_cancel_drops_a_start_that_is_already_posted()
    {
        var device = NewDevice(analog: 1);
        Apply(device);
        _connectDefault.TryQueueStart();
        Land(device, 0);
        Assert.Single(_posted);

        _connectDefault.Cancel();
        RunPosted();

        Assert.Empty(_started);
    }

    /// <summary>A second tap starts the stream by itself, so the posted Start must not run after it.</summary>
    [Fact]
    public void A_tap_before_the_posted_start_runs_replaces_it()
    {
        var device = NewDevice(analog: 1);
        Apply(device);
        _connectDefault.TryQueueStart();
        Land(device, 0);

        Assert.False(_connectDefault.TryQueueStart());
        RunPosted();

        Assert.Empty(_started);
    }

    /// <summary>The timer posts its callback on its own thread, so a newer connect can come before the callback runs.</summary>
    [Fact]
    public void A_deadline_posted_for_one_device_does_nothing_to_the_next()
    {
        Apply(NewDevice(analog: 1));
        _connectDefault.TryQueueStart();
        _clock.Advance(ConnectDefault.Window);
        _clock.FireTimers();
        Assert.Single(_posted);

        Apply(NewDevice(analog: 1));
        Assert.True(_connectDefault.TryQueueStart());
        RunPosted();

        Assert.Empty(_started);
        Assert.Single(_connectDefault.Pending);
    }

    /// <summary>The next device has every channel on, so nothing of its own replaces the old wait.</summary>
    [Fact]
    public void A_new_connect_drops_the_wait_of_the_last_one()
    {
        Apply(NewDevice(analog: 1));
        _connectDefault.TryQueueStart();
        var next = NewDevice(analog: 1);
        Land(next, 0);

        Apply(next);

        Assert.Empty(_connectDefault.Pending);
        Assert.Equal(0, _clock.LiveTimers);
        Assert.False(_connectDefault.TryQueueStart());
    }

    /// <summary>An analog output has the type and the number of an analog input, and no connect turns it on.</summary>
    [Fact]
    public void An_analog_output_that_is_off_does_not_hold_the_start()
    {
        var device = NewDevice(analog: 1);
        Add(device, new CoreAnalogChannel(0));
        ((AbstractChannel)device.DataChannels[1]).IsOutput = true;
        _connectDefault.Apply(device, [device.DataChannels[0]], _memory);
        Assert.True(_connectDefault.TryQueueStart());

        Land(device, 0);
        RunPosted();

        Assert.Single(_started);
    }

    /// <summary>#1200: DI0 has the same number as AI0, and AI0 is not part of the set.</summary>
    [Fact]
    public void A_remembered_set_replaces_the_default_and_its_digital_input_is_waited_for()
    {
        var device = NewDevice(analog: 2, digital: 1);
        _memory.Remember(device.DeviceSerialNo, [(ChannelType.Digital, 0), (ChannelType.Analog, 9)]);
        Apply(device);
        Assert.Equal([(ChannelType.Digital, 0)], _connectDefault.Pending);
        Assert.True(_connectDefault.TryQueueStart());

        Land(device, 0);
        Assert.Empty(_posted);

        Land(device, 2);
        RunPosted();
        Assert.Single(_started);
    }

    [Fact]
    public void An_empty_remembered_set_turns_nothing_on()
    {
        var device = NewDevice(analog: 2);
        _memory.Remember(device.DeviceSerialNo, []);

        Apply(device);

        Assert.Empty(_connectDefault.Pending);
        Assert.False(_connectDefault.TryQueueStart());
    }

    /// <summary>The device can replace its channel objects, so the state is read from its current list.</summary>
    [Fact]
    public void A_replaced_channel_object_counts_as_landed()
    {
        var device = NewDevice(analog: 1);
        Apply(device);
        device.DataChannels.Clear();
        Add(device, new CoreAnalogChannel(0));
        Land(device, 0);

        Assert.False(_connectDefault.TryQueueStart());
    }

    /// <summary>Core rebuilds the list on its own thread, and a read during that can find a null entry.</summary>
    [Fact]
    public void A_null_entry_in_the_channel_list_is_skipped()
    {
        var device = NewDevice(analog: 1);
        Apply(device);
        Assert.True(_connectDefault.TryQueueStart());
        device.DataChannels.Add(null!);

        Land(device, 0);
        RunPosted();

        Assert.Single(_started);
    }

    /// <summary>The same rebuild clears the list first. A channel that is not in it is not on.</summary>
    [Fact]
    public void An_empty_channel_list_does_not_count_as_landed()
    {
        var device = NewDevice(analog: 1);
        Apply(device);
        device.DataChannels.Clear();

        Assert.True(_connectDefault.TryQueueStart());
    }

    private RecordingStreamingDevice NewDevice(int analog, int digital = 0)
    {
        var device = new RecordingStreamingDevice();
        for (var i = 0; i < analog; i++) { Add(device, new CoreAnalogChannel(i)); }
        for (var i = 0; i < digital; i++) { Add(device, new CoreDigitalChannel(i)); }
        return device;
    }

    private void Add(RecordingStreamingDevice device, Daqifi.Core.Channel.IChannel core)
    {
        AbstractChannel channel = core is Daqifi.Core.Channel.IAnalogChannel analog
            ? new AnalogChannel(device, analog)
            : new DigitalChannel(device, (Daqifi.Core.Channel.IDigitalChannel)core);
        _core[channel] = core;
        device.DataChannels.Add(channel);
    }

    private void Apply(RecordingStreamingDevice device) =>
        _connectDefault.Apply(device, device.DataChannels.Where(c => c.Type == ChannelType.Analog).ToList(), _memory);

    /// <summary>Turns the channel at <paramref name="position"/> of the device's list on, and announces it.</summary>
    private void Land(RecordingStreamingDevice device, int position)
    {
        var channel = (AbstractChannel)device.DataChannels[position];
        _core[channel].SetEnabledForTest(true);
        channel.RaiseIsActiveChanged();
    }

    private void EndWindow()
    {
        _clock.Advance(ConnectDefault.Window);
        _clock.FireTimers();
        RunPosted();
    }

    private void RunPosted()
    {
        while (_posted.TryDequeue(out var action)) { action(); }
    }
}

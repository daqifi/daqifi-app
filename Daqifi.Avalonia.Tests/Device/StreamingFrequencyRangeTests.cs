using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Desktop.Device;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Pins the range <see cref="AbstractStreamingDevice.StreamingFrequency"/> will store.
///
/// The wrapper's value is not private state: every path that starts acquisition assigns it
/// straight onto the Core device (<c>InitializeStreaming</c> and <c>StartSdCardLogging</c> both
/// do <c>coreDevice.StreamingFrequency = StreamingFrequency</c>), and Core's setter is
/// validating — it throws <see cref="ArgumentOutOfRangeException"/> outside
/// <c>1..DeviceCapabilities.MaximumSampleRateHz</c>. So a rate the wrapper accepts but Core does not
/// is not a wrong number, it is a device that refuses to start recording at the moment the user
/// presses the button, with the cause several screens away from where the value was set.
///
/// The <c>Core_</c> tests below pin that downstream contract against the pinned Daqifi.Core
/// package rather than restating it in prose; the rest pin that the wrapper never stores a value
/// those tests say Core would reject.
/// </summary>
public class StreamingFrequencyRangeTests
{
    /// <summary>
    /// Minimal concrete <see cref="AbstractStreamingDevice"/>. The property under test is a
    /// plain store, so nothing here connects or sends.
    /// </summary>
    private sealed class TestDevice : AbstractStreamingDevice
    {
        public override ConnectionType ConnectionType => ConnectionType.Usb;

        protected override void SendMessage(IOutboundMessage<string> message) =>
            throw new NotSupportedException();

        /// <summary>
        /// Re-hydrates from a Core device, as <c>ChannelsPopulated</c> and a reconnect do.
        /// <see cref="AbstractStreamingDevice.SyncFromCoreDevice"/> is protected, so the test
        /// reaches it the way the real subclasses do rather than through reflection.
        /// </summary>
        public void Sync(DaqifiDevice coreDevice) => SyncFromCoreDevice(coreDevice);

        /// <summary>
        /// The re-clamp both acquisition paths run immediately before handing the rate to Core.
        /// Reached the same way the base class's own subclasses reach it.
        /// </summary>
        public void ClampForHandoff() => ClampRateToAdvertisedCeiling();
    }

    private static TestDevice DeviceAdvertising(int maxSamplingRate)
    {
        var device = new TestDevice();
        device.Metadata = device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = maxSamplingRate } };
        return device;
    }

    // ---- What Core does with the value the wrapper hands it -------------------------------

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void Core_rejects_a_rate_below_one(int rate)
    {
        var core = new TestCoreDevice("core");

        Assert.Throws<ArgumentOutOfRangeException>(() => core.SampleRateHz = rate);
    }

    [Fact]
    public void Core_rejects_a_rate_above_the_advertised_maximum()
    {
        var core = new TestCoreDevice("core");
        core.Metadata = core.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 } };

        Assert.Throws<ArgumentOutOfRangeException>(() => core.SampleRateHz = 1001);
    }

    [Fact]
    public void Core_accepts_a_rate_above_1000_when_the_device_advertises_it()
    {
        var core = new TestCoreDevice("core");
        core.Metadata = core.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 22000 } };

        core.SampleRateHz = 5000;

        // 1000 is the UI slider's ceiling and the board table's default, not a hardware limit:
        // a device that describes itself as faster is entitled to be driven faster. Pinning
        // this stops the wrapper's guard from being written as a hard-coded 1000.
        // 22000 is not a hypothetical either: it is what the bench Nq1 (fw 3.7.2) states in its
        // own capability document, which the connect template hydrates onto the wrapper (#257).
        Assert.Equal(5000, core.SampleRateHz);
    }

    // ---- What the wrapper stores ----------------------------------------------------------

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(500)]
    [InlineData(1000)]
    public void A_rate_inside_the_advertised_range_is_stored_unchanged(int rate)
    {
        var device = DeviceAdvertising(1000);

        device.StreamingFrequency = rate;

        Assert.Equal(rate, device.StreamingFrequency);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void A_rate_below_one_is_raised_to_one(int rate)
    {
        var device = DeviceAdvertising(1000);

        device.StreamingFrequency = rate;

        Assert.Equal(1, device.StreamingFrequency);
    }

    [Theory]
    [InlineData(1001)]
    [InlineData(22000)]
    [InlineData(int.MaxValue)]
    public void A_rate_above_the_advertised_maximum_is_lowered_to_it(int rate)
    {
        var device = DeviceAdvertising(1000);

        device.StreamingFrequency = rate;

        Assert.Equal(1000, device.StreamingFrequency);
    }

    [Fact]
    public void A_device_that_advertises_a_higher_ceiling_keeps_the_higher_rate()
    {
        var device = DeviceAdvertising(22000);

        device.StreamingFrequency = 5000;

        Assert.Equal(5000, device.StreamingFrequency);
    }

    [Fact]
    public void An_unusable_advertised_ceiling_still_leaves_one_hertz_settable()
    {
        // MaximumSampleRateHz is a mutable, unvalidated public field on Core's capabilities, so a
        // capability document can leave it at zero. Core sanitizes that ceiling to 1 rather than
        // producing an impossible "1..0" range; the wrapper has to agree, or it would store a
        // rate Core then rejects.
        var device = DeviceAdvertising(0);

        device.StreamingFrequency = 1;

        Assert.Equal(1, device.StreamingFrequency);
    }

    // ---- The rate a new device starts at (#770) --------------------------------------------

    [Fact]
    public void A_new_device_starts_at_a_lively_default_not_one_hertz()
    {
        // At 1 Hz a new user's first live graph drew one point a second and looked frozen.
        Assert.Equal(100, AbstractStreamingDevice.DefaultStreamingFrequency);
        Assert.Equal(AbstractStreamingDevice.DefaultStreamingFrequency, new TestDevice().StreamingFrequency);
    }

    [Fact]
    public void The_default_fits_the_ceiling_a_device_has_before_it_describes_itself()
    {
        // The field is initialized, not assigned through the clamp, so it must already fit the
        // board-table ceiling Core seeds a fresh device with, or Core would reject it at the start.
        var device = new TestDevice();

        Assert.InRange(device.StreamingFrequency, 1, device.MaxStreamingFrequency);

        var core = new TestCoreDevice("core");
        core.SampleRateHz = device.StreamingFrequency;
        Assert.Equal(AbstractStreamingDevice.DefaultStreamingFrequency, core.SampleRateHz);
    }

    [Fact]
    public void The_default_is_lowered_for_a_device_that_advertises_less()
    {
        var device = new TestDevice();
        var core = new TestCoreDevice("core");
        core.Metadata = core.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 50 } };

        device.Sync(core);

        Assert.Equal(50, device.StreamingFrequency);
    }

    /// <summary>
    /// The drawer shows the rate that was set, and the RATE chip the rate the device runs at. A new
    /// rate changes both while the device is idle, and only the first while it streams.
    /// </summary>
    [Theory]
    [InlineData(false, 250, new[] { "StreamingFrequency", "RunningStreamingFrequency" })]
    [InlineData(true, 250, new[] { "StreamingFrequency" })]
    [InlineData(false, 5000, new[] { "StreamingFrequency", "RunningStreamingFrequency" })]   // lowered to 1000
    [InlineData(false, AbstractStreamingDevice.DefaultStreamingFrequency, new string[0])]    // no change
    public void A_new_rate_announces_what_it_changes(bool streaming, int rate, string[] announced)
    {
        var device = DeviceAdvertising(1000);
        device.IsStreaming = streaming;
        var raised = new List<string?>();
        device.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        device.StreamingFrequency = rate;

        Assert.Equal(announced, raised);
    }

    /// <summary>A rate that a new, lower ceiling corrects is announced as one that the user sets.</summary>
    [Fact]
    public void A_ceiling_that_lowers_the_rate_announces_the_rate()
    {
        var device = DeviceAdvertising(22000);
        device.StreamingFrequency = 5000;
        device.Metadata = device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 } };
        var raised = new List<string?>();
        device.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        device.ClampForHandoff();

        Assert.Equal(["StreamingFrequency", "RunningStreamingFrequency"], raised);
    }

    // ---- A ceiling that moves under a rate already chosen ---------------------------------

    [Fact]
    public void A_stored_rate_is_brought_inside_a_ceiling_that_moves_down()
    {
        var device = DeviceAdvertising(22000);
        device.StreamingFrequency = 5000;
        Assert.Equal(5000, device.StreamingFrequency);

        // The wrapper outlives the ceiling it was clamped against: Core raises ChannelsPopulated
        // repeatedly on a live device and a reconnect builds a fresh Core device, and each of
        // those re-hydrates Capabilities onto this same instance. A board that then describes a
        // lower ceiling must not leave the old rate stored.
        var core = new TestCoreDevice("core");
        core.Metadata = core.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 } };

        device.Sync(core);

        Assert.Equal(1000, device.StreamingFrequency);

        // And the value is one the re-described device will take, which is the whole point.
        core.SampleRateHz = device.StreamingFrequency;
        Assert.Equal(1000, core.SampleRateHz);
    }

    [Fact]
    public void A_rate_that_still_fits_survives_re_hydration_untouched()
    {
        var device = DeviceAdvertising(1000);
        device.StreamingFrequency = 250;

        var core = new TestCoreDevice("core");
        core.Metadata = core.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 22000 } };

        device.Sync(core);

        Assert.Equal(250, device.StreamingFrequency);
    }

    [Fact]
    public void The_handoff_re_clamps_against_a_ceiling_that_moved_after_hydration()
    {
        var device = DeviceAdvertising(22000);
        device.StreamingFrequency = 5000;

        // Capabilities can be replaced without the re-clamp having run yet — hydration installs
        // the new set before it corrects the rate, and Capabilities is a public mutable property
        // besides. Acquisition starting in that window must not hand Core the old rate.
        device.Metadata = device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 } };

        device.ClampForHandoff();

        Assert.Equal(1000, device.StreamingFrequency);

        var core = new TestCoreDevice("core");
        core.Metadata = core.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 } };
        core.SampleRateHz = device.StreamingFrequency;
        Assert.Equal(1000, core.SampleRateHz);
    }

    [Fact]
    public void The_handoff_leaves_a_rate_that_still_fits_alone()
    {
        var device = DeviceAdvertising(1000);
        device.StreamingFrequency = 250;

        device.ClampForHandoff();

        Assert.Equal(250, device.StreamingFrequency);
    }

    // ---- The two halves together ----------------------------------------------------------

    [Theory]
    [InlineData(0, 1000)]
    [InlineData(-1, 1000)]
    [InlineData(int.MinValue, 1000)]
    [InlineData(1001, 1000)]
    [InlineData(int.MaxValue, 1000)]
    [InlineData(int.MaxValue, 22000)]
    [InlineData(0, 22000)]
    public void Whatever_the_wrapper_stores_is_a_rate_Core_will_accept(int rate, int maxSamplingRate)
    {
        var device = DeviceAdvertising(maxSamplingRate);
        var core = new TestCoreDevice("core");
        core.Metadata = core.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = maxSamplingRate } };

        device.StreamingFrequency = rate;

        // This is exactly what InitializeStreaming and StartSdCardLogging do with the stored
        // value. Before the guard, each of these rows threw here.
        core.SampleRateHz = device.StreamingFrequency;

        Assert.Equal(device.StreamingFrequency, core.SampleRateHz);
    }
}

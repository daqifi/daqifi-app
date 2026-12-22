using Daqifi.Core.Device;
using Daqifi.Desktop.Device;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// The rules of <see cref="StreamRate"/> that need no device.
/// <see cref="CurrentRateCapEnforcementTests"/> covers a start, and
/// <see cref="StreamingFrequencyRangeTests"/> the properties of the device.
/// </summary>
public sealed class StreamRateTests
{
    private readonly RecordingAppLogger _logger = new();
    private int _ceilingHz = 1000;
    private int _changes;

    [Fact]
    public void A_rate_outside_the_range_is_corrected_with_a_warning_that_names_the_device()
    {
        var rate = Rate();

        rate.RequestedHz = 1001;

        Assert.Equal(1000, rate.RequestedHz);
        Assert.Equal(
            "Streaming frequency 1001 Hz is outside device COM3's 1-1000 Hz range; using 1000 Hz.",
            Assert.Single(_logger.Warnings));
        Assert.Equal(1, _changes);
    }

    /// <summary>The user did not ask for a wrong rate here: the device changed what it can do.</summary>
    [Fact]
    public void A_ceiling_that_moved_down_lowers_the_rate_with_no_warning()
    {
        var rate = Rate();
        rate.RequestedHz = 800;
        _ceilingHz = 500;

        rate.HoldToCeiling();
        rate.HoldToCeiling();

        Assert.Equal(500, rate.RequestedHz);
        Assert.Empty(_logger.Warnings);
        Assert.Equal(2, _changes);
    }

    [Fact]
    public void Before_the_first_start_the_running_rate_is_the_requested_rate()
    {
        var rate = Rate();
        rate.RequestedHz = 250;

        Assert.Equal(250, rate.RunningHz(isStreaming: true));
        Assert.Equal(250, rate.RunningHz(isStreaming: false));
    }

    private StreamRate Rate() => new(
        () => new DeviceCapabilities { MaximumSampleRateHz = _ceilingHz }, _logger, () => "COM3", () => _changes++);
}

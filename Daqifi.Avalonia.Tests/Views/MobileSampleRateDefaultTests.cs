using Daqifi.Avalonia.Views;
using Daqifi.Desktop.Device;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// The mobile shell must start at the same rate as a desktop device (#770), and that rate must be
/// one its picker offers, or the picker opens with nothing selected.
/// </summary>
public sealed class MobileSampleRateDefaultTests
{
    [Fact]
    public void Sample_rate_starts_at_the_device_default_and_the_picker_offers_it()
    {
        using var shell = new MobileShellViewModel();

        Assert.Equal(AbstractStreamingDevice.DefaultStreamingFrequency, shell.SampleRate);
        Assert.Contains(shell.SampleRate, shell.AvailableRates);
    }
}

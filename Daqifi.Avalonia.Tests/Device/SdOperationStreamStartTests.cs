using Daqifi.Desktop.Device;
using Xunit;
using CoreDevice = Daqifi.Core.Device.DaqifiStreamingDevice;
using DeviceNotConnectedException = Daqifi.Core.Device.DeviceNotConnectedException;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// #1077. Run the second operation exactly when the first has passed admission but has not
/// yet reached Core. No scheduling assumptions, card, or board required.
/// </summary>
public sealed class SdOperationStreamStartTests
{
    [Fact]
    public void A_pending_listing_refuses_a_start_and_releases_it_on_failure()
    {
        var device = new Probe();
        device.EnteringSd = () =>
        {
            var refusal = Assert.Throws<InvalidOperationException>(device.InitializeStreaming);
            Assert.Contains("SD card", refusal.Message);
        };

        Assert.Throws<DeviceNotConnectedException>(device.RefreshSdCardFiles);
        Assert.True(device.ListAttempted);
        Assert.False(device.StartAttempted);

        Assert.Throws<DeviceNotConnectedException>(device.InitializeStreaming);
        Assert.True(device.StartAttempted);
    }

    [Fact]
    public void Starting_refuses_a_listing_even_before_IsStreaming_is_set_and_releases_it_on_failure()
    {
        var device = new Probe();
        device.EnteringStart = () =>
        {
            var refusal = Assert.Throws<SdOperationBlockedException>(device.RefreshSdCardFiles);
            Assert.Equal(SdOperationBlockedReason.Streaming, refusal.Reason);
        };

        Assert.Throws<DeviceNotConnectedException>(device.InitializeStreaming);
        Assert.True(device.StartAttempted);
        Assert.False(device.ListAttempted);

        Assert.Throws<DeviceNotConnectedException>(device.RefreshSdCardFiles);
        Assert.True(device.ListAttempted);
    }

    private sealed class Probe : AbstractStreamingDevice
    {
        public override ConnectionType ConnectionType => ConnectionType.Usb;
        public Action? EnteringSd { get; set; }
        public Action? EnteringStart { get; set; }
        public bool ListAttempted { get; private set; }
        public bool StartAttempted { get; private set; }

        protected override CoreDevice? CoreDeviceForSd
        {
            get
            {
                ListAttempted = true;
                EnteringSd?.Invoke();
                return null;
            }
        }

        protected override CoreDevice? CoreDeviceForStreaming
        {
            get
            {
                StartAttempted = true;
                EnteringStart?.Invoke();
                return null;
            }
        }
    }
}

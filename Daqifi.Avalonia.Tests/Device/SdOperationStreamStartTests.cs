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
    [Theory]
    [InlineData(DeviceMode.StreamToApp)]
    [InlineData(DeviceMode.LogToDevice)]
    public void A_pending_listing_refuses_a_start_and_releases_it_on_failure(DeviceMode mode)
    {
        var device = new Probe();
        device.SwitchMode(mode);
        Action start = mode == DeviceMode.StreamToApp ? device.InitializeStreaming : device.StartSdCardLogging;
        device.OnFirstRequest = () =>
        {
            // A typed refusal, so the phone keeps its wait-and-retry words (review of PR #1191).
            var refusal = Assert.Throws<CaptureStartBlockedException>(start);
            Assert.Equal("Wait for the SD card operation to finish, then try again.", refusal.Message);
        };

        Assert.Throws<DeviceNotConnectedException>(device.RefreshSdCardFiles);
        Assert.Equal(1, device.CoreRequests);

        Assert.Throws<DeviceNotConnectedException>(start);
        Assert.Equal(2, device.CoreRequests);
    }

    [Theory]
    [InlineData(DeviceMode.StreamToApp, SdOperationBlockedReason.Streaming)]
    [InlineData(DeviceMode.LogToDevice, SdOperationBlockedReason.SdCardLogging)]
    public void Starting_refuses_a_listing_until_the_start_completes(DeviceMode mode, SdOperationBlockedReason reason)
    {
        var device = new Probe();
        device.SwitchMode(mode);
        Action start = mode == DeviceMode.StreamToApp ? device.InitializeStreaming : device.StartSdCardLogging;
        device.OnFirstRequest = () =>
        {
            var refusal = Assert.Throws<SdOperationBlockedException>(device.RefreshSdCardFiles);
            Assert.Equal(reason, refusal.Reason);
        };

        Assert.Throws<DeviceNotConnectedException>(start);
        Assert.Equal(1, device.CoreRequests);

        Assert.Throws<DeviceNotConnectedException>(device.RefreshSdCardFiles);
        Assert.Equal(2, device.CoreRequests);
    }

    private sealed class Probe : AbstractStreamingDevice
    {
        public override ConnectionType ConnectionType => ConnectionType.Usb;
        public Action? OnFirstRequest { get; set; }
        public int CoreRequests { get; private set; }

        // A listing and an SD log both reach CoreDeviceForSd. Count calls through either
        // property so no second operation can silently get through.
        protected override CoreDevice? CoreDeviceForSd => Request();
        protected override CoreDevice? CoreDeviceForStreaming => Request();

        private CoreDevice? Request()
        {
            if (++CoreRequests == 1) { OnFirstRequest?.Invoke(); }
            return null;
        }
    }
}

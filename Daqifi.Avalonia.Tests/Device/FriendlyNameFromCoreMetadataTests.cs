using Daqifi.Core.Communication.Messages;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// The device's friendly name comes from Core's metadata (daqifi-core#1108). Core 2.1.0 takes an
/// empty name in a full status reply as "no name", so a name the user cleared is cleared in the
/// app too. Up to Core 2.0 Core kept the old name, and the app read the field from the message
/// itself.
/// </summary>
public sealed class FriendlyNameFromCoreMetadataTests : IDisposable
{
    private readonly CoreDecodingHarness _harness = CoreDecodingHarness.Create();

    public void Dispose() => _harness.Dispose();

    /// <summary>
    /// A full status reply, the <c>SYSTem:SYSInfoPB?</c> answer: it reports the WiFi settings
    /// block, whose infrastructure mode is never 0, and every other device setting.
    /// </summary>
    private static DaqifiOutMessage FullStatus(string friendlyName) => new()
    {
        AnalogInPortNum = 3,
        AnalogInRes = 65535,
        TimestampFreq = CoreDecodingHarness.TicksPerSecond,
        WifiInfMode = 1,
        FriendlyDeviceName = friendlyName,
    };

    [Fact]
    public void A_status_reply_with_a_name_shows_the_name()
    {
        _harness.Core.ReceiveStatus(FullStatus("Kiln"));

        Assert.Equal("Kiln", _harness.Device.FriendlyName);
    }

    [Fact]
    public void A_status_reply_with_no_name_clears_the_name()
    {
        _harness.Core.ReceiveStatus(FullStatus("Kiln"));

        _harness.Core.ReceiveStatus(FullStatus(string.Empty));

        Assert.Equal(string.Empty, _harness.Device.FriendlyName);
    }

    /// <summary>A stream frame never carries the name, so it keeps the name it had.</summary>
    [Fact]
    public void A_stream_frame_keeps_the_name()
    {
        _harness.Core.ReceiveStatus(FullStatus("Kiln"));
        _harness.EnableAnalog(0);
        _harness.Device.InitializeStreaming();

        _harness.Core.Feed(CoreDecodingHarness.FloatFrame(CoreDecodingHarness.FirstCounter, 1f));

        Assert.Equal("Kiln", _harness.Device.FriendlyName);
    }
}

using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Desktop.Device.WiFiDevice;
using Xunit;

namespace Daqifi.Avalonia.Tests.Services;

/// <summary>
/// When the app asks the phone to use WiFi and not mobile data (#1281). In the collection of the
/// shell tests, because <see cref="BoardNetwork.Current"/> is one for the process.
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class BoardNetworkTests : IDisposable
{
    private readonly IBoardNetwork? _previous = BoardNetwork.Current;
    private readonly CountingBoardNetwork _network = new();

    public BoardNetworkTests() => BoardNetwork.Current = _network;

    public void Dispose() => BoardNetwork.Current = _previous;

    [Theory]
    [InlineData("192.168.1.1", true)]
    [InlineData("10.0.0.7", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.1", true)]
    [InlineData("169.254.3.4", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.169.1.1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_a_local_address_needs_WiFi(string? address, bool isLocal)
    {
        Assert.Equal(isLocal, BoardNetwork.IsLocalAddress(address));

        BoardNetwork.HoldFor(address)?.Dispose();

        Assert.Equal(isLocal ? 1 : 0, _network.Held);
        Assert.Equal(_network.Held, _network.Released);
    }

    [Fact]
    public async Task A_connect_asks_for_WiFi_before_it_opens_the_socket()
    {
        // The refusal ends the connect there, so that the test opens no connection.
        _network.OnHold = static () => throw new IOException("asked for WiFi");
        var device = new DaqifiStreamingDevice(System.Net.IPAddress.Parse("192.168.1.1"), 9760, "Board");

        Assert.False(await Task.Run(device.Connect));

        Assert.Equal(1, _network.Held);
        Assert.Equal("asked for WiFi", device.LastConnectError?.Message);
    }

    [Fact]
    public async Task A_scan_uses_WiFi_until_it_ends()
    {
        var sweep = new DiscoverySweep(static _ => { }, static (_, _) => null!, static ex => ex.Message)
        {
            CreateWifiFinder = () => new ScriptedWifiFinder(_ => ScriptedWifiFinder.Board),
            CreateMdnsFinder = static () => null,
            WifiPassWindow = TimeSpan.FromMilliseconds(40),
            WifiPassPause = TimeSpan.FromMilliseconds(10),
        };

        sweep.Start([]);
        await Eventually.True(() => _network.Held == 1);
        Assert.Equal(0, _network.Released);

        sweep.End();
        await Eventually.True(() => _network.Released == 1);
    }

    private sealed class CountingBoardNetwork : IBoardNetwork
    {
        private readonly CountingDiscoveryScope _count = new();

        public int Held => _count.Entered;

        public int Released => _count.Disposed;

        public Action? OnHold { get; set; }

        public IDisposable Hold()
        {
            var hold = _count.Enter();
            OnHold?.Invoke();
            return hold;
        }
    }
}

using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #1415: a profile keeps the name the owner gave its board, so the editor shows it also when
/// the board is away.
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class ProfileFriendlyNameTests : IDisposable
{
    private const string BenchSerial = "9090539562006014104";
    private readonly ProfilesPaneViewModel _pane;
    private readonly List<RecordingStreamingDevice> _connected = [];

    public ProfileFriendlyNameTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _pane = new ProfilesPaneViewModel { MarshalToUiThread = action => action() };
    }

    public void Dispose()
    {
        _pane.Cleanup();
        _connected.ToList().ForEach(Disconnect);
        foreach (var profile in LoggingManager.Instance.SubscribedProfiles.Where(p => p.Name.StartsWith("#1415", StringComparison.Ordinal)).ToList())
        {
            LoggingManager.Instance.UnsubscribeProfile(profile);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_new_profile_and_its_copy_keep_the_name_when_the_board_is_away(bool fromTheForm)
    {
        var board = Connect("Kiln rig");
        if (fromTheForm)
        {
            _pane.OpenNewDrawerCommand.Execute(null);
            _pane.NewProfileName = "#1415";
            _pane.NewDeviceItems.Single(item => ReferenceEquals(item.Device, board)).IsSelected = true;
            _pane.NewDeviceItems.Single(item => ReferenceEquals(item.Device, board)).ChannelItems[0].IsSelected = true;
            _pane.SaveNewProfileCommand.Execute(null);
        }
        else
        {
            _pane.NewProfileName = "#1415";
            _pane.SaveCurrentSettingsCommand.Execute(null);
        }
        Disconnect(board);

        _pane.DuplicateProfileCommand.Execute(Assert.Single(LoggingManager.Instance.SubscribedProfiles, p => p.Name == "#1415"));
        _pane.CloseDrawerCommand.Execute(null);

        Assert.Equal("Kiln rig", LabelInTheFile("#1415"));
        Assert.Equal("Kiln rig", LabelInTheFile("#1415 (copy)"));
    }

    /// <summary>A board that got its name, or a new one, after the profile was saved.</summary>
    [Fact]
    public void An_open_profile_takes_the_name_that_its_board_has_now()
    {
        var profile = new Profile
        {
            Name = "#1415 older",
            ProfileId = Guid.NewGuid(),
            Devices =
            [
                new ProfileDevice { DeviceName = "Nq1", DevicePartName = "Nq1", DeviceSerialNo = BenchSerial, Channels = [] },
                new ProfileDevice { DeviceName = "Nq1", DevicePartName = "Nq1", DeviceSerialNo = "4660", FriendlyName = "Oven", Channels = [] },
            ],
        };
        Assert.True(LoggingManager.Instance.SubscribeProfile(profile));
        _pane.OpenEditDrawerCommand.Execute(profile);
        Assert.Equal(["Nyquist 1 E898", "Oven"], profile.Devices.Select(d => d.DeviceLabel));

        var board = Connect("Kiln rig");
        Assert.Equal(["Kiln rig", "Oven"], profile.Devices.Select(d => d.DeviceLabel));

        _pane.CloseDrawerCommand.Execute(null);
        Assert.Equal("Kiln rig", LabelInTheFile("#1415 older"));

        board.FriendlyName = string.Empty;
        _pane.OpenEditDrawerCommand.Execute(profile);
        Assert.Equal(["Nyquist 1 E898", "Oven"], profile.Devices.Select(d => d.DeviceLabel));
    }

    private static string LabelInTheFile(string name) =>
        Assert.Single(LoggingManager.Instance.LoadProfilesFromXml(), p => p.Name == name).Devices[0].DeviceLabel;

    private RecordingStreamingDevice Connect(string friendlyName)
    {
        var device = new RecordingStreamingDevice(BenchSerial) { FriendlyName = friendlyName };
        device.DataChannels.Add(new FakeChannel("AI0", BenchSerial));
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _connected.Add(device);
        return device;
    }

    private void Disconnect(RecordingStreamingDevice device)
    {
        ConnectionManager.Instance.UnregisterConnectedDevice(device);
        _connected.Remove(device);
    }
}

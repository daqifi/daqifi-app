using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;
using IStreamingDevice = Daqifi.Desktop.Device.IStreamingDevice;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #829: an active profile was not applied again when its board connected again. The
/// Profiles pane still showed the profile as active, but the board came back with no channels on
/// and with the rate it connected at.
/// </summary>
/// <remarks>
/// A reconnect makes a new device object for the same board, so each test connects a second
/// <see cref="BenchDevice"/> with the same serial number. Devices go through the production
/// <c>ConnectionManager.Instance</c>, whose "ConnectedDevices" notification is what a desktop
/// connect and a phone connect both raise, and profiles go through the production
/// <c>LoggingManager.Instance</c>.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class ProfileReconnectTests : IDisposable
{
    private readonly List<IStreamingDevice> _registered = [];
    private readonly List<BenchDevice> _created = [];
    private readonly ProfilesPaneViewModel _pane;

    public ProfileReconnectTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _pane = new ProfilesPaneViewModel();
    }

    /// <summary>Both managers are process-wide singletons; leave nothing for the next test.</summary>
    public void Dispose()
    {
        foreach (var profile in LoggingManager.Instance.SubscribedProfiles.ToList())
        {
            profile.IsProfileActive = false;
            profile.ActivatedDevices.Clear();
            try { LoggingManager.Instance.UnsubscribeProfile(profile); } catch { /* best-effort cleanup */ }
        }
        foreach (var device in _registered.ToList())
        {
            Disconnect(device);
        }
        _pane.Cleanup();
        foreach (var device in _created)
        {
            device.Dispose();
        }
    }

    private sealed class BenchDevice(int analogInputs) : CoreBackedBenchDevice(analogInputs);

    /// <summary>
    /// Connects a device. <paramref name="startRate"/> stands for a rate the connect puts on the
    /// device before it is listed, such as the remembered rate of PR #809.
    /// </summary>
    private BenchDevice Connect(string serial, int startRate = 100)
    {
        var device = new BenchDevice(4) { Name = serial, DeviceSerialNo = serial, MacAddress = "" };
        _created.Add(device);
        device.Metadata = device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 } };
        device.Metadata = device.Metadata with { PartNumber = "Nq1" };
        for (var i = 0; i < 4; i++)
        {
            device.AddAnalogInput(i, $"AI{i}");
        }
        device.StreamingFrequency = startRate;
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
        return device;
    }

    /// <summary>What a drop does: the device's channels leave the logger, then the device leaves the list.</summary>
    private void Disconnect(IStreamingDevice device)
    {
        foreach (var channel in device.DataChannels.ToList())
        {
            try { LoggingManager.Instance.Unsubscribe(channel); } catch { /* best-effort cleanup */ }
        }
        ConnectionManager.Instance.UnregisterConnectedDevice(device);
        _registered.Remove(device);
    }

    private static void Enable(IStreamingDevice device, params string[] names)
    {
        foreach (var name in names)
        {
            var channel = device.DataChannels.Single(c => c.Name == name);
            device.AddChannel(channel);
            LoggingManager.Instance.Subscribe(channel);
        }
    }

    /// <summary>A profile captured from <paramref name="device"/> at 10 Hz with AI1 and AI3 on, then activated.</summary>
    private async Task<Profile> ActivateTenHertzProfile(BenchDevice device, string name)
    {
        Enable(device, "AI1", "AI3");
        device.StreamingFrequency = 10;
        var before = LoggingManager.Instance.SubscribedProfiles.ToList();
        _pane.NewProfileName = name;
        _pane.SaveCurrentSettingsCommand.Execute(null);
        var profile = LoggingManager.Instance.SubscribedProfiles.Except(before).Single();

        // Something else on the device first, so the activation has to change it.
        foreach (var channel in device.DataChannels.ToList()) LoggingManager.Instance.Unsubscribe(channel);
        device.RemoveAllChannels();
        device.StreamingFrequency = 100;

        await _pane.ActivateProfileCommand.ExecuteAsync(profile);
        Assert.True(profile.IsProfileActive);
        Assert.Equal(10, device.StreamingFrequency);
        return profile;
    }

    private static string[] ActiveNames(IStreamingDevice device) =>
        device.DataChannels.Where(c => c.IsActive).Select(c => c.Name).Order().ToArray();

    private static string[] SubscribedNames(IStreamingDevice device) =>
        LoggingManager.Instance.SubscribedChannels
            .Where(c => device.DataChannels.Any(d => ReferenceEquals(d, c)))
            .Select(c => c.Name).Order().ToArray();

    [Fact]
    public async Task The_same_board_connected_again_gets_the_active_profile_channels_and_rate()
    {
        var first = Connect("RECONNECT-829-A");
        var profile = await ActivateTenHertzProfile(first, "Reconnect same board");

        Disconnect(first);
        // 500 Hz: the rate the connect put on the device before it was listed. The profile wins.
        var again = Connect("RECONNECT-829-A", startRate: 500);

        Assert.True(profile.IsProfileActive);
        Assert.Equal(10, again.StreamingFrequency);
        Assert.Equal(["AI1", "AI3"], ActiveNames(again));
        Assert.Equal(["AI1", "AI3"], SubscribedNames(again));
        Assert.Equal("10", again.LastAdcMask()); // AI1 | AI3 reached the board
        Assert.Same(again, Assert.Single(profile.ActivatedDevices));
    }

    [Fact]
    public async Task A_different_board_does_not_get_the_active_profile()
    {
        var first = Connect("RECONNECT-829-B");
        var profile = await ActivateTenHertzProfile(first, "Reconnect other board");

        Disconnect(first);
        var other = Connect("RECONNECT-829-OTHER", startRate: 500);

        Assert.True(profile.IsProfileActive);
        Assert.Equal(500, other.StreamingFrequency);
        Assert.Empty(ActiveNames(other));
        Assert.Empty(SubscribedNames(other));
    }

    /// <summary>
    /// Only a board that the activation configured is configured again. A board the profile names
    /// but that was away at the activation (#530) is not changed when it connects later; the user
    /// activates the profile again for it.
    /// </summary>
    [Fact]
    public async Task A_board_that_was_away_at_the_activation_does_not_get_the_profile_when_it_connects()
    {
        var present = Connect("RECONNECT-829-P");
        var away = Connect("RECONNECT-829-AWAY");
        Enable(away, "AI2");
        var profile = await ActivateTenHertzProfile(present, "Reconnect away board");
        Assert.Equal(2, profile.Devices.Count);
        await _pane.ActivateProfileCommand.ExecuteAsync(profile); // off, to activate without the second board
        Disconnect(away);
        await _pane.ActivateProfileCommand.ExecuteAsync(profile);
        Assert.True(profile.IsProfileActive);
        Assert.Same(present, Assert.Single(profile.ActivatedDevices));

        var later = Connect("RECONNECT-829-AWAY", startRate: 500);

        Assert.Equal(500, later.StreamingFrequency);
        Assert.Empty(ActiveNames(later));
    }

    [Fact]
    public async Task A_deactivated_profile_is_not_applied_when_its_board_connects_again()
    {
        var first = Connect("RECONNECT-829-C");
        var profile = await ActivateTenHertzProfile(first, "Reconnect deactivated");
        await _pane.ActivateProfileCommand.ExecuteAsync(profile); // the same tile again turns it off
        Assert.False(profile.IsProfileActive);

        Disconnect(first);
        var again = Connect("RECONNECT-829-C", startRate: 500);

        Assert.False(profile.IsProfileActive);
        Assert.Equal(500, again.StreamingFrequency);
        Assert.Empty(ActiveNames(again));
    }

    /// <summary>
    /// The profile is applied once per connect of its board, not on every change of the device
    /// list: a channel the user turns on after the reconnect stays on when another device connects.
    /// </summary>
    [Fact]
    public async Task A_board_already_given_the_profile_is_not_cleared_again_when_another_device_connects()
    {
        var first = Connect("RECONNECT-829-D");
        await ActivateTenHertzProfile(first, "Reconnect once");
        Disconnect(first);
        var again = Connect("RECONNECT-829-D");
        Enable(again, "AI0");
        Assert.Equal(["AI0", "AI1", "AI3"], ActiveNames(again));

        Connect("RECONNECT-829-OTHER-D");

        Assert.Equal(["AI0", "AI1", "AI3"], ActiveNames(again));
        Assert.Equal(["AI0", "AI1", "AI3"], SubscribedNames(again));
    }

    /// <summary>
    /// After a reconnect, turning the profile off clears the board as it is connected now, and
    /// says nothing about a board that is gone.
    /// </summary>
    [Fact]
    public async Task Turning_the_profile_off_after_a_reconnect_clears_the_reconnected_board()
    {
        var first = Connect("RECONNECT-829-E");
        var profile = await ActivateTenHertzProfile(first, "Reconnect then off");
        Disconnect(first);
        var again = Connect("RECONNECT-829-E");

        await _pane.ActivateProfileCommand.ExecuteAsync(profile);

        Assert.False(profile.IsProfileActive);
        Assert.Empty(ActiveNames(again));
        Assert.False(_pane.HasNotice);
    }
}

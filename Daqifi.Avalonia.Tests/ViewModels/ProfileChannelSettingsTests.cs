using System.Xml.Linq;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using IStreamingDevice = Daqifi.Desktop.Device.IStreamingDevice;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #999, the part that the reconnect fix left: a profile did not hold the scaling and the
/// colour of a channel, and held its name but did not give it back. A user who named and scaled 16
/// inputs and saved a profile got only the active inputs and the rate back.
/// </summary>
/// <remarks>
/// Devices and profiles go through the production singletons, as in <see cref="ProfileActivationTests"/>.
/// The desktop and the phone use the same view model.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class ProfileChannelSettingsTests : IDisposable
{
    private static readonly IBrush Purple = new ImmutableSolidColorBrush(Color.Parse(MaterialColors.Purple700));

    private readonly List<BenchDevice> _created = [];
    private readonly ProfilesPaneViewModel _pane;

    public ProfileChannelSettingsTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _pane = new ProfilesPaneViewModel();
    }

    /// <summary>Both managers are process-wide singletons; leave nothing for the next test.</summary>
    public void Dispose()
    {
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
        foreach (var profile in LoggingManager.Instance.SubscribedProfiles.ToList())
        {
            profile.IsProfileActive = false;
            profile.ActivatedDevices.Clear();
            try { LoggingManager.Instance.UnsubscribeProfile(profile); } catch { /* best-effort cleanup */ }
        }
        foreach (var device in _created)
        {
            Disconnect(device);
            device.Dispose();
        }
        _pane.Cleanup();
    }

    private sealed class BenchDevice(int analogInputs) : CoreBackedBenchDevice(analogInputs);

    private BenchDevice Connect(string serial, int inputs = 4, string macAddress = "")
    {
        var device = new BenchDevice(inputs) { Name = "Nq1", DeviceSerialNo = serial, MacAddress = macAddress };
        _created.Add(device);
        device.Metadata = device.Metadata with
        {
            Capabilities = new Daqifi.Core.Device.DeviceCapabilities { MaximumSampleRateHz = 1000 },
            PartNumber = "Nq1",
        };
        for (var i = 0; i < inputs; i++)
        {
            device.AddAnalogInput(i, $"AI{i}").DeviceSerialNo = serial;
        }
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        return device;
    }

    private static void Disconnect(IStreamingDevice device)
    {
        foreach (var channel in device.DataChannels.ToList())
        {
            try { LoggingManager.Instance.Unsubscribe(channel); } catch { /* best-effort cleanup */ }
        }
        try { ConnectionManager.Instance.UnregisterConnectedDevice(device); } catch { /* best-effort cleanup */ }
    }

    private static void SetUp(IChannel channel, string name, string expression, bool scaling = true, IBrush? colour = null)
    {
        channel.Name = name;
        channel.ScaleExpression = expression;
        channel.IsScalingActive = scaling;
        if (colour != null) channel.ChannelColorBrush = colour;
    }

    private static void TurnOn(IStreamingDevice device, params int[] inputs)
    {
        foreach (var input in inputs)
        {
            device.AddChannel(device.DataChannels[input]);
            LoggingManager.Instance.Subscribe(device.DataChannels[input]);
        }
    }

    private Profile Capture(string name)
    {
        var before = LoggingManager.Instance.SubscribedProfiles.ToList();
        _pane.NewProfileName = name;
        _pane.SaveCurrentSettingsCommand.Execute(null);
        return LoggingManager.Instance.SubscribedProfiles.Except(before).Single();
    }

    /// <summary>The profile as the next start of the app reads it from the file.</summary>
    private static Profile FromFile(Profile profile, Action<XElement>? edit = null)
    {
        if (edit != null)
        {
            var path = LoggingManager.Instance.ProfilesFilePath;
            var document = XDocument.Load(path);
            edit(ElementOf(profile, document));
            document.Save(path);
        }
        LoggingManager.Instance.LoadProfilesFromXml();
        return LoggingManager.Instance.SubscribedProfiles.Single(p => p.ProfileId == profile.ProfileId);
    }

    private static XElement ElementOf(Profile profile, XDocument document) =>
        document.Descendants("Profile").Single(p => (Guid)p.Element("ProfileID")! == profile.ProfileId);

    private Task Activate(Profile profile) => _pane.ActivateProfileCommand.ExecuteAsync(profile);

    private static string Colour(IChannel channel) => DataSample.FormatColor(channel.ChannelColorBrush)!;

    private static string DefaultColour(int input) =>
        DataSample.FormatColor(ChannelColorManager.Instance.ColorFor(ChannelType.Analog, input))!;

    private static void AssertSettings(IChannel channel, string name, string? expression, bool scaling, string colour)
    {
        Assert.Equal(name, channel.Name);
        Assert.Equal(expression ?? "", channel.ScaleExpression ?? "");
        Assert.Equal(scaling, channel.IsScalingActive);
        Assert.Equal(colour, Colour(channel));
    }

    /// <summary>
    /// The report: name, scale and colour the inputs, save a profile, change them all, start the app
    /// again and activate the profile. AI0 had the default settings when the profile was saved, so it
    /// gets those back too: its values must not stay scaled by another setup.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the + ADD PROFILE form, not SAVE CURRENT SETTINGS
    public async Task An_activated_profile_gives_back_the_name_scaling_and_colour_of_each_channel(bool byForm)
    {
        var device = Connect("SETTINGS-RT-" + byForm);
        SetUp(device.DataChannels[1], "Oven °C", "(x - 0.5) * 100", colour: Purple);
        SetUp(device.DataChannels[2], "Load <kg>", "x^2 & \"", scaling: false);
        TurnOn(device, 0, 1, 2);
        var profile = byForm ? SaveByForm("Rig", device, 0, 1, 2) : Capture("Rig");

        SetUp(device.DataChannels[0], "Pump", "x * 7", colour: Purple);
        SetUp(device.DataChannels[1], "Other", "x + 1", colour: Brushes.Red);
        SetUp(device.DataChannels[2], "Another", "", colour: Purple);
        SetUp(device.DataChannels[3], "Not in the profile", "x * 3", colour: Purple);

        await Activate(FromFile(profile));

        AssertSettings(device.DataChannels[0], "AI0", null, false, DefaultColour(0));
        AssertSettings(device.DataChannels[1], "Oven °C", "(x - 0.5) * 100", true, DataSample.FormatColor(Purple)!);
        Assert.True(device.DataChannels[1].AppliesScaling);
        AssertSettings(device.DataChannels[2], "Load <kg>", "x^2 & \"", false, DefaultColour(2));
        AssertSettings(device.DataChannels[3], "Not in the profile", "x * 3", true, DataSample.FormatColor(Purple)!);
        Assert.Equal([0, 1, 2], device.DataChannels.Where(c => c.IsActive).Select(c => c.Index));
        Assert.Equal(string.Empty, _pane.DrawerError);
        Assert.False(_pane.HasNotice);

        // The next connect of the board gives these settings back, not the ones before the profile.
        Assert.Equal(
            new ChannelUserSettings("Oven °C", "(x - 0.5) * 100", true, DataSample.FormatColor(Purple)),
            DaqifiSettings.Instance.RememberedChannelSettings(device.DeviceSerialNo, ChannelType.Analog, 1));
        Assert.Null(DaqifiSettings.Instance.RememberedChannelSettings(device.DeviceSerialNo, ChannelType.Analog, 0));
    }

    private Profile SaveByForm(string name, IStreamingDevice device, params int[] inputs)
    {
        var before = LoggingManager.Instance.SubscribedProfiles.ToList();
        _pane.OpenNewDrawerCommand.Execute(null);
        _pane.NewProfileName = name;
        var item = _pane.NewDeviceItems.Single(d => ReferenceEquals(d.Device, device));
        item.IsSelected = true;
        foreach (var channel in item.ChannelItems) channel.IsSelected = inputs.Contains(channel.Channel.Index);
        _pane.SaveNewProfileCommand.Execute(null);
        return LoggingManager.Instance.SubscribedProfiles.Except(before).Single();
    }

    /// <summary>
    /// A profile of version 4.0.2 holds the name of the channel at the save, but no scaling and no
    /// colour. It switches the channels on and does not touch the settings on the screen, the name
    /// included, and a save does not add settings that nobody saved.
    /// </summary>
    [Fact]
    public async Task A_profile_of_an_earlier_version_leaves_the_channel_settings_as_they_are()
    {
        var device = Connect("SETTINGS-OLD");
        TurnOn(device, 1);
        var profile = FromFile(Capture("Old"), p => p.Descendants("Settings").Remove());
        SetUp(device.DataChannels[1], "Oven", "x * 100", colour: Purple);

        await Activate(profile);

        Assert.True(profile.IsProfileActive);
        AssertSettings(device.DataChannels[1], "Oven", "x * 100", true, DataSample.FormatColor(Purple)!);
        Assert.Equal(string.Empty, _pane.DrawerError);
        Assert.True(LoggingManager.Instance.UpdateProfileInXml(profile));
        // Only this profile: the file also has the ones that other tests of the run left.
        Assert.Empty(ElementOf(profile, XDocument.Load(LoggingManager.Instance.ProfilesFilePath)).Descendants("Settings"));
    }

    /// <summary>
    /// What the app cannot apply does not stop the rest, and the drawer names each one: an expression
    /// it refuses gives raw values, a colour it cannot read gives the default, and a channel the
    /// device does not have is not switched on.
    /// </summary>
    [Fact]
    public async Task A_bad_value_or_a_missing_channel_does_not_stop_the_others_and_the_drawer_says_so()
    {
        var device = Connect("SETTINGS-BAD");
        for (var i = 0; i < 4; i++) SetUp(device.DataChannels[i], $"Probe {i}", "x * 10", colour: Purple);
        TurnOn(device, 0, 1, 2, 3);
        var profile = FromFile(Capture("Damaged"), p =>
        {
            var channels = p.Descendants("Channel").ToList();
            channels[0].Element("Settings")!.SetAttributeValue("scaleExpression", "((((((((((((x");
            channels[1].Element("Settings")!.SetAttributeValue("color", "no colour");
            channels[2].Element("Index")!.Value = "9";
        });

        await Activate(profile);

        Assert.True(profile.IsProfileActive);
        Assert.Equal([0, 1, 3], device.DataChannels.Where(c => c.IsActive).Select(c => c.Index));
        Assert.False(device.DataChannels[0].AppliesScaling);
        AssertSettings(device.DataChannels[1], "Probe 1", "x * 10", true, DefaultColour(1));
        AssertSettings(device.DataChannels[3], "Probe 3", "x * 10", true, DataSample.FormatColor(Purple)!);
        Assert.True(device.DataChannels[3].AppliesScaling);
        Assert.True(_pane.IsDrawerOpen);
        Assert.Equal(
            "'Damaged' is active, but the app could not apply all of it.\n"
            + "• Not on the device: Probe 2\n"
            + "• Raw values, bad scale expression: Probe 0\n"
            + "• Default colour, bad colour in the profile: Probe 1",
            _pane.DrawerError);
    }

    /// <summary>Two boards: the same input of each has its own settings in one profile.</summary>
    [Fact]
    public async Task Each_of_two_devices_gets_its_own_settings()
    {
        var first = Connect("SETTINGS-TWO-1");
        var second = Connect("SETTINGS-TWO-2");
        SetUp(first.DataChannels[1], "Oven", "x * 100");
        SetUp(second.DataChannels[1], "Oven", "x * 5", colour: Purple);
        TurnOn(first, 1);
        TurnOn(second, 1);
        var profile = FromFile(Capture("Two boards"));
        SetUp(first.DataChannels[1], "A", "");
        SetUp(second.DataChannels[1], "B", "", scaling: false);

        await Activate(profile);

        AssertSettings(first.DataChannels[1], "Oven", "x * 100", true, DefaultColour(1));
        AssertSettings(second.DataChannels[1], "Oven", "x * 5", true, DataSample.FormatColor(Purple)!);
    }

    /// <summary>
    /// A recording holds the scaling it started with (#1276), so its values must not change unit. An
    /// activation is refused with the reason while one runs, and changes no channel setting.
    /// </summary>
    [Fact]
    public async Task An_activation_during_a_recording_changes_no_setting_and_says_why()
    {
        var device = Connect("SETTINGS-REC");
        SetUp(device.DataChannels[1], "Oven", "x * 100");
        TurnOn(device, 1);
        var profile = Capture("During a recording");
        SetUp(device.DataChannels[1], "Fridge", "x * 2");

        LoggingManager.Instance.Active = true;
        Assert.True(device.DataChannels[1].IsScalingLocked);
        await Activate(profile);

        Assert.False(profile.IsProfileActive);
        AssertSettings(device.DataChannels[1], "Fridge", "x * 2", true, DefaultColour(1));
        Assert.Equal(ProfilesPaneViewModel.LoggingActiveNotice, _pane.Notice);
    }

    /// <summary>
    /// The app remembers no settings for a board with no serial number, so an active profile that is
    /// applied again after a reconnect (#829) gives them. For a board with a serial number, a change
    /// that the user made after the activation stays.
    /// </summary>
    [Theory]
    [InlineData("", "Oven")]
    [InlineData("SETTINGS-AGAIN", "Changed later")]
    public async Task An_active_profile_and_a_board_that_connects_again(string serial, string expectedName)
    {
        const string mac = "00-11-22-33-44-99";
        var first = Connect(serial, macAddress: mac);
        SetUp(first.DataChannels[1], "Oven", "x * 100");
        TurnOn(first, 1);
        var profile = Capture("Again");
        await Activate(profile);
        first.DataChannels[1].Name = "Changed later";

        Disconnect(first);
        var again = Connect(serial, macAddress: mac);

        AssertSettings(again.DataChannels[1], expectedName, "x * 100", true, DefaultColour(1));
        Assert.True(again.DataChannels[1].IsActive);
    }

    /// <summary>A copy of a profile holds the same settings.</summary>
    [Fact]
    public void A_copy_of_a_profile_holds_the_same_settings()
    {
        var device = Connect("SETTINGS-COPY");
        SetUp(device.DataChannels[1], "Oven", "x * 100", colour: Purple);
        TurnOn(device, 1);
        var profile = Capture("Original");

        _pane.DuplicateProfileCommand.Execute(profile);

        var copy = FromFile(_pane.SelectedProfile!);
        Assert.NotEqual(profile.ProfileId, copy.ProfileId);
        Assert.Equal(
            new ChannelUserSettings("Oven", "x * 100", true, DataSample.FormatColor(Purple)),
            copy.Devices[0].Channels[0].Settings);
    }
}

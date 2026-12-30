using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;
using IStreamingDevice = Daqifi.Desktop.Device.IStreamingDevice;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #520: saving a profile and then activating it did not apply it.
///
/// <para>
/// The save, the XML round trip, the device match and the rate were all fine; the second test
/// below passes on the unfixed code and pins that. What was wrong is that activation only ever
/// ADDED the profile's channels. <c>AbstractStreamingDevice.AddChannels</c> writes the ADC enable
/// as one whole mask built from the channels it is given, so the board was switched to exactly the
/// profile's inputs, while every channel the user had switched on since the capture stayed active
/// and subscribed in the app. The Channels pane, the plot and the logger went on showing channels
/// the board had just been told to stop sending, which reads on the bench as "the profile did not
/// take".
/// </para>
///
/// <para>
/// The other two tests cover the issue's second half: when activation cannot apply, the user is
/// told why in one short line instead of getting nothing (logging on) or an ACTIVE tile over a
/// device that was given nothing (no channel matched).
/// </para>
///
/// <para>
/// Devices are registered with the production <c>ConnectionManager.Instance</c>, which is what
/// the pane matches against, and the profiles go through the production
/// <c>LoggingManager.Instance</c>, whose profiles file sits in the throwaway data directory the
/// assembly's module initializer points <c>DAQIFI_DATA_DIR</c> at.
/// </para>
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class ProfileActivationTests : IDisposable
{
    private readonly List<IStreamingDevice> _registered = [];
    private readonly ProfilesPaneViewModel _pane;

    public ProfileActivationTests()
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
            try { LoggingManager.Instance.UnsubscribeProfile(profile); } catch { /* best-effort cleanup */ }
        }
        foreach (var device in _registered)
        {
            foreach (var channel in device.DataChannels.Where(c => c.IsActive).ToList())
            {
                try { LoggingManager.Instance.Unsubscribe(channel); } catch { /* best-effort cleanup */ }
            }
            try { ConnectionManager.Instance.UnregisterConnectedDevice(device); } catch { /* best-effort cleanup */ }
        }
        _pane.Cleanup();
        foreach (var device in _created)
        {
            device.Dispose();
        }
    }

    /// <summary>
    /// A wrapper over a connected Core device whose analog inputs are Core's own channels: Core 2.0
    /// carries out and records a channel switch, so what reaches the board is read off the wire.
    /// </summary>
    private sealed class BenchDevice(int analogInputs) : CoreBackedBenchDevice(analogInputs);

    /// <summary>Every bench device a test made, disconnected or not, so each Core device is disposed.</summary>
    private readonly List<BenchDevice> _created = [];

    private BenchDevice Connect(
        string serial, int channelCount = 4, string macAddress = "", string? name = null, string partNumber = "Nq1")
    {
        var device = new BenchDevice(channelCount) { Name = name ?? serial, DeviceSerialNo = serial, MacAddress = macAddress };
        _created.Add(device);
        device.Metadata = device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 } };
        device.Metadata = device.Metadata with { PartNumber = partNumber };
        for (var i = 0; i < channelCount; i++)
        {
            device.AddAnalogInput(i, $"AI{i}");
        }
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
        return device;
    }

    private void Disconnect(IStreamingDevice device)
    {
        ConnectionManager.Instance.UnregisterConnectedDevice(device);
        _registered.Remove(device);
    }

    /// <summary>What the Channels pane does when a tile is switched on.</summary>
    private static void Enable(IStreamingDevice device, params string[] names)
    {
        foreach (var name in names)
        {
            var channel = device.DataChannels.Single(c => c.Name == name);
            device.AddChannel(channel);
            LoggingManager.Instance.Subscribe(channel);
        }
    }

    /// <summary>What the Channels pane does when a tile is switched off.</summary>
    private static void Disable(IStreamingDevice device, params string[] names)
    {
        foreach (var name in names)
        {
            var channel = device.DataChannels.Single(c => c.Name == name);
            LoggingManager.Instance.Unsubscribe(channel);
            device.RemoveChannel(channel);
        }
    }

    /// <summary>The SAVE CURRENT SETTINGS button.</summary>
    private Profile CaptureCurrentSettings(string name)
    {
        var before = LoggingManager.Instance.SubscribedProfiles.ToList();
        _pane.NewProfileName = name;
        _pane.SaveCurrentSettingsCommand.Execute(null);
        return LoggingManager.Instance.SubscribedProfiles.Except(before).Single();
    }

    private Task Activate(Profile profile) => _pane.ActivateProfileCommand.ExecuteAsync(profile);

    private static string[] ActiveNames(IStreamingDevice device) =>
        device.DataChannels.Where(c => c.IsActive).Select(c => c.Name).Order().ToArray();

    private static string[] SubscribedNames(IStreamingDevice device) =>
        LoggingManager.Instance.SubscribedChannels
            .Where(c => device.DataChannels.Any(d => ReferenceEquals(d, c)))
            .Select(c => c.Name).Order().ToArray();

    /// <summary>
    /// The bench report: set up channels and a rate, capture them, change the device, activate the
    /// profile. The device must come back to exactly what was captured: the rate, the channels,
    /// and nothing that was switched on after the capture, in the app and on the board alike.
    /// </summary>
    [Fact]
    public async Task Activating_a_captured_profile_puts_the_device_back_to_exactly_its_rate_and_channels()
    {
        var device = Connect("PROFILE-RT-1");
        Enable(device, "AI0", "AI1");
        device.StreamingFrequency = 500;
        var profile = CaptureCurrentSettings("Bench round trip");

        Disable(device, "AI0", "AI1");
        Enable(device, "AI2");
        device.StreamingFrequency = 200;

        await Activate(profile);

        Assert.True(profile.IsProfileActive);
        Assert.Equal(500, device.StreamingFrequency);
        Assert.Equal(["AI0", "AI1"], ActiveNames(device));
        Assert.Equal(["AI0", "AI1"], SubscribedNames(device));
        Assert.Equal("3", device.LastAdcMask()); // AI0 | AI1: what the board ends on agrees with the app
        Assert.Equal(string.Empty, _pane.DrawerError);
        Assert.False(_pane.HasNotice);
    }

    /// <summary>
    /// Issue #770: the order is the default, then the rate the user last chose, then a profile. A
    /// device connects at the remembered rate, and a profile activated on it assigns its own rate
    /// over that. Activation is not the user choosing a rate, so the remembered rate stays.
    /// </summary>
    [Fact]
    public async Task An_activated_profile_wins_over_the_remembered_rate_and_does_not_replace_it()
    {
        var directory = Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "profile-rate-" + Guid.NewGuid().ToString("N"));
        try
        {
            var memory = new DaqifiSettings(Path.Combine(directory, "DAQifiConfiguration.xml"));
            var device = Connect("PROFILE-RATE-770");
            Enable(device, "AI0");
            device.StreamingFrequency = 10;
            var profile = CaptureCurrentSettings("Ten hertz");

            memory.RememberStreamingFrequency("PROFILE-RATE-770", 500);
            ConnectionManager.ApplyRememberedStreamingFrequency(device, memory); // what a connect does
            Assert.Equal(500, device.StreamingFrequency);

            await Activate(profile);

            Assert.True(profile.IsProfileActive);
            Assert.Equal(10, device.StreamingFrequency);
            Assert.Equal(500, memory.RememberedStreamingFrequency("PROFILE-RATE-770"));
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    /// <summary>
    /// A channel switched on while a profile is active is not the profile's, but turning the
    /// profile off (or switching away from it) still switches it off. Otherwise it stays
    /// subscribed with the board no longer sending it (#529 audit).
    /// </summary>
    [Fact]
    public async Task Deactivating_a_profile_also_drops_channels_switched_on_outside_it()
    {
        var device = Connect("PROFILE-OFF-1");
        Enable(device, "AI0", "AI1");
        var profile = CaptureCurrentSettings("Off drops extras");
        await Activate(profile);

        Enable(device, "AI2");
        await Activate(profile); // the same tile again: toggle off

        Assert.False(profile.IsProfileActive);
        Assert.Empty(ActiveNames(device));
        Assert.Empty(SubscribedNames(device));
    }

    /// <summary>
    /// A click on the tile of an active profile after a channel or the rate changed gives both back,
    /// and does not switch every channel off. The next click turns the profile off.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_click_on_a_changed_profile_restores_it_and_the_next_one_turns_it_off(bool changeChannels)
    {
        var device = Connect("PROFILE-CHANGED-1");
        Enable(device, "AI0", "AI1");
        device.StreamingFrequency = 200;
        var profile = CaptureCurrentSettings("Restore me");
        await _pane.ClickProfileCommand.ExecuteAsync(profile);
        Assert.False(_pane.HasNotice);

        if (changeChannels)
        {
            Disable(device, "AI0");
            Enable(device, "AI2");
        }
        else
        {
            device.StreamingFrequency = 50;
        }

        await _pane.ClickProfileCommand.ExecuteAsync(profile);

        Assert.True(profile.IsProfileActive);
        Assert.Equal(["AI0", "AI1"], ActiveNames(device));
        Assert.Equal(["AI0", "AI1"], SubscribedNames(device));
        Assert.Equal(200, device.StreamingFrequency);
        Assert.Equal(ProfilesPaneViewModel.AppliedAgainNotice, _pane.Notice);

        await _pane.ClickProfileCommand.ExecuteAsync(profile);

        Assert.False(profile.IsProfileActive);
        Assert.Empty(ActiveNames(device));
        Assert.False(_pane.HasNotice);
    }

    /// <summary>
    /// #670 through a profile: two channels the user gave one name, both switched on and captured.
    /// Activating the profile must switch on both inputs, not the first of them twice.
    /// </summary>
    [Fact]
    public async Task A_profile_with_two_channels_of_one_name_switches_on_both_inputs()
    {
        var device = Connect("PROFILE-DUP-1");
        var temps = device.DataChannels.Skip(2).ToList();   // AI2 and AI3
        foreach (var channel in temps)
        {
            channel.Name = "Temp";
            device.AddChannel(channel);
            LoggingManager.Instance.Subscribe(channel);
        }
        var profile = CaptureCurrentSettings("Two of one name");
        foreach (var channel in temps)
        {
            LoggingManager.Instance.Unsubscribe(channel);
            device.RemoveChannel(channel);
        }

        await Activate(profile);

        Assert.True(profile.IsProfileActive);
        Assert.Equal("12", device.LastAdcMask()); // AI2 | AI3
        Assert.All(temps, channel => Assert.True(channel.IsActive));
        Assert.Equal(2, LoggingManager.Instance.SubscribedChannels.Count(c => temps.Any(t => ReferenceEquals(t, c))));
    }

    /// <summary>
    /// PR #678 review: AI0 and AI1 both named Temp, only AI1 on when the profile is captured. The
    /// profile must turn on AI1, the input it captured, and not the first channel with that name.
    /// </summary>
    [Fact]
    public async Task A_profile_with_one_of_two_same_named_channels_turns_on_the_input_it_captured()
    {
        var device = Connect("PROFILE-DUP-2");
        device.DataChannels[0].Name = "Temp";
        device.DataChannels[1].Name = "Temp";
        device.AddChannel(device.DataChannels[1]);
        LoggingManager.Instance.Subscribe(device.DataChannels[1]);
        var profile = CaptureCurrentSettings("One of two of one name");
        LoggingManager.Instance.Unsubscribe(device.DataChannels[1]);
        device.RemoveChannel(device.DataChannels[1]);

        await Activate(profile);

        Assert.True(profile.IsProfileActive);
        Assert.Equal("2", device.LastAdcMask()); // AI1, as captured
        Assert.False(device.DataChannels[0].IsActive);
        Assert.True(device.DataChannels[1].IsActive);
    }

    /// <summary>The same through the profiles file: the input survives the save and the load.</summary>
    [Fact]
    public async Task A_profile_read_back_from_the_file_turns_on_the_input_it_captured()
    {
        var device = Connect("PROFILE-DUP-3");
        device.DataChannels[0].Name = "Temp";
        device.DataChannels[1].Name = "Temp";
        device.AddChannel(device.DataChannels[1]);
        LoggingManager.Instance.Subscribe(device.DataChannels[1]);
        var saved = CaptureCurrentSettings("One of two of one name, from the file");
        LoggingManager.Instance.Unsubscribe(device.DataChannels[1]);
        device.RemoveChannel(device.DataChannels[1]);

        LoggingManager.Instance.LoadProfilesFromXml();
        var reloaded = LoggingManager.Instance.SubscribedProfiles.Single(p => p.ProfileId == saved.ProfileId);
        Assert.NotSame(saved, reloaded);
        await Activate(reloaded);

        Assert.Equal("2", device.LastAdcMask());
        Assert.True(device.DataChannels[1].IsActive);
        Assert.False(device.DataChannels[0].IsActive);
    }

    /// <summary>
    /// A profile saved before input numbers were stored names a channel only by its name. When two
    /// channels now have that name, the app cannot tell which input the profile means. It must say
    /// so and change nothing, not turn on the first of them.
    /// </summary>
    [Fact]
    public async Task An_older_profile_that_names_one_of_two_same_named_channels_is_refused_with_the_reason()
    {
        var device = Connect("PROFILE-OLD-1");
        device.DataChannels[0].Name = "Temp";
        device.DataChannels[1].Name = "Temp";
        var profile = OlderProfile("Older, ambiguous", device, "Temp");

        await Activate(profile);

        Assert.False(profile.IsProfileActive);
        Assert.Contains("Temp", _pane.DrawerError, StringComparison.Ordinal);
        Assert.DoesNotContain(device.DataChannels, c => c.IsActive);
    }

    /// <summary>
    /// The new-profile drawer is the other way to make a profile. With two channels named Temp and
    /// only the second chosen, the profile must turn on the second.
    /// </summary>
    [Fact]
    public async Task A_new_profile_with_one_of_two_same_named_channels_turns_on_the_input_chosen()
    {
        var device = Connect("PROFILE-DUP-NEW");
        device.DataChannels[0].Name = "Temp";
        device.DataChannels[1].Name = "Temp";
        var profile = SaveNewProfile("New, one of two of one name", device, device.DataChannels[1]);

        await Activate(profile);

        Assert.Equal("2", device.LastAdcMask());
        Assert.False(device.DataChannels[0].IsActive);
        Assert.True(device.DataChannels[1].IsActive);
    }

    /// <summary>
    /// Issue #1038: the new-profile drawer lists the channels of a device in hardware order, and the
    /// profile keeps that order, also for a renamed channel. Sorted by name, "Alpha" (AI10) came
    /// before "Zeta" (AI2).
    /// </summary>
    [Fact]
    public void The_new_profile_drawer_lists_a_renamed_channel_in_its_hardware_place()
    {
        var device = Connect("PROFILE-ORDER", channelCount: 12);
        device.DataChannels.Single(c => c.Index == 2).Name = "Zeta";
        device.DataChannels.Single(c => c.Index == 10).Name = "Alpha";

        _pane.OpenNewDrawerCommand.Execute(null);
        var item = _pane.NewDeviceItems.Single(d => ReferenceEquals(d.Device, device));
        item.IsSelected = true;

        Assert.Equal(
            ["AI0", "AI1", "Zeta", "AI3", "AI4", "AI5", "AI6", "AI7", "AI8", "AI9", "Alpha", "AI11"],
            item.ChannelItems.Select(c => c.Channel.Name));
    }

    /// <summary>
    /// The new-profile drawer: choose one connected device and some of its channels, and save.
    /// Every other device stays unchosen.
    /// </summary>
    private Profile SaveNewProfile(string name, IStreamingDevice device, params IChannel[] channels)
    {
        _pane.OpenNewDrawerCommand.Execute(null);
        var item = _pane.NewDeviceItems.Single(d => ReferenceEquals(d.Device, device));
        item.IsSelected = true;
        foreach (var channelItem in item.ChannelItems)
        {
            channelItem.IsSelected = channels.Any(c => ReferenceEquals(c, channelItem.Channel));
        }
        _pane.NewProfileName = name;
        var before = LoggingManager.Instance.SubscribedProfiles.ToList();
        _pane.SaveNewProfileCommand.Execute(null);
        return LoggingManager.Instance.SubscribedProfiles.Except(before).Single();
    }

    /// <summary>
    /// PR #678 review, round 2: two boards of one model, AI1 named differently on each. The
    /// new-profile drawer saves only the second board's AI1, and the profile is read back from the
    /// file. Activation must turn on AI1 of the board the profile was saved from, and leave the
    /// first board as it was. Boards with no serial number are told apart by the MAC address the
    /// profile stores. Without that, activation fell back to the first board of the model, where
    /// the input number alone found an AI1.
    /// </summary>
    [Theory]
    [InlineData("", "AA-BB-CC-00-00-01", "", "AA-BB-CC-00-00-02")]  // no serial: the reviewer's case
    [InlineData("PROFILE-TWO-1", "", "PROFILE-TWO-2", "")]          // serial numbers
    public async Task A_new_profile_from_the_second_of_two_boards_turns_on_that_board(
        string firstSerial, string firstMac, string secondSerial, string secondMac)
    {
        var first = Connect(firstSerial, macAddress: firstMac, name: "Nq1 left");
        var second = Connect(secondSerial, macAddress: secondMac, name: "Nq1 right");
        first.DataChannels[1].Name = "Left";
        second.DataChannels[1].Name = "Right";
        var saved = SaveNewProfile("Second board, AI1", second, second.DataChannels[1]);

        LoggingManager.Instance.LoadProfilesFromXml();
        var profile = LoggingManager.Instance.SubscribedProfiles.Single(p => p.ProfileId == saved.ProfileId);
        Assert.NotSame(saved, profile);
        Assert.Equal(secondMac, profile.Devices.Single().MacAddress);
        await Activate(profile);

        Assert.DoesNotContain(first.DataChannels, c => c.IsActive);
        Assert.DoesNotContain(first.Sent, s => s.StartsWith("ENAble:VOLTage:DC ", StringComparison.Ordinal));
        Assert.True(profile.IsProfileActive);
        Assert.Equal("2", second.LastAdcMask()); // AI1 of the board the profile was saved from
        Assert.True(second.DataChannels[1].IsActive);
    }

    /// <summary>
    /// The board a profile was saved from is not connected, and another board of its model is. The
    /// profile must not guess that board: activation is refused with the reason, which names the
    /// board, and the other board stays as it was. Once for a board found by serial number, once
    /// for a board with no serial, found by MAC address.
    /// </summary>
    [Theory]
    [InlineData("PROFILE-AWAY-1", "", "PROFILE-AWAY-2", "", "PROFILE-AWAY-1")]
    [InlineData("", "AA-BB-CC-00-00-11", "", "AA-BB-CC-00-00-12", "AA-BB-CC-00-00-11")]
    public async Task A_profile_whose_board_is_not_connected_does_not_change_another_board(
        string savedSerial, string savedMac, string otherSerial, string otherMac, string named)
    {
        var saved = Connect(savedSerial, macAddress: savedMac, name: "Nq1 saved");
        var other = Connect(otherSerial, macAddress: otherMac, name: "Nq1 other");
        var profile = SaveNewProfile("Board away", saved, saved.DataChannels[1]);
        Disconnect(saved);
        Enable(other, "AI3");

        await Activate(profile);

        Assert.Equal(["AI3"], ActiveNames(other));
        Assert.Equal(["AI3"], SubscribedNames(other));
        Assert.False(profile.IsProfileActive);
        Assert.Contains("is not connected", _pane.DrawerError, StringComparison.Ordinal);
        Assert.Contains(named, _pane.DrawerError, StringComparison.Ordinal);
    }

    /// <summary>
    /// Issue #553: a person copies board 1024's serial off the screen, <c>0000000000000400</c>, into
    /// the <c>&lt;DeviceSerialHex&gt;</c> of a profile saved from board 400. The text is also the
    /// decimal number 400, so only the element says it is hex. The profile must change board 1024 and
    /// must not change board 400.
    /// </summary>
    [Fact]
    public async Task A_hex_serial_copied_into_the_profiles_file_selects_its_own_board()
    {
        var board1024 = Connect("1024", name: "Nq1 1024");
        var board400 = Connect("400", name: "Nq1 400");
        var saved = SaveNewProfile("Copied serial", board400, board400.DataChannels[1]);

        var profile = EditSavedDeviceAndReload(saved, d => d.SetElementValue("DeviceSerialHex", "0000000000000400"));
        await Activate(profile);

        Assert.True(profile.IsProfileActive);
        Assert.Equal("2", board1024.LastAdcMask()); // AI1
        Assert.True(board1024.DataChannels[1].IsActive);
        Assert.DoesNotContain(board400.DataChannels, c => c.IsActive);
        Assert.DoesNotContain(board400.Sent, s => s.StartsWith("ENAble:VOLTage:DC ", StringComparison.Ordinal));
    }

    /// <summary>
    /// Issue #553 review: a person writes a <c>&lt;DeviceSerialHex&gt;</c> that is not a hex serial
    /// into a profile saved from board 400. The decimal serial beside it still names board 400, which
    /// the person edited away from. Activation must refuse the profile with the reason and send no
    /// configuration to either board. A save (here DUPLICATE) keeps the edit, so it does not turn
    /// back into board 400.
    /// </summary>
    [Theory]
    [InlineData("0x400")]
    [InlineData("10000000000000000")] // more than 64 bits; also a decimal number
    [InlineData("7E28-1591")]
    public async Task A_profile_with_an_unreadable_hex_serial_is_refused_and_changes_no_board(string text)
    {
        var board1024 = Connect("1024", name: "Nq1 1024");
        var board400 = Connect("400", name: "Nq1 400");
        var saved = SaveNewProfile("Unreadable serial", board400, board400.DataChannels[1]);
        var sentBefore = (board1024.Sent.Count, board400.Sent.Count);

        var profile = EditSavedDeviceAndReload(saved, d => d.SetElementValue("DeviceSerialHex", text));
        await Activate(profile);

        Assert.False(profile.IsProfileActive);
        Assert.Contains(text, _pane.DrawerError, StringComparison.Ordinal);
        Assert.Contains("cannot tell which device", _pane.DrawerError, StringComparison.Ordinal);
        Assert.Equal(sentBefore, (board1024.Sent.Count, board400.Sent.Count));
        Assert.DoesNotContain(board1024.DataChannels, c => c.IsActive);
        Assert.DoesNotContain(board400.DataChannels, c => c.IsActive);

        var before = LoggingManager.Instance.SubscribedProfiles.ToList();
        _pane.DuplicateProfileCommand.Execute(profile);
        var copy = LoggingManager.Instance.SubscribedProfiles.Except(before).Single();
        var file = System.Xml.Linq.XDocument.Load(LoggingManager.Instance.ProfilesFilePath);
        Assert.Equal(text, (string?)SavedDevice(file, copy).Element("DeviceSerialHex"));
    }

    /// <summary>
    /// Issue #553: a profiles file from before the fix holds the decimal <c>&lt;DeviceSerialNo&gt;</c>
    /// only. It still selects its board, and the board whose hex form has the same digits stays as it
    /// was.
    /// </summary>
    [Fact]
    public async Task A_profiles_file_with_the_decimal_serial_only_still_selects_its_board()
    {
        var board1024 = Connect("1024", name: "Nq1 1024");
        var board400 = Connect("400", name: "Nq1 400");
        var saved = SaveNewProfile("Older file", board400, board400.DataChannels[1]);

        var profile = EditSavedDeviceAndReload(saved, d => d.Element("DeviceSerialHex")?.Remove());
        await Activate(profile);

        Assert.True(profile.IsProfileActive);
        Assert.Equal("2", board400.LastAdcMask());
        Assert.DoesNotContain(board1024.DataChannels, c => c.IsActive);
    }

    /// <summary>
    /// Issue #553: the app writes each profile device's serial twice, as the stored decimal and as
    /// the hex form the screen shows, so a person who edits the file finds the text they can copy.
    /// A serial that is not a decimal number gets no hex element.
    /// </summary>
    [Fact]
    public void A_saved_profile_holds_the_serial_in_the_form_the_screen_shows()
    {
        var board1024 = Connect("1024", name: "Nq1 1024");
        var named = Connect("PROFILE-HEX-1", name: "Nq1 named");
        var saved = SaveNewProfile("Both forms", board1024, board1024.DataChannels[0]);
        var savedNamed = SaveNewProfile("No hex form", named, named.DataChannels[0]);

        var document = System.Xml.Linq.XDocument.Load(LoggingManager.Instance.ProfilesFilePath);
        var device = SavedDevice(document, saved);
        Assert.Equal("1024", (string?)device.Element("DeviceSerialNo"));
        Assert.Equal(DeviceSerials.ToDisplay(board1024.DeviceSerialNo), (string?)device.Element("DeviceSerialHex"));
        Assert.Equal("0000000000000400", (string?)device.Element("DeviceSerialHex"));
        Assert.Null(SavedDevice(document, savedNamed).Element("DeviceSerialHex"));
    }

    /// <summary>The one device element of a saved profile in the profiles file.</summary>
    private static System.Xml.Linq.XElement SavedDevice(System.Xml.Linq.XDocument document, Profile saved) =>
        document.Descendants("Profile")
            .Single(p => (Guid)p.Element("ProfileID")! == saved.ProfileId)
            .Descendants("Device").Single();

    /// <summary>A hand edit of the one device of a saved profile in the profiles file, then a reload.</summary>
    private static Profile EditSavedDeviceAndReload(Profile saved, Action<System.Xml.Linq.XElement> edit)
    {
        var path = LoggingManager.Instance.ProfilesFilePath;
        var document = System.Xml.Linq.XDocument.Load(path);
        edit(SavedDevice(document, saved));
        document.Save(path);

        LoggingManager.Instance.LoadProfilesFromXml();
        var reloaded = LoggingManager.Instance.SubscribedProfiles.Single(p => p.ProfileId == saved.ProfileId);
        Assert.NotSame(saved, reloaded);
        return reloaded;
    }

    /// <summary>
    /// A board that reports no serial number and no MAC address leaves a profile nothing to find it
    /// by. With one such board connected, it is the board: a reconnect (a new device object) still
    /// gets the profile. With two of them, the profile cannot say which, so it is refused and
    /// neither board changes.
    /// </summary>
    [Fact]
    public async Task A_profile_from_a_board_with_no_identifier_applies_to_the_only_board_and_refuses_two()
    {
        var board = Connect(string.Empty, name: "Nq1 bare");
        var profile = SaveNewProfile("Bare board", board, board.DataChannels[1]);
        Disconnect(board);
        var again = Connect(string.Empty, name: "Nq1 bare");

        await Activate(profile);

        Assert.True(profile.IsProfileActive);
        Assert.Equal("2", again.LastAdcMask());
        await Activate(profile); // toggle off

        var another = Connect(string.Empty, name: "Nq1 bare");
        Enable(again, "AI0");
        Enable(another, "AI3");
        await Activate(profile);

        Assert.Equal(["AI0"], ActiveNames(again));
        Assert.Equal(["AI3"], ActiveNames(another));
        Assert.False(profile.IsProfileActive);
        Assert.Contains("cannot tell which", _pane.DrawerError, StringComparison.Ordinal);
    }

    /// <summary>
    /// PR #678 review, round 3: a profile captured with every input off on one board holds no
    /// channels, so nothing in it can check a board by name. With that board away and another board
    /// of the model connected, activation must not clear the other board. Captured, read back from
    /// the file, then activated.
    /// </summary>
    /// <remarks>
    /// SAVE CURRENT SETTINGS now refuses a capture with no channel on (#1002), so the
    /// profile is written as an older file would hold it.
    /// </remarks>
    [Fact]
    public async Task A_profile_captured_all_off_does_not_clear_another_board()
    {
        var saved = Connect("PROFILE-ALLOFF-1");
        var captured = OlderProfile("All off", saved);
        Disconnect(saved);
        var other = Connect("PROFILE-ALLOFF-2");
        Enable(other, "AI3");

        LoggingManager.Instance.LoadProfilesFromXml();
        var profile = LoggingManager.Instance.SubscribedProfiles.Single(p => p.ProfileId == captured.ProfileId);
        Assert.Empty(profile.Devices.Single().Channels);
        await Activate(profile);

        Assert.Equal(["AI3"], ActiveNames(other));
        Assert.Equal(["AI3"], SubscribedNames(other));
        Assert.False(profile.IsProfileActive);
        Assert.Contains("PROFILE-ALLOFF-1", _pane.DrawerError, StringComparison.Ordinal);
    }

    /// <summary>
    /// An older profile (names only) holds the serial number of its board too, and applies only to
    /// that board. Default channel names are the same on every board, so a name does not tell boards
    /// apart. With the board away and another board of the model connected, activation is refused
    /// and the other board stays as it was: once with AI1 on, once with every channel switched off
    /// in the editor.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_older_profile_whose_board_is_not_connected_does_not_change_another_board(bool everyChannelOff)
    {
        var saved = Connect("PROFILE-OLDAWAY-1");
        var profile = OlderProfile("Older, board away", saved, "AI1");
        profile.Devices[0].Channels[0].IsChannelActive = !everyChannelOff;
        Disconnect(saved);
        var other = Connect("PROFILE-OLDAWAY-2");
        Enable(other, "AI3");

        await Activate(profile);

        Assert.Equal(["AI3"], ActiveNames(other));
        Assert.False(profile.IsProfileActive);
        Assert.Contains("PROFILE-OLDAWAY-1", _pane.DrawerError, StringComparison.Ordinal);
    }

    /// <summary>
    /// PR #678 review, round 3: two boards with no serial number and no MAC address, AI1 on the
    /// first and AI3 on the second, captured together. With the first board away, one board is left
    /// and two saved entries could each own it. The profile cannot tell which, so activation is
    /// refused and the board keeps AI3. Profile order used to decide, and AI1 replaced AI3.
    /// </summary>
    [Fact]
    public async Task Two_saved_boards_with_no_identifier_do_not_compete_for_the_one_left()
    {
        var first = Connect(string.Empty, name: "Nq1 bare");
        var second = Connect(string.Empty, name: "Nq1 bare");
        Enable(first, "AI1");
        Enable(second, "AI3");
        var profile = CaptureCurrentSettings("Two bare boards");
        Disable(first, "AI1");
        Disconnect(first);

        await Activate(profile);

        Assert.Equal(["AI3"], ActiveNames(second));
        Assert.Equal(["AI3"], SubscribedNames(second));
        Assert.False(profile.IsProfileActive);
        Assert.Contains("cannot tell which", _pane.DrawerError, StringComparison.Ordinal);
    }

    /// <summary>
    /// PR #678 review, round 4: a profile is on for a board with no serial number and no MAC
    /// address, and then a second such board is connected. Turning the profile off, or switching to
    /// another profile, must still turn off the board the profile turned on. Matching again cannot
    /// say which of the two boards that was, and the old code left AI1 on while the tile said off.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Turning_a_profile_off_turns_off_the_board_it_turned_on_after_a_second_board_connects(bool bySwitching)
    {
        var board = Connect(string.Empty, name: "Nq1 bare");
        var other = Connect("PROFILE-OFF2-S", partNumber: "Nq3");
        var profile = SaveNewProfile("Bare board on", board, board.DataChannels[1]);
        var otherProfile = SaveNewProfile("Other model", other, other.DataChannels[2]);
        await Activate(profile);
        Assert.Equal(["AI1"], ActiveNames(board));

        Connect(string.Empty, name: "Nq1 bare");
        if (bySwitching)
        {
            var switching = Activate(otherProfile);
            _pane.ConfirmOverlay.AffirmativeCommand.Execute(null);
            await switching;
            Assert.True(otherProfile.IsProfileActive);
        }
        else
        {
            await Activate(profile); // the same tile again: toggle off
        }

        Assert.False(profile.IsProfileActive);
        Assert.Empty(ActiveNames(board));
        Assert.Empty(SubscribedNames(board));
        Assert.False(_pane.HasNotice);
    }

    /// <summary>
    /// The other half: the board the profile turned on is replaced by another board with no
    /// identifier, which the user gives AI3. Turning the profile off must not clear the replacement,
    /// which the profile never turned on, and the status line says why nothing changed.
    /// </summary>
    [Fact]
    public async Task Turning_a_profile_off_does_not_clear_a_board_that_replaced_the_one_it_turned_on()
    {
        var board = Connect(string.Empty, name: "Nq1 bare");
        var profile = SaveNewProfile("Bare board on", board, board.DataChannels[1]);
        await Activate(profile);
        Disable(board, "AI1");
        Disconnect(board);
        var replacement = Connect(string.Empty, name: "Nq1 bare");
        Enable(replacement, "AI3");

        await Activate(profile); // the same tile again: toggle off

        Assert.Equal(["AI3"], ActiveNames(replacement));
        Assert.Equal(["AI3"], SubscribedNames(replacement));
        Assert.False(profile.IsProfileActive);
        Assert.Equal(ProfilesPaneViewModel.ActivatedDeviceGoneNotice, _pane.Notice);
    }

    /// <summary>
    /// A board with a serial number that disconnects and connects again is a new device object but
    /// the same board, so turning the profile off still clears it, as it clears every channel on
    /// the profile's board (#529 audit).
    /// </summary>
    [Fact]
    public async Task Turning_a_profile_off_still_clears_its_board_after_a_reconnect()
    {
        var first = Connect("PROFILE-RECON-1");
        var profile = SaveNewProfile("Reconnect", first, first.DataChannels[1]);
        await Activate(profile);
        Disable(first, "AI1");
        Disconnect(first);
        var again = Connect("PROFILE-RECON-1");
        Enable(again, "AI3");

        await Activate(profile); // the same tile again: toggle off

        Assert.False(profile.IsProfileActive);
        Assert.Empty(ActiveNames(again));
        Assert.Empty(SubscribedNames(again));
        Assert.False(_pane.HasNotice);
    }

    /// <summary>
    /// An older profile (no input numbers) from a board with no serial also looks for its board by
    /// MAC address first, so its channel names are checked on the right board.
    /// </summary>
    [Fact]
    public async Task An_older_profile_from_a_board_with_no_serial_finds_its_board_by_MAC_address()
    {
        var first = Connect(string.Empty, macAddress: "AA-BB-CC-00-00-21", name: "Nq1 left");
        var second = Connect(string.Empty, macAddress: "AA-BB-CC-00-00-22", name: "Nq1 right");
        var profile = OlderProfile("Older, second board", second, "AI1");

        await Activate(profile);

        Assert.DoesNotContain(first.DataChannels, c => c.IsActive);
        Assert.True(profile.IsProfileActive);
        Assert.Equal("2", second.LastAdcMask());
    }

    /// <summary>
    /// An older profile with as many entries of one name as the device has channels of that name is
    /// not ambiguous: each entry claims one, and both inputs are turned on (#670).
    /// </summary>
    [Fact]
    public async Task An_older_profile_with_two_entries_for_two_same_named_channels_turns_on_both()
    {
        var device = Connect("PROFILE-OLD-3");
        device.DataChannels[2].Name = "Temp";
        device.DataChannels[3].Name = "Temp";
        var profile = OlderProfile("Older, two of one name", device, "Temp", "Temp");

        await Activate(profile);

        Assert.True(profile.IsProfileActive);
        Assert.Equal("12", device.LastAdcMask()); // AI2 | AI3
    }

    /// <summary>An older profile whose names are unique on the device still applies by name.</summary>
    [Fact]
    public async Task An_older_profile_with_unique_names_still_applies_by_name()
    {
        var device = Connect("PROFILE-OLD-2");
        var profile = OlderProfile("Older, unique", device, "AI2");

        await Activate(profile);

        Assert.True(profile.IsProfileActive);
        Assert.Equal("4", device.LastAdcMask()); // AI2
    }

    /// <summary>
    /// A profile in the shape files had before input numbers were stored: each channel entry holds
    /// only a name and a type.
    /// </summary>
    private static Profile OlderProfile(string name, IStreamingDevice device, params string[] channelNames)
    {
        var profile = new Profile
        {
            Name = name,
            ProfileId = Guid.NewGuid(),
            CreatedOn = DateTime.Now,
            Devices =
            [
                new ProfileDevice
                {
                    DeviceName = device.Name,
                    DevicePartName = device.DevicePartNumber,
                    DeviceSerialNo = device.DeviceSerialNo,
                    MacAddress = device.MacAddress,
                    SamplingFrequency = 100,
                    Channels = [.. channelNames.Select(n => new ProfileChannel
                    {
                        Name = n,
                        Type = "Analog Input",
                        IsChannelActive = true,
                        SerialNo = device.DeviceSerialNo,
                    })],
                },
            ],
        };
        Assert.True(LoggingManager.Instance.SubscribeProfile(profile));
        return profile;
    }

    /// <summary>
    /// The same round trip through the file: the profile activated is the one read back from the
    /// profiles XML, which is what a profile saved in an earlier session is. Passes on the unfixed
    /// code too; it pins that the save and the load agree, which the issue asked to be checked.
    /// </summary>
    [Fact]
    public async Task A_profile_read_back_from_the_file_applies_the_rate_and_channels_it_was_saved_with()
    {
        var device = Connect("PROFILE-RT-2");
        Enable(device, "AI1", "AI3");
        device.StreamingFrequency = 250;
        var saved = CaptureCurrentSettings("Bench file round trip");

        Disable(device, "AI1", "AI3");
        device.StreamingFrequency = 1000;

        LoggingManager.Instance.LoadProfilesFromXml();
        var reloaded = LoggingManager.Instance.SubscribedProfiles.Single(p => p.ProfileId == saved.ProfileId);
        Assert.NotSame(saved, reloaded);

        await Activate(reloaded);

        Assert.True(reloaded.IsProfileActive);
        Assert.Equal(250, device.StreamingFrequency);
        Assert.Equal(["AI1", "AI3"], ActiveNames(device));
        Assert.Equal("10", device.LastAdcMask()); // AI1 | AI3
    }

    /// <summary>
    /// A click while logging is on still changes nothing, but now says why. It used to be a
    /// breadcrumb and nothing else.
    /// </summary>
    [Fact]
    public async Task Activating_while_logging_says_why_and_changes_nothing()
    {
        var device = Connect("PROFILE-LOG-1");
        Enable(device, "AI0");
        device.StreamingFrequency = 500;
        var profile = CaptureCurrentSettings("Bench while logging");
        Disable(device, "AI0");
        Enable(device, "AI2");
        device.StreamingFrequency = 200;

        LoggingManager.Instance.Active = true;
        await Activate(profile);

        Assert.False(profile.IsProfileActive);
        Assert.Equal(200, device.StreamingFrequency);
        Assert.Equal(["AI2"], ActiveNames(device));
        Assert.Equal(ProfilesPaneViewModel.LoggingActiveNotice, _pane.Notice);
        Assert.True(_pane.HasNotice);

        LoggingManager.Instance.Active = false;
        Assert.False(_pane.HasNotice);
    }

    /// <summary>
    /// A device that matches the profile by model but has none of its channels used to be cleared
    /// of nothing, given nothing, and shown under an ACTIVE tile. Now the profile is refused with
    /// the reason, and the device is left as it was.
    /// </summary>
    [Fact]
    public async Task A_profile_whose_channels_match_nothing_is_refused_with_the_reason()
    {
        var original = Connect(string.Empty, name: "Nq1 bare");
        Enable(original, "AI3");
        var profile = CaptureCurrentSettings("Bench other model");
        Disable(original, "AI3");
        Disconnect(original);

        // No serial and no MAC on either board, and one device of the model, so the model fallback
        // pairs it with the profile; it has no input 3. (Since PR #678 an entry that holds a serial
        // number or a MAC address applies only to that board, so this is the one way left to reach
        // the fallback.)
        var other = Connect(string.Empty, channelCount: 2, name: "Nq1 bare");
        Enable(other, "AI1");

        await Activate(profile);

        Assert.False(profile.IsProfileActive);
        Assert.Equal(["AI1"], ActiveNames(other));
        Assert.Equal(["AI1"], SubscribedNames(other));
        Assert.Equal(ProfilesPaneViewModel.NoChannelsMatchedMessage, _pane.DrawerError);
    }

    /// <summary>
    /// Two matched devices, one of which has none of its saved channels: that device would be
    /// cleared and given nothing under an ACTIVE tile. The whole activation is refused, and
    /// neither device is touched (#529 audit).
    /// </summary>
    [Fact]
    public async Task A_matched_device_with_none_of_its_channels_refuses_the_whole_profile()
    {
        var x = Connect("PROFILE-PER-X");
        var y = Connect("PROFILE-PER-Y");
        Enable(x, "AI0");
        Enable(y, "AI1");
        var profile = CaptureCurrentSettings("Per device");
        Disable(x, "AI0");
        Disable(y, "AI1");
        Disconnect(y);

        // Same serial, so it matches Y's entry, but it has no input 1. (This used to give it other
        // channel names; see the note in the test above.)
        var renamed = Connect("PROFILE-PER-Y", channelCount: 1);
        Enable(renamed, "AI0");
        Enable(x, "AI3");

        await Activate(profile);

        Assert.False(profile.IsProfileActive);
        Assert.Equal(["AI3"], ActiveNames(x));
        Assert.Equal(["AI0"], ActiveNames(renamed));
        Assert.Equal(ProfilesPaneViewModel.NoChannelsMatchedMessage, _pane.DrawerError);
    }

    /// <summary>
    /// #530: a device saved with every channel off is restored to all-off, even while the
    /// profile's other device is disconnected.
    /// </summary>
    [Fact]
    public async Task A_device_saved_all_off_is_restored_while_the_other_device_is_away()
    {
        var x = Connect("PROFILE-OFF-X");
        var y = Connect("PROFILE-OFF-Y");
        Enable(x, "AI0");
        var profile = CaptureCurrentSettings("One device off");
        Disable(x, "AI0");
        Disconnect(x);
        Enable(y, "AI2");

        await Activate(profile);

        Assert.True(profile.IsProfileActive);
        Assert.Empty(ActiveNames(y));
        Assert.Empty(SubscribedNames(y));
        Assert.Equal(string.Empty, _pane.DrawerError);
    }

    /// <summary>
    /// The same while a device of a different model is connected too. Only a device of the away
    /// board's own model could be a guess for it, so the profile still applies (PR #678 review), and
    /// the other model's device stays as it was.
    /// </summary>
    [Fact]
    public async Task A_device_of_another_model_does_not_stop_a_profile_whose_other_board_is_away()
    {
        var x = Connect("PROFILE-MODEL-X");
        var y = Connect("PROFILE-MODEL-Y");
        Enable(x, "AI0");
        var profile = CaptureCurrentSettings("Other model connected");
        Disable(x, "AI0");
        Disconnect(x);
        var otherModel = Connect("PROFILE-MODEL-Z", partNumber: "Nq3");
        Enable(otherModel, "AI2");
        Enable(y, "AI2");

        await Activate(profile);

        Assert.Equal(string.Empty, _pane.DrawerError);
        Assert.True(profile.IsProfileActive);
        Assert.Empty(ActiveNames(y));
        Assert.Equal(["AI2"], ActiveNames(otherModel));
    }

    /// <summary>
    /// The SWITCH confirm is in-pane only, so logging can start from another tab while it is
    /// open. Confirming then must still refuse: the active profile and its channels stay as they
    /// were (#529 audit).
    /// </summary>
    [Fact]
    public async Task Logging_started_while_the_switch_confirm_is_open_still_refuses()
    {
        var device = Connect("PROFILE-SW-1");
        Enable(device, "AI0");
        var first = CaptureCurrentSettings("First");
        Disable(device, "AI0");
        Enable(device, "AI1");
        var second = CaptureCurrentSettings("Second");
        Disable(device, "AI1");
        await Activate(first);

        var switching = Activate(second);
        Assert.True(_pane.ConfirmOverlay.IsOpen);
        // SWITCH is not destructive: the view shows the accent button, not the danger one.
        Assert.False(_pane.ConfirmOverlay.AffirmativeIsDestructive);
        LoggingManager.Instance.Active = true;
        _pane.ConfirmOverlay.AffirmativeCommand.Execute(null);
        await switching;

        Assert.True(first.IsProfileActive);
        Assert.False(second.IsProfileActive);
        Assert.Equal(["AI0"], ActiveNames(device));
        Assert.Equal(["AI0"], SubscribedNames(device));
        Assert.Equal(ProfilesPaneViewModel.LoggingActiveNotice, _pane.Notice);
    }

    /// <summary>
    /// #1002: the new-profile form saved a profile with a device and no channel. Activating it
    /// switched every channel of the device off. SAVE PROFILE must stay disabled, with the reason
    /// under it (<see cref="ProfilesPaneViewModel.SaveNewProfileBlockedReason"/>), while a selected
    /// device has no selected channel, and it must be enabled again when each selected device has one.
    /// </summary>
    [Fact]
    public void A_new_profile_with_a_device_and_no_channel_cannot_be_saved_and_says_why()
    {
        var first = Connect("PROFILE-EMPTY-NEW-1");
        var second = Connect("PROFILE-EMPTY-NEW-2");
        _pane.OpenNewDrawerCommand.Execute(null);
        _pane.NewProfileName = "No channels";
        var firstItem = _pane.NewDeviceItems.Single(d => ReferenceEquals(d.Device, first));
        var secondItem = _pane.NewDeviceItems.Single(d => ReferenceEquals(d.Device, second));
        var hintChanges = 0;
        _pane.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ProfilesPaneViewModel.SaveNewProfileBlockedReason)) hintChanges++;
        };

        Assert.Equal("Select a device to save this profile.", _pane.SaveNewProfileBlockedReason);

        firstItem.IsSelected = true;
        Assert.False(_pane.SaveNewProfileCommand.CanExecute(null));
        Assert.Equal(ProfilesPaneViewModel.SelectAChannelMessage, _pane.SaveNewProfileBlockedReason);

        var beforeChannel = hintChanges;
        firstItem.ChannelItems[0].IsSelected = true;
        Assert.True(hintChanges > beforeChannel, "A channel check box did not announce the reason to the view.");
        Assert.True(_pane.SaveNewProfileCommand.CanExecute(null));
        Assert.Equal(string.Empty, _pane.SaveNewProfileBlockedReason);

        // Each selected device needs a channel, not only one of them.
        secondItem.IsSelected = true;
        Assert.False(_pane.SaveNewProfileCommand.CanExecute(null));
        Assert.Equal(ProfilesPaneViewModel.SelectAChannelMessage, _pane.SaveNewProfileBlockedReason);

        // Run anyway (a stale CanExecute): nothing is saved.
        var before = LoggingManager.Instance.SubscribedProfiles.Count;
        _pane.SaveNewProfileCommand.Execute(null);
        Assert.Equal(before, LoggingManager.Instance.SubscribedProfiles.Count);

        secondItem.IsSelected = false;
        Assert.True(_pane.SaveNewProfileCommand.CanExecute(null));
        Assert.Equal(string.Empty, _pane.SaveNewProfileBlockedReason);
    }

    /// <summary>
    /// #1002: SAVE CURRENT SETTINGS with no channel on saved a profile that only switched
    /// channels off. It must save nothing and say why.
    /// </summary>
    [Fact]
    public void A_capture_with_no_channel_on_saves_nothing_and_says_why()
    {
        Connect("PROFILE-EMPTY-CAPTURE");
        _pane.OpenNewDrawerCommand.Execute(null);
        var before = LoggingManager.Instance.SubscribedProfiles.Count;

        _pane.SaveCurrentSettingsCommand.Execute(null);

        Assert.Equal(before, LoggingManager.Instance.SubscribedProfiles.Count);
        Assert.Equal(ProfilesPaneViewModel.NothingToCaptureMessage, _pane.DrawerError);
        Assert.True(_pane.IsDrawerOpen);
    }

    /// <summary>
    /// #1002: a profile already saved with no channel (an older save, or every channel cleared in
    /// the editor) is refused at activation with the reason. The device keeps its channels: the
    /// QA pass lost all 16.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Activating_a_profile_with_no_channel_is_refused_and_keeps_the_device_channels(bool clearedInEditor)
    {
        var device = Connect("PROFILE-EMPTY-ACT");
        Enable(device, "AI0", "AI1", "AI2", "AI3");
        var profile = clearedInEditor ? OlderProfile("Cleared in editor", device, "AI0") : OlderProfile("Saved empty", device);
        if (clearedInEditor) profile.Devices[0].Channels[0].IsChannelActive = false;

        await Activate(profile);

        Assert.False(profile.IsProfileActive);
        Assert.Equal(["AI0", "AI1", "AI2", "AI3"], ActiveNames(device));
        Assert.Equal(["AI0", "AI1", "AI2", "AI3"], SubscribedNames(device));
        Assert.Equal(ProfilesPaneViewModel.ProfileHasNoChannelsMessage, _pane.DrawerError);
    }

    /// <summary>
    /// #1002: what DEACTIVATE PROFILE does, as the note under the button says. Deactivation
    /// switches the device's channels off. It does not bring back the channels that were on before
    /// the activation.
    /// </summary>
    [Fact]
    public async Task Deactivating_switches_the_channels_off_and_does_not_restore_the_earlier_ones()
    {
        var device = Connect("PROFILE-NO-RESTORE");
        Enable(device, "AI0");
        var profile = CaptureCurrentSettings("One channel");
        Enable(device, "AI1", "AI2", "AI3");

        await Activate(profile);
        Assert.Equal(["AI0"], ActiveNames(device));
        await Activate(profile); // the same tile again: toggle off

        Assert.False(profile.IsProfileActive);
        Assert.Empty(ActiveNames(device));
        Assert.Empty(SubscribedNames(device));
    }
}

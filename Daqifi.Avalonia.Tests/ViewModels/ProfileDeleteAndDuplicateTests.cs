using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// The profile drawer's DELETE PROFILE and DUPLICATE PROFILE buttons.
///
/// <para>
/// DELETE used to remove the profile at the first click, with no way back. It now asks first,
/// through the pane's confirm overlay, which the desktop pane and the phone view both show. Its
/// refusal while a profile is active said "Deactivate the profile before deleting it." also when
/// the active profile was a different one, so the user deactivated nothing useful; it now names the
/// profile to deactivate.
/// </para>
///
/// <para>
/// These tests use the production <c>LoggingManager.Instance</c>, in the throwaway data directory
/// the assembly's module initializer sets, and read the profiles file back, so a delete or a copy
/// is proven on disk and not only in the list.
/// </para>
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class ProfileDeleteAndDuplicateTests : IDisposable
{
    private readonly List<ProfilesPaneViewModel> _panes = [];
    private readonly List<IChannel> _subscribed = [];

    public ProfileDeleteAndDuplicateTests() => Daqifi.Desktop.App.InitializeMobile();

    public void Dispose()
    {
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
        foreach (var pane in _panes) pane.Cleanup();
        foreach (var channel in _subscribed) LoggingManager.Instance.Unsubscribe(channel);
        foreach (var profile in LoggingManager.Instance.SubscribedProfiles.ToList())
        {
            profile.IsProfileActive = false;
            try { LoggingManager.Instance.UnsubscribeProfile(profile); } catch { /* best-effort cleanup */ }
        }
    }

    private ProfilesPaneViewModel Pane(Func<Profile, bool>? writeProfile = null)
    {
        var pane = writeProfile == null ? new ProfilesPaneViewModel() : new ProfilesPaneViewModel(writeProfile);
        _panes.Add(pane);
        return pane;
    }

    /// <summary>A saved profile with one device and two channels, in the file and in the list.</summary>
    private static Profile Saved(string name)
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
                    DeviceName = "Nq1",
                    DevicePartName = "Nq1",
                    DeviceSerialNo = "SN-PROFILE-COPY",
                    MacAddress = "00:11:22:33:44:55",
                    SamplingFrequency = 500,
                    Channels =
                    [
                        new ProfileChannel { Name = "AI0", Type = "Analog", Index = 0, IsChannelActive = true, SerialNo = "SN-PROFILE-COPY" },
                        new ProfileChannel { Name = "AI1", Type = "Analog", Index = 1, IsChannelActive = true, SerialNo = "SN-PROFILE-COPY" },
                    ],
                },
            ],
        };
        Assert.True(LoggingManager.Instance.SubscribeProfile(profile));
        return profile;
    }

    /// <summary>A channel that is on at the board and in the recording, as the Channels pane leaves it.</summary>
    private void TurnedOn(string name)
    {
        var channel = new PaneTestChannel(name, ChannelType.Analog, ChannelDirection.Input, isActive: true);
        LoggingManager.Instance.Subscribe(channel);
        _subscribed.Add(channel);
    }

    /// <summary>
    /// Whether the file holds the profile. Note: the load also REPLACES the list with new objects
    /// read from the file, so <see cref="InList"/> goes by id, not by object.
    /// </summary>
    private static bool OnDisk(Profile profile) =>
        LoggingManager.Instance.LoadProfilesFromXml().Any(p => p.ProfileId == profile.ProfileId);

    private static bool InList(Profile profile) =>
        LoggingManager.Instance.SubscribedProfiles.Any(p => p.ProfileId == profile.ProfileId);

    /// <summary>
    /// The phone scrolls to the top of the editor on this event. The same refusal again, and EDIT on the
    /// profile that is open, change no property, so the event must come each time.
    /// </summary>
    [Fact]
    public async Task Each_edit_and_each_refusal_asks_for_the_top_of_the_editor()
    {
        var profile = Saved("In use");
        var pane = Pane();
        var requests = 0;
        pane.DrawerTopRequested += () => requests++;

        pane.OpenEditDrawerCommand.Execute(profile);
        pane.OpenEditDrawerCommand.Execute(profile);
        Assert.Equal(2, requests);

        await pane.ActivateProfileCommand.ExecuteAsync(profile);
        await pane.ActivateProfileCommand.ExecuteAsync(profile);
        Assert.Equal("No connected devices match this profile.", pane.DrawerError);
        Assert.Equal(4, requests);

        profile.IsProfileActive = true;
        await pane.DeleteProfileCommand.ExecuteAsync(profile);
        await pane.DeleteProfileCommand.ExecuteAsync(profile);
        Assert.Equal("Deactivate 'In use' before you delete it.", pane.DrawerError);
        Assert.Equal(6, requests);
    }

    [Fact]
    public async Task Delete_asks_first_and_cancel_keeps_the_profile()
    {
        var profile = Saved("Keep me");
        var pane = Pane();
        pane.OpenEditDrawerCommand.Execute(profile);

        var deleting = pane.DeleteProfileCommand.ExecuteAsync(profile);

        Assert.True(pane.ConfirmOverlay.IsOpen);
        Assert.Equal("Delete profile 'Keep me'? This can't be undone.", pane.ConfirmOverlay.Message);
        Assert.Equal("DELETE", pane.ConfirmOverlay.AffirmativeLabel);
        Assert.True(pane.ConfirmOverlay.AffirmativeIsDestructive);
        Assert.True(InList(profile));

        pane.ConfirmOverlay.NegativeCommand.Execute(null);
        await deleting;

        Assert.True(InList(profile));
        Assert.True(OnDisk(profile));
        Assert.True(pane.IsDrawerOpen);
        Assert.Same(profile, pane.SelectedProfile);
    }

    [Fact]
    public async Task Delete_confirmed_removes_the_profile_and_closes_the_drawer()
    {
        var profile = Saved("Delete me");
        var pane = Pane();
        pane.OpenEditDrawerCommand.Execute(profile);

        var deleting = pane.DeleteProfileCommand.ExecuteAsync(profile);
        pane.ConfirmOverlay.AffirmativeCommand.Execute(null);
        await deleting;

        Assert.False(InList(profile));
        Assert.False(OnDisk(profile));
        Assert.False(pane.IsDrawerOpen);
        Assert.False(pane.HasDrawerError);
    }

    /// <summary>
    /// The channels that the user turned on by hand are not part of the profile. The delete took them
    /// out of the recording while the board still had them on, so their tiles still showed them as
    /// active and the next recording did not have them.
    /// </summary>
    [Fact]
    public async Task Delete_keeps_the_channels_that_were_turned_on_by_hand()
    {
        TurnedOn("AI0");
        TurnedOn("AI1");
        var turnedOn = LoggingManager.Instance.SubscribedChannels;
        var profile = Saved("Not in use");
        var pane = Pane();
        pane.OpenEditDrawerCommand.Execute(profile);

        var deleting = pane.DeleteProfileCommand.ExecuteAsync(profile);
        pane.ConfirmOverlay.AffirmativeCommand.Execute(null);
        await deleting;

        Assert.False(InList(profile));
        Assert.Equal(turnedOn, LoggingManager.Instance.SubscribedChannels);
    }

    [Fact]
    public async Task Deleting_the_active_profile_is_refused_and_names_it()
    {
        var profile = Saved("Bench rig");
        profile.IsProfileActive = true;
        var pane = Pane();
        pane.OpenEditDrawerCommand.Execute(profile);

        var deleting = pane.DeleteProfileCommand.ExecuteAsync(profile);

        // Asserted before the await: a delete that reached the confirm would wait for an answer.
        Assert.False(pane.ConfirmOverlay.IsOpen);
        await deleting;
        Assert.Equal("Deactivate 'Bench rig' before you delete it.", pane.DrawerError);
        Assert.True(InList(profile));
        Assert.True(OnDisk(profile));
    }

    /// <summary>
    /// #1008: the refusal says to deactivate the profile. Once the user does, the banner must go: it
    /// used to stay above a button that already read ACTIVATE PROFILE.
    /// </summary>
    [Fact]
    public async Task Deactivating_the_profile_clears_the_delete_refusal()
    {
        var profile = Saved("Bench rig");
        profile.IsProfileActive = true;
        var pane = Pane();
        pane.OpenEditDrawerCommand.Execute(profile);
        await pane.DeleteProfileCommand.ExecuteAsync(profile);
        Assert.Equal("Deactivate 'Bench rig' before you delete it.", pane.DrawerError);

        await pane.ActivateProfileCommand.ExecuteAsync(profile);

        Assert.False(profile.IsProfileActive);
        Assert.False(pane.HasDrawerError);
        Assert.True(pane.IsDrawerOpen);
    }

    /// <summary>
    /// A delete clears the subscribed channel list, so it stays refused while ANY profile is active.
    /// The message used to tell the user to deactivate "the profile" — the one open in the drawer,
    /// which was not active at all.
    /// </summary>
    [Fact]
    public async Task Deleting_while_another_profile_is_active_names_the_active_profile()
    {
        var active = Saved("Active one");
        active.IsProfileActive = true;
        var other = Saved("Old one");
        var pane = Pane();
        pane.OpenEditDrawerCommand.Execute(other);

        var deleting = pane.DeleteProfileCommand.ExecuteAsync(other);

        // Asserted before the await: a delete that reached the confirm would wait for an answer.
        Assert.False(pane.ConfirmOverlay.IsOpen);
        await deleting;
        Assert.Equal(
            "Deactivate the active profile 'Active one' before you delete 'Old one'. " +
            "A delete clears the channel list that 'Active one' uses.",
            pane.DrawerError);
        Assert.True(InList(other));
        Assert.True(OnDisk(other));
    }

    /// <summary>The overlay is in-pane only: logging can start from another tab while it is open.</summary>
    [Fact]
    public async Task Logging_started_while_the_delete_confirm_is_open_still_refuses()
    {
        var profile = Saved("Mid-session");
        var pane = Pane();
        pane.OpenEditDrawerCommand.Execute(profile);

        var deleting = pane.DeleteProfileCommand.ExecuteAsync(profile);
        LoggingManager.Instance.Active = true;
        pane.ConfirmOverlay.AffirmativeCommand.Execute(null);
        await deleting;

        Assert.True(InList(profile));
        Assert.True(OnDisk(profile));
        Assert.Equal("Cannot delete a profile while logging is active.", pane.DrawerError);
    }

    [Fact]
    public void Duplicate_names_the_copy_uniquely_selects_it_and_does_not_activate_it()
    {
        var original = Saved("Rig");
        original.IsProfileActive = true;
        var pane = Pane();
        pane.OpenEditDrawerCommand.Execute(original);

        pane.DuplicateProfileCommand.Execute(original);
        var first = pane.SelectedProfile!;
        pane.DuplicateProfileCommand.Execute(original);
        var second = pane.SelectedProfile!;
        pane.DuplicateProfileCommand.Execute(original);
        var third = pane.SelectedProfile!;

        Assert.Equal(["Rig (copy)", "Rig (copy 2)", "Rig (copy 3)"], new[] { first.Name, second.Name, third.Name });
        Assert.True(pane.IsDrawerOpen);
        Assert.False(pane.IsNewProfile);
        Assert.True(original.IsProfileActive);
        Assert.Equal("Rig", pane.ActiveProfileName);
        Assert.All(new[] { first, second, third }, copy =>
        {
            Assert.False(copy.IsProfileActive);
            Assert.NotEqual(original.ProfileId, copy.ProfileId);
            Assert.True(InList(copy));
        });
        // Last: reading the file back replaces the list (see OnDisk).
        Assert.All(new[] { first, second, third }, copy => Assert.True(OnDisk(copy)));
    }

    [Fact]
    public void Editing_the_copy_does_not_change_the_original()
    {
        var original = Saved("Source");
        var pane = Pane();

        pane.DuplicateProfileCommand.Execute(original);
        var copy = pane.SelectedProfile!;

        Assert.Equal(
            original.Devices.SelectMany(d => d.Channels).Select(c => (c.Name, c.Type, c.Index, c.IsChannelActive)),
            copy.Devices.SelectMany(d => d.Channels).Select(c => (c.Name, c.Type, c.Index, c.IsChannelActive)));
        Assert.Equal(500, copy.Devices.Single().SamplingFrequency);

        copy.Devices[0].Channels[0].IsChannelActive = false;
        copy.Devices[0].Channels.RemoveAt(1);
        copy.Devices[0].SamplingFrequency = 10;
        copy.Devices.Add(new ProfileDevice { DeviceName = "Extra", Channels = [] });

        Assert.Single(original.Devices);
        Assert.Equal(500, original.Devices[0].SamplingFrequency);
        Assert.Equal(2, original.Devices[0].Channels.Count);
        Assert.All(original.Devices[0].Channels, c => Assert.True(c.IsChannelActive));
    }

    /// <summary>
    /// The drawer moves to the copy, so an edit open on the original is saved first (#541). When
    /// that save fails, no copy is made and the drawer stays on the original with the reason.
    /// </summary>
    [Fact]
    public void Duplicate_does_not_leave_an_unsaved_edit_behind()
    {
        var original = Saved("Unsaved edit");
        var pane = Pane(_ => false);
        pane.OpenEditDrawerCommand.Execute(original);
        var before = LoggingManager.Instance.SubscribedProfiles.Count;

        pane.DuplicateProfileCommand.Execute(original);

        Assert.Equal(before, LoggingManager.Instance.SubscribedProfiles.Count);
        Assert.Same(original, pane.SelectedProfile);
        Assert.True(pane.HasDrawerError);
    }
}

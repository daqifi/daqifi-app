using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Xml;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Setups;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// Backs the unified Profiles pane. Owns drawer state, profile activation,
/// creation, and deletion without going through DaqifiViewModel.
/// </summary>
public partial class ProfilesPaneViewModel : ObservableObject
{
    #region Private Fields
    private readonly AppLogger _logger = AppLogger.Instance;

    /// <summary>Writes an edited profile to the file; <c>true</c> when it reached disk.</summary>
    private readonly Func<Profile, bool> _writeProfile;

    /// <summary>
    /// The phone shell, which restarts a stream with no recording around an activation (#898), or
    /// null. The desktop has none: its preview sets <see cref="LoggingManager.Active"/>, which
    /// refuses an activation.
    /// </summary>
    private readonly IChannelSelectionHost? _host;
    #endregion

    #region Observable Properties
    /// <summary>True when there is at least one saved profile to display.</summary>
    [ObservableProperty] private bool _hasProfiles;

    /// <summary>True when the edit/new-profile drawer is visible.</summary>
    [ObservableProperty] private bool _isDrawerOpen;

    // The panes with their editor open. Static because each pane makes its own view model, and
    // the app update has to know about any of them (#503 audit).
    private static readonly HashSet<ProfilesPaneViewModel> OpenEditors = [];

    /// <summary>
    /// True while any profile editor is open. Closing it is what saves an edit, so the restart an
    /// app update makes would lose the edit; the update waits for this instead.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    internal static bool IsAnyEditorOpen
    {
        get { lock (OpenEditors) { return OpenEditors.Count > 0; } }
    }

    partial void OnIsDrawerOpenChanged(bool value)
    {
        lock (OpenEditors)
        {
            if (value) OpenEditors.Add(this);
            else OpenEditors.Remove(this);
        }
    }

    /// <summary>True when the drawer is showing the "new profile" form rather than editing an existing profile.</summary>
    [ObservableProperty] private bool _isNewProfile;

    /// <summary>The profile currently being edited in the drawer, if any.</summary>
    [ObservableProperty] private Profile? _selectedProfile;

    // Downstream-only: no upstream counterpart.
    partial void OnSelectedProfileChanged(Profile? value) => UpdateEditFromConnectedDevices();

    /// <summary>Mirrors <see cref="LoggingManager.Active"/> to drive the locked-out UI state.</summary>
    [ObservableProperty] private bool _isLoggingActive;

    /// <summary>User-facing error message surfaced inside the drawer. <see cref="HasDrawerError"/> recomputes from this.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDrawerError))]
    private string _drawerError = string.Empty;

    /// <summary>
    /// One short line in the pane's status area saying why the last activation did nothing.
    /// Empty the rest of the time. <see cref="HasNotice"/> recomputes from this.
    /// </summary>
    /// <remarks>
    /// The drawer is the wrong place for the logging refusal: it cannot be opened while logging
    /// (its edits are locked), so a click on a dimmed tile used to be answered with nothing at all
    /// (#520).
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    private string _notice = string.Empty;

    /// <summary>Name of the currently active profile (null when none is active).</summary>
    [ObservableProperty] private string? _activeProfileName;

    // New-profile form fields (active only when IsNewProfile = true)

    /// <summary>Name bound to the new-profile form.</summary>
    [ObservableProperty] private string _newProfileName = string.Empty;

    private int _newProfileFrequency = AbstractStreamingDevice.DefaultStreamingFrequency;

    /// <summary>
    /// Sampling frequency (Hz) of the new-profile form: its FREQ box, and the slider at the nearest
    /// stop. Held to <see cref="NewProfileMaxFrequency"/>; a number below 1 Hz is refused. When the
    /// user leaves the box, it shows the rate the form keeps, not the number that was typed (issue
    /// #798, <see cref="Daqifi.Avalonia.Views.KeptNumber"/>).
    /// </summary>
    public int NewProfileFrequency
    {
        get => _newProfileFrequency;
        set
        {
            var held = value < 1 ? _newProfileFrequency : Math.Min(value, NewProfileMaxFrequency);
            if (!SetProperty(ref _newProfileFrequency, held))
            {
                OnPropertyChanged();
                return;
            }
            OnPropertyChanged(nameof(NewProfileFrequencySliderPosition));
        }
    }

    private int _newProfileMaxFrequency = ProfileDevice.DefaultMaxSamplingFrequency;

    /// <summary>
    /// The top of the new-profile form's rate range: the lowest maximum of the selected devices
    /// (of all connected devices while none is selected), or
    /// <see cref="ProfileDevice.DefaultMaxSamplingFrequency"/> with no device. See
    /// <see cref="RefreshNewProfileMaxFrequency"/>.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public int NewProfileMaxFrequency
    {
        get => _newProfileMaxFrequency;
        private set
        {
            if (SetProperty(ref _newProfileMaxFrequency, Math.Max(1, value)))
            {
                // The maximum first: a slider coerces a new position to its old maximum.
                OnPropertyChanged(nameof(NewProfileFrequencySliderMaximum));
                OnPropertyChanged(nameof(NewProfileFrequencySliderPosition));
            }
        }
    }

    /// <summary>
    /// The new-profile form's FREQ slider position: the index of a
    /// <see cref="FrequencySliderStops"/> stop up to <see cref="NewProfileMaxFrequency"/>, so 10,
    /// 100 and 1000 Hz are each one step (issue #798). A typed rate between two stops shows at the
    /// nearest stop and is not replaced when the slider writes that position back.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public int NewProfileFrequencySliderPosition
    {
        get => FrequencySliderStops.PositionOf(NewProfileFrequency, FrequencySliderStops.For(NewProfileMaxFrequency));
        set
        {
            if (value == NewProfileFrequencySliderPosition) return;
            NewProfileFrequency = FrequencySliderStops.RateAt(value, FrequencySliderStops.For(NewProfileMaxFrequency));
        }
    }

    /// <summary>The last new-profile slider position: the stop that is <see cref="NewProfileMaxFrequency"/>.</summary>
    // Downstream-only: no upstream counterpart.
    public int NewProfileFrequencySliderMaximum => FrequencySliderStops.For(NewProfileMaxFrequency).Length - 1;
    #endregion

    #region Public Properties
    /// <summary>
    /// Computed flag mirroring <see cref="DrawerError"/> being non-empty.
    /// Raised automatically via <see cref="NotifyPropertyChangedForAttribute"/>
    /// when <see cref="DrawerError"/> changes.
    /// </summary>
    public bool HasDrawerError => !string.IsNullOrEmpty(DrawerError);

    /// <summary>
    /// The answer to a tap is at the top of the drawer: its error, or the profile it shows now. Both
    /// heads scroll there, because the buttons are at the end of the same page. An event, because the
    /// same refusal again, or EDIT on the open profile again, changes no property.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public event Action? DrawerTopRequested;

    /// <summary>
    /// Raised before the drawer's values are read: a save, an activation, or the end of an edit. A rate
    /// box writes its number when it loses the focus, and Escape, a click on the scrim, Back on the phone
    /// and a press from a screen reader do not take the focus from it. The view writes that number now
    /// (<see cref="Daqifi.Avalonia.Views.KeptNumber.Write"/>), or it would be lost.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public event Action? DrawerValuesNeeded;

    /// <summary>True when <see cref="Notice"/> has something to say.</summary>
    // Downstream-only: no upstream counterpart.
    public bool HasNotice => !string.IsNullOrEmpty(Notice);

    /// <summary>What the pane says when a profile is clicked while logging is on.</summary>
    // Downstream-only: no upstream counterpart.
    public const string LoggingActiveNotice = "Stop streaming to change the active profile.";

    /// <summary>
    /// What the pane says when a profile is clicked while the phone shell starts a device off the
    /// UI thread (#887, review of PR #891).
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public const string StreamStartingNotice = "The stream is starting. Stop it to change the active profile.";

    /// <summary>What the pane says when a click on an active profile gave the devices its channels and rate back.</summary>
    // Downstream-only: no upstream counterpart.
    public const string AppliedAgainNotice = "Applied again, because the channels or the rate had changed. Click once more to turn it off.";

    /// <summary>
    /// What the pane says when the phone stream had to stop for a profile change and the device
    /// refused the stop (#898). The profile is not changed: the device still streams its old channels.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public const string StreamDidNotStopNotice = "The active profile did not change, because the stream did not stop.";

    /// <summary>
    /// What the pane says when a profile is turned off and a device that it turned on is no longer
    /// connected. Nothing else is changed in that device's place (PR #678 review).
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public const string ActivatedDeviceGoneNotice =
        "The profile is off. A device that it turned on is not connected now, so the profile did not change any other device.";

    /// <summary>What the drawer says when a matched device has none of the channels the profile switches on for it.</summary>
    // Downstream-only: no upstream counterpart.
    public const string NoChannelsMatchedMessage = "A connected device has none of the channels this profile switches on.";

    /// <summary>
    /// What the drawer says when a profile switches on no channel at all. Activating it would only
    /// switch every channel of its devices off (#1002).
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public const string ProfileHasNoChannelsMessage =
        "This profile switches no channel on, so activating it would only switch channels off. " +
        "Select a channel in it, or delete it and make a new profile with at least one channel.";

    /// <summary>
    /// What the new-profile form says under SAVE PROFILE while a selected device has no selected
    /// channel (#1002): such a profile only switched channels off. A step of
    /// <see cref="SaveNewProfileBlockedReason"/>.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public const string SelectAChannelMessage = "Select at least one channel for each device.";

    /// <summary>
    /// What the drawer says when SAVE CURRENT SETTINGS finds no channel switched on (#1002).
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public const string NothingToCaptureMessage =
        "No channel is on. Switch on at least one channel, then save again.";

    /// <summary>
    /// Why an older profile (saved without input numbers) was refused: it names a channel by a name
    /// that more than one channel of the device has, so it cannot say which input it means.
    /// </summary>
    internal static string AmbiguousChannelMessage(string channelName) =>
        $"More than one channel is named \"{channelName}\", and this profile does not say which one. " +
        "Give the channels different names, or save the profile again from the current settings.";

    /// <summary>
    /// Why a profile was refused when the board it was saved from is not connected and another
    /// board of that model is. The profile does not change the other board (PR #678 review).
    /// </summary>
    internal static string SavedDeviceNotConnectedMessage(ProfileDevice pd)
    {
        var identifier = string.IsNullOrWhiteSpace(pd.DeviceSerialNo)
            ? $"MAC address {pd.MacAddress}"
            : $"serial number {DeviceSerials.ToDisplay(pd.DeviceSerialNo)}";
        // The device by the label the profile list shows (ProfileDevice.DeviceLabel, issue #816), not
        // the raw stored name ("Nq1" or a WiFi host name).
        var hasName = !string.IsNullOrWhiteSpace(pd.FriendlyName)
            || !string.IsNullOrWhiteSpace(pd.DeviceName) || !string.IsNullOrWhiteSpace(pd.DevicePartName);
        var device = hasName ? $"\"{pd.DeviceLabel}\" ({identifier})" : identifier;
        return $"This profile is for the device {device}, which is not connected. " +
               "The profile does not change a different device. Connect that device, or save the profile again from the connected device.";
    }

    /// <summary>
    /// Why a profile was refused when the profiles file holds a <c>&lt;DeviceSerialHex&gt;</c> that
    /// is not a hex serial (<see cref="ProfileDevice.InvalidSerialHex"/>, issue #553 review). The
    /// profile does not change any device: the decimal serial beside it can name the board that the
    /// edit was meant to replace.
    /// </summary>
    internal static string InvalidSerialHexMessage(ProfileDevice pd) =>
        $"This profile cannot tell which device to change. The profiles file gives the serial number \"{pd.InvalidSerialHex}\", " +
        "which is not a serial number in the form the app shows. Write the 16-character serial number into DeviceSerialHex, " +
        "or save the profile again from the connected device.";

    /// <summary>
    /// Why a profile was refused when a board it was saved from has no serial number and no MAC
    /// address, and the profile's devices and the connected devices of that model do not pair one
    /// to one: two connected devices for one saved board, or two saved boards for one device.
    /// </summary>
    internal const string WhichDeviceMessage =
        "This profile cannot tell which connected device to change. The devices it was saved from have no serial number or MAC address. " +
        "A profile like this applies only when it has one device of a model and one device of that model is connected.";

    /// <summary>Live view of the saved profiles backed by <see cref="LoggingManager"/>.</summary>
    public ObservableCollection<Profile> Profiles => LoggingManager.Instance.SubscribedProfiles;

    /// <summary>Devices available to include when building a new profile.</summary>
    public ObservableCollection<NewProfileDeviceItem> NewDeviceItems { get; } = [];

    /// <summary>
    /// Why SAVE PROFILE is disabled, for the line under the button; empty when it is enabled. The
    /// button used to be disabled with no reason near it (#1008). <see cref="CanSaveNewProfile"/>
    /// reads this, so the rule and the reason cannot differ: a new save rule adds its reason here.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public string SaveNewProfileBlockedReason =>
        NewDeviceItems.Count == 0 ? "Connect a device to save a profile."
        : !NewDeviceItems.Any(d => d.IsSelected) ? "Select a device to save this profile."
        : NewDeviceItems.Any(d => d.IsSelected && !d.ChannelItems.Any(c => c.IsSelected)) ? SelectAChannelMessage
        : string.IsNullOrWhiteSpace(NewProfileName) ? "Enter a name to save this profile."
        : string.Empty;

    /// <summary>
    /// Backs the in-pane confirm overlay. Bound by the Profiles confirm overlay via
    /// <c>ConfirmOverlay.IsOpen</c> / <c>ConfirmOverlay.Title</c> / <c>ConfirmOverlay.Message</c> /
    /// <c>ConfirmOverlay.AffirmativeLabel</c> and the affirmative/negative button commands.
    /// </summary>
    public ConfirmOverlayViewModel ConfirmOverlay { get; } = new();

    /// <summary>The one-click setups for applications. Each one that the user applies becomes a profile.</summary>
    // Downstream-only: no upstream counterpart.
    public SetupsViewModel Setups { get; }
    #endregion

    #region Commands
    /// <summary>Opens the drawer to edit the supplied profile.</summary>
    public IRelayCommand<Profile> OpenEditDrawerCommand { get; }

    /// <summary>Opens the drawer in new-profile mode with the device list pre-populated.</summary>
    public IRelayCommand OpenNewDrawerCommand { get; }

    /// <summary>Closes the drawer, persisting edits to the selected profile.</summary>
    public IRelayCommand CloseDrawerCommand { get; }

    /// <summary>Toggles the supplied profile on/off with a user confirmation when switching.</summary>
    public IAsyncRelayCommand<Profile> ActivateProfileCommand { get; }

    /// <summary>
    /// A click on a profile's tile on the desktop, which has no label that says what it does. It
    /// activates the profile, applies it again when the channels or the rate changed since, and
    /// otherwise turns it off.
    /// </summary>
    // Downstream-only: upstream binds the tile to ActivateProfileCommand.
    public IAsyncRelayCommand<Profile> ClickProfileCommand { get; }

    /// <summary>
    /// Asks for confirmation, then deletes the supplied profile. Refused while logging, and while
    /// any profile is active.
    /// </summary>
    public IAsyncRelayCommand<Profile> DeleteProfileCommand { get; }

    /// <summary>
    /// Saves a copy of the supplied profile under a new name and opens the copy in the drawer. The
    /// copy is not activated.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public IRelayCommand<Profile> DuplicateProfileCommand { get; }

    /// <summary>Saves the new-profile form as a new <see cref="Profile"/>.</summary>
    public IRelayCommand SaveNewProfileCommand { get; }

    /// <summary>Snapshots the current device configuration into a new profile.</summary>
    public IRelayCommand SaveCurrentSettingsCommand { get; }
    #endregion

    #region Constructor
    /// <summary>
    /// Applies an active profile again when its board connects again (#829). Once per process, not
    /// per pane: the desktop pane goes away with its tab and the phone makes a new pane each time
    /// its Profiles view opens, but a board can reconnect at any time. A profile can only be active
    /// after a pane activated it, so the hook is in place before it is needed.
    /// </summary>
    static ProfilesPaneViewModel() =>
        ConnectionManager.Instance.PropertyChanged += OnConnectedDevicesChanged;

    /// <summary>
    /// Wires up commands, subscribes to <see cref="LoggingManager"/> and profile
    /// collection events, and seeds the initial <see cref="HasProfiles"/> /
    /// <see cref="ActiveProfileName"/> state.
    /// </summary>
    public ProfilesPaneViewModel() : this(WriteProfileToFile)
    {
    }

    /// <summary>
    /// Creates the phone's pane: <paramref name="host"/> restarts a stream with no recording around
    /// an activation, because the device refuses a channel change while it streams (#898).
    /// </summary>
    public ProfilesPaneViewModel(IChannelSelectionHost host) : this(WriteProfileToFile, host)
    {
    }

    private static bool WriteProfileToFile(Profile profile) => LoggingManager.Instance.UpdateProfileInXml(profile);

    /// <summary>
    /// Test seam: <paramref name="writeProfile"/> stands in for
    /// <see cref="LoggingManager.UpdateProfileInXml"/>, so a test can make an edit's write fail
    /// without breaking the profiles file every other test shares.
    /// </summary>
    internal ProfilesPaneViewModel(Func<Profile, bool> writeProfile, IChannelSelectionHost? host = null)
    {
        _writeProfile = writeProfile;
        _host = host;
        Setups = new SetupsViewModel(SetupLibrary.CreateDefault(), ActivateSetup);
        Setups.Applied += message => Notice = message;
        OpenEditDrawerCommand = new RelayCommand<Profile>(OpenEditDrawer);
        OpenNewDrawerCommand = new RelayCommand(OpenNewDrawer);
        CloseDrawerCommand = new RelayCommand(CloseDrawer);
        ActivateProfileCommand = new AsyncRelayCommand<Profile>(ActivateProfile);
        ClickProfileCommand = new AsyncRelayCommand<Profile>(ClickProfile);
        DeleteProfileCommand = new AsyncRelayCommand<Profile>(DeleteProfile);
        DuplicateProfileCommand = new RelayCommand<Profile>(DuplicateProfile);
        SaveNewProfileCommand = new RelayCommand(SaveNewProfile, CanSaveNewProfile);
        SaveCurrentSettingsCommand = new RelayCommand(SaveCurrentSettings);

        LoggingManager.Instance.PropertyChanged += OnLoggingManagerPropertyChanged;
        ConnectionManager.Instance.PropertyChanged += OnConnectionManagerPropertyChanged;
        IsLoggingActive = LoggingManager.Instance.Active;
        HasProfiles = Profiles.Count > 0;
        foreach (var p in Profiles) p.PropertyChanged += OnProfilePropertyChanged;
        Profiles.CollectionChanged += OnProfilesCollectionChanged;
        RefreshActiveProfileName();
    }
    #endregion

    #region Event Handlers
    private void OnProfilesCollectionChanged(object? sender,
        System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        HasProfiles = Profiles.Count > 0;
        if (e.OldItems != null)
            foreach (Profile p in e.OldItems) p.PropertyChanged -= OnProfilePropertyChanged;
        if (e.NewItems != null)
            foreach (Profile p in e.NewItems) p.PropertyChanged += OnProfilePropertyChanged;
        RefreshActiveProfileName();
    }

    private void OnProfilePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Profile.IsProfileActive))
            RefreshActiveProfileName();
    }

    // Downstream-only: no upstream counterpart.
    private static void OnConnectedDevicesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ConnectionManager.ConnectedDevices)) return;
        try
        {
            ReapplyActiveProfiles();
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, "Could not apply the active profile again to a device that connected.");
        }
    }

    private void OnLoggingManagerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LoggingManager.Active))
        {
            IsLoggingActive = LoggingManager.Instance.Active;
            // The logging refusal stops being true the moment logging stops.
            if (!IsLoggingActive) Notice = string.Empty;
        }
    }

    /// <summary>How the pane reaches the UI thread, which owns the list of the new-profile form.</summary>
    internal UiThread UiThread { get; set; } = UiThread.App;

    /// <summary>
    /// A device connected or disconnected. The device list can change off the UI thread (the
    /// phone registers a device from its connect task), and the form's list is bound to the view.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    private void OnConnectionManagerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConnectionManager.ConnectedDevices))
            UiThread.RunOrPost(() =>
            {
                ReconcileNewDeviceItems();
                UpdateEditFromConnectedDevices();
                if (Setups.IsOpen) Setups.RefreshDevices();
            });
    }

    /// <summary>
    /// Raises each entry of the profile in the edit drawer to the advertised maximum of the
    /// connected board it matches, as the new-profile form offers that board's maximum. Without it
    /// the editor held a profile to 1000 Hz or its saved rate, so a profile captured at 1000 Hz
    /// from a 22000 Hz board kept 1000 when 22000 was typed. The ceiling only rises; a rate above
    /// what a board can run is clamped when the profile is applied. Runs when the drawer gets a
    /// profile (EDIT, DUPLICATE, an activation refusal) and when a board connects.
    /// <para>
    /// An entry also takes the name its own board has now (#1415): the owner can name the board after
    /// the profile was saved, and an older profile holds no name.
    /// </para>
    /// </summary>
    // Downstream-only: no upstream counterpart.
    private void UpdateEditFromConnectedDevices()
    {
        if (SelectedProfile is not { } profile) return;
        foreach (var (entry, device) in MatchProfileToConnected(profile))
        {
            entry.RaiseMaxSamplingFrequency(device.MaxStreamingFrequency);
            if (IsSavedDevice(entry, device)) entry.FriendlyName = device.FriendlyName;
        }
    }

    /// <summary>
    /// Keeps an open new-profile form's device list equal to the connected devices. The phone
    /// keeps the form open across tabs, so a user who follows "Connect a device to save a profile."
    /// comes back to it; the list used to be read only when the form opened, so SAVE stayed
    /// disabled with no device to select (review of #1014). The name, the rate and the selection of
    /// each device that is still connected stay as they are.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    private void ReconcileNewDeviceItems()
    {
        if (!IsDrawerOpen || !IsNewProfile) return;

        ListConnectedDevices();
        RefreshNewProfileMaxFrequency();
        RefreshCanSaveNewProfile();
    }

    /// <summary>
    /// Makes <see cref="NewDeviceItems"/> equal to the connected devices. A device that goes into
    /// an empty list alone is selected: with one board there is nothing to choose (#1267).
    /// </summary>
    // Downstream-only: no upstream counterpart.
    private void ListConnectedDevices()
    {
        var connected = ConnectionManager.Instance.ConnectedDevices.ToList();
        foreach (var gone in NewDeviceItems.Where(item => !connected.Any(d => ReferenceEquals(d, item.Device))).ToList())
        {
            gone.PropertyChanged -= OnNewDeviceItemPropertyChanged;
            NewDeviceItems.Remove(gone);
        }
        var wasEmpty = NewDeviceItems.Count == 0;
        foreach (var device in connected.Where(d => NewDeviceItems.All(item => !ReferenceEquals(item.Device, d))))
        {
            var item = new NewProfileDeviceItem { Device = device };
            item.PropertyChanged += OnNewDeviceItemPropertyChanged;
            NewDeviceItems.Add(item);
        }
        if (wasEmpty && NewDeviceItems is [var only]) only.IsSelected = true;
    }

    partial void OnNewProfileNameChanged(string value) => RefreshCanSaveNewProfile();

    private void OnNewDeviceItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not NewProfileDeviceItem deviceItem ||
            e.PropertyName != nameof(NewProfileDeviceItem.IsSelected))
            return;

        if (deviceItem.IsSelected)
        {
            // By hardware place, not by name, as the Channels pane (#1038).
            foreach (var ch in ChannelOrder.ByHardwarePlace(deviceItem.Device.DataChannels.ToList()))
            {
                var channelItem = new NewProfileChannelItem { Channel = ch };
                channelItem.PropertyChanged += OnNewChannelItemPropertyChanged;
                deviceItem.ChannelItems.Add(channelItem);
            }
        }
        else
        {
            foreach (var channelItem in deviceItem.ChannelItems)
                channelItem.PropertyChanged -= OnNewChannelItemPropertyChanged;
            deviceItem.ChannelItems.Clear();
        }

        RefreshNewProfileMaxFrequency();
        RefreshCanSaveNewProfile();
    }

    /// <summary>A channel check box in the new-profile form changes whether the form can save (#1002).</summary>
    // Downstream-only: no upstream counterpart.
    private void OnNewChannelItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NewProfileChannelItem.IsSelected)) RefreshCanSaveNewProfile();
    }

    /// <summary>
    /// Sets <see cref="NewProfileMaxFrequency"/> to the lowest maximum of the selected devices (all
    /// connected devices while none is selected) and holds the form's rate to it. The saved rate
    /// goes to every selected device, so it must not be above what any of them can run (PR #813
    /// review). A raised maximum does not raise the rate.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    private void RefreshNewProfileMaxFrequency()
    {
        var selected = NewDeviceItems.Where(item => item.IsSelected).ToList();
        var candidates = selected.Count > 0 ? selected : NewDeviceItems.ToList();
        NewProfileMaxFrequency = candidates
            .Select(item => item.Device.MaxStreamingFrequency)
            .DefaultIfEmpty(ProfileDevice.DefaultMaxSamplingFrequency)
            .Min();
        NewProfileFrequency = NewProfileFrequency;
    }
    #endregion

    #region Drawer Lifecycle
    private void OpenEditDrawer(Profile? profile)
    {
        if (profile == null) return;
        if (LoggingManager.Instance.Active)
        {
            _logger.AddBreadcrumb("profile", "Blocked opening profile drawer while logging active");
            return;
        }
        // On mobile the list stays live under the drawer, so EDIT on another profile replaces the
        // one being edited. Save that one first, and keep it open when the write fails (#541).
        if (!ReferenceEquals(profile, SelectedProfile) && SaveOpenEdit() is { } unsaved)
        {
            ShowDrawerError(unsaved);
            return;
        }
        DrawerError = ProfileRecoveryNotice();
        SelectedProfile = profile;
        IsNewProfile = false;
        IsDrawerOpen = true;
        DrawerTopRequested?.Invoke();
    }

    private void OpenNewDrawer()
    {
        if (LoggingManager.Instance.Active)
        {
            _logger.AddBreadcrumb("profile", "Blocked opening new-profile drawer while logging active");
            return;
        }
        if (SaveOpenEdit() is { } unsaved)
        {
            ShowDrawerError(unsaved);
            return;
        }
        DrawerError = ProfileRecoveryNotice();
        SelectedProfile = null;
        IsNewProfile = true;
        NewProfileName = NextDefaultProfileName();

        foreach (var item in NewDeviceItems)
            item.PropertyChanged -= OnNewDeviceItemPropertyChanged;
        NewDeviceItems.Clear();

        ListConnectedDevices();

        // Issue #798: the device default (100 Hz), held to the devices' maximum.
        RefreshNewProfileMaxFrequency();
        NewProfileFrequency = AbstractStreamingDevice.DefaultStreamingFrequency;
        RefreshCanSaveNewProfile();

        IsDrawerOpen = true;
        DrawerTopRequested?.Invoke();
    }

    private void CloseDrawer()
    {
        // A failed write must not close: doing so would discard the user's edit while showing
        // them a pane that says it was applied, which is the silent data loss #184 is about. The
        // drawer stays open with the reason, and the close button retries.
        if (SaveOpenEdit() is { } unsaved)
        {
            ShowDrawerError(unsaved);
            return;
        }

        IsDrawerOpen = false;
        DrawerError = string.Empty;
        SelectedProfile = null;
    }

    /// <summary>
    /// Writes the profile open in the edit drawer to the file. <c>null</c> when there is nothing
    /// to save or the write succeeded; otherwise what the drawer says about why it did not.
    /// </summary>
    /// <remarks>
    /// The drawer binds straight to the <see cref="Profile"/> in memory, so every edit is applied
    /// the moment it is typed, and the list shows it as saved. Every way out of the drawer must
    /// therefore come through here, not only the close button: leaving the pane and opening a
    /// different profile once skipped it, and the edit was gone at the next launch (#541). A blank
    /// name used to count as "nothing to save", which closed the drawer on the edit without a
    /// word; it is refused with the reason now, like a name the file cannot hold (#559).
    /// </remarks>
    // Downstream-only: extracted from CloseDrawer.
    private string? SaveOpenEdit()
    {
        DrawerValuesNeeded?.Invoke();
        if (IsNewProfile || SelectedProfile == null) return null;
        return ProfileNameProblem(SelectedProfile.Name)
               ?? (_writeProfile(SelectedProfile) ? null : ProfileWriteFailureMessage("save your changes to this profile"));
    }
    #endregion

    #region Activation
    private async Task ActivateProfile(Profile? profile)
    {
        if (profile == null) return;
        DrawerValuesNeeded?.Invoke();
        Notice = string.Empty;

        if (RefusedWhileLogging()) return;

        var anyActive = Profiles.FirstOrDefault(p => p.IsProfileActive);

        // Case 1: same tile clicked — toggle off. (If none of its devices remain,
        // DeactivateProfile still flips IsProfileActive so the UI stays consistent.)
        if (anyActive != null && anyActive.ProfileId == profile.ProfileId)
        {
            // As the activate branch below does: the banner may say "Deactivate '...' before you
            // delete it.", which stops being true here (#1008).
            DrawerError = string.Empty;
            ChangeDevices(() => DeactivateProfile(profile));
            return;
        }

        // Case 2 & 3 share this validation: nothing is touched unless it passes.
        var newMatches = MatchProfileToConnected(profile);
        if (RefusedMatches(profile, newMatches)) return;

        // Case 2: a different profile is active — ask the user to switch.
        if (anyActive != null)
        {
            var confirmed = await ConfirmOverlay.ShowAsync(
                "Switch profile?",
                $"'{anyActive.Name}' is currently active. Switch to '{profile.Name}'?",
                affirmativeLabel: "SWITCH");
            if (!confirmed) return;

            // The overlay is in-pane only, so logging can start from another tab, or a device can
            // drop, while it is open. Check again against what is true now (#529 audit).
            if (RefusedWhileLogging()) return;
            newMatches = MatchProfileToConnected(profile);
            if (RefusedMatches(profile, newMatches)) return;
        }

        // Case 2 (post-confirm) and Case 3 (no profile active): activate the new one.
        DrawerError = string.Empty;
        string? notApplied = null;
        ChangeDevices(() =>
        {
            if (anyActive != null) DeactivateProfile(anyActive);
            notApplied = ApplyProfileToDevices(profile, newMatches);
            // Also with a part that the app could not apply: the drawer says that, and the page this.
            Notice = Setups.AlarmsOffNotice(profile.Name, newMatches.Values);
        });
        if (notApplied != null) ShowError(profile, notApplied);
    }

    /// <summary>
    /// Saves and activates the profile of a one-click setup. The page of the setup says what changes, the active profile
    /// included, so there is no second question here.
    /// </summary>
    /// <param name="before">What the setup changes in the app. It runs only when the device can change.</param>
    // Downstream-only: no upstream counterpart.
    private SetupResult ActivateSetup(Profile profile, Action before)
    {
        if (StreamStartInProgress.IsActive) return new(false, StreamStartingNotice);
        if (LoggingManager.Instance.Active) return new(false, "Stop streaming first.");
        if (!LoggingManager.Instance.SubscribeProfile(profile)) return new(false, ProfileWriteFailureMessage("save the profile of this setup"));

        var result = new SetupResult(false, "The profile is saved, but it is not on, because the stream did not stop.");
        // A live view stops for the change and starts again after it, so nobody has to press START.
        var streams = _host is { IsPreviewRunning: true } or { IsPreviewWaitingForInput: true };
        ChangeDevices(() =>
        {
            before();
            foreach (var active in Profiles.Where(p => p.IsProfileActive).ToList()) DeactivateProfile(active);
            result = new(true, ApplyProfileToDevices(profile, MatchProfileToConnected(profile)) ?? string.Empty, streams);
        });
        return result;
    }

    /// <summary>
    /// Applies an active profile again when its devices no longer have its channels and rate.
    /// Turning it off then, as <see cref="ActivateProfile"/> does, switched every channel off, and
    /// the user who wanted the profile's channels back had to click a second time.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    private Task ClickProfile(Profile? profile)
    {
        if (profile is not { IsProfileActive: true } || !DiffersFromActivation(profile)) return ActivateProfile(profile);

        DrawerValuesNeeded?.Invoke();
        Notice = string.Empty;
        if (RefusedWhileLogging()) return Task.CompletedTask;

        var matches = MatchProfileToConnected(profile);
        if (RefusedMatches(profile, matches)) return Task.CompletedTask;

        DrawerError = string.Empty;
        string? notApplied = null;
        ChangeDevices(() =>
        {
            notApplied = ApplyProfileToDevices(profile, matches);
            Notice = AppliedAgainNotice;
        });
        if (notApplied != null) ShowError(profile, notApplied);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Whether a connected device that the activation configured now has other channels on, or
    /// another rate. A device that is away does not count: there is nothing to apply to it.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    private static bool DiffersFromActivation(Profile profile)
    {
        var connected = ConnectionManager.Instance.ConnectedDevices.ToList();
        return profile.ActivatedDevices.Any(a =>
            connected.Any(cd => ReferenceEquals(cd, a.Device))
            && (a.Device.StreamingFrequency != a.RateOnDevice
                || !a.Device.DataChannels.Where(c => c.IsActive).Select(c => (c.TypeString, c.Index)).ToHashSet()
                    .SetEquals(a.Inputs.Select(i => (i.Type, i.Index)))));
    }

    /// <summary>
    /// Runs a change to the devices' channels and rate. During a phone stream with no recording the
    /// shell stops the stream around it and starts it again with the new channels and rate (#898),
    /// as the desktop does for a channel change in a live preview (#859). When the device refuses
    /// the stop, nothing changes and the status line says why.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    private void ChangeDevices(Action change)
    {
        if (_host is not ({ IsPreviewRunning: true } or { IsPreviewWaitingForInput: true }))
        {
            change();
            return;
        }

        var changed = false;
        _host.RestartPreview(() =>
        {
            changed = true;
            change();
        });
        if (!changed) Notice = StreamDidNotStopNotice;
    }

    /// <summary>
    /// Refuse while logging, saying why on the status line. Not by opening the drawer: it cannot
    /// be opened while logging, and opening it here would contradict the gear button. This used
    /// to be a breadcrumb and nothing else, so a click mid-session looked like a broken profile
    /// (#520).
    /// </summary>
    /// <remarks>
    /// Also refused while the phone shell starts a device (<see cref="StreamStartInProgress"/>): the
    /// shell has already chosen the channels and the rate it streams, so a profile that changed them
    /// then would make the stream differ from what the shell shows (review of PR #891). A phone
    /// stream without a recording does not set <see cref="LoggingManager.Active"/>.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    private bool RefusedWhileLogging()
    {
        if (StreamStartInProgress.IsActive)
        {
            _logger.AddBreadcrumb("profile", "Blocked activate while a stream starts");
            Notice = StreamStartingNotice;
            if (IsDrawerOpen) ShowDrawerError(StreamStartingNotice);
            return true;
        }

        if (!LoggingManager.Instance.Active) return false;

        _logger.AddBreadcrumb("profile", "Blocked activate while logging active");
        Notice = LoggingActiveNotice;
        if (IsDrawerOpen) ShowDrawerError(LoggingActiveNotice);
        return true;
    }

    /// <summary>
    /// Refuse, with the reason in the drawer, when the profile cannot find a board it was saved
    /// from (<see cref="UnresolvedDevice"/>), when no device matches, or when a matched device the
    /// profile switches channels on has none of them. That device would be cleared and given
    /// nothing while the tile said ACTIVE. A device saved with every channel off is not refused
    /// when another device of the profile has a channel: clearing it is what the profile asks for.
    /// A profile with no channel at all is refused: it would only switch channels off (#1002).
    /// </summary>
    // Downstream-only: no upstream counterpart.
    private bool RefusedMatches(Profile profile, Dictionary<ProfileDevice, IStreamingDevice> matches)
    {
        if (profile.Devices.FirstOrDefault(pd => pd.InvalidSerialHex != null) is { } unreadable)
        {
            ShowError(profile, InvalidSerialHexMessage(unreadable));
            return true;
        }

        if (UnresolvedDevice(profile, matches) is { } unresolved)
        {
            ShowError(profile, unresolved);
            return true;
        }

        if (matches.Count == 0)
        {
            ShowError(profile, "No connected devices match this profile.");
            return true;
        }

        if (!profile.Devices.Any(NamesChannels))
        {
            ShowError(profile, ProfileHasNoChannelsMessage);
            return true;
        }

        if (matches.Any(m => NamesChannels(m.Key) && ResolveChannels(m.Key, m.Value).Count == 0))
        {
            ShowError(profile, NoChannelsMatchedMessage);
            return true;
        }

        if (matches.Select(m => AmbiguousOlderEntry(m.Key, m.Value)).FirstOrDefault(n => n != null) is { } ambiguous)
        {
            ShowError(profile, AmbiguousChannelMessage(ambiguous));
            return true;
        }

        return false;
    }

    /// <summary>
    /// Two-pass match: first the board each <see cref="ProfileDevice"/> was saved from
    /// (<see cref="IsSavedDevice"/>), then, for an entry that holds no serial number and no MAC
    /// address, a device of the same model (part number) when the two pair one to one. Each
    /// connected device is claimed at most once.
    /// </summary>
    /// <remarks>
    /// Upstream lets every entry fall back to the first unclaimed device of its model. That guess
    /// turned on or cleared a board the user did not choose (PR #678 review): an input number finds
    /// an input on any board of the model, an entry with no channel on clears whatever board it gets,
    /// and default channel names are the same on every board. So an entry that holds a serial number
    /// or a MAC address applies only to that board. An entry with neither has nothing to find its
    /// board by, so it takes a device only when it is the one such entry of its model and that
    /// device is the one device of the model left. <see cref="UnresolvedDevice"/> says why when an
    /// entry gets no device.
    /// </remarks>
    private static Dictionary<ProfileDevice, IStreamingDevice> MatchProfileToConnected(Profile profile)
    {
        // Identity set: match each profile entry to a distinct connected instance. With
        // DaqifiStreamingDevice's value-based GetHashCode, two devices sharing Name/IP/MAC would
        // collide in a default set and one could be double-claimed — ReferenceComparer prevents that.
        var claimed = new HashSet<IStreamingDevice>(ReferenceComparer<IStreamingDevice>.Instance);
        var result = new Dictionary<ProfileDevice, IStreamingDevice>();
        var connected = ConnectionManager.Instance.ConnectedDevices.ToList();

        void Claim(ProfileDevice pd, IStreamingDevice device)
        {
            result[pd] = device;
            claimed.Add(device);
        }

        foreach (var pd in profile.Devices)
        {
            var exact = connected.FirstOrDefault(cd => IsSavedDevice(pd, cd) && !claimed.Contains(cd));
            if (exact != null) Claim(pd, exact);
        }

        var unidentified = profile.Devices
            .Where(pd => !result.ContainsKey(pd) && !HasDeviceIdentity(pd))
            .GroupBy(pd => pd.DevicePartName);
        foreach (var entries in unidentified)
        {
            var candidates = connected
                .Where(cd => cd.DevicePartNumber == entries.Key && !claimed.Contains(cd))
                .ToList();
            if (entries.Count() == 1 && candidates.Count == 1) Claim(entries.Single(), candidates[0]);
        }

        return result;
    }

    /// <summary>
    /// Whether a connected device is the board a profile entry was saved from: the same serial
    /// number or, when the entry holds no serial, the same MAC address.
    /// </summary>
    /// <remarks>
    /// The MAC address is compared by Core's <see cref="Daqifi.Core.Device.DeviceIdentity"/>, the
    /// rule <c>ConnectionManager</c> and <see cref="AbstractChannel.IsSameInput"/> use to tell two
    /// boards with no serial apart, so the separator spelling does not matter. The serial stays on
    /// <see cref="DeviceSerials.SameDevice"/>, which never reads a stored serial as hex (#553).
    /// </remarks>
    // Downstream-only: upstream matches the serial number only.
    private static bool IsSavedDevice(ProfileDevice pd, IStreamingDevice device) =>
        !string.IsNullOrWhiteSpace(pd.DeviceSerialNo)
            ? DeviceSerials.SameDevice(device.DeviceSerialNo, pd.DeviceSerialNo)
            : Daqifi.Core.Device.DeviceIdentity.Create(null, pd.MacAddress)
                .Matches(Daqifi.Core.Device.DeviceIdentity.Create(null, device.MacAddress));

    /// <summary>Whether a profile entry holds a serial number or a MAC address to find its board by.</summary>
    // Downstream-only: no upstream counterpart.
    private static bool HasDeviceIdentity(ProfileDevice pd) =>
        !Daqifi.Core.Device.DeviceIdentity.Create(pd.DeviceSerialNo, pd.MacAddress).IsEmpty;

    /// <summary>
    /// Why activation must stop at a board the profile cannot find, or <see langword="null"/>. It
    /// stops when an entry has no matched device while a device of that entry's model is left over:
    /// the upstream fall back would have guessed that device, which
    /// <see cref="MatchProfileToConnected"/> no longer does. When no device of the model is left
    /// over, the entry's board is only away, and the profile's other devices still apply (#530).
    /// </summary>
    // Downstream-only: no upstream counterpart.
    private static string? UnresolvedDevice(Profile profile, Dictionary<ProfileDevice, IStreamingDevice> matches)
    {
        var leftOver = ConnectionManager.Instance.ConnectedDevices
            .Where(cd => !matches.Values.Any(m => ReferenceEquals(m, cd)))
            .ToList();
        var unresolved = profile.Devices.FirstOrDefault(pd =>
            !matches.ContainsKey(pd) && leftOver.Any(cd => cd.DevicePartNumber == pd.DevicePartName));
        if (unresolved == null) return null;

        return HasDeviceIdentity(unresolved) ? SavedDeviceNotConnectedMessage(unresolved) : WhichDeviceMessage;
    }

    /// <summary>
    /// Apply a profile to its matched devices: clear each device with <see cref="ClearDevice"/>, give
    /// the profile's channels the name, scaling and colour it holds (#999), then set the streaming
    /// frequency, add the channels and subscribe them. Records the devices in
    /// <see cref="Profile.ActivatedDevices"/> and flips <see cref="Profile.IsProfileActive"/> last.
    /// </summary>
    /// <returns>What could not be applied, for the drawer, or <see langword="null"/>.</returns>
    /// <remarks>
    /// Activation clears first because a profile is the device's whole channel set, not an
    /// addition to it (#520). <see cref="AbstractStreamingDevice.AddChannels"/> writes the ADC
    /// enable as one whole mask built only from the channels it is given, so on its own it
    /// switched the board to exactly the profile's analog inputs while every channel the user had
    /// on before stayed active and subscribed in the app.
    /// </remarks>
    private string? ApplyProfileToDevices(Profile profile, Dictionary<ProfileDevice, IStreamingDevice> matches)
    {
        // Resolved before any name changes: an older entry finds its channel by the name.
        var resolved = matches
            .Select(m => (Entry: m.Key, Device: m.Value, Channels: ResolveChannels(m.Key, m.Value)))
            .ToList();

        var applied = resolved
            .Select(r => Apply(r.Device, r.Entry.SamplingFrequency, r.Channels.Select(c => (c.Channel, c.Entry.Settings)).ToList()))
            .ToList();

        profile.ActivatedDevices.Clear();
        profile.ActivatedDevices.AddRange(applied);
        profile.IsProfileActive = true;
        _logger.AddBreadcrumb("profile", $"Profile activated: {profile.Name}");

        return NotAppliedMessage(profile.Name, resolved
            .SelectMany(r => r.Entry.Channels.Where(e => e.IsChannelActive).Select(entry => (
                Entry: entry,
                Label: resolved.Count == 1 ? entry.Name : $"{entry.Name} ({DeviceLabels.For(r.Device)})",
                Channel: (IChannel?)r.Channels.FirstOrDefault(c => ReferenceEquals(c.Entry, entry)).Channel))));
    }

    /// <summary>
    /// What the drawer says when a profile is on but the app could not apply all of it (#999): a
    /// channel that the device does not have, a scale expression that the app refuses, or a colour
    /// that is not a colour. One line for each problem, with its channels. The rest of the profile
    /// is applied. <see langword="null"/> when all of it is.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    private static string? NotAppliedMessage(
        string profileName, IEnumerable<(ProfileChannel Entry, string Label, IChannel? Channel)> channels)
    {
        var all = channels.ToList();
        string[] problems =
        [
            Line("Not on the device", c => c.Channel == null),
            Line("Raw values, bad scale expression",
                c => c.Entry.Settings != null && c.Channel is { ShowsScaleExpressionError: true }),
            Line("Default colour, bad colour in the profile",
                c => c.Channel != null && c.Entry.Settings?.Color is { } color && !global::Avalonia.Media.Color.TryParse(color, out _)),
        ];
        problems = [.. problems.Where(line => line.Length > 0)];
        return problems.Length == 0
            ? null
            : string.Join('\n', [$"'{profileName}' is active, but the app could not apply all of it.", .. problems]);

        string Line(string problem, Func<(ProfileChannel Entry, string Label, IChannel? Channel), bool> hasProblem)
        {
            var labels = all.Where(hasProblem).Select(c => c.Label).ToList();
            return labels.Count == 0 ? string.Empty : $"• {problem}: {string.Join(", ", labels)}";
        }
    }

    /// <summary>
    /// Clear the device, give the channels their settings, set the rate, add and subscribe the
    /// channels, and say what was applied. A channel with no settings keeps those it has. The
    /// settings change while every channel is off, so no value mixes two scalings.
    /// </summary>
    // Downstream-only: extracted from ApplyProfileToDevices so a reconnect can apply one device again.
    private static ActivatedDevice Apply(
        IStreamingDevice device, int rate, List<(IChannel Channel, ChannelUserSettings? Settings)> given)
    {
        var channels = given.Select(g => g.Channel).ToList();
        ClearDevice(device);
        ConnectionManager.Instance.GiveChannelSettings(given);
        device.StreamingFrequency = rate;
        device.AddChannels(channels);
        foreach (var ch in channels) LoggingManager.Instance.Subscribe(ch);
        return new ActivatedDevice(device, rate, device.StreamingFrequency, given.Select(g => (g.Channel.TypeString, g.Channel.Index, g.Settings)).ToList());
    }

    /// <summary>
    /// Apply each active profile again to a board that its activation configured and that has
    /// connected again (<see cref="IsSameBoard"/>): the same rate and the same inputs, by channel
    /// type and input number, and for a board with no serial number their settings (#999). The new device object replaces the old one in
    /// <see cref="Profile.ActivatedDevices"/>. The active flag does not change (#829).
    /// </summary>
    /// <remarks>
    /// A reconnect makes a new device object that starts with no channel on, so without this the
    /// pane said ACTIVE over a board that did not run the profile. A device that is already in
    /// <see cref="Profile.ActivatedDevices"/> is skipped, so a later change of the device list does
    /// not clear it again. A board with no serial number and no MAC address is only ever the same
    /// device object, so it is not found again; the user activates the profile again for it. A
    /// board that no longer has every input the activation turned on is not changed, and the
    /// warning says why.
    /// <para>
    /// On the desktop this runs after <c>ConnectionManager.Connect</c> has put its start rate on
    /// the device (the rate is set before the device is listed), so the profile rate wins.
    /// </para>
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    private static void ReapplyActiveProfiles()
    {
        foreach (var profile in LoggingManager.Instance.SubscribedProfiles.Where(p => p.IsProfileActive).ToList())
        {
            foreach (var device in ConnectionManager.Instance.ConnectedDevices.ToList())
            {
                if (profile.ActivatedDevices.Any(a => ReferenceEquals(a.Device, device))) continue;
                if (profile.ActivatedDevices.FirstOrDefault(a => IsSameBoard(a.Device, device)) is not { } previous) continue;

                // The connect gave a board with a serial number its last settings back, and the user
                // can have changed them since the activation. A board without one has the defaults.
                var remembered = !string.IsNullOrWhiteSpace(device.DeviceSerialNo);
                var channels = previous.Inputs
                    .SelectMany(input => device.DataChannels
                        .Where(c => c.TypeString == input.Type && c.Index == input.Index)
                        .Take(1)
                        .Select(c => (c, remembered ? null : input.Settings)))
                    .ToList();
                if (channels.Count != previous.Inputs.Count)
                {
                    AppLogger.Instance.Warning(
                        $"Profile {profile.Name} was not applied again to {device.DeviceDisplayName}: it does not have every input the profile turned on.");
                    continue;
                }

                var applied = Apply(device, previous.SamplingFrequency, channels);
                profile.ActivatedDevices.RemoveAll(a => IsSameBoard(a.Device, device));
                profile.ActivatedDevices.Add(applied);
                AppLogger.Instance.AddBreadcrumb("profile", $"Profile applied again: {profile.Name} on {device.DeviceDisplayName}");
            }
        }
    }

    /// <summary>
    /// Switch a profile off: clear, with <see cref="ClearDevice"/>, each connected device that its
    /// activation configured (<see cref="IsSameBoard"/>), then flip
    /// <see cref="Profile.IsProfileActive"/>. When a device it configured is no longer connected,
    /// the status line says so, because no other device changes in its place.
    /// </summary>
    /// <remarks>
    /// This used to match the profile to the connected devices again. A board with no serial number
    /// and no MAC address cannot be found that way once a second such board is connected (the
    /// profile went off and left its inputs on), or once it is replaced (the profile went off and
    /// cleared the replacement) (PR #678 review).
    /// </remarks>
    // Downstream-only: split from ApplyProfileToDevices, which upstream also uses to deactivate.
    private void DeactivateProfile(Profile profile)
    {
        var connected = ConnectionManager.Instance.ConnectedDevices.ToList();
        var anyGone = profile.ActivatedDevices.Any(activated => !connected.Any(cd => IsSameBoard(activated.Device, cd)));
        foreach (var device in connected.Where(cd => profile.ActivatedDevices.Any(activated => IsSameBoard(activated.Device, cd))))
        {
            ClearDevice(device);
        }

        profile.ActivatedDevices.Clear();
        profile.IsProfileActive = false;
        if (anyGone) Notice = ActivatedDeviceGoneNotice;
        _logger.AddBreadcrumb("profile", $"Profile deactivated: {profile.Name}");
    }

    /// <summary>
    /// Whether a connected device is a device the profile's activation configured: the same device
    /// object, or the same board connected again, by the rule <c>ConnectionManager</c> uses to tell
    /// boards apart (Core's <see cref="Daqifi.Core.Device.DeviceIdentity"/>). A board with no
    /// serial number and no MAC address is only ever the same device object.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    private static bool IsSameBoard(IStreamingDevice activated, IStreamingDevice device) =>
        ReferenceEquals(activated, device)
        || Daqifi.Core.Device.DeviceIdentity.Create(activated.DeviceSerialNo, activated.MacAddress)
            .Matches(Daqifi.Core.Device.DeviceIdentity.Create(device.DeviceSerialNo, device.MacAddress));

    /// <summary>
    /// Switch every channel on the device off, in the app and on the board. Every subscribed
    /// channel, not just the profile's: one the user switched on outside the profile would
    /// otherwise stay subscribed with nothing behind it (#529 audit).
    /// </summary>
    /// <remarks>
    /// Every channel of the device, not only the active ones: Core 2.0 records a channel as enabled
    /// only when its command goes out, so one whose enable is still parked behind another operation
    /// is subscribed but not yet active (review of PR #706). Unsubscribing a channel that is not
    /// subscribed does nothing.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    internal static void ClearDevice(IStreamingDevice device)
    {
        foreach (var ch in device.DataChannels.ToList())
            LoggingManager.Instance.Unsubscribe(ch);
        device.RemoveAllChannels();
    }

    /// <summary>The connected device's channels that a profile entry switches on, each with its entry.</summary>
    /// <remarks>
    /// An entry that holds the input number it captured resolves by type and input number: the name
    /// is a label, and two channels can share one, so by name a profile that captured only the
    /// second of two channels named Temp turned on the first (PR #678 review). An entry from a file
    /// saved before the number was stored resolves by name and type, as before. Each entry claims a
    /// channel no earlier entry claimed, so two such entries of one name turn on two inputs (#670);
    /// <see cref="AmbiguousOlderEntry"/> refuses the case where a name alone cannot say which.
    /// </remarks>
    // Downstream-only: extracted from ApplyProfileToDevices so activation can check it first.
    private static List<(ProfileChannel Entry, IChannel Channel)> ResolveChannels(ProfileDevice pd, IStreamingDevice device)
    {
        var resolved = new List<(ProfileChannel Entry, IChannel Channel)>();
        foreach (var entry in pd.Channels.Where(c => c.IsChannelActive))
        {
            var channel = device.DataChannels.FirstOrDefault(x =>
                x.TypeString == entry.Type.Trim()
                && (entry.Index is int index ? x.Index == index : x.Name == entry.Name.Trim())
                && resolved.All(r => !ReferenceEquals(r.Channel, x)));
            if (channel != null) resolved.Add((entry, channel));
        }

        return resolved;
    }

    /// <summary>
    /// The name of an older entry (one with no input number) that more channels of the device carry
    /// than the profile has entries for, or <see langword="null"/> when there is none. Such an entry
    /// cannot say which input it means, so activation refuses it rather than turn on the first.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    private static string? AmbiguousOlderEntry(ProfileDevice pd, IStreamingDevice device) =>
        pd.Channels
            .Where(c => c.IsChannelActive && c.Index is null)
            .GroupBy(c => (Name: c.Name.Trim(), Type: c.Type.Trim()))
            .FirstOrDefault(g => device.DataChannels.Count(x => x.Name == g.Key.Name && x.TypeString == g.Key.Type) > g.Count())
            ?.Key.Name;

    /// <summary>Whether a profile entry switches on any channel at all.</summary>
    // Downstream-only: no upstream counterpart.
    private static bool NamesChannels(ProfileDevice pd) => pd.Channels.Any(c => c.IsChannelActive);
    #endregion

    #region Profile CRUD
    private void ShowError(Profile profile, string message)
    {
        SelectedProfile = profile;
        IsNewProfile = false;
        IsDrawerOpen = true;
        ShowDrawerError(message);
    }

    /// <summary>Shows a refusal in the open drawer.</summary>
    // Downstream-only: no upstream counterpart.
    private void ShowDrawerError(string message)
    {
        DrawerError = message;
        DrawerTopRequested?.Invoke();
    }

    private async Task DeleteProfile(Profile? profile)
    {
        if (profile == null) return;
        if (RefusedDelete(profile)) return;

        // A delete cannot be undone, and the button sits under ACTIVATE in the drawer.
        var confirmed = await ConfirmOverlay.ShowAsync(
            "Delete profile",
            $"Delete profile '{profile.Name}'? This can't be undone.",
            affirmativeLabel: "DELETE",
            isDestructive: true);
        if (!confirmed) return;

        // The overlay is in-pane only, so logging can start from another tab while it is open.
        // Check again against what is true now, as activation does (#529 audit).
        if (RefusedDelete(profile)) return;

        // Drop the pending edit before closing rather than writing it back: this profile is being
        // deleted, so persisting it first is work that can only fail for nothing.
        SelectedProfile = null;
        CloseDrawer();

        // The delete also empties the channel list, but the channels that the user turned on by hand
        // stay on at the board. Put them back, or the next recording does not have them.
        var turnedOn = LoggingManager.Instance.SubscribedChannels;
        var deleted = LoggingManager.Instance.UnsubscribeProfile(profile);
        foreach (var channel in turnedOn)
        {
            LoggingManager.Instance.Subscribe(channel);
        }

        if (!deleted)
        {
            ShowError(profile, ProfileWriteFailureMessage("delete this profile"));
        }
    }

    /// <summary>
    /// Refuse a delete while logging or while any profile is active, saying why in the drawer.
    /// </summary>
    /// <remarks>
    /// Any active profile, not only this one: <see cref="LoggingManager.UnsubscribeProfile"/> also
    /// clears the subscribed channel list, which would take the channels of the active profile out
    /// of it. The message used to say "Deactivate the profile" when the active profile was a
    /// different one, so it named neither.
    /// </remarks>
    // Downstream-only: extracted from DeleteProfile so the check can run again after the confirm.
    private bool RefusedDelete(Profile profile)
    {
        if (LoggingManager.Instance.Active)
        {
            ShowDrawerError("Cannot delete a profile while logging is active.");
            return true;
        }

        var active = profile.IsProfileActive ? profile : Profiles.FirstOrDefault(p => p.IsProfileActive);
        if (active == null) return false;

        ShowDrawerError(DeleteWhileActiveMessage(profile, active));
        return true;
    }

    /// <summary>What the drawer says when a delete is refused because a profile is active.</summary>
    internal static string DeleteWhileActiveMessage(Profile profile, Profile active) =>
        ReferenceEquals(profile, active)
            ? $"Deactivate '{profile.Name}' before you delete it."
            : $"Deactivate the active profile '{active.Name}' before you delete '{profile.Name}'. " +
              $"A delete clears the channel list that '{active.Name}' uses.";

    /// <summary>
    /// Save a copy of <paramref name="profile"/> as "&lt;name&gt; (copy)" and open the copy in the
    /// drawer. The copy shares no device or channel object with the original, so an edit to one does
    /// not change the other. It is off: nothing on a device changes.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    private void DuplicateProfile(Profile? profile)
    {
        if (profile == null) return;

        // The drawer shows the copy next, so save an edit open on the original first (#541).
        if (SaveOpenEdit() is { } unsaved)
        {
            ShowDrawerError(unsaved);
            return;
        }

        var copy = new Profile
        {
            Name = CopyName(profile.Name),
            ProfileId = Guid.NewGuid(),
            CreatedOn = DateTime.Now,
            Devices = new ObservableCollection<ProfileDevice>(profile.Devices.Select(pd => new ProfileDevice
            {
                DeviceName = pd.DeviceName,
                DevicePartName = pd.DevicePartName,
                FriendlyName = pd.FriendlyName,
                DeviceSerialNo = pd.DeviceSerialNo,
                InvalidSerialHex = pd.InvalidSerialHex,
                MacAddress = pd.MacAddress,
                SamplingFrequency = pd.SamplingFrequency,
                Channels = pd.Channels.Select(c => new ProfileChannel
                {
                    Name = c.Name,
                    SerialNo = c.SerialNo,
                    Type = c.Type,
                    IsChannelActive = c.IsChannelActive,
                    Index = c.Index,
                    Settings = c.Settings,
                }).ToList(),
            })),
        };

        if (!LoggingManager.Instance.SubscribeProfile(copy))
        {
            ShowDrawerError(ProfileWriteFailureMessage("save the copy of this profile"));
            return;
        }

        DrawerError = string.Empty;
        SelectedProfile = copy;
        IsNewProfile = false;
        IsDrawerOpen = true;
        DrawerTopRequested?.Invoke();
    }

    /// <summary>
    /// "&lt;name&gt; (copy)", or "&lt;name&gt; (copy 2)", "(copy 3)" and so on when a saved profile
    /// already has that name.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    private string CopyName(string name)
    {
        var baseName = $"{name.Trim()} (copy";
        var candidate = baseName + ")";
        for (var n = 2; Profiles.Any(p => string.Equals(p.Name?.Trim(), candidate, StringComparison.OrdinalIgnoreCase)); n++)
            candidate = $"{baseName} {n})";
        return candidate;
    }

    private void SaveNewProfile()
    {
        DrawerValuesNeeded?.Invoke();
        if (!CanSaveNewProfile()) return;
        if (ProfileNameProblem(NewProfileName) is { } nameProblem)
        {
            ShowDrawerError(nameProblem);
            return;
        }

        var now = DateTime.Now;
        var profile = new Profile
        {
            Name = NewProfileName.Trim(),
            ProfileId = Guid.NewGuid(),
            CreatedOn = now,
            Devices = [],
        };

        foreach (var deviceItem in NewDeviceItems.Where(d => d.IsSelected))
        {
            var device = deviceItem.Device;
            var pd = new ProfileDevice
            {
                DeviceName = device.Name,
                DevicePartName = device.DevicePartNumber,
                FriendlyName = device.FriendlyName,
                DeviceSerialNo = device.DeviceSerialNo,
                MacAddress = device.MacAddress,
                SamplingFrequency = NewProfileFrequency,
                Channels = [],
            };

            pd.Channels.AddRange(deviceItem.ChannelItems.Where(c => c.IsSelected).Select(c => Capture(c.Channel)));
            profile.Devices.Add(pd);
        }

        if (!LoggingManager.Instance.SubscribeProfile(profile))
        {
            ShowDrawerError(ProfileWriteFailureMessage("save this profile"));
            return;
        }

        CloseDrawer();
    }

    /// <summary>The profile entry that switches a channel on with the settings it has now (#999).</summary>
    // Downstream-only: extracted from SaveNewProfile and SaveCurrentSettings.
    private static ProfileChannel Capture(IChannel channel) => new()
    {
        Name = channel.Name,
        Type = channel.TypeString,
        Index = channel.Index,
        IsChannelActive = true,
        SerialNo = channel.DeviceSerialNo,
        Settings = ConnectionManager.AllChannelSettingsOf(channel),
    };

    private void SaveCurrentSettings()
    {
        var connected = ConnectionManager.Instance.ConnectedDevices.ToList();
        if (connected.Count == 0)
        {
            ShowDrawerError("No devices connected.");
            return;
        }

        var now = DateTime.Now;
        var name = string.IsNullOrWhiteSpace(NewProfileName)
            ? NextDefaultProfileName()
            : NewProfileName.Trim();
        if (ProfileNameProblem(name) is { } nameProblem)
        {
            ShowDrawerError(nameProblem);
            return;
        }
        // A capture with no channel on saved a profile that only switched channels off (#1002). A
        // device with every channel off is still captured when another device has one on (#530).
        if (!connected.Any(d => d.DataChannels.Any(c => c.IsActive)))
        {
            ShowDrawerError(NothingToCaptureMessage);
            return;
        }

        var profile = new Profile
        {
            Name = name,
            ProfileId = Guid.NewGuid(),
            CreatedOn = now,
            Devices = [],
        };

        foreach (var device in connected)
        {
            if (device.DataChannels.Count == 0) continue;
            var pd = new ProfileDevice
            {
                DeviceName = device.Name,
                DevicePartName = device.DevicePartNumber,
                FriendlyName = device.FriendlyName,
                DeviceSerialNo = device.DeviceSerialNo,
                MacAddress = device.MacAddress,
                SamplingFrequency = device.StreamingFrequency,
                Channels = ChannelOrder.ByHardwarePlace(device.DataChannels.ToList())
                    .Where(c => c.IsActive)
                    .Select(Capture)
                    .ToList(),
            };
            profile.Devices.Add(pd);
        }

        if (!LoggingManager.Instance.SubscribeProfile(profile))
        {
            ShowDrawerError(ProfileWriteFailureMessage("save this profile"));
            return;
        }

        CloseDrawer();
    }

    /// <summary>
    /// What the drawer says when a profile could not be written. The pane used to say nothing at
    /// all: the write failed, the drawer closed, and the profile sat in the list looking saved
    /// until the next launch removed it (#184).
    /// </summary>
    private static string ProfileWriteFailureMessage(string attempt) =>
        $"Could not {attempt} — the profiles file could not be written. " +
        "Check that you have permission to write it and that the storage is not full, then try again.";

    /// <summary>
    /// What the app notification says when the pane closed on an edit it could not write. The
    /// edit is still in memory, so opening the profile shows it and closing the drawer retries.
    /// </summary>
    internal static string UnsavedEditMessage(string profileName) =>
        $"Could not save your changes to the profile '{profileName}' — the profiles file could not be written. " +
        "The changes are kept until the app closes: open the profile and close it to try again.";

    /// <summary>What the drawer says when the name is blank (#559).</summary>
    internal const string ProfileNameBlankMessage =
        "Give the profile a name — a profile with no name cannot be saved.";

    /// <summary>
    /// What the drawer says when the name holds a character XML 1.0 does not permit, which
    /// <c>XDocument.Save</c> refuses (#559). A paste is the usual way one gets into the box.
    /// </summary>
    internal const string ProfileNameCharacterMessage =
        "The name contains a character that cannot be saved, for example a control character from a paste. " +
        "Remove it, then try again.";

    /// <summary>
    /// What the app notification says when the pane closed on an edit whose name was refused. The
    /// name is not repeated: it is blank, or it holds the character that is the problem.
    /// </summary>
    internal static string UnsavedNameMessage(string reason) =>
        $"Could not save your changes to a profile. {reason} " +
        "The changes are kept until the app closes: open the profile, correct the name and close it.";

    /// <summary>
    /// <c>null</c> when <paramref name="name"/> can be written to the profiles file; otherwise
    /// what the drawer says about it.
    /// </summary>
    /// <remarks>
    /// Refuse, not repair. A blank name has nothing to repair it from, and deleting a character
    /// would change the name under the user's cursor in a box bound straight to the profile. So
    /// both cases keep the drawer open with the reason, and the user decides the name.
    /// <c>XmlConvert.VerifyXmlChars</c> reads surrogate pairs as one character, so an emoji passes;
    /// a check per <c>char</c> with <c>IsXmlChar</c> would refuse it.
    /// </remarks>
    // Downstream-only: upstream closed the drawer without saving on a blank name, and let the
    // XML writer throw on the rest.
    private static string? ProfileNameProblem(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return ProfileNameBlankMessage;
        try
        {
            XmlConvert.VerifyXmlChars(name);
            return null;
        }
        catch (XmlException)
        {
            return ProfileNameCharacterMessage;
        }
    }

    /// <summary>
    /// The one-shot notice about a damaged profiles file, shown the first time the drawer opens
    /// after one was moved aside; empty the rest of the time, which is every other open.
    /// </summary>
    private static string ProfileRecoveryNotice() =>
        LoggingManager.Instance.TakeProfileRecoveryNotice() ?? string.Empty;
    #endregion

    #region Helpers
    /// <summary>
    /// The name a new profile gets when the user does not type one: "Profile N", with the lowest N
    /// that no profile has. The old default, "DAQiFi Profile" and the date and time, did not fit a
    /// phone row, and the row already shows the date on the line below (#1034).
    /// </summary>
    internal string NextDefaultProfileName()
    {
        var taken = Profiles.Select(p => p.Name?.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var number = 1;
        while (taken.Contains($"Profile {number}")) number++;
        return $"Profile {number}";
    }

    private void RefreshActiveProfileName() =>
        ActiveProfileName = Profiles.FirstOrDefault(p => p.IsProfileActive)?.Name;

    // The rate needs no reason: NewProfileFrequency holds itself to 1 Hz or more.
    private bool CanSaveNewProfile() =>
        SaveNewProfileBlockedReason.Length == 0 &&
        NewProfileFrequency > 0;

    /// <summary>Tells SAVE PROFILE and the line under it that the form changed.</summary>
    // Downstream-only: no upstream counterpart.
    private void RefreshCanSaveNewProfile()
    {
        OnPropertyChanged(nameof(SaveNewProfileBlockedReason));
        SaveNewProfileCommand.NotifyCanExecuteChanged();
    }
    #endregion

    #region Cleanup
    /// <summary>
    /// Saves an edit left open in the drawer, detaches every event handler the view model
    /// subscribed to and releases any pending confirm-dialog awaiter. Call when the hosting view
    /// unloads.
    /// </summary>
    /// <returns>
    /// A sentence for an app notification when the open edit could not be saved, naming the
    /// profile; <c>null</c> otherwise. The drawer is going away, so it cannot keep the edit open
    /// and say why, as <see cref="CloseDrawer"/> does; the caller must show it somewhere that
    /// stays.
    /// </returns>
    public string? Cleanup()
    {
        // On desktop the pane is a tab's content, so a different tab detaches it with the drawer
        // still open. That used to drop the edit without a word (#541).
        // A refused name is not repeated in the notification (#559): it is blank, or it holds the
        // character that is the problem.
        var unsaved = SaveOpenEdit() is not { } reason ? null
            : ProfileNameProblem(SelectedProfile!.Name) is null ? UnsavedEditMessage(SelectedProfile.Name)
            : UnsavedNameMessage(reason);
        if (unsaved != null) _logger.Warning(unsaved);

        LoggingManager.Instance.PropertyChanged -= OnLoggingManagerPropertyChanged;
        ConnectionManager.Instance.PropertyChanged -= OnConnectionManagerPropertyChanged;
        Profiles.CollectionChanged -= OnProfilesCollectionChanged;
        foreach (var p in Profiles) p.PropertyChanged -= OnProfilePropertyChanged;
        foreach (var item in NewDeviceItems)
            item.PropertyChanged -= OnNewDeviceItemPropertyChanged;
        // Release any awaiter on an unresolved confirm dialog.
        ConfirmOverlay.Cancel();
        // A pane that goes away with its editor open must not hold app updates forever.
        lock (OpenEditors) { OpenEditors.Remove(this); }
        return unsaved;
    }
    #endregion
}

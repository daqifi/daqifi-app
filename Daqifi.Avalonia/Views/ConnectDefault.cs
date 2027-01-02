using System.ComponentModel;
using Daqifi.Demo;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Views;

/// <summary>
/// The phone's connect default (#838): the channels a connect turns on, through their own active
/// state, so a fresh connect plus one tap on Start streams. Core can hold that change behind the
/// connect's own status read (about 1 s on the bench Nq1), so a Start tapped before the channels are
/// on waits here, and runs when they are.
/// </summary>
/// <remarks>Call it on the UI thread, where the device also announces a channel change.</remarks>
/// <param name="startStream">Starts the stream of a device, for a Start that waited. True for a preview, which records nothing.</param>
internal sealed class ConnectDefault(
    Func<TimeProvider> clock,
    Action<Action> postToUiThread,
    Action<IStreamingDevice, bool> startStream)
{
    /// <summary>How long a Start waits before it streams whatever is active.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(5);

    /// <summary>The change that is still on its way, or <c>null</c>.</summary>
    private Landing? _landing;

    private sealed class Landing(IStreamingDevice device, List<IChannel> channels, long requestedAt)
    {
        public IStreamingDevice Device => device;
        public List<IChannel> Channels => channels;
        public HashSet<(ChannelType Type, int Index)> Keys { get; } = [.. channels.Select(c => (c.Type, c.Index))];
        public long RequestedAt => requestedAt;
        public bool StartIsQueued { get; set; }
        public bool StartIsPreview { get; set; }

        /// <summary>
        /// Fires once at the end of <see cref="Window"/>, so a queued Start still runs when the
        /// device holds or refuses the change and announces nothing more.
        /// </summary>
        public ITimer? Deadline { get; set; }
    }

    /// <summary>The channels (type and number) that were asked for and are not on yet.</summary>
    public IReadOnlyCollection<(ChannelType Type, int Index)> Pending => _landing?.Keys ?? [];

    /// <summary>The same for one device: another one that is connected has nothing on its way.</summary>
    public IReadOnlyCollection<(ChannelType Type, int Index)> PendingOf(IStreamingDevice device) =>
        ReferenceEquals(_landing?.Device, device) ? Pending : [];

    /// <summary>
    /// Turns on every input in <paramref name="analog"/> (the first ones of the demo board), or the set the board had when it was last
    /// used (#1200), as on the desktop (#878).
    /// </summary>
    /// <remarks>
    /// An active profile that applied when the device was listed wins: its channels stay as they
    /// are. A set the device reported as already enabled is not adopted. The connect cleared it
    /// (<see cref="AbstractStreamingDevice.AdoptDeviceChannelSet"/>, #165), because the app owns
    /// the active set, and this default is the app's set. A remembered set comes back as it was,
    /// also when it is empty in this run; a channel the board no longer has is skipped.
    /// </remarks>
    public void Apply(IStreamingDevice device, IReadOnlyList<IChannel> analog, ChannelSetMemory channelSets)
    {
        Cancel();
        if (AnActiveProfileConfigured(device))
        {
            AppLogger.Instance.AddBreadcrumb("profile", "Connect default skipped — an active profile configured the device");
            return;
        }

        var wanted = device is DemoDevice ? analog.Take(DemoBoard.FirstInputs).ToList() : analog;
        if (channelSets.Recall(device.DeviceSerialNo) is { } remembered)
        {
            wanted = device.DataChannels.ToList().Where(c => remembered.Contains((c.Type, c.Index))).ToList();
            if (channelSets.IsFromEarlierRun(device.DeviceSerialNo)) { channelSets.Restored.Add(device, wanted); }
            AppLogger.Instance.AddBreadcrumb(
                "device", $"Connect default: {wanted.Count} channel(s) of {PrivateDetails.InMessage(device.ShortLabel)} again, the set it had when it was last used");
        }

        var inactive = wanted.Where(c => !c.IsActive).ToList();
        if (inactive.Count == 0) { return; }
        try { device.AddChannels(inactive); }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, "Could not turn on the analog inputs at connect.");
            return;
        }

        var held = inactive.Where(c => CanWaitFor(c) && !c.IsActive).ToList();
        if (held.Count == 0) { return; }
        var landing = _landing = new Landing(device, held, clock().GetTimestamp());
        foreach (var channel in held.OfType<INotifyPropertyChanged>()) { channel.PropertyChanged += OnChannelChanged; }
        landing.Deadline = clock().CreateTimer(
            _ => postToUiThread(() => EndWait(landing)), null, Window, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Makes a Start wait for the channels that are not on yet. Returns <c>false</c> when there is
    /// nothing to wait for: they are on, or the window is over. The caller then starts at once.
    /// </summary>
    /// <param name="preview">The start must not record, whatever the Record switch says when it runs. The last call counts.</param>
    public bool TryQueueStart(bool preview = false)
    {
        if (_landing is not { } landing) { return false; }
        if (IsOver(landing))
        {
            Cancel();
            return false;
        }
        landing.StartIsQueued = true;
        landing.StartIsPreview = preview;
        return true;
    }

    /// <summary>
    /// Stops the wait and drops a queued Start, also one that is already posted: a new connect, a disconnect, or a set the user
    /// changed by hand. The channels stay as they are.
    /// </summary>
    public void Cancel()
    {
        if (_landing is not { } landing) { return; }
        _landing = null;
        foreach (var channel in landing.Channels.OfType<INotifyPropertyChanged>()) { channel.PropertyChanged -= OnChannelChanged; }
        landing.Deadline?.Dispose();
    }

    private void OnChannelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IChannel.IsActive) && _landing is { } landing && IsOver(landing))
        {
            postToUiThread(() => EndWait(landing));
        }
    }

    /// <summary>
    /// Ends the wait, and runs a queued Start with whatever is active, which can be nothing when the window ended. It is
    /// posted, so a cancel, a newer connect or a tap can come first, and then it does nothing.
    /// </summary>
    private void EndWait(Landing landing)
    {
        if (!ReferenceEquals(landing, _landing)) { return; }
        Cancel();
        if (landing.StartIsQueued) { startStream(landing.Device, landing.StartIsPreview); }
    }

    /// <summary>Whether every channel is on, or the window ended and the timer is late.</summary>
    private bool IsOver(Landing landing)
    {
        // The device's current channels, not the ones that were asked for: it can replace the
        // instances. A channel that is not in the list does not count as on.
        var channels = landing.Device.DataChannels;
        return landing.Keys.All(key => channels.Exists(c => c.IsActive && CanWaitFor(c) && (c.Type, c.Index) == key))
            || clock().GetElapsedTime(landing.RequestedAt) >= Window;
    }

    /// <summary>Any channel but an analog output, which shares its type and number with an analog input.</summary>
    private static bool CanWaitFor(IChannel channel) => !(channel.Type == ChannelType.Analog && channel.IsOutput);

    /// <summary>Whether an active profile turned on this device's channels when it was listed (#829).</summary>
    /// <remarks>
    /// With no app services there is no profile store, so no profile can be active. That is checked
    /// first because reading <c>LoggingManager.Instance</c> then would fail and its lazy singleton
    /// would keep the failure for the rest of the process. A lookup that fails for another reason
    /// keeps the device's set: a profile that could not be read must not be overwritten by the default.
    /// </remarks>
    private static bool AnActiveProfileConfigured(IStreamingDevice device)
    {
        if (Daqifi.Desktop.App.ServiceProvider is null) { return false; }
        try
        {
            return Daqifi.Desktop.Logger.LoggingManager.Instance.SubscribedProfiles.Any(profile =>
                profile.IsProfileActive && profile.ActivatedDevices.Any(a => ReferenceEquals(a.Device, device)));
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, "Could not read the active profiles at connect; the channels are left as they are.");
            return true;
        }
    }
}

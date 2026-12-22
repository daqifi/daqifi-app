using System.ComponentModel;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Views;

/// <summary>
/// The channels the phone turns on at a connect (#838), and the Start that waits for them.
/// </summary>
internal sealed class ConnectDefault(
    Func<TimeProvider> clock,
    Action<Action> postToUiThread,
    Action<AbstractStreamingDevice> startStream)
{
    /// <summary>
    /// How long Start waits for the connect default to land before it streams whatever is active.
    /// Core holds a change behind the connect's own status read; on the bench Nq1 that took about
    /// 1 s.
    /// </summary>
    internal static readonly TimeSpan Window = TimeSpan.FromSeconds(5);

    /// <summary>The channels (type and number) the connect default turned on that the device has not recorded yet.</summary>
    private readonly HashSet<(ChannelType Type, int Index)> _pending = [];

    /// <summary>
    /// The channels of the connect default that have no box in the picker (a restored digital
    /// input, #1200). Their own change tells a queued Start that they landed.
    /// </summary>
    private readonly List<IChannel> _watched = [];
    private long _requestedAt;
    private bool _startWhenLanded;
    private AbstractStreamingDevice? _device;

    /// <summary>The channels (type and number) that the device has not turned on yet.</summary>
    public IReadOnlyCollection<(ChannelType Type, int Index)> Pending => _pending;

    /// <summary>Makes <see cref="StartIfLanded"/>, or the end of the window, start the stream.</summary>
    public void StartWhenLanded() => _startWhenLanded = true;

    /// <summary>
    /// Fires once when <see cref="Window"/> ends, so a Start queued behind a default
    /// that never lands (the board holds or refuses it, and announces nothing more) still runs.
    /// </summary>
    private ITimer? _deadline;

    /// <summary>Which connect default a deadline belongs to; a newer one, or a cancel, makes an older deadline do nothing.</summary>
    private int _generation;

    /// <summary>Stops waiting for the connect default: a new connect, a disconnect, or a pick by hand.</summary>
    public void Cancel()
    {
        _generation++;
        _pending.Clear();
        foreach (var channel in _watched)
        {
            if (channel is INotifyPropertyChanged source) { source.PropertyChanged -= OnChannelChanged; }
        }
        _watched.Clear();
        _startWhenLanded = false;
        _deadline?.Dispose();
        _deadline = null;
    }

    /// <summary>
    /// The phone's connect default (#838): every analog input on, through the channels' own active
    /// state, so the Channels tab reads 16 / 16 ACTIVE, the picker shows every box checked, and a
    /// fresh connect plus one tap on Start streams. A board that already left once in this run gets
    /// the set it had then instead (#1200), as on the desktop (#878).
    /// </summary>
    /// <remarks>
    /// An active profile that applied when the device was listed wins: its channels stay as they
    /// are. A set the device reported as already enabled is not adopted. The connect cleared it
    /// (<see cref="AbstractStreamingDevice.AdoptDeviceChannelSet"/>, #165), because the app owns
    /// the active set, and this default is the app's set. A remembered set comes back as it was,
    /// also when it is empty; an input the board no longer has is skipped.
    /// </remarks>
    public void Apply(AbstractStreamingDevice device, List<IChannel> analog, ChannelSetMemory channelSets)
    {
        Cancel();
        _device = device;
        if (AnActiveProfileConfigured(device))
        {
            AppLogger.Instance.AddBreadcrumb("profile", "Connect default skipped — an active profile configured the device");
            return;
        }

        var wanted = analog;
        if (channelSets.Recall(device.DeviceSerialNo) is { } remembered)
        {
            wanted = device.DataChannels.ToList().Where(c => remembered.Contains((c.Type, c.Index))).ToList();
            AppLogger.Instance.AddBreadcrumb(
                "device", $"Connect default: {wanted.Count} channel(s) of {device.ShortLabel} again, the set it had when it left");
        }

        var inactive = wanted.Where(c => !c.IsActive).ToList();
        if (inactive.Count == 0) { return; }
        try { device.AddChannels(inactive); }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, "Could not turn on the analog inputs at connect.");
            return;
        }

        // Core may hold the enable behind another operation and record it later (see
        // AbstractStreamingDevice.SetChannelsEnabled). Until it lands, Start waits for it.
        foreach (var channel in inactive.Where(c => CanWaitFor(c) && !c.IsActive))
        {
            _pending.Add((channel.Type, channel.Index));
            if (channel.Type != ChannelType.Analog && channel is INotifyPropertyChanged source)
            {
                source.PropertyChanged += OnChannelChanged;
                _watched.Add(channel);
            }
        }
        if (_pending.Count == 0) { return; }
        _requestedAt = clock().GetTimestamp();
        var generation = _generation;
        _deadline = clock().CreateTimer(
            _ => postToUiThread(() => OnDeadline(generation, device)),
            null, Window, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// The window for the connect default has ended. A Start that is still waiting runs now, with
    /// whatever is active: the inputs that did land, or none, and then it says so.
    /// </summary>
    private void OnDeadline(int generation, AbstractStreamingDevice device)
    {
        if (generation != _generation) { return; }
        var startWasWaiting = _startWhenLanded;
        Cancel();
        if (startWasWaiting) { startStream(device); }
    }

    /// <summary>Whether an active profile turned on this device's channels when it was listed (#829).</summary>
    /// <remarks>
    /// With no app services there is no profile store, so no profile can be active. That is checked
    /// first because reading <c>LoggingManager.Instance</c> then would fail and its lazy singleton
    /// would keep the failure for the rest of the process (review of PR #841). A lookup that fails
    /// for another reason keeps the device's set: a profile that could not be read must not be
    /// overwritten by the default.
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

    /// <summary>
    /// Whether the connect default is still on its way to the device. Ends when every input it
    /// turned on is active, when the user changes the picker, or after <see cref="Window"/>.
    /// </summary>
    public bool StillLanding(AbstractStreamingDevice device)
    {
        if (_pending.Count == 0) { return false; }
        var landed = device.DataChannels.ToList()
            .Where(c => CanWaitFor(c) && _pending.Contains((c.Type, c.Index)))
            .All(c => c.IsActive);
        if (landed || clock().GetElapsedTime(_requestedAt) >= Window)
        {
            Cancel();
            return false;
        }
        return true;
    }

    /// <summary>
    /// Whether the connect default can wait for <paramref name="channel"/>: any channel but an
    /// analog output, which shares its type and number with an analog input.
    /// </summary>
    private static bool CanWaitFor(IChannel channel) => !(channel.Type == ChannelType.Analog && channel.IsOutput);

    /// <summary>A restored channel with no box in the picker changed: a queued Start may run now (#1200).</summary>
    private void OnChannelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IChannel.IsActive)) { StartIfLanded(); }
    }

    /// <summary>Runs the Start that was queued behind the connect default, once every channel of it is on.</summary>
    public void StartIfLanded()
    {
        if (!_startWhenLanded) { return; }
        var device = _device;
        if (device == null || StillLanding(device)) { return; }
        _startWhenLanded = false;
        postToUiThread(() => startStream(device));
    }
}

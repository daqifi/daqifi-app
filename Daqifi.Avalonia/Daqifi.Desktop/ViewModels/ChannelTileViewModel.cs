using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Brush = Avalonia.Media.IBrush;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// View-model for a single channel tile. All type-specific presentation
/// (stripe, label) is computed from the channel's current state so a
/// bidirectional channel flipping direction updates its tile in place.
/// </summary>
public sealed class ChannelTileViewModel : ObservableObject, IDisposable
{
    private readonly ChannelsPaneViewModel? _parent;
    private readonly INotifyPropertyChanged? _channelNotifier;

    /// <summary>The underlying domain channel this tile represents.</summary>
    public IChannel Channel { get; }

    /// <summary>Display name of the channel.</summary>
    public string Name => Channel.Name;

    /// <summary>Human-readable type label ("ANALOG IN", "DIGITAL IN", "DIGITAL OUT").</summary>
    public string TypeLabel => Channel.IsAnalog
        ? "ANALOG IN"
        : IsDigitalOutput ? "DIGITAL OUT" : "DIGITAL IN";

    /// <summary>
    /// The physical channel: the name the device gives the pin ("AI5", "DIO3"), from Core's
    /// <see cref="IChannel.PhysicalName"/>. It is the channel's name until the user renames it.
    /// </summary>
    // Downstream-only (issue #779): upstream shows only the name, so a renamed tile loses its pin.
    public string PhysicalLabel => Channel.PhysicalName;

    /// <summary>Whether the user gave the channel a name other than its physical label.</summary>
    // Downstream-only (issue #779).
    public bool HasCustomName => !string.Equals(Name, PhysicalLabel, StringComparison.Ordinal);

    /// <summary>
    /// The tile's footer: the type label, after the physical label when the name no longer
    /// shows it ("AI5 · ANALOG IN").
    /// </summary>
    // Downstream-only (issue #779).
    public string FooterLabel => HasCustomName ? $"{PhysicalLabel} · {TypeLabel}" : TypeLabel;

    /// <summary>
    /// The tile's accessible name, as a screen reader says it: the name, the physical label when
    /// the name no longer shows it, the type, the device name when the tile shows one (two boards
    /// both have an AI0), and the state. "Light sensor, AI5, analog input, active";
    /// "AI0, analog input, Nyquist 1, inactive".
    /// </summary>
    // Downstream-only (issue #803): upstream names the tile by its channel name only.
    public string AutomationName
    {
        get
        {
            var parts = new List<string> { Name };
            if (HasCustomName) parts.Add(PhysicalLabel);
            parts.Add(Channel.IsAnalog ? "analog input" : IsDigitalOutput ? "digital output" : "digital input");
            if (ShowDeviceLabel) parts.Add(DeviceName);
            parts.Add(IsActive ? "active" : "inactive");
            return string.Join(", ", parts);
        }
    }

    /// <summary>
    /// What a screen reader says for the gear button of the tile: "AI0 settings", with the device when the tile
    /// shows one. The button has only a picture, and a list has many of them.
    /// </summary>
    public string SettingsName => ShowDeviceLabel ? $"{Name} settings, {DeviceName}" : $"{Name} settings";

    /// <summary>The tile's tooltip: the names in full, because a narrow tile cuts them.</summary>
    // Downstream-only (issues #779, #1429).
    public string ToolTipText => ShowDeviceLabel ? $"{Name}\n{DeviceName}" : Name;

    /// <summary>
    /// Whether the channel is currently streaming samples. A tap that the pane keeps for the end of
    /// a phone preview start shows here at once (#1168).
    /// </summary>
    public bool IsActive => _parent?.QueuedActive(Channel) ?? Channel.IsActive;

    /// <summary>Whether PWM output is currently enabled on this channel.</summary>
    public bool IsPwmActive => Channel.IsDigital && Channel.IsPwmEnabled;

    /// <summary>
    /// Whether this tile shelves as a digital output: a digital channel in output
    /// direction, or one with PWM enabled — a PWM channel drives its pin regardless
    /// of the stored direction (issue #664).
    /// </summary>
    public bool IsDigitalOutput =>
        Channel.IsDigital && (Channel.Direction == ChannelDirection.Output || IsPwmActive);

    /// <summary>
    /// Whether the tile renders its quick drive toggle. Hidden while PWM runs —
    /// the hardware ignores digital state writes on a PWM-active channel. Hidden also while nobody
    /// knows the level: a switch can only show on or off. The settings of the pin then ask for a level.
    /// </summary>
    public bool ShowDriveToggle => IsDigitalOutput && !IsPwmActive && !Channel.IsLevelUnknown;

    /// <summary>
    /// Whether the tile should render its value line. Input tiles show live
    /// values only while streaming; output tiles always show the commanded
    /// state, because the pin is driven regardless of streaming activation.
    /// </summary>
    public bool ShowValue => IsActive || IsDigitalOutput;

    /// <summary>Type-coded stripe color — analog, digital in, or digital out.</summary>
    public Brush StripeBrush => Channel.IsAnalog
        ? AnalogAccent
        : IsDigitalOutput ? DigitalOutAccent : DigitalInAccent;

    /// <summary>
    /// Formatted value line: the commanded duty for PWM-active channels (issue #664),
    /// the last commanded state for digital outputs (issue #663), the live streamed
    /// value for inputs, or null when hidden.
    /// </summary>
    public string? Value
    {
        get
        {
            if (IsPwmActive) return $"PWM {Channel.PwmDutyCyclePercent}%";
            if (IsDigitalOutput) return Channel.IsLevelUnknown ? "UNKNOWN" : Channel.IsDigitalOn ? "HIGH" : "LOW";
            return IsActive ? ChannelValueFormatter.Format(Channel) : null;
        }
    }

    /// <summary>
    /// Name of the device this channel belongs to. Only surfaced on the tile
    /// when the pane is showing more than one connected device.
    /// </summary>
    public string DeviceName => DeviceParts.Text;

    /// <summary><see cref="DeviceName"/> in its two pieces, which the tile shows.</summary>
    public DeviceLabel DeviceParts { get; }

    /// <summary>
    /// Whether the tile should render its device label. True only when the
    /// parent pane has more than one connected device, so single-device
    /// sessions stay uncluttered.
    /// </summary>
    public bool ShowDeviceLabel { get; }

    /// <summary>
    /// Creates a tile bound to the given channel and parent pane. A null
    /// parent (unit tests only) skips the shared value-refresh subscription.
    /// </summary>
    public ChannelTileViewModel(
        IChannel channel,
        ChannelsPaneViewModel? parent,
        DeviceLabel deviceName,
        bool showDeviceLabel)
    {
        Channel = channel;
        _parent = parent;
        DeviceParts = deviceName;
        ShowDeviceLabel = showDeviceLabel;

        _channelNotifier = channel as INotifyPropertyChanged;
        if (_channelNotifier != null)
        {
            _channelNotifier.PropertyChanged += OnChannelPropertyChanged;
        }
        if (_parent != null)
        {
            _parent.ValueRefresh += OnValueRefresh;
        }
    }

    private void OnChannelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // ActiveSample changes on the streaming thread and raises no PropertyChanged (#620); the
        // value is read on the UI-thread ValueRefresh tick instead. Only react here to properties
        // set from the UI thread.
        if (e.PropertyName == nameof(IChannel.IsActive))
        {
            NotifyActiveChanged();

            // Core 2.0 can record a switch after the click returns (a command parked behind
            // another operation), so the pane's counts follow the channel, not the click.
            _parent?.RequestCountsRefresh();
        }
        else if (e.PropertyName == nameof(IChannel.Name))
        {
            OnPropertyChanged(nameof(Name));
            OnPropertyChanged(nameof(ToolTipText));
            OnPropertyChanged(nameof(HasCustomName));
            OnPropertyChanged(nameof(FooterLabel));
            OnPropertyChanged(nameof(SettingsName));
            OnPropertyChanged(nameof(AutomationName));
        }
        else if (e.PropertyName == nameof(IChannel.IsDigitalOn) ||
                 e.PropertyName == nameof(IChannel.PwmDutyCyclePercent))
        {
            OnPropertyChanged(nameof(Value));
        }
        else if (e.PropertyName == nameof(IChannel.IsLevelUnknown))
        {
            OnPropertyChanged(nameof(ShowDriveToggle));
            OnPropertyChanged(nameof(Value));
        }
        else if (e.PropertyName == nameof(IChannel.Direction) ||
                 e.PropertyName == nameof(IChannel.IsOutput) ||
                 e.PropertyName == nameof(IChannel.IsPwmEnabled))
        {
            OnPropertyChanged(nameof(TypeLabel));
            OnPropertyChanged(nameof(FooterLabel));
            OnPropertyChanged(nameof(AutomationName));
            OnPropertyChanged(nameof(StripeBrush));
            OnPropertyChanged(nameof(IsPwmActive));
            OnPropertyChanged(nameof(IsDigitalOutput));
            OnPropertyChanged(nameof(ShowDriveToggle));
            OnPropertyChanged(nameof(ShowValue));
            OnPropertyChanged(nameof(Value));
            _parent?.RequestSectionReshuffle();
        }
    }

    /// <summary>Tells the bindings that <see cref="IsActive"/> and what follows it may have changed.</summary>
    internal void NotifyActiveChanged()
    {
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(ShowValue));
        OnPropertyChanged(nameof(Value));
        OnPropertyChanged(nameof(AutomationName));
    }

    private void OnValueRefresh(object? sender, EventArgs e)
    {
        if (IsActive) OnPropertyChanged(nameof(Value));
    }

    /// <summary>Detaches channel and parent-pane subscriptions.</summary>
    public void Dispose()
    {
        if (_channelNotifier != null)
        {
            _channelNotifier.PropertyChanged -= OnChannelPropertyChanged;
        }
        if (_parent != null)
        {
            _parent.ValueRefresh -= OnValueRefresh;
        }
    }

    // Tile fill and border are not here: they are DesignTokens resources, set by the tile
    // styles in ChannelsPanePrototype.axaml and ChannelsMobileView.axaml (issue #494).
    private static readonly Brush AnalogAccent = MakeBrush("#4A9EFF");
    private static readonly Brush DigitalInAccent = MakeBrush("#4ADE80");
    private static readonly Brush DigitalOutAccent = MakeBrush("#F59E0B");

    private static ImmutableSolidColorBrush MakeBrush(string hex)
    {
        // WPF BrushConverter + Freeze() → ImmutableSolidColorBrush (born frozen).
        return new ImmutableSolidColorBrush(Color.Parse(hex));
    }
}

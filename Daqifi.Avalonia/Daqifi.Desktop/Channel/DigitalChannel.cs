using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Channel;

public class DigitalChannel : AbstractChannel
{
    #region Constants
    // Core 1.3.0's DigitalChannel seeds a commandable default duty (50) and clamps 1-100 in its
    // own setter, so the port no longer seeds one here; these bounds still clamp UI edits below.
    private const int MIN_PWM_DUTY_CYCLE_PERCENT = 1;
    private const int MAX_PWM_DUTY_CYCLE_PERCENT = 100;
    #endregion

    #region Private Fields
    /// <summary>
    /// Core channel implementation handling device communication
    /// </summary>
    private Daqifi.Core.Channel.IDigitalChannel _coreChannel;

    /// <summary>
    /// The duty cycle to send on the next PWM enable. Core 2.0 records a duty cycle only when it
    /// sends one, so a value the user picks while PWM is off is kept here until the enable sends it.
    /// </summary>
    private int _dutyCyclePercent;

    /// <summary>How many output-level commands the owner has handed to Core for this pin.</summary>
    private long _outputCommands;

    /// <summary>The last PWM state that the app gave the board, or null when it gave none.</summary>
    private bool? _sentPwm;
    #endregion

    #region Properties
    public override ChannelType Type => ChannelType.Digital;

    public override bool IsAnalog => false;

    public override bool IsDigital => true;

    /// <summary>
    /// Gets or sets the channel name. Delegates to core channel to avoid duplication. A blank name
    /// is kept as an empty text, and reads as the <see cref="PhysicalName"/> (#1297).
    /// </summary>
    public override string Name
    {
        get => string.IsNullOrWhiteSpace(_coreChannel.Name) ? PhysicalName : _coreChannel.Name;
        set
        {
            var name = string.IsNullOrWhiteSpace(value) ? string.Empty : value;
            if (_coreChannel.Name != name)
            {
                _coreChannel.Name = name;
                if (name != PhysicalName) { PrivateDetails.Hide(name, "<channel>"); }
                OnPropertyChanged();
                OnPropertyChanged(nameof(NameText));
            }
        }
    }

    /// <inheritdoc />
    public override string NameText
    {
        get => _coreChannel.Name;
        set => Name = value;
    }

    /// <summary>
    /// Gets or sets the channel direction. Delegates to core channel to avoid duplication.
    /// </summary>
    public override ChannelDirection Direction
    {
        get => IsPwmKeptOn ? ChannelDirection.Output : _coreChannel.Direction;
        set
        {
            if (Direction == value)
            {
                return;
            }

            // Core 2.0 changes a pin's direction only through the device command, and records it
            // when the command goes out. A command that is not sent leaves Core's direction as it
            // was, so the derived state below snaps back to the direction the pin really has.
            _owner?.SetChannelDirection(this, value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(TypeString));

            // Update derived state
            IsOutput = Direction == ChannelDirection.Output;
        }
    }

    /// <summary>
    /// Gets the channel index. Delegates to core ChannelNumber to avoid duplication.
    /// </summary>
    public override int Index => _coreChannel.ChannelNumber;

    /// <inheritdoc />
    public override string PhysicalName => _coreChannel.PhysicalName;

    /// <summary>
    /// Gets whether the channel is enabled for acquisition. Core owns this state: the device's
    /// <see cref="IStreamingDevice.AddChannel"/> and <see cref="IStreamingDevice.RemoveChannel"/>
    /// change it through Core's channel commands.
    /// </summary>
    public override bool IsActive => _coreChannel.IsEnabled;

    /// <summary>
    /// Gets whether this channel's hardware supports PWM output. Delegates to Core,
    /// which populates it from the firmware board mask.
    /// </summary>
    public override bool IsPwmCapable => _coreChannel.IsPwmCapable;

    /// <summary>
    /// Gets or sets whether PWM output is enabled. Setting delegates to the owner device,
    /// which commands Core in the documented duty → frequency → enable order; Core mirrors
    /// the resulting state into its channel bookkeeping, so the getter always reflects what
    /// was actually commanded (a failed command leaves it unchanged and the UI snaps back).
    /// The exception is <see cref="IsPwmKeptOn"/>.
    /// </summary>
    public override bool IsPwmEnabled
    {
        get => IsPwmKeptOn || _coreChannel.IsPwmEnabled;
        set
        {
            if (IsPwmEnabled == value)
            {
                return;
            }

            _owner?.SetChannelPwmEnabled(this, value);

            // The firmware zeroes the pin's stored output value when PWM disables (the pin goes
            // transiently high-impedance). Keep the commanded-state flag in step without
            // re-issuing a drive command.
            if (!value && !IsPwmEnabled)
            {
                HydrateIsDigitalOn(false);
            }

            // The direction follows PWM: Core reads a PWM pin as an output, and the pin goes back
            // to its stored direction when PWM stops. Re-derived here when the change went out at
            // once, as the owner's follow-up does for a parked one, or a delayed enable followed
            // by an immediate disable left the drawer on OUTPUT (review of PR #706).
            if (IsPwmEnabled == value)
            {
                RefreshCommandedState();
            }
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// Gets or sets the PWM duty cycle in whole percent (1-100, coerced). While PWM is
    /// enabled the change is commanded live through the owner device (Core mirrors it into
    /// bookkeeping on success); otherwise only the bookkeeping is updated and the value is
    /// applied on the next enable.
    /// </summary>
    public override int PwmDutyCyclePercent
    {
        get => IsPwmEnabled ? _coreChannel.PwmDutyCyclePercent : _dutyCyclePercent;
        set
        {
            var clamped = Math.Clamp(value, MIN_PWM_DUTY_CYCLE_PERCENT, MAX_PWM_DUTY_CYCLE_PERCENT);
            if (PwmDutyCyclePercent != clamped)
            {
                if (IsPwmEnabled)
                {
                    _owner?.SetChannelPwmDutyCycle(this, clamped);

                    // What Core recorded, so a command that was not sent snaps the control back.
                    _dutyCyclePercent = _coreChannel.PwmDutyCyclePercent;
                }
                else
                {
                    _dutyCyclePercent = clamped;
                }
            }

            // Always notify so an out-of-range edit snaps the bound control back.
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// Gets the core channel for device communication
    /// </summary>
    internal Daqifi.Core.Channel.IDigitalChannel CoreChannel => _coreChannel;

    #endregion

    #region Constructors
    /// <summary>
    /// Creates a new DigitalChannel by wrapping a Core channel instance.
    /// </summary>
    /// <param name="owner">The device that owns this channel.</param>
    /// <param name="coreChannel">The Core channel instance to wrap.</param>
    /// <exception cref="ArgumentNullException">Thrown when owner or coreChannel is null.</exception>
    public DigitalChannel(IStreamingDevice owner, Daqifi.Core.Channel.IDigitalChannel coreChannel)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(coreChannel);

        _owner = owner;
        _coreChannel = coreChannel;

        // Set desktop-specific properties (not in core)
        DeviceName = owner.DevicePartNumber;
        DeviceSerialNo = owner.DeviceSerialNo;
        IsBidirectional = true; // Digital channels are typically bidirectional
        ChannelColorBrush = ChannelColorManager.Instance.ColorFor(ChannelType.Digital, coreChannel.ChannelNumber);

        // Initialize derived desktop state based on core
        IsOutput = coreChannel.Direction == ChannelDirection.Output;
        _dutyCyclePercent = coreChannel.PwmDutyCyclePercent;
    }

    /// <summary>
    /// Shows the pin's direction and PWM state as Core now records them, after a command that Core
    /// parked behind another operation has gone out. The owning device calls this (on the UI thread)
    /// once it sees the state land; <see cref="Daqifi.Desktop.Device.ParkedCommandFollower"/> tells
    /// why it does not wait for an event of Core.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    internal void RefreshCommandedState()
    {
        if (_coreChannel.IsPwmEnabled)
        {
            _dutyCyclePercent = _coreChannel.PwmDutyCyclePercent;
            _sentPwm = true;
        }

        // Derived state first, so a handler of the notifications below reads it settled.
        IsOutput = Direction == ChannelDirection.Output;
        OnPropertyChanged(nameof(Direction));
        OnPropertyChanged(nameof(TypeString));
        OnPropertyChanged(nameof(IsPwmEnabled));
        OnPropertyChanged(nameof(PwmDutyCyclePercent));
    }

    /// <summary>
    /// How many output-level commands the owner has handed to Core for this pin, so a parked PWM
    /// disable can tell whether a later level replaced its reset.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    internal long OutputCommands => Interlocked.Read(ref _outputCommands);

    /// <summary>The owner handed Core an output-level command for this pin.</summary>
    // Downstream-only: no upstream counterpart.
    internal void NoteOutputCommand()
    {
        Interlocked.Increment(ref _outputCommands);
        IsLevelUnknown = false;
    }

    /// <summary>
    /// A parked PWM enable or disable has gone out. A disable zeroes the pin's stored output level
    /// on the device, as in <see cref="IsPwmEnabled"/>'s setter, unless a level command handed to
    /// Core after it (<paramref name="outputCommandsBefore"/> is the count when the disable was
    /// handed over) has replaced that reset: Core sends in order, so that level is what the pin has
    /// (sixth review of PR #706).
    /// </summary>
    // Downstream-only: no upstream counterpart.
    internal void OnPwmCommandLanded(bool enabled, long outputCommandsBefore)
    {
        if (!enabled)
        {
            _sentPwm = false;
            if (OutputCommands == outputCommandsBefore)
            {
                HydrateIsDigitalOn(false);
            }
        }

        RefreshCommandedState();
    }

    /// <summary>
    /// The board still drives this pin with the PWM that the app started before a hidden reconnect.
    /// Core records PWM as off when a connection ends (daqifi-core#945), but the board keeps it on.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    internal bool IsPwmKeptOn { get; private set; }

    /// <summary>The user has set an output level, also when the command did not go out.</summary>
    // Downstream-only: no upstream counterpart.
    internal bool HasOutputLevel { get; private set; }

    /// <summary>
    /// The last PWM command was OFF and the pin shows LOW, so one more OFF does not change the pin. It
    /// would pull a HIGH output low for a moment.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    internal bool CanRepeatPwmOff => _sentPwm == false && !IsDigitalOn;

    /// <summary>
    /// Gives the pin a level for the app, not for a click. It goes out also when the app shows that level already:
    /// an earlier run can have left the board with the other one. Returns false when the device is not connected.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    internal bool Drive(bool isHigh)
    {
        if (IsDigitalOn != isHigh) { IsDigitalOn = isHigh; }
        else { _owner?.SetChannelOutputValue(this, isHigh ? 1 : 0); }
        return _owner?.IsConnected == true;
    }

    /// <summary>The user set an output level.</summary>
    // Downstream-only: no upstream counterpart.
    internal void NoteOutputLevel() => HasOutputLevel = true;

    /// <summary>Core took a PWM command for this pin, so Core knows its PWM state again.</summary>
    // Downstream-only: no upstream counterpart.
    internal void NotePwmCommand(bool enabled)
    {
        IsPwmKeptOn = false;
        if (!enabled)
        {
            _sentPwm = false;
        }
    }

    /// <summary>The connection ended and the app does not tell the user: keep a PWM output shown as on.</summary>
    // Downstream-only: no upstream counterpart.
    internal void KeepPwmThroughReconnect()
    {
        IsPwmKeptOn = _sentPwm == true;
        RefreshCommandedState();
    }

    internal void ReplaceCoreChannel(Daqifi.Core.Channel.IDigitalChannel coreChannel)
    {
        ArgumentNullException.ThrowIfNull(coreChannel);

        // Core repopulates channels in place, so a status message normally hands back the object
        // this wrapper already holds. Core 2.0 makes a channel's state read-only, so when it does
        // hand over a different object there is no state to carry onto it: that object's state is
        // the device's own, from the status message. The commanded output level (IsDigitalOn) and
        // the duty cycle to send next live on this wrapper, so they survive the swap.
        _coreChannel = coreChannel;

        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Direction));
        OnPropertyChanged(nameof(Index));
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(IsPwmCapable));
        OnPropertyChanged(nameof(IsPwmEnabled));
        OnPropertyChanged(nameof(PwmDutyCyclePercent));
    }

    /// <summary>Shows the level that the board drives on this output, or that it is unknown. Sends nothing.</summary>
    // Downstream-only: no upstream counterpart.
    internal void ShowLevelOfBoard(bool? isHigh)
    {
        if (isHigh is { } level) { HydrateIsDigitalOn(level); }
        else { IsLevelUnknown = true; }
    }

    /// <summary>
    /// Shows an output that the board now reports as an input as INPUT and LOW, which is what a
    /// restarted board has. Sends nothing: an output must not come on again without the user.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    internal void ShowPinStateAfterRestart()
    {
        if (!IsOutput || Direction == ChannelDirection.Output) { return; }

        HydrateIsDigitalOn(false);
        RefreshCommandedState();
    }
    #endregion

    #region Object Overrides
    public override string ToString()
    {
        return Name;
    }
    #endregion
}

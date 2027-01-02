using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Channel;

public class AnalogChannel : AbstractChannel
{
    #region Private Fields
    /// <summary>
    /// Core channel implementation handling device communication and scaling
    /// </summary>
    private Daqifi.Core.Channel.IAnalogChannel _coreChannel;
    #endregion

    #region Properties
    public override ChannelType Type => ChannelType.Analog;

    public override bool IsAnalog => true;

    public override bool IsDigital => false;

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
        get => _coreChannel.Direction;
        // Core 2.0: an analog input is always an input, so there is no direction to change, and
        // the owner's direction command acts on digital channels only.
        set { }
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

    public double CalibrationBValue
    {
        get => _coreChannel.CalibrationOffset;
        set => _coreChannel.CalibrationOffset = value;
    }

    public double CalibrationMValue
    {
        get => _coreChannel.CalibrationSlope;
        set => _coreChannel.CalibrationSlope = value;
    }

    public double InternalScaleMValue
    {
        get => _coreChannel.InternalScaleM;
        set => _coreChannel.InternalScaleM = value;
    }

    public double PortRange
    {
        get => _coreChannel.PortRange;
        set => _coreChannel.PortRange = value;
    }

    public uint Resolution => _coreChannel.FullScaleCount;

    /// <summary>The voltage of one step of the converter: no smaller change can be seen on this input.</summary>
    internal double VoltageStep => Math.Abs(GetScaledValue(1) - GetScaledValue(0));

    /// <summary>
    /// Gets the core channel for device communication
    /// </summary>
    internal Daqifi.Core.Channel.IAnalogChannel CoreChannel => _coreChannel;

    #endregion

    #region Constructors
    /// <summary>
    /// Creates a new AnalogChannel by wrapping a Core channel instance.
    /// </summary>
    /// <param name="owner">The device that owns this channel.</param>
    /// <param name="coreChannel">The Core channel instance to wrap.</param>
    /// <exception cref="ArgumentNullException">Thrown when owner or coreChannel is null.</exception>
    public AnalogChannel(IStreamingDevice owner, Daqifi.Core.Channel.IAnalogChannel coreChannel)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(coreChannel);

        _owner = owner;
        _coreChannel = coreChannel;

        // Set desktop-specific properties (not in core)
        DeviceName = owner.DevicePartNumber;
        DeviceSerialNo = owner.DeviceSerialNo;
        IsBidirectional = false;
        ChannelColorBrush = ChannelColorManager.Instance.ColorFor(ChannelType.Analog, coreChannel.ChannelNumber);

        // Initialize derived desktop state based on core
        IsOutput = coreChannel.Direction == ChannelDirection.Output;
    }
    #endregion

    #region Internal Methods
    /// <summary>
    /// Gets the scaled value using core's calibration formula
    /// </summary>
    internal double GetScaledValue(int rawValue)
    {
        return _coreChannel.GetScaledValue(rawValue);
    }

    internal void ReplaceCoreChannel(Daqifi.Core.Channel.IAnalogChannel coreChannel)
    {
        ArgumentNullException.ThrowIfNull(coreChannel);

        // Core 2.0 makes a channel's enabled state read-only: the new object's state is the
        // device's own, from the status message, so there is nothing to carry over.
        _coreChannel = coreChannel;

        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Direction));
        OnPropertyChanged(nameof(Index));
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(CalibrationBValue));
        OnPropertyChanged(nameof(CalibrationMValue));
        OnPropertyChanged(nameof(InternalScaleMValue));
        OnPropertyChanged(nameof(PortRange));
        OnPropertyChanged(nameof(Resolution));
    }
    #endregion

    #region Object Overrides
    public override string ToString()
    {
        return Name;
    }
    #endregion
}

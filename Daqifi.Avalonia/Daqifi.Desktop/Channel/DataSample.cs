using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Globalization;
using Avalonia.Media;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;

namespace Daqifi.Desktop.Channel;

public class DataSample : Daqifi.Core.Channel.IDataSample
{
    #region Properties
    public int ID { get; init; }

    public int LoggingSessionID { get; set; }

    public double Value { get; set; }

    public long TimestampTicks { get; init; }

    public string DeviceName { get; init; }

    public string ChannelName { get; init; }

    /// <summary>This sample under another channel name. The original does not change.</summary>
    internal DataSample WithChannelName(string channelName) => new(this) { ChannelName = channelName };

    public string DeviceSerialNo { get; init; }

    public string Color { get; init; }

    public ChannelType Type { get; init; }

    [Required]
    public LoggingSession LoggingSession { get; set; }

    /// <summary>
    /// The Core channel this sample was decoded onto, or <see langword="null"/> for samples that
    /// did not come from a live stream (an SD card import, or a row rehydrated from the database).
    /// </summary>
    /// <remarks>
    /// Carried so a consumer can hand the sample to a Core aggregator that keys channels the way
    /// Core does — by <c>(type, channel number)</c> — rather than by the display name.
    /// <para>
    /// Deliberately <c>internal</c> and <c>[NotMapped]</c>: this type is an EF entity, and a public
    /// property here would join the mapped model and demand a migration for something that is
    /// in-memory plumbing.
    /// </para>
    /// </remarks>
    [NotMapped]
    internal Daqifi.Core.Channel.IChannel? CoreChannel { get; init; }

    /// <summary>
    /// <see langword="true"/> when this sample comes from the first stream frame after a gap that
    /// Core found in the device's stream: frames were lost before this one. The live plot breaks the
    /// line in front of such a sample instead of drawing it straight across the missing time.
    /// </summary>
    /// <remarks>
    /// Set by <c>AbstractStreamingDevice</c> from Core's <c>DaqifiStreamingDevice.GapDetected</c>
    /// (issue #629). Core measures the gap with the device clock, so transport jitter does not set
    /// it. Always <see langword="false"/> on a sample that did not come from a live stream.
    /// <c>internal</c> and <c>[NotMapped]</c> for the same reason as <see cref="CoreChannel"/>.
    /// </remarks>
    [NotMapped]
    internal bool FollowsGap { get; init; }

    /// <summary>
    /// <see langword="true"/> when the channel's scale expression rewrote <see cref="Value"/>, so the
    /// value is in the user's units, not volts. Set before the sample is published as the channel's
    /// <c>ActiveSample</c>.
    /// </summary>
    /// <remarks>
    /// On the sample, not on the channel: a reader on the UI thread takes one reference and gets the
    /// value and its unit together. A flag on the channel can already belong to a newer sample when
    /// the reader formats the older one, and the user can switch scaling between two samples.
    /// <c>internal</c> and <c>[NotMapped]</c> for the same reason as <see cref="CoreChannel"/>.
    /// </remarks>
    [NotMapped]
    internal bool IsScaled { get; set; }

    /// <summary>
    /// The decimals that a live reading of a scaled <see cref="Value"/> has
    /// (<see cref="ScaleExpressionReader.DecimalsOf"/>). Zero when <see cref="IsScaled"/> is false.
    /// </summary>
    [NotMapped]
    internal byte ScaledDecimals { get; set; }

    /// <summary>The unit that the user gave for a scaled <see cref="Value"/>; null when there is none, or no scaling.</summary>
    [NotMapped]
    internal string? ScaledUnit { get; set; }
    #endregion

    #region Daqifi.Core.Channel.IDataSample
    // Explicit implementations throughout: an implicit one would add public properties to an EF
    // entity and pull them into the mapped model. `Value` is the exception — the entity already
    // declares it with a matching signature, so it satisfies the interface as it stands.

    /// <inheritdoc />
    DateTime Daqifi.Core.Channel.IDataSample.Timestamp => new(TimestampTicks);

    /// <summary>
    /// Always <see langword="null"/>: the raw ADC count is consumed by the decode path that
    /// produced <see cref="Value"/> and is not retained on this type.
    /// </summary>
    int? Daqifi.Core.Channel.IDataSample.RawValue => null;

    /// <summary>
    /// Always <see langword="null"/>: only the rollover-adjusted <see cref="TimestampTicks"/> is
    /// retained, not the device's verbatim counter.
    /// </summary>
    uint? Daqifi.Core.Channel.IDataSample.DeviceTimestamp => null;

    // Scaling is left at the interface default (null), which makes IDataSample.ScaledValue return
    // Value unchanged. That is the correct answer here: any scaling the user configured has ALREADY
    // been applied to Value by AbstractChannel.ActiveSample, so reporting a Core ChannelScaling as
    // well would claim a second, unapplied conversion.
    #endregion

    #region Constructors
    public DataSample() { }

    private DataSample(DataSample other)
    {
        ID = other.ID;
        LoggingSessionID = other.LoggingSessionID;
        Value = other.Value;
        TimestampTicks = other.TimestampTicks;
        DeviceName = other.DeviceName;
        ChannelName = other.ChannelName;
        DeviceSerialNo = other.DeviceSerialNo;
        Color = other.Color;
        Type = other.Type;
        LoggingSession = other.LoggingSession;
        CoreChannel = other.CoreChannel;
        FollowsGap = other.FollowsGap;
        IsScaled = other.IsScaled;
        ScaledDecimals = other.ScaledDecimals;
        ScaledUnit = other.ScaledUnit;
    }

    /// <summary>
    /// Initializes a new <see cref="DataSample"/> from a live streaming device message.
    /// </summary>
    /// <param name="streamingDevice">The device that produced the sample.</param>
    /// <param name="channel">The channel the sample belongs to.</param>
    /// <param name="timestamp">The calculated system timestamp for the sample.</param>
    /// <param name="value">The scaled sample value (volts for analog, 0/1 for digital).</param>
    public DataSample(IStreamingDevice streamingDevice, IChannel channel, DateTime timestamp, double value)
    {
        DeviceName = streamingDevice.Name;
        DeviceSerialNo=channel.DeviceSerialNo;
        // Not channel.Name: that changes on every keystroke in the NAME box, and each change split the
        // session's data into another column (#668). RecordedName is fixed for the session.
        ChannelName = channel.RecordedName;
        Type = channel.Type;
        // Rendered by the channel when its colour changes, not here: this runs for every sample.
        // Null only for a channel never given a brush; the live plot and the viewer draw it grey.
        Color = channel.ChannelColorText!;
        Value = value;
        TimestampTicks = timestamp.Ticks;
        CoreChannel = channel switch
        {
            AnalogChannel analog => analog.CoreChannel,
            DigitalChannel digital => digital.CoreChannel,
            _ => null
        };
    }
    #endregion

    /// <summary>
    /// Renders a channel brush in the form a sample records its colour: <c>#aarrggbb</c> for a
    /// solid brush (Avalonia gives a named colour's name instead, e.g. <c>Red</c>), or
    /// <see langword="null"/> when there is no brush.
    /// </summary>
    // WPF Brush.ToString(culture) yields "#AARRGGBB"; Avalonia IBrush has no culture overload —
    // read the colour off the solid brush to keep the same persisted format.
    internal static string? FormatColor(IBrush? brush) =>
        brush is ISolidColorBrush solid ? solid.Color.ToString() : brush?.ToString();

    #region Object overrides
    public override string ToString()
    {
        return ID.ToString(CultureInfo.InvariantCulture);
    }
    #endregion
}

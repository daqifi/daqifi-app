using Avalonia.Media;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Channel;

public delegate void OnChannelUpdatedHandler(object sender, DataSample e);

// Upstream declares `IChannel : IColorable`. Here IColorable is gone: its single member
// SetColor had no callers on either head, and the live colour path assigns
// ChannelColorBrush directly (ChannelsPaneViewModel.SetColor). See #206.
public interface IChannel
{
    #region Properties
    int ID { get; set; }

    /// <summary>
    /// The label the user sees and edits. It is not the channel's identity: two channels can share
    /// one, and it changes on every keystroke in the NAME box. The identity is the device's serial
    /// number, the type and the <see cref="Index"/> (see <see cref="AbstractChannel.IsSameInput"/>).
    /// Never blank: a channel whose name the user cleared has its <see cref="PhysicalName"/> (#1297).
    /// </summary>
    string Name { get; set; }

    /// <summary>
    /// The text of the NAME box: the <see cref="Name"/>, but empty when the user cleared it. The box
    /// must not bind to <see cref="Name"/>, or the fallback name fills it again while the user types
    /// a new one, as in #681. It shows the fallback as its placeholder.
    /// </summary>
    string NameText { get; set; }

    /// <summary>
    /// The name this channel's samples carry. The live plot, the database, the CSV export and Logged
    /// Data group a session's samples by it, so it must not change during a session (#668) and must
    /// differ from every other channel of the device (#670). <see cref="Daqifi.Desktop.Logger.LoggingManager"/>
    /// fixes it each time a session starts. Until the first session it is <see cref="Name"/>.
    /// </summary>
    // Downstream-only: upstream samples take Name as each one arrives.
    string RecordedName { get; }

    /// <summary>Fixes <see cref="RecordedName"/> at <paramref name="recordedName"/>.</summary>
    // Downstream-only: no upstream counterpart.
    void SetRecordedName(string recordedName);

    string DeviceName { get; set; }

    string DeviceSerialNo { get; set; }

    int Index { get; }

    /// <summary>
    /// The name the device gives the pin ("AI5", "DIO3"): Core's
    /// <see cref="Daqifi.Core.Channel.IChannel.PhysicalName"/> (daqifi-core#1104). A rename does not
    /// change it.
    /// </summary>
    // Downstream-only (issue #779): upstream shows only the name.
    string PhysicalName { get; }

    /// <summary>
    /// The settings of an input that the user never changed: the name of the pin and no scaling, or the name and the
    /// built-in sensor that a custom board states for it.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    Models.ChannelUserSettings DefaultSettings => new(PhysicalName, null, false, null);

    ChannelType Type { get; }

    ChannelDirection Direction { get; set; }

    string TypeString { get; }

    string ScaleExpression { get; set; }

    // WPF System.Windows.Media.Brush → Avalonia IBrush (immutable brushes replace Freeze()).
    IBrush ChannelColorBrush { get; set; }

    /// <summary>
    /// <see cref="ChannelColorBrush"/> in the form a <see cref="DataSample"/> records it
    /// (<see cref="DataSample.FormatColor"/>), or <see langword="null"/> while the channel has no
    /// brush. An immutable brush is rendered once each time it is assigned; any other brush can
    /// change colour in place, so it is rendered on each read.
    /// </summary>
    // Downstream-only: upstream samples render the brush as each one arrives.
    string? ChannelColorText { get; }

    bool IsBidirectional { get; set; }

    bool IsOutput { get; set; }

    bool IsActive { get; }

    bool IsDigital { get; }

    bool IsAnalog { get; }

    bool IsDigitalOn { get; set; }

    /// <summary>
    /// The board drives this output, and nobody knows its level: it did not answer the question for it.
    /// <see cref="IsDigitalOn"/> then says nothing. The next level that is set, or read, ends this.
    /// </summary>
    bool IsLevelUnknown => false;

    /// <summary>The output is LOW, and that is known. Setting true gives it that level.</summary>
    bool IsLevelLow { get => !IsDigitalOn; set { if (value) { IsDigitalOn = false; } } }

    /// <summary>The output is HIGH, and that is known. Setting true gives it that level.</summary>
    bool IsLevelHigh { get => IsDigitalOn; set { if (value) { IsDigitalOn = true; } } }

    /// <summary>
    /// Gets whether this channel's hardware supports PWM output. Populated from the
    /// firmware board mask via Core; false for analog channels.
    /// </summary>
    bool IsPwmCapable { get; }

    /// <summary>
    /// Gets or sets whether PWM output is enabled on this channel. Setting it commands
    /// the device through Core (duty → shared frequency → enable on the way up).
    /// </summary>
    bool IsPwmEnabled { get; set; }

    /// <summary>
    /// Gets or sets the PWM duty cycle in whole percent (1-100). While PWM is enabled the
    /// change is commanded to the device immediately; otherwise it is stored and applied
    /// on the next enable.
    /// </summary>
    int PwmDutyCyclePercent { get; set; }

    bool IsScalingActive { get; set; }

    bool HasValidExpression { get; set; }

    /// <summary>
    /// Whether samples get scaled now: scaling is on and its expression is valid. With an expression
    /// the app refuses, or none, the channel keeps its raw values.
    /// </summary>
    bool AppliesScaling { get; }

    /// <summary>
    /// Keeps the scaling the channel applies now until <see cref="ReleaseScaling"/>. A recording
    /// calls it when it opens: its channel list says one time whether the values are scaled, so a
    /// change during the recording must not mix raw and scaled values in one column (#1276).
    /// </summary>
    void HoldScaling();

    /// <summary>
    /// For a channel that joins an open recording, for example after its board connected again:
    /// keeps the scaling that the recording holds for the same input, <paramref name="recorded"/>,
    /// or raw values when the recording does not list the input.
    /// </summary>
    void HoldScalingOf(IChannel? recorded);

    /// <summary>
    /// The unit of the scaled values, such as "°C", or empty when the user gave none. It says nothing
    /// while <see cref="AppliesScaling"/> is false: the values are then volts.
    /// </summary>
    string ScaledUnit { get; set; }

    /// <summary>The last value before the scaling: volts, for an analog input. Null with no sample yet.</summary>
    double? UnscaledValue { get; }

    /// <summary>The recording closed: the scaling in the settings applies again.</summary>
    void ReleaseScaling();

    /// <summary>Whether a recording holds the scaling. The settings drawers then lock its controls.</summary>
    bool IsScalingLocked { get; }

    /// <summary>
    /// Why the current <see cref="ScaleExpression"/> was refused. Declared here, not only on
    /// <see cref="AbstractChannel"/>, because the settings drawers bind it through
    /// <c>SelectedChannel</c>, which is typed <see cref="IChannel"/> (#311, #327).
    /// </summary>
    string ScaleExpressionError { get; }

    /// <summary>
    /// Whether the red label under the scaling box shows: scaling is on and non-empty text is
    /// refused (#1034). Declared here for the same <c>SelectedChannel</c> reason as
    /// <see cref="ScaleExpressionError"/>.
    /// </summary>
    bool ShowsScaleExpressionError { get; }

    /// <summary>
    /// Whether the scale expression had no valid result for any sample this session, so the app
    /// dropped it (#540). Declared here for the same <c>SelectedChannel</c> reason as
    /// <see cref="ScaleExpressionError"/>.
    /// </summary>
    bool HasRejectedScaleResults { get; }

    /// <summary>How many samples were dropped that way, in the words the drawer shows.</summary>
    string RejectedScaleResultsMessage { get; }

    DataSample? ActiveSample { get; set; }

    bool IsVisible { get; set; }
    #endregion

    #region Events
    event OnChannelUpdatedHandler OnChannelUpdated;

    /// <summary>
    /// Raised for every sample that arrives, including one the scale expression drops and
    /// <see cref="OnChannelUpdated"/> therefore never sees (#540). It says only that data arrived,
    /// and carries no value, so nothing can record a dropped sample from it.
    /// </summary>
    event EventHandler? SampleReceived;
    #endregion
}

/// <summary>Which active channels can supply measurements to a live stream (#1075).</summary>
internal static class StreamedInputs
{
    // A pin driving PWM is an output even when its stored direction is input.
    internal static bool IsStreamedInput(IChannel channel) =>
        !channel.IsOutput
        && (channel.Type == ChannelType.Analog || (channel.Type == ChannelType.Digital && !channel.IsPwmEnabled));
}

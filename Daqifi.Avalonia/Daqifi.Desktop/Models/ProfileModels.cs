using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Daqifi.Desktop.ViewModels;

namespace Daqifi.Desktop.Models;

public partial class Profile : ObservableObject
{
    [ObservableProperty]
    private string name;
    [ObservableProperty]
    private Guid profileId;
    [ObservableProperty]
    private DateTime createdOn;
    [ObservableProperty]
    private bool isProfileActive;
    [ObservableProperty]
    private ObservableCollection<ProfileDevice> devices;

    /// <summary>
    /// The connected devices that the last activation configured, each with the rate and the
    /// inputs it was given, or empty while the profile is off. Not saved. Turning the profile off clears these devices, not the devices it would match
    /// now: a board with no serial number and no MAC address cannot be found again by matching once
    /// a second such board is connected or the first is replaced (PR #678 review). It is kept here,
    /// not in the pane, because the phone makes a new pane each time its Profiles view opens.
    /// </summary>
    /// <remarks>
    /// A board that connects again gets back the same rate and inputs (#829). Not the profile
    /// entry matched again: an entry with no serial number or MAC address cannot find its board
    /// once a second board of the model is connected, and an older entry that names a channel only
    /// by its label can turn on a different input when two channels now share that label.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    internal List<ActivatedDevice> ActivatedDevices { get; } = [];
}

/// <summary>A device that a profile activation configured, and the rate and inputs it gave the device.</summary>
/// <param name="Device">The device object the activation configured.</param>
/// <param name="SamplingFrequency">The rate it set.</param>
/// <param name="RateOnDevice">The rate the device had after that, which its own limit can lower.</param>
/// <param name="Inputs">
/// The channels it turned on, by channel type and input number, with the settings it gave each.
/// </param>
// Downstream-only: no upstream counterpart.
internal sealed record ActivatedDevice(
    Daqifi.Desktop.Device.IStreamingDevice Device,
    int SamplingFrequency,
    int RateOnDevice,
    IReadOnlyList<(string Type, int Index, ChannelUserSettings? Settings)> Inputs);

public partial class ProfileDevice : ObservableObject
{
    /// <summary>
    /// The rate ceiling a profile entry offers before anything raises it: Core's board-table
    /// bootstrap figure, the conservative answer for a DAQiFi board that has not described itself.
    /// </summary>
    /// <remarks>
    /// A profile is XML, not a device — it can name a board that is not connected, and one profile
    /// can name several boards with different ceilings — so this is the only number available
    /// until the entry itself says otherwise.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    public const int DefaultMaxSamplingFrequency = 1000;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeviceLabel))]
    private string deviceName;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeviceLabel))]
    private string devicePartName;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeviceLabel))]
    private string deviceSerialNo;

    /// <summary>
    /// The label the profile editor shows for this entry, the rule the other screens use:
    /// <see cref="FriendlyName"/>, else "Nyquist 1 E898"
    /// (<see cref="Daqifi.Desktop.Device.DeviceLabels.ForStored"/>, issue #836). The stored part
    /// number gives the type; an entry without one uses its stored device name.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public string DeviceLabel => string.IsNullOrWhiteSpace(FriendlyName)
        ? Daqifi.Desktop.Device.DeviceLabels.ForStored(
            string.IsNullOrWhiteSpace(DevicePartName) ? DeviceName : DevicePartName, DeviceSerialNo)
        : FriendlyName;

    /// <summary>
    /// The name the owner gave the board, or blank: it has none, or the profile was saved before
    /// the name was stored (issue #1415). The board can be away, so the profile keeps it.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeviceLabel))]
    private string? friendlyName;
    [ObservableProperty]
    private string macAddress;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SamplingFrequencyInput))]
    [NotifyPropertyChangedFor(nameof(SamplingFrequencySliderPosition))]
    private int samplingFrequency;
    [ObservableProperty]
    private List<ProfileChannel> channels;

    private int _maxSamplingFrequency = DefaultMaxSamplingFrequency;

    /// <summary>
    /// The text of a <c>&lt;DeviceSerialHex&gt;</c> that is not blank and is not a hex serial, for
    /// example <c>0x400</c> after a hand edit; otherwise <see langword="null"/> (issue #553 review).
    /// </summary>
    /// <remarks>
    /// The person meant a board, and the text does not say which. Activation refuses the profile
    /// with the reason, and does not use the decimal serial beside it, which can name the board the
    /// person edited away from. The writer and DUPLICATE keep the text, so a save does not turn the
    /// edit back into that board.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    public string? InvalidSerialHex { get; init; }

    /// <summary>
    /// Upper bound of this entry's FREQ slider in the profile editor. Never below
    /// <see cref="SamplingFrequency"/>, so every rate the profile has held stays expressible —
    /// and stays editable — on the control that edits it.
    /// </summary>
    /// <remarks>
    /// The editor's slider used to state <c>Maximum="1000"</c> itself. Since a profile can be
    /// captured from a connected device at that device's own rate
    /// (<c>ProfilesPaneViewModel.SaveCurrentSettings</c> copies
    /// <see cref="Daqifi.Desktop.Device.IStreamingDevice.StreamingFrequency"/> unfiltered, and the
    /// Devices pane can now reach the board's advertised ceiling — 22000 Hz on the bench Nq1), a
    /// saved profile can carry a rate that slider could not represent: the thumb sat pinned at the
    /// right-hand end while the readout beside it said 5000 Hz, and the first drag collapsed the
    /// profile to at most 1000. Closing the drawer is the save, so that loss was durable.
    /// <para>
    /// It only ever rises. Recomputing it from <see cref="SamplingFrequency"/> on every change
    /// would ratchet: each drag downwards would pull the ceiling down with it and the rate could
    /// never be brought back up. Rising-only means a 5000 Hz profile dragged to 200 can be dragged
    /// back to 5000 within the same edit, and a reload from XML starts the ceiling over at
    /// whatever that file now holds.
    /// </para>
    /// <para>
    /// The entry does not consult hardware itself. While the editor is open, the pane raises it
    /// to the advertised maximum of the connected board the entry matches
    /// (<see cref="RaiseMaxSamplingFrequency"/>), so a saved profile gets the range the
    /// new-profile form offers (a captured 1000 Hz profile was held to 1000 Hz on a 22000 Hz
    /// board). A rate higher than a matched device supports is clamped when the profile is
    /// applied, by <c>AbstractStreamingDevice.StreamingFrequency</c>.
    /// </para>
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    public int MaxSamplingFrequency
    {
        get => _maxSamplingFrequency;
        private set
        {
            if (SetProperty(ref _maxSamplingFrequency, value))
            {
                // The maximum first: a slider coerces a new position to its old maximum. The
                // position moves with the stops when a board raises the ceiling.
                OnPropertyChanged(nameof(SamplingFrequencySliderMaximum));
                OnPropertyChanged(nameof(SamplingFrequencySliderPosition));
            }
        }
    }

    /// <summary>
    /// The FREQ box in the profile editor (issue #798): <see cref="SamplingFrequency"/>, held to
    /// <see cref="MaxSamplingFrequency"/>, so it takes any exact rate the slider range holds. A number
    /// below 1 Hz is refused.
    /// </summary>
    /// <remarks>
    /// The box does not raise the ceiling; a matched connected board does, see
    /// <see cref="MaxSamplingFrequency"/>. When the user leaves the box, it shows the rate
    /// the profile keeps, not the number that was typed
    /// (<see cref="Daqifi.Avalonia.Views.KeptNumber"/>).
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    public int SamplingFrequencyInput
    {
        get => SamplingFrequency;
        set
        {
            var held = value < 1 ? SamplingFrequency : Math.Min(value, MaxSamplingFrequency);
            if (held == SamplingFrequency)
            {
                OnPropertyChanged();
                return;
            }
            SamplingFrequency = held;
        }
    }

    /// <summary>
    /// The FREQ slider's position in the profile editor: the index of a
    /// <see cref="FrequencySliderStops"/> stop, from 0 (1 Hz) to
    /// <see cref="SamplingFrequencySliderMaximum"/> (<see cref="MaxSamplingFrequency"/>), so 10, 100
    /// and 1000 Hz are each one step (issue #798).
    /// </summary>
    /// <remarks>
    /// A stored rate between two stops (150 Hz) shows at the nearest stop. The slider writes that
    /// position back when it renders; the guard ignores it, so opening the editor does not replace
    /// the stored rate with the stop. The FREQ box can select that rate again.
    /// </remarks>
    // Downstream-only: no upstream counterpart.
    public int SamplingFrequencySliderPosition
    {
        get => FrequencySliderStops.PositionOf(SamplingFrequency, FrequencySliderStops.For(MaxSamplingFrequency));
        set
        {
            if (value == SamplingFrequencySliderPosition) return;
            SamplingFrequency = FrequencySliderStops.RateAt(value, FrequencySliderStops.For(MaxSamplingFrequency));
        }
    }

    /// <summary>The last FREQ slider position: the stop that is <see cref="MaxSamplingFrequency"/>.</summary>
    // Downstream-only: no upstream counterpart.
    public int SamplingFrequencySliderMaximum => FrequencySliderStops.For(MaxSamplingFrequency).Length - 1;

    /// <summary>
    /// Lifts <see cref="MaxSamplingFrequency"/> to cover a rate the profile has taken on — from
    /// the XML on load, from a capture, or from the editor itself.
    /// </summary>
    partial void OnSamplingFrequencyChanged(int value) => RaiseMaxSamplingFrequency(value);

    /// <summary>
    /// Lifts <see cref="MaxSamplingFrequency"/> to <paramref name="rate"/> when that is higher. The
    /// profile editor calls it with the advertised maximum of the connected board this entry
    /// matches. It never lowers the ceiling.
    /// </summary>
    // Downstream-only: no upstream counterpart.
    public void RaiseMaxSamplingFrequency(int rate)
    {
        if (rate > MaxSamplingFrequency)
        {
            MaxSamplingFrequency = rate;
        }
    }
}

public partial class ProfileChannel : ObservableObject
{
    [ObservableProperty]
    private string name;
    [ObservableProperty]
    private string serialNo;
    [ObservableProperty]
    private string type;
    [ObservableProperty]
    private bool isChannelActive;

    /// <summary>
    /// The input number of the channel the profile captured, or <see langword="null"/> in a profile
    /// saved before it was stored. With it, activation turns on the input that was captured; by name
    /// alone it cannot tell two channels of one name apart (PR #678 review).
    /// </summary>
    // Downstream-only: upstream profiles hold only the name and the type.
    [ObservableProperty]
    private int? index;

    /// <summary>
    /// The name, scaling and colour the channel had when the profile was saved, which activation
    /// gives back (issue #999). <see langword="null"/> in a profile saved before they were stored:
    /// activation then leaves those settings of the channel as they are.
    /// </summary>
    // Downstream-only: upstream profiles do not hold them.
    public ChannelUserSettings? Settings { get; init; }
}

using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Core.Channel;
using Daqifi.Desktop.Device;
using IStreamingDevice = Daqifi.Desktop.Device.IStreamingDevice;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// One analog output in the Channels pane, for example of a Nyquist 3 (#1629): the voltage the user
/// types, and the one that the app last gave the board.
/// </summary>
/// <remarks>
/// It looks the output up by its number each time, because a reconnect can give the device new
/// channel objects. A voltage goes to the board only with <see cref="SetCommand"/>, never while the
/// user types: "10" begins with "1".
/// </remarks>
// Downstream-only: no upstream counterpart.
public sealed partial class AnalogOutputViewModel : ObservableObject
{
    private readonly IStreamingDevice _device;
    private readonly int _number;
    private double? _shownVoltage;

    /// <summary>The voltage in the box, as the user typed it.</summary>
    [ObservableProperty] private string _entry = "";

    /// <summary>Why the board did not get the voltage in the box, or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string? _error;

    public AnalogOutputViewModel(IStreamingDevice device, int number, DeviceLabel deviceName, bool showDeviceLabel)
    {
        _device = device;
        _number = number;
        DeviceParts = deviceName;
        ShowDeviceLabel = showDeviceLabel;
        Name = $"{Output?.PhysicalName} {device.DescriptionOf(Daqifi.Core.Channel.ChannelType.AnalogOutput, number)?.Name}".Trim();
        _shownVoltage = Output?.OutputVoltage;
    }

    /// <summary>The name of the terminal, "AO0", and what a custom board calls it: "AO0 Valve drive".</summary>
    public string Name { get; }

    public DeviceLabel DeviceParts { get; }

    /// <summary>The pane shows more than one device, so the row names its own.</summary>
    public bool ShowDeviceLabel { get; }

    public bool HasError => Error != null;

    /// <summary>
    /// What the app last set. It says "last set", because a board that lost its power since then has
    /// its outputs at their start values again.
    /// </summary>
    public string LastSetText => _shownVoltage is { } voltage
        ? $"Last set to {Text(voltage)} V"
        : "Not set since the app connected";

    /// <summary>The voltages that the output takes.</summary>
    public string RangeText => Output is { } output
        ? $"{Text(output.MinimumVoltage)} to {Text(output.MaximumVoltage)} V"
        : "";

    /// <summary>What a screen reader says for the box.</summary>
    public string EntryName => ShowDeviceLabel ? $"Voltage of {Name}, {DeviceParts.Text}" : $"Voltage of {Name}";

    /// <summary>What a screen reader says for the button.</summary>
    public string SetName => ShowDeviceLabel ? $"Set {Name}, {DeviceParts.Text}" : $"Set {Name}";

    private IAnalogOutputChannel? Output =>
        _device.AnalogOutputs.FirstOrDefault(output => output.ChannelNumber == _number);

    /// <summary>Gives the board the voltage in the box, or says why not.</summary>
    [RelayCommand]
    private void Set()
    {
        if (Output is not { } output || !_device.IsConnected)
        {
            Error = "The device is not connected.";
        }
        else if (!TryRead(Entry, out var voltage))
        {
            Error = $"Enter a voltage from {RangeText}.";
        }
        else if (!output.IsInRange(voltage))
        {
            Error = $"{Name} takes {RangeText}.";
        }
        else
        {
            Error = _device.SetAnalogOutput(output, voltage) ? null : "The device did not take the voltage. Try again.";
            Refresh();
        }
    }

    /// <summary>
    /// Shows the voltage again when it changed. The pane calls it on its clock, because Core can send a
    /// command later than the click.
    /// </summary>
    internal void Refresh()
    {
        var voltage = Output?.OutputVoltage;
        if (voltage == _shownVoltage) { return; }

        _shownVoltage = voltage;
        OnPropertyChanged(nameof(LastSetText));
    }

    partial void OnEntryChanged(string value) => Error = null;

    /// <summary>
    /// Reads a number with the decimal sign of the user, or with a point. Neither allows a sign for
    /// thousands, so "1,5" is never 15.
    /// </summary>
    private static bool TryRead(string text, out double voltage) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out voltage)
        || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out voltage);

    private static string Text(double voltage) => voltage.ToString("0.####", CultureInfo.CurrentCulture);
}

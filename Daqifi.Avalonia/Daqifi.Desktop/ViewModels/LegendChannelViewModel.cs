using System.ComponentModel;
using Avalonia.Collections;
using Daqifi.Desktop.Logger;
using CommunityToolkit.Mvvm.ComponentModel;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// One row of the Live Graph legend: a channel and its live value.
/// </summary>
/// <remarks>
/// The value is read from <see cref="IChannel.ActiveSample"/> when <see cref="RefreshValue"/> is
/// called, on a UI timer, and never on a sample. A sample arrives on the device reader thread and
/// raises no <c>PropertyChanged</c>, because each one used to cost the UI thread a job (#620).
/// </remarks>
public sealed class LegendChannelViewModel : ObservableObject, IDisposable
{
    /// <summary>The hint under the name in a legend row's tooltip.</summary>
    public const string ToggleHint = "Click to show/hide channel";

    /// <summary>The device whose <see cref="IStreamingDevice.ShortLabel"/> this row follows, or null.</summary>
    private readonly IStreamingDevice? _device;

    /// <summary>Creates a row for <paramref name="channel"/> and reads its current value.</summary>
    /// <param name="channel">The channel this row shows.</param>
    /// <param name="deviceLabel">The short device name under the channel name, or null for none.</param>
    public LegendChannelViewModel(IChannel channel, DeviceLabel? deviceLabel = null)
    {
        Channel = channel;
        DeviceParts = deviceLabel;
        Value = ChannelValueFormatter.Format(channel);
        if (channel is INotifyPropertyChanged notifier)
        {
            notifier.PropertyChanged += OnChannelPropertyChanged;
        }
    }

    /// <summary>
    /// Creates a row that names <paramref name="device"/> and follows its
    /// <see cref="IStreamingDevice.ShortLabel"/>, so a rename reaches the row without a channel
    /// change (#776 review). <see cref="Dispose"/> stops following it.
    /// </summary>
    private LegendChannelViewModel(IChannel channel, IStreamingDevice device)
        : this(channel, DeviceLabels.InPieces(device))
    {
        _device = device;
        if (device is INotifyPropertyChanged notifier)
        {
            notifier.PropertyChanged += OnDevicePropertyChanged;
        }
    }

    /// <summary>The channel this row shows.</summary>
    public IChannel Channel { get; }

    private AvaloniaList<double>? _traceDashes;
    public AvaloniaList<double>? TraceDashes => _traceDashes;

    internal void RefreshTraceStyle(PlotLogger plotter)
    {
        AvaloniaList<double>? dashes;
        lock (plotter.PlotModel.SyncRoot)
        {
            plotter.LoggedChannels.TryGetValue((Channel.DeviceSerialNo, Channel.RecordedName), out var line);
            dashes = TraceStyles.LegendDashes(line);
        }
        SetProperty(ref _traceDashes, dashes, nameof(TraceDashes));
    }

    /// <summary>
    /// The short name of the channel's device (<see cref="IStreamingDevice.ShortLabel"/>), or null
    /// when the legend shows one device only, where a device line in every row says nothing
    /// (issue #776).
    /// </summary>
    public string? DeviceLabel => DeviceParts?.Text;

    /// <summary><see cref="DeviceLabel"/> in its two pieces, which the row shows.</summary>
    public DeviceLabel? DeviceParts { get; private set; }

    /// <summary>
    /// The row's tooltip: the full channel name, which the row cuts with an ellipsis when it is
    /// long, then the device label when the row shows one, then <see cref="ToggleHint"/> (#803).
    /// </summary>
    public string ToolTipText => ToolTipFor(Channel.Name, DeviceLabel);

    /// <summary>The row's name for a screen reader: the channel, then the device when the row shows one.</summary>
    public string AutomationName => string.IsNullOrEmpty(DeviceLabel) ? Channel.Name : $"{Channel.Name}, {DeviceLabel}";

    /// <summary>
    /// A legend tooltip: <paramref name="channelName"/>, <paramref name="deviceLabel"/> when it is
    /// not empty, and <see cref="ToggleHint"/>, one to a line.
    /// </summary>
    public static string ToolTipFor(string channelName, string? deviceLabel) =>
        string.IsNullOrEmpty(deviceLabel)
            ? $"{channelName}\n{ToggleHint}"
            : $"{channelName}\n{deviceLabel}\n{ToggleHint}";

    /// <summary>
    /// Makes the legend rows for <paramref name="channels"/>, in order. Each row names its device only
    /// when the channels come from more than one device. The caller disposes the rows it replaces.
    /// </summary>
    /// <param name="channels">The input channels the legend shows.</param>
    /// <param name="devices">The connected devices, which supply the friendly name and type.</param>
    public static IReadOnlyList<LegendChannelViewModel> CreateRows(
        IReadOnlyList<IChannel> channels, IEnumerable<IStreamingDevice> devices)
    {
        var showDevice = channels
            .Select(channel => channel.DeviceSerialNo)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Skip(1)
            .Any();
        if (!showDevice)
        {
            return channels.Select(channel => new LegendChannelViewModel(channel)).ToList();
        }

        var deviceList = devices.ToList();
        return channels.Select(channel => RowNamingItsDevice(channel, deviceList)).ToList();
    }

    private static LegendChannelViewModel RowNamingItsDevice(IChannel channel, IReadOnlyList<IStreamingDevice> devices)
    {
        var device = devices.FirstOrDefault(d => DeviceSerials.SameDevice(d.DeviceSerialNo, channel.DeviceSerialNo));
        // A channel whose device has already gone keeps a label from what the channel itself holds:
        // its part number and its serial. ForStored turns the part number ("Nq1") into the type name,
        // so the row keeps the "Nyquist 1 E898" it had while the device was there (issue #816).
        return device != null
            ? new LegendChannelViewModel(channel, device)
            : new LegendChannelViewModel(channel, DeviceLabels.ForStored(channel.DeviceName, channel.DeviceSerialNo));
    }

    private void OnDevicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(IStreamingDevice.ShortLabel)) return;
        var label = DeviceLabels.InPieces(_device!);
        if (label == DeviceParts) return;
        DeviceParts = label;
        OnPropertyChanged(nameof(DeviceParts));
        OnPropertyChanged(nameof(DeviceLabel));
        OnPropertyChanged(nameof(ToolTipText));
        OnPropertyChanged(nameof(AutomationName));
    }

    /// <summary>Whether the row shows the number of its plot: an analog channel, while there is more than one plot.</summary>
    public bool ShowsPlot { get; private set; }

    /// <summary>Tells the row whether Live Graph has more than one plot.</summary>
    internal void SetSplit(bool isSplit)
    {
        if (ShowsPlot == (isSplit && Channel.IsAnalog)) { return; }
        ShowsPlot = !ShowsPlot;
        OnPropertyChanged(nameof(ShowsPlot));
    }

    /// <summary>The user or a profile put the channel on another plot.</summary>
    internal event EventHandler? PlotChanged;

    private void OnChannelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IChannel.Plot))
        {
            PlotChanged?.Invoke(this, EventArgs.Empty);
            return;
        }
        if (e.PropertyName != nameof(IChannel.Name)) return;
        OnPropertyChanged(nameof(ToolTipText));
        OnPropertyChanged(nameof(AutomationName));
    }

    /// <summary>Stops following the channel's and the device's names. Safe to call more than once.</summary>
    public void Dispose()
    {
        if (Channel is INotifyPropertyChanged channelNotifier)
        {
            channelNotifier.PropertyChanged -= OnChannelPropertyChanged;
        }
        if (_device is INotifyPropertyChanged notifier)
        {
            notifier.PropertyChanged -= OnDevicePropertyChanged;
        }
    }

    /// <summary>The channel's value as of the last <see cref="RefreshValue"/>.</summary>
    public string Value { get; private set; }

    /// <summary>
    /// Reads the channel's value again. Raises <c>PropertyChanged</c> only when the shown text
    /// changes, so a steady value costs the UI nothing.
    /// </summary>
    public void RefreshValue()
    {
        var value = ChannelValueFormatter.Format(Channel);
        if (value == Value) return;
        Value = value;
        OnPropertyChanged(nameof(Value));
    }
}

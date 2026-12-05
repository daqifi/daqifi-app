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
public sealed class LegendChannelViewModel : ObservableObject
{
    /// <summary>Creates a row for <paramref name="channel"/> and reads its current value.</summary>
    /// <param name="channel">The channel this row shows.</param>
    /// <param name="deviceLabel">The short device name under the channel name, or null for none.</param>
    public LegendChannelViewModel(IChannel channel, string? deviceLabel = null)
    {
        Channel = channel;
        DeviceLabel = deviceLabel;
        Value = ChannelValueFormatter.Format(channel);
    }

    /// <summary>The channel this row shows.</summary>
    public IChannel Channel { get; }

    /// <summary>
    /// The short name of the channel's device (<see cref="DeviceLabels"/>), or null when the legend
    /// shows one device only, where a device line in every row says nothing (issue #776).
    /// </summary>
    public string? DeviceLabel { get; }

    /// <summary>
    /// Makes the legend rows for <paramref name="channels"/>, in order. Each row names its device only
    /// when the channels come from more than one device.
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
        return channels.Select(channel => new LegendChannelViewModel(channel, LabelFor(channel, deviceList))).ToList();
    }

    private static string LabelFor(IChannel channel, IReadOnlyList<IStreamingDevice> devices)
    {
        var device = devices.FirstOrDefault(d => DeviceSerials.SameDevice(d.DeviceSerialNo, channel.DeviceSerialNo));
        // A channel whose device has already gone keeps a label from what the channel itself holds:
        // its part number and its serial.
        return device != null
            ? DeviceLabels.For(device)
            : DeviceLabels.Compose(null, channel.DeviceName, channel.DeviceSerialNo);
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

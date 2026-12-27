using System;
using Avalonia;
using Avalonia.Controls;

namespace Daqifi.Avalonia.Views;

/// <summary>
/// A channel name and then a <see cref="DeviceNameText"/> with <see cref="DeviceNameText.OneLine"/>,
/// in a row that has the height of one line. When they do not fit, the serial of the device gets its
/// width first, because it tells two devices with one name apart. The channel name and the device
/// name share the rest, and each has an ellipsis (#1429). In a DockPanel, a long channel name took
/// the width that the serial needs.
/// </summary>
public sealed class ChannelAndDevice : Panel
{
    /// <summary>Room for a channel name such as "AI15", before the name of the device gets any.</summary>
    private const double ShortChannelName = 30;

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        var (channel, device) = (Children[0], (DeviceNameText)Children[1]);
        channel.Measure(Size.Infinity);
        device.UseShortSerial = false;
        device.Measure(Size.Infinity);
        if (channel.DesiredSize.Width + device.DesiredSize.Width > availableSize.Width)
        {
            if (SerialWidth() > availableSize.Width / 2)
            {
                device.UseShortSerial = true;
                device.Measure(Size.Infinity);
            }

            var rest = Math.Max(0, availableSize.Width - SerialWidth());
            var deviceName = device.DesiredSize.Width - SerialWidth();
            var share = Math.Max(rest - deviceName, Math.Max(rest / 2, ShortChannelName));
            channel.Measure(new Size(Math.Min(rest, share), double.PositiveInfinity));
            device.Measure(new Size(Math.Max(0, availableSize.Width - channel.DesiredSize.Width), double.PositiveInfinity));
        }

        return new Size(
            channel.DesiredSize.Width + device.DesiredSize.Width,
            Math.Max(channel.DesiredSize.Height, device.DesiredSize.Height));

        double SerialWidth() => device.SerialWidth + device.Margin.Left + device.Margin.Right;
    }

    /// <inheritdoc />
    protected override Size ArrangeOverride(Size finalSize)
    {
        var x = 0d;
        foreach (var child in Children)
        {
            child.Arrange(new Rect(x, 0, child.DesiredSize.Width, finalSize.Height));
            x += child.DesiredSize.Width;
        }

        return finalSize;
    }
}

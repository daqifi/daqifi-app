using CommunityToolkit.Mvvm.ComponentModel;
using Daqifi.Desktop.Channel;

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
    public LegendChannelViewModel(IChannel channel)
    {
        Channel = channel;
        Value = ChannelValueFormatter.Format(channel);
    }

    /// <summary>The channel this row shows.</summary>
    public IChannel Channel { get; }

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

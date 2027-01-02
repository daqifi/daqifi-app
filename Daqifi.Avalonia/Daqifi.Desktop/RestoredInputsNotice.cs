using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.ViewModels;

namespace Daqifi.Desktop;

/// <summary>
/// Says that a connect turned on the inputs of an earlier run of the app, and offers to start clean.
/// One for both shells: Live Graph on the desktop, the start page on the phone.
/// </summary>
/// <remarks>
/// It blocks nothing. It goes away when the user closes it, changes an input, applies a profile or
/// starts a run, and when the board leaves. Use it on the UI thread.
/// </remarks>
public sealed partial class RestoredInputsNotice : ObservableObject
{
    private sealed record Restored(IStreamingDevice Device, List<IChannel> On, List<INotifyPropertyChanged> Watched, Action StartClean)
    {
        /// <summary>The inputs of <see cref="On"/> that Core has turned on. It can hold them back after a connect.</summary>
        public HashSet<IChannel> Landed { get; } = new(On.Where(c => c.IsActive), ReferenceEqualityComparer.Instance);

        /// <summary>Whether the new state of <paramref name="channel"/> is another choice than the one that came back.</summary>
        public bool IsChangedBy(IChannel channel)
        {
            if (!Watched.Contains((INotifyPropertyChanged)channel)) { return false; }
            if (!channel.IsActive) { return Landed.Contains(channel); }
            if (!On.Exists(c => ReferenceEquals(c, channel))) { return true; }

            Landed.Add(channel);
            return false;
        }
    }

    private readonly List<Restored> _restored = [];

    /// <summary>
    /// The sentence, or empty when there is nothing to say. It says "on again" only when every input is on:
    /// until then, and after a command that was refused or lost, it gives the number that is on.
    /// </summary>
    public string Text
    {
        get
        {
            var count = _restored.Sum(r => r.On.Count);
            if (count == 0) { return string.Empty; }
            var on = _restored.Sum(r => r.On.Count(c => c.IsActive));
            var inputs = count == 1 ? "1 input from last time" : $"{count} inputs from last time";
            var devices = _restored.Count == 1 ? string.Empty : $", on {_restored.Count} devices";
            return on == count
                ? $"{inputs} {(count == 1 ? "is" : "are")} on again{devices}."
                : $"Asked for {inputs}{devices}. {on} {(on == 1 ? "is" : "are")} on.";
        }
    }

    /// <summary>True while the notice shows.</summary>
    public bool IsShown => _restored.Count > 0;

    /// <summary>A connect turns on <paramref name="channels"/> of <paramref name="device"/> again. Call it before it does.</summary>
    /// <param name="startClean">What <see cref="StartClean"/> does besides turning the inputs off.</param>
    internal void Add(IStreamingDevice device, IEnumerable<IChannel> channels, Action startClean)
    {
        Drop(r => ReferenceEquals(r.Device, device));
        var restored = new Restored(device, channels.ToList(), device.DataChannels.ToList().OfType<INotifyPropertyChanged>().ToList(), startClean);
        if (restored.On.Count > 0)
        {
            _restored.Add(restored);
            foreach (var channel in restored.Watched) { channel.PropertyChanged += OnChannelChanged; }
        }

        Announce();
    }

    /// <summary>The board <paramref name="serial"/> started a run or left: its set is the one of this run now.</summary>
    internal void Remove(string serial)
    {
        if (Drop(r => string.Equals(r.Device.DeviceSerialNo, serial, StringComparison.OrdinalIgnoreCase))) { Announce(); }
    }

    [RelayCommand]
    internal void Dismiss()
    {
        if (Drop(_ => true)) { Announce(); }
    }

    /// <summary>
    /// Turns off every input of the boards that the notice is about, and gives back the rate that the user chose
    /// when the inputs brought the rate of a profile.
    /// </summary>
    [RelayCommand]
    internal void StartClean()
    {
        var devices = _restored.ConvertAll(r => (r.Device, r.StartClean));
        Dismiss();
        foreach (var (device, startClean) in devices)
        {
            // It refuses a change while it streams, and the logger must keep what it streams.
            if (device is AbstractStreamingDevice { IsStreaming: true }) { continue; }

            ProfilesPaneViewModel.ClearDevice(device);
            startClean();
            AppLogger.Instance.AddBreadcrumb("ui", $"Start clean: every input of {device.LogName()} is off");
        }
    }

    /// <summary>
    /// An input that came back went off, or another one went on: the user has seen the inputs and chose
    /// others. An input that the notice waits for went on: the text changes.
    /// </summary>
    private void OnChannelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(IChannel.IsActive) || sender is not IChannel channel) { return; }

        Drop(r => r.IsChangedBy(channel));
        Announce();
    }

    private bool Drop(Predicate<Restored> which)
    {
        var dropped = _restored.FindAll(which);
        foreach (var restored in dropped)
        {
            _restored.Remove(restored);
            foreach (var channel in restored.Watched) { channel.PropertyChanged -= OnChannelChanged; }
        }

        return dropped.Count > 0;
    }

    private void Announce()
    {
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(IsShown));
    }
}

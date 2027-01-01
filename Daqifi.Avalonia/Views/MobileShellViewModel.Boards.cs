using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Avalonia.Services;
using Daqifi.Core.Device;
using Daqifi.Demo;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using BreadcrumbLevel = Daqifi.Desktop.Common.Loggers.BreadcrumbLevel;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;

namespace Daqifi.Avalonia.Views;

/// <summary>One device that the phone holds: its row in the device selector, and its part in the run.</summary>
public sealed partial class MobileConnectedBoard : ObservableObject
{
    private readonly MobileShellViewModel _shell;

    internal MobileConnectedBoard(MobileShellViewModel shell, AbstractStreamingDevice device, string reconnectHint)
    {
        _shell = shell;
        Device = device;
        ReconnectHint = reconnectHint;
        _name = device.ShortLabel;
    }

    internal AbstractStreamingDevice Device { get; }

    /// <summary>What a lost connection tells the user to tap when no other device is connected.</summary>
    internal string ReconnectHint { get; }

    /// <summary>The rate that each start of this device asks for.</summary>
    internal int RequestedRate { get; set; } = AbstractStreamingDevice.DefaultStreamingFrequency;

    /// <summary>The device's short label, as the device bar shows it.</summary>
    [ObservableProperty]
    private string _name;

    /// <summary>True for the device whose channels and rate Live Graph shows.</summary>
    [ObservableProperty]
    private bool _isSelected;

    /// <summary>The device's part in the stream that runs or starts now, or null.</summary>
    internal BoardRun? Run { get; set; }

    [RelayCommand]
    private void Select() => _shell.SelectBoard(this);
}

/// <summary>The part of one device in a stream: how its samples are counted, plotted and watched.</summary>
internal sealed record BoardRun(
    StreamSilenceWatchdog Watchdog,
    EventHandler SampleHandler,
    OnChannelUpdatedHandler PlotHandler,
    IReadOnlyDictionary<(Daqifi.Core.Channel.ChannelType Type, int Index), ChannelSeries> SeriesByInput,
    string LegendSuffix)
{
    public IEnumerable<ChannelSeries> Series => SeriesByInput.Values;
}

// More than one device on the phone (#761). One device is selected: the device bar, the channel
// picker, the rate and the Device sheet are of that device. A stream runs on all of them.
public partial class MobileShellViewModel
{
    /// <summary>The connected devices, in the order in which they connected.</summary>
    public ObservableCollection<MobileConnectedBoard> Boards { get; } = [];

    /// <summary>The selector shows only when there is something to select.</summary>
    public bool ShowBoardSelector => HasSeveralBoards && ShowChannelSelector;

    internal bool HasSeveralBoards => Boards.Count > 1;

    private MobileConnectedBoard? BoardOf(object? device) => Boards.FirstOrDefault(b => ReferenceEquals(b.Device, device));

    private IEnumerable<MobileConnectedBoard> RunningBoards => Boards.Where(b => b.Run is not null);

    /// <summary>
    /// True while the user adds another device: the screen then shows the scan, the list and the other ways to
    /// connect, although a device is connected. No stream runs or starts then.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsDevice))]
    [NotifyPropertyChangedFor(nameof(ShowDeviceList))]
    [NotifyPropertyChangedFor(nameof(ShowChannelSelector))]
    [NotifyPropertyChangedFor(nameof(ShowBoardSelector))]
    [NotifyPropertyChangedFor(nameof(ShowAddDevice))]
    [NotifyPropertyChangedFor(nameof(ShowChannelSelectionHint))]
    [NotifyPropertyChangedFor(nameof(ShowStatusUnderStart))]
    [NotifyPropertyChangedFor(nameof(PlotPlaceholderTitle))]
    [NotifyPropertyChangedFor(nameof(PlotPlaceholderDetail))]
    [NotifyCanExecuteChangedFor(nameof(StreamToggleCommand))]
    private bool _isAddingDevice;

    partial void OnIsAddingDeviceChanged(bool value) => NotifyConnectCommands();

    /// <summary>True while the screen shows the connected device, and not the ways to connect one.</summary>
    public bool ShowsDevice => IsConnected && !IsAddingDevice;

    /// <summary>ADD DEVICE is on the screen while a device is connected and no run is on or starting.</summary>
    public bool ShowAddDevice => ShowsDevice && !IsDeviceSetupLockedByRun;

    internal const string AddNeedsStreamToApp =
        "Log to device works with one device. Tap the device above and set the logging mode to Stream to app, then add the other device.";

    /// <summary>Shows the ways to connect another device, and searches for one at once.</summary>
    [RelayCommand]
    private void AddDevice()
    {
        if (!ShowAddDevice) { return; }
        if (IsLogToDeviceMode)
        {
            Status = AddNeedsStreamToApp;
            return;
        }

        AppLogger.Instance.AddBreadcrumb("ui", "Tapped Add device");
        // The list needs the place.
        SignalLab.IsOpen = false;
        CloseDeviceSheet();
        IsAddingDevice = true;
        if (!IsScanning) { ScanCommand.Execute(null); }
    }

    [RelayCommand]
    private void CancelAddDevice() => CloseAddDevice();

    /// <summary>Goes back to the connected device. Returns true when the list was open (the Android Back gesture).</summary>
    internal bool CloseAddDevice()
    {
        if (!IsAddingDevice) { return false; }
        if (IsScanning) { EndScanSweep(); }
        IsAddingDevice = false;
        // A connect that still runs reports its result itself.
        if (!_connecting) { Status = ""; }
        return true;
    }

    /// <summary>Shows another connected device. Not during a run: the picker of the rate is then of this one.</summary>
    internal void SelectBoard(MobileConnectedBoard board)
    {
        if (board.IsSelected || IsDeviceSetupLockedByRun || !Boards.Contains(board)) { return; }
        AppLogger.Instance.AddBreadcrumb("ui", $"Selected device {board.Name}");
        ShowBoard(board);
        Status = "";
    }

    private void ShowBoard(MobileConnectedBoard board)
    {
        _connected = board.Device;
        foreach (var other in Boards) { other.IsSelected = ReferenceEquals(other, board); }
        ShowRateOnPicker(board.RequestedRate);
        ListChannelToggles(board.Device);
        ShowDeviceIdentity(board.Device);
        CloseDeviceSheet();
        RaiseLoggingModeChanged();
    }

    private void OnBoardsChanged()
    {
        OnPropertyChanged(nameof(HasSeveralBoards));
        OnPropertyChanged(nameof(ShowBoardSelector));
    }

    /// <summary>The same device, over the same link or over the other one.</summary>
    private MobileConnectedBoard? SameBoard(AbstractStreamingDevice device)
    {
        var identity = DeviceIdentity.Create(device.DeviceSerialNo, device.MacAddress);
        return identity.IsEmpty
            ? null
            : Boards.FirstOrDefault(b => !ReferenceEquals(b.Device, device) &&
                DeviceIdentity.Create(b.Device.DeviceSerialNo, b.Device.MacAddress).Matches(identity));
    }

    /// <summary>
    /// The connected device that <paramref name="endpoint"/> is. A Nyquist takes one connection, so a second one to
    /// it would only fail, or take the board away from this app.
    /// </summary>
    private MobileConnectedBoard? BoardAt(string endpoint) => Boards.FirstOrDefault(b =>
        EndpointKey(b.Device) == endpoint || (b.Device is DemoDevice && endpoint == DemoBoard.Name));

    private static string AlreadyConnected(MobileConnectedBoard board) => $"{board.Name} is already connected.";

    /// <summary>
    /// Lets go of one device while others stay connected. A run goes on with the others; the caller has checked that
    /// there are some.
    /// </summary>
    private void DropBoard(MobileConnectedBoard board)
    {
        RememberChannelSet(board.Device);
        LeaveRun(board);
        Boards.Remove(board);
        if (board.IsSelected) { ShowBoard(Boards[0]); }
        // A restart that waits for a channel change would start with a set that was made for all of them.
        CancelChannelChangeWait();
        OnBoardsChanged();
        ReleaseDevice(board.Device);
    }

    /// <summary>Takes <paramref name="board"/> out of the run: its samples and its traces.</summary>
    private void LeaveRun(MobileConnectedBoard board)
    {
        if (board.Run is not { } run) { return; }
        lock (_countedChannels)
        {
            board.Run = null;
            run.Watchdog.Stop();
            foreach (var channel in _countedChannels.Where(c => ReferenceEquals(c.Value, run)).Select(c => c.Key).ToList())
            {
                Uncount(channel, run);
                _countedChannels.Remove(channel);
            }
        }

        // Without samples, an alarm of this device would say until the stop that its signal is past the limit.
        SignalLab.Alarms.EndRunOf(board.Device.DeviceSerialNo);
        foreach (var series in run.Series) { Series.Remove(series); }
        RemoveMathTraces(board.Device.DeviceSerialNo);
        _runChannelCount = Math.Max(0, _runChannelCount - run.SeriesByInput.Count);
    }

    /// <summary>The connection of <paramref name="board"/> is gone. The run goes on with the other devices.</summary>
    private void LoseBoard(MobileConnectedBoard board, string? reason = null)
    {
        if (!HasSeveralBoards)
        {
            HandleConnectionLost(reason);
            return;
        }

        reason = board.Device.LostToOtherProgram switch
        {
            OtherProgramUse.Known => "is in use by another program",
            OtherProgramUse.SdCard => "is recording to its SD card",
            OtherProgramUse.Possible => "gave no clear answer",
            _ => reason
        };
        var what = reason is null ? $"Lost connection to {board.Name}" : $"{board.Name} {reason}";
        AppLogger.Instance.AddBreadcrumb("device", $"Connection lost: {board.Name}", BreadcrumbLevel.Error);
        GoOnWithout(board, what, drop: true);
    }

    /// <summary>The device sends nothing more, but it is still connected.</summary>
    private void LoseStreamOf(MobileConnectedBoard board, string reason = "stopped sending data")
    {
        if (!RunningBoards.Any(b => !ReferenceEquals(b, board)))
        {
            HandleStreamLost();
            return;
        }

        AppLogger.Instance.AddBreadcrumb(
            "streaming", $"Stream of {board.Name} lost: {reason}", BreadcrumbLevel.Warning);
        GoOnWithout(board, $"{board.Name} {reason}", drop: false);
    }

    /// <summary>
    /// The device in a legend entry, after the name of the channel, because a long entry loses its end: the name that
    /// the user gave it, or else the last four characters of its serial, which tell two boards of one type apart.
    /// </summary>
    private static string LegendName(AbstractStreamingDevice device) =>
        string.IsNullOrWhiteSpace(device.FriendlyName) ? device.ShortLabel.Split(' ')[^1] : device.FriendlyName;

    /// <summary>
    /// The colour of a trace. AI0 of each device has the same default colour, and two traces of one colour cannot be
    /// told apart, so a colour that is on the plot already gets lighter for the next device. Only here: the
    /// channel, its tile and the recording keep the colour of the channel (#433).
    /// </summary>
    internal static uint UnusedColor(uint argb, HashSet<uint> used)
    {
        while (!used.Add(argb))
        {
            var lighter = Lighter(argb);
            if (lighter == argb) { break; }
            argb = lighter;
        }
        return argb;

        static uint Lighter(uint color)
        {
            var result = color & 0xFF000000;
            for (var shift = 0; shift <= 16; shift += 8)
            {
                var part = (color >> shift) & 0xFF;
                result |= (part + (255 - part + 1) / 2) << shift;
            }
            return result;
        }
    }

    /// <summary>
    /// Gives the trace of <paramref name="channel"/> the name and the colour that the channel has now: the user can
    /// change both in the Channels tab while the stream runs.
    /// </summary>
    private void FollowChannel(IChannel channel, BoardRun run)
    {
        if (!run.SeriesByInput.TryGetValue((channel.Type, channel.Index), out var series)) { return; }
        series.Name = channel.Name + run.LegendSuffix;
        var color = SeriesColorArgb(channel);
        if (color == series.ChannelColorArgb) { return; }
        series.ChannelColorArgb = color;
        series.ColorArgb = UnusedColor(color, [.. Series.Where(other => other != series).Select(other => other.ColorArgb)]);
    }

    private void GoOnWithout(MobileConnectedBoard board, string what, bool drop)
    {
        var wasInRun = board.Run is not null;
        var othersRun = RunningBoards.Any(b => !ReferenceEquals(b, board));
        if (wasInRun && !othersRun)
        {
            EndRecording($"{what}, so the recording stopped.");
            StopCountingSamples();
            IsStreaming = false;
        }

        if (drop) { DropBoard(board); }
        else { LeaveRun(board); }

        // The status line now says why the data stopped, so the next poll must not put the run status over it.
        _stallWarningShown = false;
        if (!IsStreaming)
        {
            Status = drop ? $"{what}. To connect it again, tap Add device." : $"{what}.";
            return;
        }

        var goesOn = IsRecording ? "The recording" : "The stream";
        var details = $"{what}. {goesOn} goes on without it. To use it again, stop, " +
            (drop ? "connect it with Add device, and start again." : "and start again.");
        Status = $"{what}. {goesOn} goes on without it.";
        // Over the plot too: in landscape the status is hidden during a stream.
        RecordingSaved = false;
        _recordingNotice = WithSavingNotice(Status, details);
        RecordingOutcome = _recordingNotice.Summary;
    }
}

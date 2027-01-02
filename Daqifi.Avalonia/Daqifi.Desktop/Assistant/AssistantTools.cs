using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Daqifi.SignalLab;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Assistant;

/// <summary>
/// What an assistant can do in the app. Each tool does what a button of the app does, with the same rules. A call comes on
/// any thread; what it changes, it changes on the UI thread.
/// </summary>
internal sealed partial class AssistantTools(DaqifiViewModel shell, AssistantViewModel access)
{
    private const string NoBoard =
        "No board is connected. Ask the person to connect one (show_connect_window opens the window), or use connect_demo_board for a try without hardware.";

    private async Task<T> OnUi<T>(Func<Task<T>> work)
    {
        Task<T>? running = null;
        await access.UiThread.InvokeAsync(() => running = work()).ConfigureAwait(false);
        return await running!.ConfigureAwait(false);
    }

    private Task<T> OnUi<T>(Func<T> read) => OnUi(async () =>
    {
        await Task.CompletedTask;
        return read();
    });

    /// <summary>An action, on the UI thread. See <see cref="AssistantViewModel.RunWorkAsync"/>.</summary>
    private Task<object> Work(string action, Func<AssistantWork, Task<(string, TestRun?)>> run, CancellationToken cancellationToken) =>
        OnUi(() => access.RunWorkAsync(action, run, cancellationToken));

    // The connected boards and their channels

    private sealed record LiveChannel(string Id, IChannel Channel, IStreamingDevice Device)
    {
        public string? Unit => Channel.Type == ChannelType.Digital ? RecordedChannel.DIGITAL_UNIT
            : Channel.AppliesScaling ? (Channel.ScaledUnit is { Length: > 0 } unit ? unit : null)
            : RecordedChannel.VOLTS;
    }

    private List<LiveChannel> LiveChannels()
    {
        var all = shell.ConnectedDevices.SelectMany(d => d.DataChannels.ToList().Select(c => (Device: d, Channel: c))).ToList();
        var ids = IdsOf([.. all.Select(c => (DeviceLabels.For(c.Device), c.Channel.Name, c.Channel.PhysicalName))]);
        return [.. all.Zip(ids, (c, id) => new LiveChannel(id, c.Channel, c.Device))];
    }

    /// <summary>The name of a channel when it is the only one with it. If not, the pin or the board comes with it.</summary>
    private static IReadOnlyList<string> IdsOf(IReadOnlyList<(string Board, string Name, string? Input)> channels)
    {
        var hasName = channels.GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var onBoard = channels.GroupBy(c => (c.Board, c.Name.ToUpperInvariant())).ToDictionary(g => g.Key, g => g.Count());
        return [.. channels.Select(c =>
            hasName[c.Name] == 1 ? c.Name
            : onBoard[(c.Board, c.Name.ToUpperInvariant())] == 1 || c.Input is null ? $"{c.Board}: {c.Name}"
            : $"{c.Board}: {c.Name} ({c.Input})")];
    }

    private static T Find<T>(string id, IReadOnlyList<T> all, Func<T, string> idOf, string what)
    {
        var found = all.Where(c => string.Equals(idOf(c), id.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        return found.Count == 1 ? found[0]
            : throw new AssistantRefusal($"There is no {what} '{id}'. There is: {string.Join(", ", all.Take(40).Select(idOf))}.");
    }

    private LiveChannel FindLive(string id, IReadOnlyList<LiveChannel> all)
    {
        if (all.Count == 0) { throw new AssistantRefusal(NoBoard); }
        // The pin too, when one board has it: a person says AI0 also after they gave it a name.
        var byInput = all.Where(c => string.Equals(c.Channel.PhysicalName, id.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        return byInput.Count == 1 && !all.Any(c => string.Equals(c.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
            ? byInput[0]
            : Find(id, all, c => c.Id, "channel");
    }

    private IStreamingDevice FindBoard(string? board)
    {
        if (shell.ConnectedDevices.Count == 0) { throw new AssistantRefusal(NoBoard); }
        if (board is null && shell.ConnectedDevices.Count > 1) { throw new AssistantRefusal($"Say which board: {string.Join(", ", shell.ConnectedDevices.Select(DeviceLabels.For))}."); }
        return board is null ? shell.ConnectedDevices[0] : Find(board, shell.ConnectedDevices, DeviceLabels.For, "board");
    }

    public Task<object> GetStatusAsync() => OnUi<object>(() =>
    {
        var state = shell.IsStartingRun ? AppState.Starting
            : shell.IsRecording && !shell.IsLogToDeviceMode ? AppState.Recording
            : shell.IsPreviewing ? AppState.LiveView
            : shell.IsLogging ? AppState.LoggingToSdCard : AppState.Idle;
        return new AppStatus
        {
            AppVersion = AppVersion.Semantic,
            State = state,
            RunningFor = state is AppState.Recording or AppState.LiveView ? shell.LoggingElapsed : null,
            IsRecordingOfAssistant = state == AppState.Recording ? access.OwnsRecording : null,
            Page = shell.SelectedIndex switch
            {
                DaqifiViewModel.LiveGraphTabIndex => "live_graph",
                DaqifiViewModel.LoggedDataTabIndex => "logged_data",
                DaqifiViewModel.ChannelsTabIndex => "channels",
                DaqifiViewModel.DevicesTabIndex => "devices",
                _ => "profiles",
            },
            Boards = [.. shell.ConnectedDevices.Select(d => new BoardInfo
            {
                Board = DeviceLabels.For(d),
                Connection = d is Demo.DemoDevice ? "demo" : d.ConnectionType.ToString().ToLowerInvariant(),
                IsDemo = d is Demo.DemoDevice,
                Firmware = d.DeviceVersion,
                SampleRateHz = d.RunningStreamingFrequency,
                MaxSampleRateHz = d.MaxStreamingFrequency,
            })],
            ChannelsOn = [.. LiveChannels().Where(c => c.Channel.IsActive).Select(c => c.Id)],
            Action = access.WorkStatus,
            Hint = shell.ConnectedDevices.Count == 0 ? NoBoard : null,
        };
    });

    public Task<object> ListChannelsAsync(ListChannelsArgs args) => OnUi<object>(() =>
    {
        var all = LiveChannels();
        if (all.Count == 0) { throw new AssistantRefusal(NoBoard); }
        return new ChannelList([.. all.Where(c => c.Channel.IsActive || !args.OnlyOn).Select(c => new ChannelInfo
        {
            Id = c.Id,
            Name = c.Channel.Name,
            Board = DeviceLabels.For(c.Device),
            Input = c.Channel.PhysicalName,
            Kind = $"{(c.Channel.Type == ChannelType.Digital ? "digital" : "analog")}_{(c.Channel.IsOutput ? "output" : "input")}",
            IsOn = c.Channel.IsActive,
            Unit = c.Unit,
            Level = c.Channel is { IsOutput: true, Type: ChannelType.Digital, IsLevelUnknown: false } ? LevelOf(c.Channel.IsDigitalOn) : null,
        })]);
    });

    public Task<object> ReadValuesAsync(ChannelsArgs args) => OnUi<object>(() =>
    {
        if (!shell.IsLogging || shell.IsLogToDeviceMode) { throw new AssistantRefusal("No live values now. Call start_live_view first."); }
        var all = LiveChannels();
        var wanted = args.Channels is { Length: > 0 } ids ? [.. ids.Select(id => FindLive(id, all))] : all.Where(c => StreamedInputs.IsStreamedInput(c.Channel) && c.Channel.IsActive).ToList();
        return new ChannelValues(
            [.. wanted.Select(c => new ChannelValue(c.Id, c.Channel.IsActive && c.Channel.ActiveSample is { } sample ? Short(sample.Value) : null, c.Unit))],
            shell.StreamStallMessage is { Length: > 0 } stall ? stall
                : shell.IsWaitingForFirstSample ? "No value came yet. Try again in a second."
                : wanted.Any(c => !c.Channel.IsActive) ? "A channel with no value is off. Turn it on with set_channels." : null);
    });

    public Task<object> ListAlarmsAsync() => OnUi<object>(() => new AlarmList([.. Alarms.Alarms.Select((alarm, i) => Describe(alarm, i))]));

    public Task<object> CheckActionAsync(CheckActionArgs args, CancellationToken cancellationToken) =>
        OnUi(() => access.CheckWorkAsync(args.ActionId, cancellationToken));

    private AlarmsViewModel Alarms => shell.SignalLab?.Alarms ?? throw new AssistantRefusal("The app is still starting. Try again in a second.");

    private static AlarmInfo Describe(AlarmViewModel alarm, int index) =>
        new($"alarm-{index + 1}", alarm.Name, alarm.Limit, alarm.Actions is { Length: > 0 } does ? does : null, alarm.IsOn, alarm.IsActive, alarm.State.Count);

    private static OutputLevel LevelOf(bool isHigh) => isHigh ? OutputLevel.High : OutputLevel.Low;

    private static string Written(OutputLevel level) => level == OutputLevel.High ? "HIGH" : "LOW";

    /// <summary>Seven digits: more than any board measures, and a third of what a double writes.</summary>
    private static double? Short(double value)
    {
        if (!double.IsFinite(value)) { return null; }
        return value == 0 ? 0 : double.Parse(value.ToString("G7", System.Globalization.CultureInfo.InvariantCulture), System.Globalization.CultureInfo.InvariantCulture);
    }
}

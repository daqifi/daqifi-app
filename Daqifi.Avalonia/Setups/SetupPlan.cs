using System.Globalization;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.SignalLab;

namespace Daqifi.Setups;

/// <summary>
/// What a setup does to one board and to the lab, with the inputs, the levels and the unit that the user chose. The page
/// shows <see cref="Changes"/> and applies the same plan, so the two cannot differ.
/// </summary>
internal sealed class SetupPlan
{
    private readonly ApplicationSetup _setup;
    private readonly IStreamingDevice _device;
    private readonly bool _isFahrenheit;
    private readonly SignalLabViewModel? _lab;
    private readonly List<IChannel> _channels;
    private readonly List<SetupAlarmRow> _alarms;
    private readonly List<SetupMath> _math;
    private readonly List<AlarmViewModel> _alarmsToTurnOff;
    private readonly List<MathChannelViewModel> _mathToHide;

    /// <param name="inputs">The inputs of the setup, each with its channel of the board.</param>
    /// <param name="lab">The alarms and the math channels of the app, or null while there are none.</param>
    public SetupPlan(
        ApplicationSetup setup, IStreamingDevice device, IEnumerable<SetupInputRow> inputs, IEnumerable<SetupAlarmRow> alarms, bool isFahrenheit,
        SignalLabViewModel? lab)
    {
        (_setup, _device, _isFahrenheit, _lab) = (setup, device, isFahrenheit, lab);
        _channels = device.DataChannels.ToList();
        Used = [.. inputs.Where(r => r.IsUsed)];
        _alarms = [.. alarms.Where(a => a.IsChosen && a.Input.IsUsed)];
        _math = [.. setup.Math.Where(m => setup.TryReadFormula(m, out var signals, out _) && signals.All(i => Used.Exists(r => r.Input == i)))];
        _alarmsToTurnOff = [.. (lab?.Alarms.Alarms ?? []).Where(IsInTheWay)];
        _mathToHide = [.. (lab?.Math.Channels ?? []).Where(IsInTheWay)];
    }

    /// <summary>The inputs that the setup turns on.</summary>
    public List<SetupInputRow> Used { get; }

    private int Rate => Math.Min(_setup.Rate, _device.MaxStreamingFrequency);

    /// <summary>One line for each change, for the user.</summary>
    public List<string> Changes()
    {
        List<string> lines = [];
        if (Used.Count > 0) { lines.Add($"Turns on {Joined(Used.Select(r => r.Title.Replace("  ", " ")))}."); }
        var off = _channels.Where(c => c.IsActive && Used.All(r => !ReferenceEquals(r.Channel, c))).Select(Labeled).ToList();
        if (off.Count > 0) { lines.Add($"Turns off {Joined(off)}."); }
        foreach (var row in Used)
        {
            var channel = row.Channel!;
            if (channel.Name != channel.PhysicalName && channel.Name != row.Input.Name) { lines.Add($"Renames {Labeled(channel)} to {row.Input.Name}."); }
            if (channel.IsScalingActive && channel.ScaleExpression != (ScaleOf(row) ?? string.Empty)) { lines.Add($"Replaces the scaling of {channel.PhysicalName}, which is {channel.ScaleExpression} now."); }
        }

        lines.Add(Rate == _device.StreamingFrequency ? $"Keeps {Counted(Rate)}." : $"Sets {Counted(Rate)}. It is {_device.StreamingFrequency.ToString("N0", CultureInfo.CurrentCulture)} now.");
        if (Rate < _setup.Rate) { lines.Add($"The setup is made for {Counted(_setup.Rate)}, but this board can't go that fast."); }
        foreach (var profile in LoggingManager.Instance.SubscribedProfiles.Where(p => p.IsProfileActive)) { lines.Add($"Turns off the profile {profile.Name}, which stays in the list."); }
        foreach (var math in _math)
        {
            var known = _lab?.Math.Channels.FirstOrDefault(c => MathChannelsViewModel.IsPut(c, math.Name, math.Formula, _device.DeviceSerialNo));
            if (known is null) { lines.Add($"Adds the math channel {math.Name}."); }
            else if (!known.IsVisible) { lines.Add($"Shows the math channel {known.Name} again."); }
        }

        var added = _alarms.Count(a => _lab?.Alarms.Alarms.Any(known => known.IsOn && IsSame(a, known.Definition)) != true);
        if (added > 0) { lines.Add(added == 1 ? "Adds 1 alarm." : $"Adds {added} alarms."); }
        foreach (var alarm in _alarmsToTurnOff) { lines.Add($"Turns off your alarm {alarm.Name} {alarm.LimitInText}, because its input has other values after this."); }
        foreach (var math in _mathToHide) { lines.Add($"Hides your math channel {math.Name}, because its inputs have other values after this."); }
        lines.Add("Switches no output on.");
        return lines;
    }

    /// <summary>The alarms to add. Returns the first one whose level is not a number, or null.</summary>
    public SetupAlarmRow? TryReadAlarms(out List<AlarmDefinition> alarms)
    {
        alarms = [];
        foreach (var row in _alarms)
        {
            if (!LabFormat.TryRead(row.Level, out var level)) { return row; }
            alarms.Add(new AlarmDefinition(KeyOf(row.Input.Channel!), row.Input.Input.Name, row.Alarm.Kind, level, row.Back));
        }

        return null;
    }

    /// <summary>Call it before the board changes, so that no alarm sees a value with the new scale and the old limit.</summary>
    public void ChangeLab(List<AlarmDefinition> alarms)
    {
        if (_lab is null) { return; }
        _lab.Alarms.TurnOff(_alarmsToTurnOff);
        _lab.Alarms.Add(alarms);
        _lab.Math.Hide(_mathToHide);
        foreach (var channel in _math) { _lab.Math.Put(channel.Name, channel.Formula, Used[0].Channel!.DeviceSerialNo); }
    }

    public Profile Profile() => new()
    {
        Name = FreeName(_setup.Name, LoggingManager.Instance.SubscribedProfiles.Select(p => p.Name)),
        ProfileId = Guid.NewGuid(),
        CreatedOn = DateTime.Now,
        Devices =
        [
            new ProfileDevice
            {
                DeviceName = _device.Name,
                DevicePartName = _device.DevicePartNumber,
                FriendlyName = _device.FriendlyName,
                DeviceSerialNo = _device.DeviceSerialNo,
                MacAddress = _device.MacAddress,
                SamplingFrequency = Rate,
                Channels = [.. Used.Select(ChannelOf)],
            },
        ],
    };

    private ProfileChannel ChannelOf(SetupInputRow row)
    {
        var (input, channel) = (row.Input, row.Channel!);
        var unit = _isFahrenheit && input.Unit == Temperature.Celsius ? Temperature.Fahrenheit : input.Unit;
        return new ProfileChannel
        {
            Name = input.Name,
            Type = channel.TypeString,
            Index = channel.Index,
            IsChannelActive = true,
            SerialNo = channel.DeviceSerialNo,
            // The colour is not a part of the application, so the one of the user stays.
            Settings = new ChannelUserSettings(input.Name, ScaleOf(row), input.Scale is not null,
                ConnectionManager.AllChannelSettingsOf(channel).Color, input.Scale is null || unit.Length == 0 ? null : unit),
        };
    }

    private string? ScaleOf(SetupInputRow row) =>
        _isFahrenheit && row.Input is { Unit: Temperature.Celsius, Scale: { } scale } ? $"({scale}) * 1.8 + 32" : row.Input.Scale;

    /// <summary>
    /// A math channel of this board that is not in the setup. The flow of a water meter would show a wrong value on
    /// the graph of a freezer.
    /// </summary>
    private bool IsInTheWay(MathChannelViewModel math) => math.IsVisible
        && !_math.Exists(m => MathChannelsViewModel.IsPut(math, m.Name, m.Formula, _device.DeviceSerialNo))
        && _channels.Exists(c => c.DeviceSerialNo == math.Definition.Device);

    /// <summary>
    /// An alarm on an input of the setup, or on a math channel of this board: its signal has another scale after
    /// this. One with an output would switch it for no reason.
    /// </summary>
    private bool IsInTheWay(AlarmViewModel alarm)
    {
        if (!alarm.IsOn || _alarms.Exists(r => IsSame(r, alarm.Definition))) { return false; }
        var signal = alarm.Definition.Signal;
        return Used.Exists(r => KeyOf(r.Channel!) == signal)
            || (_channels.Exists(c => c.DeviceSerialNo == signal.DeviceSerial) && _channels.TrueForAll(c => c.PhysicalName != signal.Name));
    }

    /// <summary>The setup adds the same alarm, and this one does nothing more than that.</summary>
    private static bool IsSame(SetupAlarmRow row, AlarmDefinition alarm) => alarm is { Output: null, StartsRecording: false }
        && KeyOf(row.Input.Channel!) == alarm.Signal && row.Alarm.Kind == alarm.Kind
        && LabFormat.TryRead(row.Level, out var level) && level == alarm.Level && row.Back == alarm.Hysteresis;

    internal static SignalKey KeyOf(IChannel channel) => new(channel.DeviceSerialNo, channel.PhysicalName);

    internal static string Labeled(IChannel channel) => channel.Name == channel.PhysicalName ? channel.Name : $"{channel.PhysicalName} {channel.Name}";

    internal static string FreeName(string name, IEnumerable<string> names)
    {
        var taken = names.ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        return Enumerable.Range(1, int.MaxValue).Select(n => n == 1 ? name : $"{name} ({n})").First(n => !taken.Contains(n));
    }

    private static string Counted(int rate) => rate == 1 ? "1 sample a second" : $"{rate.ToString("N0", CultureInfo.CurrentCulture)} samples a second";

    private static string Joined(IEnumerable<string> names) => string.Join(", ", names);
}

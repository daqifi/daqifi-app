using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.Setups;

/// <summary>One input of the setup on the screen.</summary>
public sealed partial class SetupInputRow(SetupInput input) : ObservableObject
{
    public SetupInput Input { get; } = input;

    public string Title => $"{Input.Terminal}  {Input.Name}";

    /// <summary>Whether the user wants it.</summary>
    [ObservableProperty]
    private bool _isChosen = !input.IsExtra;

    /// <summary>Why the board cannot have it, or an empty text.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChoose), nameof(Detail))]
    private string _problem = string.Empty;

    public bool CanChoose => Problem.Length == 0;

    public string Detail => CanChoose ? Input.Sensor : Problem;

    /// <summary>The channel of the board, or null.</summary>
    internal IChannel? Channel { get; set; }

    internal bool IsUsed => IsChosen && CanChoose && Channel is not null;
}

/// <summary>One alarm of the setup on the screen, with a level that the user can change.</summary>
public sealed partial class SetupAlarmRow(SetupAlarm alarm, SetupInputRow input) : ObservableObject
{
    public SetupAlarm Alarm { get; } = alarm;

    internal SetupInputRow Input { get; } = input;

    [ObservableProperty]
    private bool _isChosen = true;

    /// <summary>Its input is used. An alarm with no input shows nothing.</summary>
    [ObservableProperty]
    private bool _isShown = input.IsUsed;

    [ObservableProperty]
    private string _level = Written(alarm.Level);

    [ObservableProperty]
    private string _unit = input.Input.Unit;

    public string Title => $"{Input.Input.Name} {(Alarm.Kind == AlarmKind.Above ? "above" : "below")}";

    public string SpokenLevel => $"Level of the alarm {Title}";

    internal double Back { get; set; } = alarm.Back;

    internal void Convert(bool toFahrenheit)
    {
        if (Input.Input.Unit != Temperature.Celsius) { return; }
        Unit = toFahrenheit ? Temperature.Fahrenheit : Temperature.Celsius;
        Back = toFahrenheit ? Alarm.Back * 1.8 : Alarm.Back;
        if (LabFormat.TryRead(Level, out var level)) { Level = Written(toFahrenheit ? level * 1.8 + 32 : (level - 32) / 1.8); }
    }

    private static string Written(double value) => System.Math.Round(value, 6).ToString("G10", CultureInfo.CurrentCulture);
}

internal static class Temperature
{
    public const string Celsius = "°C";
    public const string Fahrenheit = "°F";
}

/// <summary>
/// The one-click setups: the list, a setup with what it changes, and a form to save the settings of the board as a
/// setup. A setup becomes a profile of the board and alarms, so after that it is like settings that the user made. It
/// switches no output, and it turns off the alarms that would look at other values than before.
/// </summary>
/// <param name="activate">
/// Saves and activates a profile. It runs the action after it is sure that it can, and before the board changes.
/// </param>
public sealed partial class SetupsViewModel(SetupLibrary library, Func<Profile, Action, SetupResult> activate) : ObservableObject
{
    private const string SampleUnit = "samples a second";

    /// <summary>The alarms and the math channels of the app, or null while there are none.</summary>
    public Func<SignalLabViewModel?> Lab { get; set; } = static () => null;

    public ObservableCollection<SetupEntry> Entries { get; } = [];

    public ObservableCollection<SetupInputRow> Inputs { get; } = [];

    public ObservableCollection<SetupAlarmRow> Alarms { get; } = [];

    /// <summary>What changes on the board and in the app when the user applies it.</summary>
    public ObservableCollection<string> Changes { get; } = [];

    public ObservableCollection<LabChoice<IStreamingDevice>> Devices { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsListShown), nameof(IsSetupShown), nameof(IsFormShown), nameof(HasBar), nameof(NeedsDevice))]
    private bool _isOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsListShown), nameof(IsSetupShown), nameof(Setup), nameof(HasWiring), nameof(HasNotes), nameof(HasTemperature), nameof(HasAlarms), nameof(HasBar), nameof(NeedsDevice))]
    private SetupEntry? _selected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsListShown), nameof(IsSetupShown), nameof(IsFormShown), nameof(HasBar), nameof(NeedsDevice))]
    private bool _isSaving;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyCommand))]
    private LabChoice<IStreamingDevice>? _device;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDevice), nameof(HasDeviceChoice), nameof(NeedsDevice))]
    private int _deviceCount;

    /// <summary>The chosen board left while this page was open. The page then takes no other board by itself.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDeviceChoice))]
    private bool _isDeviceLost;

    [ObservableProperty]
    private bool _isFahrenheit;

    /// <summary>Why the last press did nothing, or an empty text.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProblem), nameof(HasBar))]
    private string _problem = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeleteText))]
    private bool _isAskingDelete;

    [ObservableProperty]
    private string _newName = string.Empty;

    [ObservableProperty]
    private string _newSummary = string.Empty;

    /// <summary>How to wire it, in the words of the user. One note for each line.</summary>
    [ObservableProperty]
    private string _newNotes = string.Empty;

    /// <summary>A setup is on. The text says what to do next.</summary>
    public event Action<string>? Applied;

    /// <summary>Another page shows.</summary>
    public event Action? PageChanged;

    public bool IsListShown => IsOpen && Selected is null && !IsSaving;

    public bool IsSetupShown => IsOpen && Selected is not null && !IsSaving;

    public bool IsFormShown => IsOpen && IsSaving;

    public ApplicationSetup? Setup => Selected?.Setup;

    public bool HasWiring => Setup?.Wiring.Count > 0;

    public bool HasNotes => Setup?.Notes.Count > 0;

    public bool HasAlarms => Setup?.Alarms.Count > 0;

    /// <summary>A formula of a math channel is for one unit, so a setup with one keeps the unit that it has.</summary>
    public bool HasTemperature => Setup is { Math.Count: 0 } setup && setup.Inputs.Any(i => i.Unit == Temperature.Celsius && i.Scale is not null);

    public bool HasDevice => DeviceCount > 0;

    /// <summary>The user chooses the board: there are some, or the chosen one left and only another one is there.</summary>
    public bool HasDeviceChoice => DeviceCount > 1 || (DeviceCount > 0 && IsDeviceLost);

    public bool HasProblem => Problem.Length > 0;

    public bool NeedsDevice => IsSetupShown && !HasDevice;

    /// <summary>The bar under the page has a button, or a problem.</summary>
    public bool HasBar => !IsListShown || HasProblem;

    public string DeleteText => IsAskingDelete ? "DELETE IT?" : "DELETE";

    [RelayCommand]
    private void Open()
    {
        Problem = string.Empty;
        Selected = null;
        IsSaving = false;
        ListEntries();
        RefreshDevices(isNewPage: true);
        IsOpen = true;
    }

    /// <summary>One page back, and from the list to the profiles.</summary>
    [RelayCommand]
    private void GoBack()
    {
        Problem = string.Empty;
        if (IsSaving) { IsSaving = false; }
        else if (Selected is not null) { Selected = null; }
        else { IsOpen = false; }
        PageChanged?.Invoke();
    }

    [RelayCommand]
    private void Select(SetupEntry entry)
    {
        Problem = string.Empty;
        IsAskingDelete = IsFahrenheit = false;
        foreach (var row in Inputs) { row.PropertyChanged -= OnRowChanged; }
        foreach (var row in Alarms) { row.PropertyChanged -= OnRowChanged; }
        Inputs.Clear();
        Alarms.Clear();
        foreach (var input in entry.Setup.Inputs)
        {
            var row = new SetupInputRow(input);
            row.PropertyChanged += OnRowChanged;
            Inputs.Add(row);
        }

        foreach (var alarm in entry.Setup.Alarms)
        {
            var row = new SetupAlarmRow(alarm, Inputs.First(i => i.Input.Terminal == alarm.Input));
            row.PropertyChanged += OnRowChanged;
            Alarms.Add(row);
        }

        Selected = entry;
        RefreshDevices(isNewPage: true);
        PageChanged?.Invoke();
    }

    /// <summary>A board came or went.</summary>
    public void RefreshDevices() => RefreshDevices(isNewPage: false);

    private void RefreshDevices(bool isNewPage)
    {
        var connected = ConnectionManager.Instance.ConnectedDevices.ToList();
        var chosen = Device?.Value;
        if (!connected.SequenceEqual(Devices.Select(d => d.Value), ReferenceEqualityComparer.Instance))
        {
            Devices.Clear();
            foreach (var device in connected) { Devices.Add(new LabChoice<IStreamingDevice>(device, device.DeviceDisplayName)); }
        }

        DeviceCount = Devices.Count;
        var same = Devices.FirstOrDefault(d => ReferenceEquals(d.Value, chosen));
        var isLostNow = !isNewPage && !IsListShown && chosen is not null && same is null;
        IsDeviceLost = isLostNow || (IsDeviceLost && !isNewPage);
        // With two boards the user must say which one. A wrong guess would change a board that does other work.
        Device = same ?? (Devices is [var only] && !IsDeviceLost ? only : null);
        if (isLostNow) { Problem = "The board is not connected any more. Choose a board."; }
        RefreshChanges();
    }

    partial void OnDeviceChanged(LabChoice<IStreamingDevice>? value)
    {
        if (value is not null) { Problem = string.Empty; }
        RefreshChanges();
    }

    partial void OnIsFahrenheitChanged(bool value)
    {
        foreach (var alarm in Alarms) { alarm.Convert(value); }
        RefreshChanges();
    }

    private void OnRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SetupInputRow.IsChosen) or nameof(SetupAlarmRow.Level)) { RefreshChanges(); }
    }

    private void RefreshChanges()
    {
        var lines = ListChanges();
        if (lines.SequenceEqual(Changes)) { return; }
        Changes.Clear();
        foreach (var line in lines) { Changes.Add(line); }
    }

    private List<string> ListChanges()
    {
        if (Setup is not { } setup) { return []; }
        var device = Device?.Value;
        foreach (var row in Inputs)
        {
            row.Channel = device?.DataChannels.ToList().Find(c => c.IsAnalog == row.Input.IsAnalog && c.Index == row.Input.Index);
            row.Problem = device is null || row.Channel is { IsOutput: false } ? string.Empty
                : row.Channel is null ? "This board does not have this input." : "It is an output now. Make it an input on the Channels page first.";
        }

        foreach (var alarm in Alarms) { alarm.IsShown = device is null ? alarm.Input.IsChosen : alarm.Input.IsUsed; }
        if (device is null) { return []; }

        List<string> lines = [];
        var used = Inputs.Where(r => r.IsUsed).ToList();
        if (used.Count > 0) { lines.Add($"Turns on {Joined(used.Select(r => r.Title.Replace("  ", " ")))}."); }
        var off = device.DataChannels.ToList().Where(c => c.IsActive && used.All(r => !ReferenceEquals(r.Channel, c))).Select(Labeled).ToList();
        if (off.Count > 0) { lines.Add($"Turns off {Joined(off)}."); }
        foreach (var row in used)
        {
            var channel = row.Channel!;
            if (channel.Name != channel.PhysicalName && channel.Name != row.Input.Name) { lines.Add($"Renames {Labeled(channel)} to {row.Input.Name}."); }
            if (channel.IsScalingActive && channel.ScaleExpression != (ScaleOf(row) ?? string.Empty)) { lines.Add($"Replaces the scaling of {channel.PhysicalName}, which is {channel.ScaleExpression} now."); }
        }

        var rate = System.Math.Min(setup.Rate, device.MaxStreamingFrequency);
        lines.Add(rate == device.StreamingFrequency ? $"Keeps {Counted(rate)}." : $"Sets {Counted(rate)}. It is {device.StreamingFrequency.ToString("N0", CultureInfo.CurrentCulture)} now.");
        if (rate < setup.Rate) { lines.Add($"The setup is made for {Counted(setup.Rate)}, but this board can't go that fast."); }
        foreach (var profile in LoggingManager.Instance.SubscribedProfiles.Where(p => p.IsProfileActive)) { lines.Add($"Turns off the profile {profile.Name}, which stays in the list."); }
        foreach (var math in MathFor(used)) { lines.Add($"Adds the math channel {math.Name}."); }
        var added = Alarms.Count(a => a.IsChosen && a.Input.IsUsed && Lab()?.Alarms.Alarms.Any(known => known.IsOn && IsSame(a, known.Definition)) != true);
        if (added > 0) { lines.Add(added == 1 ? "Adds 1 alarm." : $"Adds {added} alarms."); }
        foreach (var alarm in AlarmsToTurnOff(device)) { lines.Add($"Turns off your alarm {alarm.Name} {alarm.LimitInText}, because its input has other values after this."); }
        foreach (var math in MathToHide(device, used)) { lines.Add($"Hides your math channel {math.Name}, because its inputs have other values after this."); }
        lines.Add("Switches no output on.");
        return lines;
    }

    private bool CanApply() => Device is not null;

    [RelayCommand(CanExecute = nameof(CanApply))]
    private void Apply()
    {
        Problem = string.Empty;
        if (Setup is not { } setup || Device?.Value is not { } device) { return; }
        var shown = Changes.ToList();
        RefreshDevices();
        if (!ReferenceEquals(Device?.Value, device) || !shown.SequenceEqual(Changes))
        {
            Refuse("The board changed since this page opened. Look at the changes again.");
            return;
        }

        var used = Inputs.Where(r => r.IsUsed).ToList();
        if (used.Count == 0)
        {
            Refuse("Choose an input.");
            return;
        }

        // A digital input turns on the digital port of the board, with every output on it.
        if (used.Any(r => !r.Input.IsAnalog)
            && device.DataChannels.ToList().Find(c => c.IsOutput && (c.IsDigitalOn || c.IsLevelUnknown || c.IsPwmEnabled)) is { } output)
        {
            Refuse($"{Labeled(output)} is an output that is not LOW. Set it LOW on the Channels page first.");
            return;
        }

        List<AlarmDefinition> alarms = [];
        foreach (var row in Alarms.Where(a => a.IsChosen && a.Input.IsUsed))
        {
            if (!LabFormat.TryRead(row.Level, out var level))
            {
                Refuse($"Give a number for the alarm {row.Title}.");
                return;
            }

            alarms.Add(new AlarmDefinition(KeyOf(row.Input.Channel!), row.Input.Input.Name, row.Alarm.Kind, level, row.Back));
        }

        var math = MathFor(used).ToList();
        var result = activate(ProfileOf(setup, device, used), () =>
        {
            // First, so that no alarm sees a value with the new scale and the old limit.
            if (Lab() is not { } lab) { return; }
            lab.Alarms.TurnOff(AlarmsToTurnOff(device));
            lab.Alarms.Add(alarms);
            lab.Math.Hide(MathToHide(device, used));
            foreach (var channel in math) { lab.Math.Put(channel.Name, channel.Formula, used[0].Channel!.DeviceSerialNo); }
        });
        if (!result.IsActive)
        {
            Refuse(result.Message);
            return;
        }

        IsOpen = false;
        Selected = null;
        Applied?.Invoke(result.Message.Length > 0 ? result.Message : result.IsStreaming ? $"{setup.Name} is on." : $"{setup.Name} is on. Press START to see the values.");
    }

    private void Refuse(string problem) => Problem = problem;

    private Profile ProfileOf(ApplicationSetup setup, IStreamingDevice device, IEnumerable<SetupInputRow> used) => new()
    {
        Name = FreeName(setup.Name, LoggingManager.Instance.SubscribedProfiles.Select(p => p.Name)),
        ProfileId = Guid.NewGuid(),
        CreatedOn = DateTime.Now,
        Devices =
        [
            new ProfileDevice
            {
                DeviceName = device.Name,
                DevicePartName = device.DevicePartNumber,
                FriendlyName = device.FriendlyName,
                DeviceSerialNo = device.DeviceSerialNo,
                MacAddress = device.MacAddress,
                SamplingFrequency = System.Math.Min(setup.Rate, device.MaxStreamingFrequency),
                Channels = [.. used.Select(ChannelOf)],
            },
        ],
    };

    private ProfileChannel ChannelOf(SetupInputRow row)
    {
        var (input, channel) = (row.Input, row.Channel!);
        var unit = IsFahrenheit && input.Unit == Temperature.Celsius ? Temperature.Fahrenheit : input.Unit;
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
        IsFahrenheit && row.Input is { Unit: Temperature.Celsius, Scale: { } scale } ? $"({scale}) * 1.8 + 32" : row.Input.Scale;

    private IEnumerable<SetupMath> MathFor(List<SetupInputRow> used) =>
        Setup!.Math.Where(m => Setup.TryReadFormula(m, out var inputs, out _) && inputs.All(i => used.Any(r => r.Input == i)));

    /// <summary>
    /// The math channels of this board that are not in the setup. The flow of a water meter would show a wrong value on
    /// the graph of a freezer.
    /// </summary>
    private List<MathChannelViewModel> MathToHide(IStreamingDevice device, List<SetupInputRow> used)
    {
        var kept = MathFor(used).ToList();
        return Lab() is not { } lab ? [] : [.. lab.Math.Channels.Where(m => m.IsVisible
            && !kept.Exists(k => MathChannelsViewModel.IsPut(m, k.Name, k.Formula, device.DeviceSerialNo))
            && device.DataChannels.ToList().Exists(c => c.DeviceSerialNo == m.Definition.Device))];
    }

    /// <summary>
    /// The alarms on an input of the setup, and on the math channels of this board: their signal has another scale after
    /// this. One with an output would switch it for no reason.
    /// </summary>
    private List<AlarmViewModel> AlarmsToTurnOff(IStreamingDevice device)
    {
        if (Lab() is not { } lab) { return []; }
        var channels = device.DataChannels.ToList();
        var taken = Inputs.Where(r => r.IsUsed).Select(r => KeyOf(r.Channel!)).ToHashSet();
        return [.. lab.Alarms.Alarms.Where(a => a.IsOn && !IsInSetup(a.Definition) && (taken.Contains(a.Definition.Signal)
            || (channels.Any(c => c.DeviceSerialNo == a.Definition.Signal.DeviceSerial) && channels.All(c => c.PhysicalName != a.Definition.Signal.Name))))];
    }

    /// <summary>The setup adds the same alarm, and this one does nothing more than that.</summary>
    private bool IsInSetup(AlarmDefinition alarm) => Alarms.Any(r => r.IsChosen && r.Input.IsUsed && IsSame(r, alarm));

    private static bool IsSame(SetupAlarmRow row, AlarmDefinition alarm) => alarm is { Output: null, StartsRecording: false }
        && KeyOf(row.Input.Channel!) == alarm.Signal && row.Alarm.Kind == alarm.Kind
        && LabFormat.TryRead(row.Level, out var level) && level == alarm.Level && row.Back == alarm.Hysteresis;

    // --- The setups of the user ---

    [RelayCommand]
    private void BeginSave()
    {
        Problem = NewSummary = NewNotes = string.Empty;
        NewName = Device is null ? string.Empty : FreeName("My setup", Entries.Select(e => e.Setup.Name));
        IsSaving = true;
        PageChanged?.Invoke();
    }

    /// <summary>Saves the settings of the board as a setup of the user.</summary>
    [RelayCommand]
    private void Save()
    {
        if (Device?.Value is not { } device)
        {
            Refuse(HasDevice ? "Choose the board first." : "Connect a board first.");
            return;
        }

        if (string.IsNullOrWhiteSpace(NewName))
        {
            Refuse("Give the setup a name.");
            return;
        }

        var setup = SetupOf(device);
        if (setup.Inputs.Count == 0)
        {
            Refuse("No input is on. Turn on the inputs of the setup first.");
            return;
        }

        Keep(setup);
    }

    /// <summary>Takes a setup from a file that the user chose.</summary>
    public async Task ImportAsync(Stream file)
    {
        var (setup, problem) = await SetupLibrary.ReadAsync(file);
        if (setup is null) { Refuse(problem); }
        else { Keep(setup); }
    }

    /// <summary>The page could not open the file.</summary>
    public void FailImport() => Refuse("The app could not read the file.");

    [RelayCommand]
    private async Task ShareAsync()
    {
        if (Setup is not { } setup) { return; }
        var problem = await LabExport.RunAsync("Save the setup", SetupLibrary.FileNameOf(setup), LabFileKind.Setup,
            () => System.Text.Encoding.UTF8.GetBytes(setup.Write()));
        if (problem is not null) { Refuse(problem); }
    }

    /// <summary>The first press asks.</summary>
    [RelayCommand]
    private void Delete()
    {
        if (Selected is not { IsOwn: true } entry) { return; }
        if (!IsAskingDelete)
        {
            IsAskingDelete = true;
            return;
        }

        IsAskingDelete = false;
        if (!library.Delete(entry))
        {
            Refuse("The app could not delete the setup.");
            return;
        }

        ListEntries();
        GoBack();
    }

    private void Keep(ApplicationSetup setup)
    {
        if (library.Add(setup, out var problem) is not { } entry)
        {
            Refuse(problem);
            return;
        }

        IsSaving = false;
        ListEntries();
        Select(entry);
    }

    private ApplicationSetup SetupOf(IStreamingDevice device)
    {
        var inputs = ChannelOrder.ByHardwarePlace(device.DataChannels.ToList()).Where(c => c.IsActive && !c.IsOutput).ToList();
        var lab = Lab();
        var setup = new ApplicationSetup
        {
            Format = ApplicationSetup.FormatName,
            Version = ApplicationSetup.NewestVersion,
            Name = NewName.Trim(),
            Summary = NewSummary.ReplaceLineEndings(" ").Trim(),
            Notes = NewNotes.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            Rate = device.StreamingFrequency,
            Inputs = [.. inputs.Select(c => new SetupInput
            {
                Terminal = (c.IsAnalog ? "AI" : "DIO") + c.Index.ToString(CultureInfo.InvariantCulture),
                Name = c.Name,
                Scale = c.IsAnalog && c.AppliesScaling ? c.ScaleExpression : null,
                Unit = c.IsAnalog && c.AppliesScaling ? c.ScaledUnit : string.Empty,
            })],
            Alarms = lab is null ? [] : [.. lab.Alarms.Alarms.Where(a => a.IsOn).SelectMany(a => inputs
                .Where(c => c.IsAnalog && KeyOf(c) == a.Definition.Signal)
                .Select(c => new SetupAlarm { Input = $"AI{c.Index}", Kind = a.Definition.Kind, Level = a.Definition.Level, Back = a.Definition.Hysteresis }))],
        };
        // A formula with a channel that is off, or of another board, has no meaning in this setup.
        return lab is null ? setup : setup with
        {
            Math = [.. lab.Math.Channels.Where(m => inputs.Any(c => c.DeviceSerialNo == m.Definition.Device))
                .Select(m => new SetupMath { Name = m.Name, Formula = m.Formula }).Where(m => setup.TryReadFormula(m, out _, out _))],
        };
    }

    private void ListEntries()
    {
        Entries.Clear();
        foreach (var entry in SetupLibrary.BuiltIn.Concat(library.Own())) { Entries.Add(entry); }
    }

    private static SignalKey KeyOf(IChannel channel) => new(channel.DeviceSerialNo, channel.PhysicalName);

    private static string Labeled(IChannel channel) => channel.Name == channel.PhysicalName ? channel.Name : $"{channel.PhysicalName} {channel.Name}";

    private static string Counted(int rate) => rate == 1 ? "1 sample a second" : $"{rate.ToString("N0", CultureInfo.CurrentCulture)} {SampleUnit}";

    private static string Joined(IEnumerable<string> names) => string.Join(", ", names);

    private static string FreeName(string name, IEnumerable<string> names)
    {
        var taken = names.ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        return Enumerable.Range(1, int.MaxValue).Select(n => n == 1 ? name : $"{name} ({n})").First(n => !taken.Contains(n));
    }
}

/// <summary>Whether the profile of a setup is on, and what to tell the user, or an empty text.</summary>
public readonly record struct SetupResult(bool IsActive, string Message, bool IsStreaming = false);

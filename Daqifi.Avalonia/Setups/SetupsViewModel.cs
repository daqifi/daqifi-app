using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Helpers;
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
        MatchInputs();
        var lines = Setup is { } setup && Device?.Value is { } device ? new SetupPlan(setup, device, Inputs, Alarms, IsFahrenheit, Lab()).Changes() : [];
        if (lines.SequenceEqual(Changes)) { return; }
        Changes.Clear();
        foreach (var line in lines) { Changes.Add(line); }
    }

    /// <summary>Finds the channel of the board for each input, and says why an input cannot be had.</summary>
    private void MatchInputs()
    {
        var device = Device?.Value;
        foreach (var row in Inputs)
        {
            row.Channel = device?.DataChannels.ToList().Find(c => c.IsAnalog == row.Input.IsAnalog && c.Index == row.Input.Index);
            row.Problem = device is null || row.Channel is { IsOutput: false } ? string.Empty
                : row.Channel is null ? "This board does not have this input." : "It is an output now. Make it an input on the Channels page first.";
        }

        foreach (var alarm in Alarms) { alarm.IsShown = device is null ? alarm.Input.IsChosen : alarm.Input.IsUsed; }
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

        var plan = new SetupPlan(setup, device, Inputs, Alarms, IsFahrenheit, Lab());
        if (plan.Used.Count == 0)
        {
            Refuse("Choose an input.");
            return;
        }

        // A digital input turns on the digital port of the board, with every output on it.
        if (plan.Used.Any(r => !r.Input.IsAnalog)
            && device.DataChannels.ToList().Find(c => c.IsOutput && (c.IsDigitalOn || c.IsLevelUnknown || c.IsPwmEnabled)) is { } output)
        {
            Refuse($"{SetupPlan.Labeled(output)} is an output that is not LOW. Set it LOW on the Channels page first.");
            return;
        }

        if (plan.TryReadAlarms(out var alarms) is { } unread)
        {
            Refuse($"Give a number for the alarm {unread.Title}.");
            return;
        }

        var result = activate(plan.Profile(), () => plan.ChangeLab(alarms));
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

    /// <summary>
    /// A setup turns off the alarms on the inputs that it changes. When the user goes back to an earlier profile, those
    /// alarms stay off, because the app cannot know whose choice that was. So it says which alarms on the inputs of
    /// <paramref name="devices"/> are off, or returns an empty text.
    /// </summary>
    internal string AlarmsOffNotice(string profile, IEnumerable<IStreamingDevice> devices)
    {
        var inputs = devices.SelectMany(d => d.DataChannels.ToList()).Where(c => c.IsActive && !c.IsOutput).Select(SetupPlan.KeyOf).ToHashSet();
        var off = (Lab()?.Alarms.Alarms ?? []).Where(a => !a.IsOn && inputs.Contains(a.Definition.Signal)).ToList();
        return off.Count switch
        {
            0 => string.Empty,
            1 => $"{profile} is on. Your alarm {off[0].Name} {off[0].LimitInText} is off. To use it, turn it on in the list of alarms.",
            _ => $"{profile} is on. {off.Count} of your alarms on its inputs are off. To use them, turn them on in the list of alarms.",
        };
    }

    // --- The setups of the user ---

    [RelayCommand]
    private void BeginSave()
    {
        Problem = NewSummary = NewNotes = string.Empty;
        NewName = Device is null ? string.Empty : SetupPlan.FreeName("My setup", Entries.Select(e => e.Setup.Name));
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
                .Where(c => c.IsAnalog && SetupPlan.KeyOf(c) == a.Definition.Signal)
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
}

/// <summary>Whether the profile of a setup is on, and what to tell the user, or an empty text.</summary>
public readonly record struct SetupResult(bool IsActive, string Message, bool IsStreaming = false);

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Daqifi.Desktop.Channel;

namespace Daqifi.SignalLab;

// What an alarm does besides its notice: it switches an output, and it starts a recording.
public sealed partial class AlarmsViewModel
{
    private static readonly LabChoice<AlarmOutput?> NoOutput = new(null, "No output");

    public static IReadOnlyList<LabChoice<bool>> LevelChoices { get; } = [new(true, "HIGH"), new(false, "LOW")];

    public static IReadOnlyList<LabChoice<bool>> BackChoices { get; } = [new(true, "Switch back"), new(false, "Keep it")];

    public static IReadOnlyList<LabChoice<OutputAtStop>> StopChoices { get; } =
        [new(OutputAtStop.Low, "LOW"), new(OutputAtStop.High, "HIGH"), new(OutputAtStop.Keep, "Keep it")];

    /// <summary>The pins that the user set to output, after the choice of none.</summary>
    public ObservableCollection<LabChoice<AlarmOutput?>> EditOutputs { get; } = [NoOutput];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEditOutput))]
    private LabChoice<AlarmOutput?>? _editOutput = NoOutput;

    [ObservableProperty]
    private LabChoice<bool> _editOutputLevel = LevelChoices[0];

    [ObservableProperty]
    private LabChoice<bool> _editOutputBack = BackChoices[0];

    [ObservableProperty]
    private LabChoice<OutputAtStop> _editOutputStop = StopChoices[0];

    [ObservableProperty]
    private bool _editStartsRecording;

    public bool HasEditOutput => EditOutput?.Value is not null;

    /// <summary>There is nothing to choose, and the user must know what to do about that.</summary>
    public bool HasNoOutputs => EditOutputs.Count == 1;

    private AlarmOutput? EditedOutput => EditOutput?.Value is { } output
        ? output with { IsHigh = EditOutputLevel.Value, SwitchesBack = EditOutputBack.Value, AtStop = EditOutputStop.Value }
        : null;

    private void EditActionsOf(AlarmOutput? output, bool startsRecording)
    {
        var pins = Outputs.Pins().Where(p => p is DigitalChannel { IsOutput: true }).ToList();
        var hasManyDevices = pins.Select(p => p.DeviceSerialNo).Distinct().Count() > 1;
        EditOutput = NoOutput;
        while (EditOutputs.Count > 1) { EditOutputs.RemoveAt(1); }
        foreach (var pin in pins)
        {
            EditOutputs.Add(new(new AlarmOutput(AlarmOutputs.KeyOf(pin), pin.Name), hasManyDevices ? $"{pin.Name} on {SignalLabViewModel.LabelOf(pin).Text}" : pin.Name));
        }

        if (output is not null)
        {
            // Its device is possibly not connected. The alarm stays on its pin, unless the user chooses another one.
            if (EditOutputs.All(c => c.Value?.Pin != output.Pin)) { EditOutputs.Add(new(output, output.Name)); }
            EditOutput = EditOutputs.First(c => c.Value?.Pin == output.Pin);
        }

        EditOutputLevel = LevelChoices.First(c => c.Value == (output?.IsHigh ?? true));
        EditOutputBack = BackChoices.First(c => c.Value == (output?.SwitchesBack ?? true));
        EditOutputStop = StopChoices.First(c => c.Value == (output?.AtStop ?? OutputAtStop.Low));
        EditStartsRecording = startsRecording;
        OnPropertyChanged(nameof(HasNoOutputs));
    }

    private AlarmOutputs CreateOutputs()
    {
        var outputs = new AlarmOutputs(engine, _post, silence);
        outputs.ProblemsChanged += () =>
        {
            foreach (var alarm in Alarms) { alarm.OutputProblem = alarm.Definition.Output is { } o ? outputs.ProblemOf(o.Pin) : string.Empty; }
        };
        return outputs;
    }
}

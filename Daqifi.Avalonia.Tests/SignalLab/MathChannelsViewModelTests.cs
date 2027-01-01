using System.Collections.Concurrent;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Channel;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using Xunit;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;

namespace Daqifi.Avalonia.Tests.SignalLab;

[Collection(Signals.SignalLabWorker)]
public sealed class MathChannelsViewModelTests : IDisposable
{
    private readonly RecordingStreamingDevice _device = new();
    private readonly SignalLabEngine _engine = new();
    private readonly Traces _traces = new();
    private readonly MathChannelsViewModel _math;
    private readonly IChannel[] _channels;
    private int _frame;

    public MathChannelsViewModelTests()
    {
        _math = new MathChannelsViewModel(_engine, _traces);
        _channels = [.. Enumerable.Range(0, 3).Select(i => new AnalogChannel(_device, new CoreAnalogChannel(i)) { Name = $"AI{i}" })];
        _math.SetChannels(_channels);
    }

    public void Dispose() => _engine.Dispose();

    [Fact]
    public void SavedFormula_MakesATrace()
    {
        var channel = Add("AI0 - AI1");
        Assert.Equal("M1", channel.Name);
        Send(5, 3);

        Eventually(() => _traces.Samples.Count == 1);
        Assert.True(_traces.Samples.TryPeek(out var sample));
        Assert.Equal((2.0, "M1", _device.DeviceSerialNo, true),
            (sample!.Value, sample.ChannelName, sample.DeviceSerialNo, sample.IsScaled));
        _math.Refresh();
        Assert.Equal("2.000", channel.Value);
        Assert.False(channel.HasProblem);
    }

    [Theory]
    [InlineData("AI0", "AI1", "AI0 IS IN USE")]
    [InlineData("ai0", "AI1", "ai0 IS IN USE")]
    [InlineData("", "AI1", "GIVE IT A NAME")]
    [InlineData("Sum", "AI1 +", "INVALID EXPRESSION")]
    [InlineData("Sum", "AI7 + 1", "UNKNOWN NAME AI7, USE AI0, AI1, AI2")]
    [InlineData("A name that is much too long", "AI1", "USE 24 CHARACTERS OR FEWER FOR THE NAME")]
    public void BadInput_CannotBeSaved(string name, string formula, string reason)
    {
        _math.BeginAdd();
        _math.EditName = name;
        _math.EditFormula = formula;
        Assert.StartsWith(reason, _math.EditError);
        Assert.False(_math.SaveCommand.CanExecute(null));
    }

    [Theory]
    [InlineData("Nq1", "AI0 - AI4", "AI0 can be one sample older than AI4, so the result is wrong for a fast signal.")]
    [InlineData("nq1", "AI4 * AI8 / AI15", "AI15 can be one sample older than AI4, so the result is wrong for a fast signal.")]
    [InlineData("Nq1", "AI4 - AI8", "")]
    [InlineData("Nq1", "AI0 - AI15", "")]
    [InlineData("Nq1", "AI0 * 2", "")]
    [InlineData("Nq1", "AI0 - ", "")]
    [InlineData("Nq3", "AI0 - AI4", "")]
    public void InputsOfTwoMoments_GiveANote(string board, string formula, string note)
    {
        _math.SetChannels([.. new[] { 0, 4, 8, 15 }.Select(i => new AnalogChannel(_device, new CoreAnalogChannel(i)) { Name = $"AI{i}", DeviceName = board })]);
        _math.BeginAdd();
        _math.EditFormula = formula;
        Assert.StartsWith(note, _math.EditTimingNote);
        Assert.Equal(note.Length == 0, _math.EditTimingNote.Length == 0);
    }

    [Fact]
    public void BlankFormula_IsNotAnError_AndCannotBeSaved()
    {
        _math.BeginAdd();
        Assert.False(_math.HasEditError);
        Assert.False(_math.SaveCommand.CanExecute(null));
    }

    [Fact]
    public void NewChannel_GetsAFreeName_AndAnotherColour()
    {
        var first = Add("AI0");
        var second = Add("AI1");
        Assert.Equal(["M1", "M2"], _math.Channels.Select(c => c.Name));
        Assert.NotEqual(first.Definition.Color, second.Definition.Color);
    }

    /// <summary>The names of the inputs are taken too, and there can be more of them than math channels.</summary>
    [Fact]
    public void NewChannel_GetsAFreeName_WhenTheInputsHaveTheFirstOnes()
    {
        _channels[0].Name = "M1";
        _channels[1].Name = "m2";
        _math.SetChannels(_channels);
        _math.BeginAdd();
        Assert.Equal(("M3", false), (_math.EditName, _math.HasEditError));
    }

    [Fact]
    public void ChangedFormula_StartsTheTraceAgain()
    {
        var channel = Add("AI0 - AI1");
        Send(5, 3);
        Eventually(() => _traces.Samples.Count == 1);

        _math.BeginEdit(channel);
        Assert.False(_math.HasEditError);
        _math.EditFormula = "AI0 + AI1";
        _math.SaveCommand.Execute(null);
        Assert.Equal([new SignalKey(_device.DeviceSerialNo, "M1")], _traces.Removed);
        Send(5, 3);
        Eventually(() => _traces.Samples.Count == 2);
        // Only the new sample: the old one is not computed again.
        Assert.Equal([2.0, 8.0], _traces.Samples.Select(s => s.Value));
    }

    [Fact]
    public void ChannelOfTheFormulaIsTurnedOff_ItWaits_AndThenGoesOn()
    {
        var channel = Add("AI0 - AI1");
        _math.SetChannels(_channels[..1]);
        Assert.StartsWith("It waits: UNKNOWN NAME AI1", channel.Problem);

        _math.SetChannels(_channels);
        Assert.False(channel.HasProblem);
        Assert.Empty(_traces.Removed);
        Send(5, 3);
        Eventually(() => _traces.Samples.Count == 1);
    }

    /// <summary>A rename does not change which channels are on, so only the open editor can ask for the names.</summary>
    [Fact]
    public void ChannelRenamedWhileItIsOn_TheEditorOffersItsNewName()
    {
        var formula = Add("AI0 * 10");
        _channels[0].Name = "Heart";
        _math.BeginAdd();
        Assert.Equal(["Heart", "AI1", "AI2"], _math.InputNames);

        _channels[0].Name = "Pulse";
        _math.BeginEdit(formula);
        Assert.Equal(["Pulse", "AI1", "AI2"], _math.InputNames);
    }

    [Fact]
    public void RenamedChannel_IsFoundByBothNames()
    {
        _channels[1].Name = "Motor temp";
        _math.SetChannels(_channels);
        Assert.Equal(["AI0", "[Motor temp]", "AI2"], _math.InputNames);
        Assert.False(Add("AI0 - AI1").HasProblem);
        Assert.False(Add("AI0 - [Motor temp]").HasProblem);
    }

    [Fact]
    public void HiddenChannel_StaysHidden_AndDeletedChannel_IsGone()
    {
        var channel = Add("AI0");
        _math.ToggleVisibleCommand.Execute(channel);
        Assert.False(_traces.Visible[new SignalKey(_device.DeviceSerialNo, "M1")]);

        _math.BeginEdit(channel);
        _math.DeleteCommand.Execute(null);
        _math.DeleteCommand.Execute(null);
        Assert.Empty(_math.Channels);
        Assert.False(_engine.IsCollecting);
        Assert.Single(_traces.Removed);
    }

    [Fact]
    public void Editor_ShowsTheResultForTheValuesOfNow()
    {
        _math.BeginAdd();
        _math.EditFormula = "AI0 * 2";
        Assert.Equal("", _math.EditResult);
        _channels[0].ActiveSample = new DataSample { Value = 1.5, DeviceSerialNo = _device.DeviceSerialNo };
        _math.Refresh();
        Assert.Equal("= 3.000", _math.EditResult);
    }

    [Fact]
    public void Settings_ComeBackInTheNextRun()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lab-{Guid.NewGuid():N}.json");
        try
        {
            var store = new SignalLabSettingsStore(path);
            using (var first = new SignalLabViewModel(_engine, store: store))
            {
                first.SetChannels(_channels);
                first.Spectrum.Window = SpectrumViewModel.WindowChoices[2];
                first.Spectrum.IsDecibels = false;
                first.IsHistogram = true;
                first.Histogram.Span = HistogramViewModel.SpanChoices[2];
                first.Math.BeginAdd();
                first.Math.EditFormula = "AI0 - AI1";
                first.Math.SaveCommand.Execute(null);
            }

            using var second = new SignalLabViewModel(_engine, store: store);
            Assert.Equal(WindowKind.FlatTop, second.Spectrum.Window.Value);
            Assert.False(second.Spectrum.IsDecibels);
            Assert.Equal((LabTool.Histogram, 60), (second.Tool, second.Histogram.Span.Value));
            var channel = Assert.Single(second.Math.Channels);
            Assert.Equal(("M1", "AI0 - AI1"), (channel.Name, channel.Formula));

            // It waits for its channels, and is then a signal for the spectrum too.
            Assert.True(channel.HasProblem);
            second.SetChannels(_channels);
            Assert.Equal(["AI0", "AI1", "AI2", "M1"], second.Signals.Select(s => s.Name));

        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>The next save would write over all the alarms and the math channels of the user.</summary>
    [Fact]
    public void DamagedSettings_GoToAnotherName_AndSettingsThatAreLocked_AreNotWrittenOver()
    {
        var folder = Directory.CreateTempSubdirectory("daqifi-lab-").FullName;
        try
        {
            var path = Path.Combine(folder, "SignalLab.json");
            File.WriteAllText(path, "{ not json");
            var store = new SignalLabSettingsStore(path);
            Assert.True(store.Load().IsDecibels);
            store.Save(new SignalLabSettings { IsDecibels = false });
            Assert.False(store.Load().IsDecibels);
            Assert.Equal("{ not json", File.ReadAllText(Assert.Single(Directory.GetFiles(folder, "*.corrupt-*"))));

            File.Delete(path);
            File.WriteAllText(path, "{ \"IsDecibels\": false }");
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                store = new SignalLabSettingsStore(path);
                Assert.True(store.Load().IsDecibels);
            }

            store.Save(new SignalLabSettings());
            Assert.Equal("{ \"IsDecibels\": false }", File.ReadAllText(path));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void SaveWithNoChange_LeavesTheTrace()
    {
        _math.SetChannels(_channels);
        _math.BeginAdd();
        _math.EditFormula = "AI0 - AI1";
        _math.SaveCommand.Execute(null);
        var task = _math.Channels[0].Task;
        _math.BeginEdit(_math.Channels[0]);
        _math.SaveCommand.Execute(null);
        Assert.Same(task, _math.Channels[0].Task);
        Assert.Empty(_traces.Removed);
    }

    [Fact]
    public void Channel_StaysOnItsDevice_WhileThatOneIsOn()
    {
        var other = new RecordingStreamingDevice("SN-B");
        IChannel[] others = [.. Enumerable.Range(0, 2).Select(i => new AnalogChannel(other, new CoreAnalogChannel(i)) { Name = $"AI{i}" })];
        _math.SetChannels([.. _channels, .. others]);
        Assert.True(_math.HasManyDevices);
        var channel = Add("AI0 - AI1");
        Assert.Equal(_device.DeviceSerialNo, channel.Task!.Output.DeviceSerial);

        // AI1 of the first board goes off. AI1 of the second board is another signal.
        _math.SetChannels([_channels[0], .. others]);
        Assert.Null(channel.Task);
        Assert.StartsWith("It waits", channel.Problem);

        _math.BeginEdit(channel);
        _math.EditDevice = _math.EditDevices.Single(d => d.Value == "SN-B");
        _math.SaveCommand.Execute(null);
        Assert.Equal(new SignalKey("SN-B", "M1"), channel.Task!.Output);
        Assert.Contains(new SignalKey(_device.DeviceSerialNo, "M1"), _traces.Removed);

        // With only the first board there, it is better to show that than nothing.
        _math.SetChannels(_channels);
        Assert.Equal(_device.DeviceSerialNo, channel.Task!.Output.DeviceSerial);
    }

    [Fact]
    public void Problem_GoesAway_WhenTheFormulaHasAResult()
    {
        var channel = Add("sqrt(AI0)");
        Send(-4);
        Eventually(() => channel.Task!.Rejected == 1);
        _math.Refresh();
        Assert.True(channel.HasProblem);

        Send(4);
        Eventually(() => channel.Task!.Computed == 1);
        _math.Refresh();
        Assert.False(channel.HasProblem);
    }

    [Fact]
    public void WaitingChannel_CanBeHidden_AndTakesItsTraceWithIt()
    {
        var channel = Add("AI0 - AI1");
        var output = channel.Task!.Output;
        _math.SetChannels(_channels[..1]);
        Assert.Null(channel.Task);

        _math.ToggleVisibleCommand.Execute(channel);
        Assert.False(_traces.Visible[output]);
        _math.BeginEdit(channel);
        _math.DeleteCommand.Execute(null);
        _math.DeleteCommand.Execute(null);
        Assert.Equal([output], _traces.Removed);
    }

    private MathChannelViewModel Add(string formula)
    {
        _math.BeginAdd();
        _math.EditFormula = formula;
        Assert.Equal("", _math.EditError);
        _math.SaveCommand.Execute(null);
        return _math.Channels[^1];
    }

    private void Send(params double[] values)
    {
        _frame++;
        for (var i = 0; i < values.Length; i++)
        {
            _engine.Log(new DataSample
            {
                DeviceSerialNo = _device.DeviceSerialNo, ChannelName = _channels[i].RecordedName,
                Value = values[i], TimestampTicks = 1_000_000 + _frame * 10_000,
            });
        }
    }

    private static void Eventually(Func<bool> condition) =>
        Assert.True(SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(10)), "The lab did not get there in 10 s.");

    private sealed class Traces : IMathTraces
    {
        public ConcurrentQueue<DataSample> Samples { get; } = new();
        public Dictionary<SignalKey, bool> Visible { get; } = [];
        public List<SignalKey> Removed { get; } = [];
        public void Log(DataSample sample) => Samples.Enqueue(sample);
        public void Show(SignalKey key, bool isVisible) => Visible[key] = isVisible;
        public void Remove(SignalKey key) => Removed.Add(key);
    }
}

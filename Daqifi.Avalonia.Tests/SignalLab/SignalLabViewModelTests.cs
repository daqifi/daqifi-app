using System.Globalization;
using Avalonia.Media;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Desktop.Channel;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using Xunit;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;

namespace Daqifi.Avalonia.Tests.SignalLab;

[Collection(Signals.SignalLabWorker)]
public sealed class SignalLabViewModelTests : IDisposable
{
    private readonly RecordingStreamingDevice _device = new();
    private readonly SignalLabEngine _engine = new();
    private readonly SignalLabViewModel _lab;
    private readonly IChannel[] _channels;
    private long _now;

    public SignalLabViewModelTests()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        _lab = new SignalLabViewModel(_engine, nowMs: () => _now);
        _channels = [.. Enumerable.Range(0, 3).Select(i => new AnalogChannel(_device, new CoreAnalogChannel(i)) { Name = $"AI{i}" })];
    }

    public void Dispose()
    {
        _lab.Dispose();
        _engine.Dispose();
    }

    [Fact]
    public void ClosedPanel_CollectsNothing()
    {
        _lab.SetChannels(_channels);
        Assert.False(_engine.IsCollecting);

        _lab.ToggleOpenCommand.Execute(null);
        Assert.True(_engine.IsCollecting);

        _lab.ToggleOpenCommand.Execute(null);
        Assert.False(_engine.IsCollecting);
    }

    [Fact]
    public void Alarm_GoesWithItsMathChannel_WhenThatGetsAnotherName()
    {
        _lab.SetChannels(_channels);
        _lab.Math.BeginAdd();
        _lab.Math.EditFormula = "AI0 - AI1";
        _lab.Math.SaveCommand.Execute(null);
        _lab.Alarms.BeginAdd(_lab.Signals.Single(s => s.Name == "M1"));
        _lab.Alarms.EditLevel = "3";
        _lab.Alarms.SaveCommand.Execute(null);

        _lab.Math.BeginEdit(_lab.Math.Channels[0]);
        _lab.Math.EditName = "Power";
        _lab.Math.SaveCommand.Execute(null);
        var alarm = Assert.Single(_lab.Alarms.Alarms);
        Assert.Equal(("Power", false), (alarm.Name, alarm.IsWaiting));
        Assert.NotNull(alarm.Task);
    }

    /// <summary>The capture has all the channels of the device, so it starts again when one goes on or off.</summary>
    [Fact]
    public void Capture_FollowsTheChannels()
    {
        _lab.SetChannels(_channels[..1]);
        _lab.IsCapture = true;
        _lab.IsOpen = true;
        _lab.SetChannels(_channels);
        _lab.Refresh();
        for (var n = 0; n < 5000; n++)
        {
            foreach (var channel in _channels)
            {
                _engine.Log(new DataSample
                {
                    DeviceSerialNo = channel.DeviceSerialNo, ChannelName = channel.RecordedName, Value = System.Math.Sin(n / 50.0), TimestampTicks = 1_000_000 + n * 10_000L,
                });
            }
        }

        Assert.True(SpinWait.SpinUntil(() =>
        {
            _now += 1000;
            _lab.Refresh();
            return _lab.Capture.Capture is not null;
        }, TimeSpan.FromSeconds(10)));
        Assert.Equal(3, _lab.Capture.Capture!.Traces.Count);
    }

    /// <summary>
    /// The stream stops while the last sample still waits for the worker thread. That sample makes the value
    /// that is past the limit. The alarm must be over at the stop, and the next stream must raise it again.
    /// </summary>
    [Fact]
    public void Alarm_OnAMathChannel_IsOverAtTheStop_WhenTheWorkerIsLate()
    {
        _lab.SetChannels(_channels);
        _lab.Math.BeginAdd();
        _lab.Math.EditFormula = "AI0 * 2";
        _lab.Math.SaveCommand.Execute(null);
        _lab.Alarms.BeginAdd(_lab.Signals.Single(s => s.Name == "M1"));
        _lab.Alarms.EditLevel = "3";
        _lab.Alarms.SaveCommand.Execute(null);
        var alarm = _lab.Alarms.Alarms[0];
        for (var run = 1; run <= 3; run++)
        {
            using var hold = new HoldTheWorker();
            _engine.Add(hold);
            Assert.True(hold.IsHeld.Wait(TimeSpan.FromSeconds(10)));
            _lab.StartRun();
            Send(_lab.Signals[0].Key, [1, 2], from: run * TimeSpan.TicksPerHour);
            _lab.EndRun();
            Assert.Equal((false, run, 4.0), (alarm.IsActive, alarm.State.Count, alarm.State.Extreme));
            Assert.True(alarm.IsPast);

            hold.Release();
            _engine.Remove(hold);
            Assert.True(SpinWait.SpinUntil(() => _engine.IsAsleep, TimeSpan.FromSeconds(10)));
            _lab.Alarms.Refresh();
            Assert.Equal((false, run), (alarm.IsActive, alarm.State.Count));
        }
    }

    private sealed class HoldTheWorker : LabTask, IDisposable
    {
        private readonly ManualResetEventSlim _go = new();

        public ManualResetEventSlim IsHeld { get; } = new();

        public void Release() => _go.Set();

        public void Dispose() => _go.Set();

        protected override void Run(SignalLabEngine engine)
        {
            IsHeld.Set();
            _go.Wait(TimeSpan.FromSeconds(20));
        }
    }

    /// <summary>A picture that looks live goes with its stream. One that the user holds, or a single capture, stays.</summary>
    [Theory]
    [InlineData(TriggerMode.Auto, false, false)]
    [InlineData(TriggerMode.Normal, false, false)]
    [InlineData(TriggerMode.Normal, true, true)]
    [InlineData(TriggerMode.Single, false, true)]
    public void Capture_OfTheLastRun_StaysOnlyWhenItIsHeldOrDone(TriggerMode mode, bool isHeld, bool stays)
    {
        _lab.SetChannels(_channels);
        _lab.IsCapture = true;
        _lab.Capture.Mode = CaptureViewModel.ModeChoices.First(c => c.Value == mode);
        _lab.IsOpen = true;
        Send(_lab.SelectedSignal!.Key, Signals.Sine(5000, 1000, 10, 2));
        Eventually(() => _lab.Capture is { HasResult: true, Capture.IsTriggered: true });
        if (isHeld) { _lab.Capture.ToggleRunCommand.Execute(null); }

        _lab.StartRun();
        Assert.Equal(stays, _lab.Capture.HasResult);
        _lab.Refresh();
        Assert.Equal(stays, _lab.Capture.HasResult);
        if (!stays) { return; }
        Assert.False(_lab.Capture.IsRunning);
        // The button goes on with the new stream.
        _lab.Capture.ToggleRunCommand.Execute(null);
        _lab.Refresh();
        Assert.True(_lab.Capture.IsRunning);
        Assert.False(_lab.Capture.HasResult);
        Send(_lab.SelectedSignal!.Key, Signals.Sine(5000, 1000, 10, 3), from: 100_000_000);
        Eventually(() => _lab.Capture is { HasResult: true, Capture.IsTriggered: true } && _lab.Capture.Maximum.StartsWith('3'));
    }

    /// <summary>
    /// A new rate starts the stream again. The spectrum of 1000 Hz must not stay beside the rate of 100 Hz until the
    /// slow stream has filled a frame, and the new one ends at 50 Hz.
    /// </summary>
    [Fact]
    public void Spectrum_AfterANewRate_IsOfTheNewRateOnly()
    {
        _lab.SetChannels(_channels);
        _lab.IsOpen = true;
        Send(_lab.SelectedSignal!.Key, Signals.Sine(5000, 1000, 180, 2));
        Eventually(() => _lab.Spectrum.Frame is { SampleRateHz: > 990 and < 1010 });

        _lab.StartRun();
        Assert.False(_lab.Spectrum.HasResult);
        Assert.Empty(_lab.Spectrum.Peaks);
        Send(_lab.SelectedSignal!.Key, Signals.Sine(100, 100, 10, 2), from: 100_000_000, rate: 100);
        Eventually(() => _lab.Spectrum.Message.Contains("It has 100", StringComparison.Ordinal));
        Assert.False(_lab.Spectrum.HasResult);

        Send(_lab.SelectedSignal!.Key, Signals.Sine(1000, 100, 10, 2), from: 110_000_000, rate: 100);
        Eventually(() => _lab.Spectrum.Frame is { SampleRateHz: > 99 and < 101 });
        Eventually(() => _lab.Spectrum.Peaks is [{ Frequency: ['1', '0', '.', ..] }, ..]);
    }

    /// <summary>On a weak link the frame never fills. The user must see why, and that the picture is an old one.</summary>
    [Fact]
    public void Spectrum_SaysThatSamplesAreMissing()
    {
        _lab.SetChannels(_channels);
        _lab.IsOpen = true;
        var (key, second) = (_lab.SelectedSignal!.Key, TimeSpan.TicksPerSecond);
        Send(key, Signals.Sine(3000, 1000, 50, 1), loseEach: 100);
        // The first look can come when only a part of the samples is there, and then says "1 in 113".
        Eventually(() => _lab.Spectrum is { IsLosingSamples: true } spectrum && spectrum.Message.StartsWith("About 1 in 10", StringComparison.Ordinal));
        Assert.False(_lab.Spectrum.HasResult);
        Assert.False(_lab.Spectrum.IsFilling);
        Assert.Contains("needs 256 in a row", _lab.Spectrum.Message);

        // The link gets good: there is a picture, and after a full frame nothing more to say.
        Send(key, Signals.Sine(5000, 1000, 50, 1), from: 3 * second + 1_000_000);
        Eventually(() => _lab.Spectrum is { HasResult: true, IsFilling: false, IsLosingSamples: false });

        // One gap alone: the frame fills again.
        Send(key, Signals.Sine(300, 1000, 50, 1), from: 9 * second);
        Eventually(() => _lab.Spectrum.IsFilling);
        Assert.Equal(("Collecting samples", false), (_lab.Spectrum.FillText, _lab.Spectrum.IsLosingSamples));

        // And bad again: the last picture stays, and says how old it is.
        Send(key, Signals.Sine(3000, 1000, 50, 1), from: 10 * second, loseEach: 100);
        Eventually(() => _lab.Spectrum.FillText.StartsWith("Samples are missing · this picture is ", StringComparison.Ordinal));
        Assert.True(_lab.Spectrum.HasResult);

        // The same when the picture is of another frame length, and the new length has none yet.
        _lab.Spectrum.Length = SpectrumViewModel.LengthChoices[0];
        Send(key, Signals.Sine(3000, 1000, 50, 1), from: 14 * second, loseEach: 100);
        Eventually(() => _lab.Spectrum is { HasResult: true, IsFilling: true } && _lab.Spectrum.FillText.StartsWith("Samples are missing · ", StringComparison.Ordinal));

        _lab.StartRun();
        Assert.False(_lab.Spectrum.IsLosingSamples);
    }

    /// <summary>A block of 100 samples comes, and the next 100 do not: that is half of them, and not one in a hundred.</summary>
    [Fact]
    public void Spectrum_CountsEachMissingSampleOfABurst()
    {
        _lab.SetChannels(_channels);
        _lab.IsOpen = true;
        var key = _lab.SelectedSignal!.Key;
        for (var block = 0; block < 30; block++) { Send(key, Signals.Sine(100, 1000, 50, 1), from: 1_000_000 + block * TimeSpan.TicksPerSecond / 5); }
        Eventually(() => _lab.Spectrum.Message.StartsWith("About 49 % of the samples are missing, and", StringComparison.Ordinal));

        // The clock goes back again and again: there is no number for that.
        _lab.StartRun();
        for (var block = 0; block < 3; block++) { Send(key, Signals.Sine(200, 1000, 50, 1), from: 900_000_000 - block * 100_000_000); }
        Eventually(() => _lab.Spectrum.Message.StartsWith("Samples are missing again and again, and", StringComparison.Ordinal));
    }

    [Fact]
    public void Selection_StaysOnItsChannel_WhenAnotherOneIsTurnedOff()
    {
        _lab.SetChannels(_channels);
        Assert.Equal("AI0", _lab.SelectedSignal!.Name);

        _lab.SelectedSignal = _lab.Signals[2];
        _lab.SetChannels(_channels[1..]);
        Assert.Equal("AI2", _lab.SelectedSignal!.Name);

        _lab.SetChannels(_channels[..1]);
        Assert.Equal("AI0", _lab.SelectedSignal!.Name);

        _lab.SetChannels([]);
        Assert.Null(_lab.SelectedSignal);
        Assert.False(_lab.HasSignal);

        // The board comes back after a break.
        _lab.SetChannels(_channels);
        Assert.Equal("AI2", _lab.SelectedSignal!.Name);
    }

    [Fact]
    public void ChannelsOfTwoDevices_SayTheirDevice_InTheListAndInTheAlarm()
    {
        var other = new AnalogChannel(new RecordingStreamingDevice("SN-TWO") { FriendlyName = "Kiln" }, new CoreAnalogChannel(0)) { Name = "AI0" };
        _lab.SetChannels(_channels);
        Assert.Equal("AI0", _lab.Signals[0].ToString());
        Assert.False(_lab.Signals[0].NamesDevice);

        _lab.SetChannels([.. _channels, other]);
        Assert.Equal("AI0 on Kiln", _lab.Signals[3].ToString());
        Assert.True(_lab.Signals[0].NamesDevice);
        Assert.NotEqual(_lab.Signals[0].ToString(), _lab.Signals[3].ToString());

        _lab.Alarms.Load([new AlarmDefinition(_lab.Signals[3].Identity, "AI0", AlarmKind.Above, 3)]);
        var alarm = _lab.Alarms.Alarms[0];
        Assert.StartsWith("AI0 on Kiln was above 3", alarm.Title);

        // The notice stays when its device goes. It must not look like one of the device that is left.
        _lab.SetChannels(_channels);
        Assert.Equal("AI0", _lab.Signals[0].ToString());
        Assert.StartsWith("AI0 on Kiln was above 3", alarm.Title);
    }

    [Fact]
    public void TheNotice_OfADeviceThatWasAlone_SaysItsDevice_WhenAnotherOneComes()
    {
        var kiln = new AnalogChannel(new RecordingStreamingDevice("SN-TWO") { FriendlyName = "Kiln" }, new CoreAnalogChannel(0)) { Name = "AI0" };
        _lab.SetChannels([kiln]);
        _lab.Alarms.Load([new AlarmDefinition(_lab.Signals[0].Identity, "AI0", AlarmKind.Above, 3)]);
        var alarm = _lab.Alarms.Alarms[0];
        var told = new List<string?>();
        alarm.PropertyChanged += (_, e) => told.Add(e.PropertyName);

        _lab.SetChannels([]);
        Assert.StartsWith("AI0 was above 3", alarm.Title);

        told.Clear();
        _lab.SetChannels(_channels);
        Assert.StartsWith("AI0 on Kiln was above 3", alarm.Title);
        Assert.Contains("Title", told);

        // The same device alone again needs no name.
        _lab.SetChannels([kiln]);
        Assert.StartsWith("AI0 was above 3", alarm.Title);
    }

    [Fact]
    public void Selection_AndItsLevel_StayOnAMathChannel_ThatGetsAnotherFormulaAndName()
    {
        _lab.SetChannels(_channels);
        _lab.IsCapture = true;
        _lab.IsOpen = true;
        AddMath("AI0 - AI1");
        _lab.SelectedSignal = _lab.Signals.Single(s => s.Name == "M1");
        _lab.Capture.LevelText = "1.5";

        _lab.Math.BeginEdit(_lab.Math.Channels[0]);
        _lab.Math.EditFormula = "AI0 - AI2";
        _lab.Math.SaveCommand.Execute(null);
        Assert.Equal(("M1", 1.5), (_lab.SelectedSignal!.Name, _lab.Capture.Level));

        _lab.Math.BeginEdit(_lab.Math.Channels[0]);
        _lab.Math.EditName = "Power";
        _lab.Math.SaveCommand.Execute(null);
        Assert.Equal("Power", _lab.SelectedSignal!.Name);
    }

    [Fact]
    public void DeletedMathChannel_AsksForItsAlarmsToo_AndTakesThemWithIt()
    {
        _lab.SetChannels(_channels);
        AddMath("AI0 - AI1");
        foreach (var name in new[] { "M1", "AI0" })
        {
            _lab.Alarms.BeginAdd(_lab.Signals.Single(s => s.Name == name));
            _lab.Alarms.EditLevel = "3";
            _lab.Alarms.SaveCommand.Execute(null);
        }

        _lab.Math.BeginEdit(_lab.Math.Channels[0]);
        _lab.Math.DeleteCommand.Execute(null);
        Assert.Equal("Delete it and its alarm?", _lab.Math.DeleteText);
        Assert.Single(_lab.Math.Channels);
        _lab.Math.DeleteCommand.Execute(null);
        Assert.Empty(_lab.Math.Channels);
        Assert.Equal("AI0", Assert.Single(_lab.Alarms.Alarms).Name);
    }

    /// <summary>The user looks at another tool, or closes the lab, and comes back to the picture. So does a board that was away.</summary>
    [Theory]
    [InlineData("tool")]
    [InlineData("panel")]
    [InlineData("board")]
    public void SingleCapture_IsStillThere_WhenTheUserComesBack(string way)
    {
        _lab.SetChannels(_channels);
        _lab.IsOpen = true;
        _lab.IsCapture = true;
        _lab.Capture.Mode = CaptureViewModel.ModeChoices.First(c => c.Value == TriggerMode.Single);
        Send(_lab.SelectedSignal!.Key, Signals.Sine(5000, 1000, 50, 2));
        Eventually(() => _lab.Capture.Status == "DONE");
        var picture = _lab.Capture.Capture;

        if (way == "tool") { _lab.IsHistogram = true; }
        else if (way == "panel") { _lab.IsOpen = false; }
        else { _lab.SetChannels([]); }

        _lab.Refresh();
        if (way == "tool") { _lab.IsCapture = true; }
        else if (way == "panel") { _lab.IsOpen = true; }
        else { _lab.SetChannels(_channels); }

        Send(_lab.SelectedSignal!.Key, Signals.Sine(5000, 1000, 50, 3), from: 100_000_000);
        for (var i = 0; i < 10; i++)
        {
            _lab.Refresh();
            Thread.Sleep(20);
        }

        Assert.Same(picture, _lab.Capture.Capture);
        Assert.Equal(("HELD", false), (_lab.Capture.Status, _lab.Capture.IsRunning));

        // Another channel is another question.
        _lab.SelectedSignal = _lab.Signals[1];
        Assert.False(_lab.Capture.HasResult);
    }

    /// <summary>The lab goes to another channel when the one of the picture goes away. The user did not ask for that.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SingleCapture_Stays_WhenOnlyItsChannelGoesAway(bool comesBack)
    {
        _lab.SetChannels(_channels);
        _lab.IsOpen = true;
        _lab.IsCapture = true;
        _lab.SelectedSignal = _lab.Signals[1];
        _lab.Capture.LevelText = "0.5";
        _lab.Capture.Mode = CaptureViewModel.ModeChoices.First(c => c.Value == TriggerMode.Single);
        Send(_lab.SelectedSignal!.Key, Signals.Sine(5000, 1000, 50, 2));
        Eventually(() => _lab.Capture.Status == "DONE");
        var picture = _lab.Capture.Capture;

        _lab.SetChannels([_channels[0], _channels[2]]);
        _lab.Refresh();
        Assert.Equal("AI0", _lab.SelectedSignal!.Name);
        Assert.Same(picture, _lab.Capture.Capture);
        Assert.Equal("HELD", _lab.Capture.Status);
        if (comesBack)
        {
            _lab.SetChannels(_channels);
            _lab.Refresh();
            Assert.Equal("AI1", _lab.SelectedSignal!.Name);
            Assert.Same(picture, _lab.Capture.Capture);
            Assert.Equal(0.5, _lab.Capture.Level);
            return;
        }

        // The user goes on with the channel that is there. The level was one of the other channel.
        _lab.Capture.ToggleRunCommand.Execute(null);
        Assert.False(_lab.Capture.HasResult);
        Assert.Null(_lab.Capture.Level);
        Send(_lab.SelectedSignal!.Key, Signals.Sine(5000, 1000, 50, 3), from: 100_000_000);
        Eventually(() => _lab.Capture.Status == "DONE");
        picture = _lab.Capture.Capture;
        Assert.Equal("AI0", picture!.Source.Name);

        // The first channel comes back. That must not take the new picture away.
        _lab.SetChannels(_channels);
        _lab.Refresh();
        Assert.Equal("AI1", _lab.SelectedSignal!.Name);
        Assert.Same(picture, _lab.Capture.Capture);
        Assert.Equal("HELD", _lab.Capture.Status);
    }

    [Fact]
    public void CaptureWithNoPicture_SaysWhatItWaitsFor()
    {
        _lab.SetChannels(_channels);
        _lab.IsOpen = true;
        _lab.IsCapture = true;
        _lab.Capture.Mode = CaptureViewModel.ModeChoices.First(c => c.Value == TriggerMode.Normal);
        _lab.Capture.LevelText = "100";
        Assert.StartsWith("Start the stream", _lab.Capture.Message);
        Send(_lab.SelectedSignal!.Key, Signals.Sine(100, 1000, 50, 2));
        Eventually(() => _lab.Capture.Message == "A capture needs 1,000 samples.");
        Send(_lab.SelectedSignal!.Key, Signals.Sine(3000, 1000, 50, 2), from: 1_000_000 + 100 * 10_000);
        Eventually(() => _lab.Capture.Message == "It waits for a trigger.");
    }

    [Fact]
    public void OpenPanel_ShowsTheSpectrumOfTheSelectedChannel()
    {
        _lab.SetChannels(_channels);
        _lab.SelectedSignal = _lab.Signals[1];
        _lab.IsOpen = true;
        Send(_lab.SelectedSignal.Key, Signals.Sine(5000, 1000, 50, 2, dc: 1));

        Eventually(() => _lab.Spectrum.Frame?.Power.Count == 2049 && !_lab.Spectrum.IsFilling);
        _now += LabToolViewModel.ReadoutIntervalMs;
        _lab.Refresh();
        Assert.Equal("50.00 Hz", _lab.Spectrum.Peaks[0].Frequency);
        Assert.Equal("2.000 V", _lab.Spectrum.Peaks[0].Amplitude);
        Assert.Equal("1.000 V", _lab.Spectrum.Dc);
        Assert.Equal("1.414 V", _lab.Spectrum.AcRms);
        Assert.Equal("0.24 Hz · 4.1 s", _lab.Spectrum.Resolution);
    }

    [Fact]
    public void AnotherWindow_KeepsThePicture_AndAnotherChannel_ClearsIt()
    {
        _lab.SetChannels(_channels);
        _lab.IsOpen = true;
        Send(_lab.SelectedSignal!.Key, Signals.Sine(5000, 1000, 50, 2));
        Eventually(() => _lab.Spectrum.HasResult);

        _lab.Spectrum.Window = SpectrumViewModel.WindowChoices.First(c => c.Value == WindowKind.FlatTop);
        Assert.True(_lab.Spectrum.HasResult);
        Eventually(() => _lab.Spectrum.Frame?.Window == WindowKind.FlatTop);

        _lab.SelectedSignal = _lab.Signals[1];
        Assert.False(_lab.Spectrum.HasResult);
        Assert.Empty(_lab.Spectrum.Peaks);
    }

    [Fact]
    public void Histogram_ShowsTheStatisticsOfTheSelectedChannel()
    {
        _lab.SetChannels(_channels);
        _lab.IsOpen = true;
        _lab.IsHistogram = true;
        Send(_lab.SelectedSignal!.Key, Signals.Sine(5000, 1000, 50, 2, phase: 0, dc: 1));

        Eventually(() => _lab.Histogram.Count == "5,000");
        Assert.Equal("1.000 V", _lab.Histogram.Mean);
        Assert.Equal("1.732 V", _lab.Histogram.Rms);
        Assert.Equal("4.000 V", _lab.Histogram.PeakToPeak);
        Assert.Equal("-1.000 V", _lab.Histogram.Minimum);
        Assert.False(_lab.Spectrum.HasResult);
    }

    [Fact]
    public void Capture_MeasuresTheSignal_AndHoldKeepsIt()
    {
        _lab.SetChannels(_channels);
        _lab.IsOpen = true;
        _lab.IsCapture = true;
        var wave = Signals.Sine(5000, 1000, 50, 2, dc: 1);
        Send(_lab.SelectedSignal!.Key, wave);
        Eventually(() => _lab.Capture.Frequency.Length > 0);
        Assert.Equal("50.00 Hz", _lab.Capture.Frequency);
        Assert.Equal("4.000 V", _lab.Capture.PeakToPeak);
        Assert.Equal("TRIGGERED", _lab.Capture.Status);
        Assert.Equal("Auto level", _lab.Capture.Summary);

        _lab.Capture.ToggleRunCommand.Execute(null);
        Assert.False(_lab.Capture.IsRunning);
        Assert.Equal("HELD", _lab.Capture.Status);
        var held = _lab.Capture.Capture;
        Send(_lab.SelectedSignal!.Key, wave, 20_000_000 + 5000 * 10_000L);
        for (var i = 0; i < 20; i++)
        {
            Thread.Sleep(10);
            _lab.Refresh();
        }

        Assert.Same(held, _lab.Capture.Capture);
    }

    [Fact]
    public void TriggerLevel_IsForgottenForAnotherSignal_AndAWrongNumberChangesNothing()
    {
        _lab.SetChannels(_channels);
        _lab.IsOpen = true;
        _lab.IsCapture = true;
        _lab.Capture.LevelText = "1.25";
        Assert.Equal((1.25, "1.250 V"), (_lab.Capture.Level, _lab.Capture.Summary));
        _lab.Capture.LevelText = "abc";
        Assert.Equal(1.25, _lab.Capture.Level);

        // Another tool and back is still the same signal.
        _lab.IsSpectrum = true;
        _lab.IsCapture = true;
        Assert.Equal(1.25, _lab.Capture.Level);

        _lab.SelectedSignal = _lab.Signals[1];
        Assert.Null(_lab.Capture.Level);
        _lab.Capture.LevelText = "";
        Assert.Null(_lab.Capture.Level);
    }

    /// <summary>A tool that does not show must cost nothing, and a button that goes off must not choose a tool.</summary>
    [Fact]
    public void OnlyTheToolThatShows_LooksAtTheSignal()
    {
        _lab.SetChannels(_channels);
        _lab.IsOpen = true;
        _lab.IsHistogram = true;
        _lab.IsSpectrum = false;
        Assert.Equal(LabTool.Histogram, _lab.Tool);
        Assert.Null(_lab.Spectrum.Signal);
        Assert.Same(_lab.SelectedSignal, _lab.Histogram.Signal);

        _lab.IsOpen = false;
        Assert.Null(_lab.Histogram.Signal);
        Assert.False(_engine.IsCollecting);
    }

    [Fact]
    public void NewNameAtTheStartOfARun_IsFollowed()
    {
        _lab.SetChannels(_channels);
        _lab.IsOpen = true;
        _channels[0].SetRecordedName("Motor");
        _lab.Refresh();
        Send(new SignalKey(_device.DeviceSerialNo, "Motor"), Signals.Sine(1000, 1000, 50, 2));
        Eventually(() => _lab.Spectrum.HasResult);
    }

    /// <summary>The same channels, some seconds later on the same clock. Nothing of the last stream may look live.</summary>
    [Fact]
    public void NewRun_ForgetsThePictureAndTheSamplesOfTheLastOne()
    {
        _lab.SetChannels(_channels);
        _lab.IsOpen = true;
        var key = _lab.SelectedSignal!.Key;
        Send(key, Signals.Sine(5000, 1000, 50, 2));
        Eventually(() => _lab.Spectrum.Peaks.Count > 0);

        _lab.StartRun();
        Assert.False(_lab.Spectrum.HasResult);
        Assert.Empty(_lab.Spectrum.Peaks);
        Send(key, Signals.Sine(25, 1000, 120, 2), from: 100_000_000);
        Eventually(() => _lab.Spectrum.Message.Contains("It has 25."));
        Assert.False(_lab.Spectrum.HasResult);

        Send(key, Signals.Sine(600, 1000, 120, 2), from: 100_000_000 + 25 * TimeSpan.TicksPerMillisecond);
        Eventually(() => _lab.Spectrum.Peaks.Count > 0);
        Assert.StartsWith("120.", Assert.Single(_lab.Spectrum.Peaks).Frequency);
    }

    /// <summary>The user can change both on the phone while the lab shows, and the live graph follows.</summary>
    [Fact]
    public void NewNameAndColourOfAChannel_ShowInTheLab()
    {
        _lab.SetChannels(_channels);
        _lab.IsOpen = true;
        _lab.Alarms.BeginAdd(_lab.SelectedSignal);
        _lab.Alarms.EditLevel = "3";
        _lab.Alarms.SaveCommand.Execute(null);
        var (signal, alarm) = (_lab.SelectedSignal!, Assert.Single(_lab.Alarms.Alarms));
        List<string?> told = [];
        signal.PropertyChanged += (_, e) => told.Add(e.PropertyName);
        alarm.PropertyChanged += (_, e) => told.Add($"alarm {e.PropertyName}");
        _lab.Refresh();
        Assert.Empty(told);

        _channels[0].ChannelColorBrush = Brushes.Lime;
        _channels[0].Name = "Heart";
        _lab.Refresh();

        Assert.Same(signal, _lab.SelectedSignal);
        Assert.Equal((Brushes.Lime, "Heart"), (signal.Color, signal.Name));
        Assert.Equal(["Color", "Name", "FullName"], told.Where(name => !name!.StartsWith("alarm")));
        Assert.Superset(new HashSet<string?> { "alarm Name", "alarm Title", "alarm ToolTipText", "alarm RowName" }, told.ToHashSet());

        // The channel goes off. The alarm waits for it with the name that the user knows.
        _lab.SetChannels(_channels[1..]);
        Assert.Equal((true, "Heart"), (alarm.IsWaiting, alarm.Name));
    }

    /// <summary>A mean of volts and scaled values is no value of the signal, and the picture of the one must not get the unit of the other.</summary>
    [Fact]
    public void NewScale_ForgetsTheSamplesOfTheOldOne()
    {
        _lab.SetChannels(_channels);
        _lab.IsOpen = true;
        _lab.IsHistogram = true;
        var key = _lab.SelectedSignal!.Key;
        _channels[0].ScaleExpression = "x * 100";
        _channels[0].IsScalingActive = true;
        _lab.Refresh();
        Send(key, [.. Enumerable.Repeat(200.0, 5000)]);
        Eventually(() => _lab.Histogram.Mean == "200.0");

        _channels[0].IsScalingActive = false;
        _lab.Refresh();
        Assert.False(_lab.Histogram.HasResult);
        Send(key, [.. Enumerable.Repeat(2.0, 3000)], from: 1_000_000 + 5000 * TimeSpan.TicksPerMillisecond);
        Eventually(() => _lab.Histogram.Count == "3,000");
        Assert.Equal(("2.000 V", "2.000 V"), (_lab.Histogram.Mean, _lab.Histogram.Maximum));
    }

    [Fact]
    public void NewScale_LeavesACaptureThatIsHeld_InItsOwnUnit()
    {
        _lab.SetChannels(_channels);
        _lab.IsOpen = true;
        _lab.IsCapture = true;
        Send(_lab.SelectedSignal!.Key, Signals.Sine(5000, 1000, 50, 2));
        Eventually(() => _lab.Capture.Frequency.Length > 0);
        _lab.Capture.ToggleRunCommand.Execute(null);
        _channels[0].ScaleExpression = "x * 100";
        _channels[0].IsScalingActive = true;
        _lab.Refresh();
        Assert.Equal(("HELD", "V", "4.000 V"), (_lab.Capture.Status, _lab.Capture.SourceUnit, _lab.Capture.PeakToPeak));
        _lab.Capture.ToggleRunCommand.Execute(null);
        Assert.False(_lab.Capture.HasResult);
    }

    /// <summary>A single capture of the last stream says DONE. When the user starts it again, it must not look like one of this stream.</summary>
    [Fact]
    public void SingleCaptureOfTheLastRun_GoesWhenTheUserStartsItAgain()
    {
        _lab.SetChannels(_channels);
        _lab.IsOpen = true;
        _lab.IsCapture = true;
        _lab.Capture.Mode = CaptureViewModel.ModeChoices.First(c => c.Value == TriggerMode.Single);
        Send(_lab.SelectedSignal!.Key, Signals.Sine(5000, 1000, 50, 2));
        Eventually(() => _lab.Capture.Status == "DONE");
        _lab.StartRun();
        Assert.True(_lab.Capture.HasResult);
        _lab.Capture.ToggleRunCommand.Execute(null);
        Assert.False(_lab.Capture.HasResult);
    }

    [Fact]
    public void SignalThatIsTooSlow_HasALimit_AndNoNumbers()
    {
        _lab.SetChannels(_channels);
        _lab.IsOpen = true;
        Send(_lab.SelectedSignal!.Key, Signals.Sine(4096, 1000, 1000.0 / 4096, 1, phase: Math.PI / 2, dc: 1.2));
        Eventually(() => _lab.Spectrum.Frame?.Power.Count == 2049 && _lab.Spectrum.Peaks.Count > 0);
        Assert.Equal(new PeakLine("< 0.73 Hz", "—"), Assert.Single(_lab.Spectrum.Peaks));
        Assert.StartsWith("≈", _lab.Spectrum.Dc);
        Assert.StartsWith("≈", _lab.Spectrum.AcRms);
        Assert.Contains("more samples in a frame", _lab.Spectrum.SlowHint);
    }

    [Fact]
    public void SignalThatIsTooFast_HasALimit_AndNoNumbers()
    {
        _lab.SetChannels(_channels);
        _lab.IsOpen = true;
        Send(_lab.SelectedSignal!.Key, Signals.Sine(4096, 1000, 499.8, 1));
        Eventually(() => _lab.Spectrum.Frame?.Power.Count == 2049 && _lab.Spectrum.Peaks.Count > 0);
        Assert.Equal(new PeakLine("> 499.27 Hz", "—"), Assert.Single(_lab.Spectrum.Peaks));
        Assert.StartsWith("≈", _lab.Spectrum.AcRms);
        Assert.Contains("above 499.27 Hz", _lab.Spectrum.SlowHint);
    }

    private void AddMath(string formula)
    {
        _lab.Math.BeginAdd();
        _lab.Math.EditFormula = formula;
        _lab.Math.SaveCommand.Execute(null);
    }

    /// <param name="loseEach">One in this many samples does not come. 0: all of them come.</param>
    private void Send(SignalKey key, double[] values, long from = 1_000_000, int rate = 1000, int loseEach = 0)
    {
        for (var n = 0; n < values.Length; n++)
        {
            if (loseEach > 0 && n % loseEach == loseEach - 1) { continue; }
            _engine.Log(new DataSample
            {
                DeviceSerialNo = key.DeviceSerial, ChannelName = key.Name, Value = values[n],
                TimestampTicks = from + n * TimeSpan.TicksPerSecond / rate,
            });
        }
    }

    private void Eventually(Func<bool> condition) => Assert.True(SpinWait.SpinUntil(() =>
    {
        _now += LabToolViewModel.ReadoutIntervalMs;
        _lab.Refresh();
        return condition();
    }, TimeSpan.FromSeconds(10)), "The panel did not get there in 10 s.");
}

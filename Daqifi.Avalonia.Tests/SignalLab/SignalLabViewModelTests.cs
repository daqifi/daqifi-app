using System.Globalization;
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
        Assert.Contains("longer length", _lab.Spectrum.SlowHint);
    }

    private void Send(SignalKey key, double[] values, long from = 1_000_000)
    {
        for (var n = 0; n < values.Length; n++)
        {
            _engine.Log(new DataSample
            {
                DeviceSerialNo = key.DeviceSerial, ChannelName = key.Name, Value = values[n],
                TimestampTicks = from + n * TimeSpan.TicksPerSecond / 1000,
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

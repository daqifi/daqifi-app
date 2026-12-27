using Avalonia.Media;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

/// <summary>The times that a recorded signal was past a limit.</summary>
public sealed class LimitSearchTests
{
    private const long Ms = TimeSpan.TicksPerMillisecond;
    private static readonly long T0 = ArrayRecording.T0;
    private static readonly SignalKey Key = new("SN1", "AI0");

    private static LimitSearch Search(AlarmKind kind, double level, double hysteresis, double[] values, long[]? ticks = null, int most = 100)
    {
        var search = new LimitSearch(kind, level, hysteresis, most);
        ticks ??= [.. Enumerable.Range(0, values.Length).Select(n => T0 + n * Ms)];
        // One sample in each block: what is between two blocks must not matter.
        for (var i = 0; i < values.Length; i++) { search.Feed(values.AsSpan(i, 1), ticks.AsSpan(i, 1)); }
        search.End();
        return search;
    }

    [Fact]
    public void Events_HaveTheirStart_TheirEnd_AndTheirFarthestValue()
    {
        var search = Search(AlarmKind.Above, 3, 0, [0, 4, 5, 4, 1, 1, 3.5, 2, 9]);
        Assert.Equal(
            [new(T0 + Ms, T0 + 4 * Ms, 5, false), new(T0 + 6 * Ms, T0 + 7 * Ms, 3.5, false), new(T0 + 8 * Ms, T0 + 8 * Ms, 9, true)],
            search.Events);
        Assert.Equal((3, 4 * Ms, 3 * Ms, 9.0), (search.Count, search.TotalTicks, search.Longest!.Ticks, search.Farthest!.Extreme));
    }

    [Fact]
    public void Below_LooksAtTheOtherSide()
    {
        var search = Search(AlarmKind.Below, 1, 0, [2, 0.5, -3, 2, 0, 2]);
        Assert.Equal([-3.0, 0], search.Events.Select(e => e.Extreme));
        Assert.Equal(-3, search.Farthest!.Extreme);
    }

    /// <summary>With a hysteresis the noise at the limit is one event, as for a live alarm.</summary>
    [Fact]
    public void Hysteresis_JoinsWhatIsOneEvent()
    {
        double[] values = [0, 3.1, 2.9, 3.1, 2.9, 3.2, 2.4, 0];
        Assert.Equal(3, Search(AlarmKind.Above, 3, 0, values).Count);
        var one = Assert.Single(Search(AlarmKind.Above, 3, 0.5, values).Events);
        Assert.Equal((T0 + Ms, T0 + 6 * Ms, 3.2), (one.FromTicks, one.ToTicks, one.Extreme));
    }

    /// <summary>Nobody knows what the signal did in a gap, so its hours are not a time past the limit.</summary>
    [Fact]
    public void AGap_EndsAnEvent()
    {
        double[] values = [0, 5, 5, 5, 5, 0];
        long[] ticks = [T0, T0 + Ms, T0 + 2 * Ms, T0 + 3_600_000 * Ms, T0 + 3_600_001 * Ms, T0 + 3_600_002 * Ms];
        var search = Search(AlarmKind.Above, 3, 0, values, ticks);
        Assert.Equal([(Ms, true), (2 * Ms, false)], search.Events.Select(e => (e.Ticks, e.IsOpen)));
        Assert.Equal(3 * Ms, search.TotalTicks);
    }

    /// <summary>Some recordings have two samples at one time. That is not a clock that went back.</summary>
    [Fact]
    public void TwoSamplesAtOneTime_DoNotEndAnEvent()
    {
        long[] ticks = [T0, T0 + Ms, T0 + 2 * Ms, T0 + 2 * Ms, T0 + 3 * Ms, T0 + 4 * Ms];
        var search = Search(AlarmKind.Above, 3, 0, [0, 5, 5, 5, 5, 0], ticks);
        Assert.Equal([(3 * Ms, false)], search.Events.Select(e => (e.Ticks, e.IsOpen)));
    }

    /// <summary>The part starts one sample before a gap. Only the samples after the gap tell that it is one.</summary>
    [Fact]
    public void AGapAfterTheFirstSample_IsNotPastTheLimit()
    {
        long[] ticks = [T0, T0 + 3_600_000 * Ms, T0 + 3_600_001 * Ms, T0 + 3_600_002 * Ms];
        var search = Search(AlarmKind.Above, 3, 0, [5, 5, 5, 0], ticks);
        Assert.Equal([(0L, true), (2 * Ms, false)], search.Events.Select(e => (e.Ticks, e.IsOpen)));
        Assert.Equal(2 * Ms, search.TotalTicks);
    }

    /// <summary>The mean time between two samples has the pause in it, and says nothing about the digits that a time needs.</summary>
    [Fact]
    public async Task Lab_TellsTwoFastEventsApart_InARecordingWithAPause()
    {
        long[] ticks = [T0, T0 + Ms / 10, T0 + Ms / 5, T0 + 3 * Ms / 10, T0 + 5000 * Ms, T0 + 5001 * Ms];
        var lab = Lab(new ArrayRecording([0, 5, 0, 5, 0, 0], ticks), key => key == Key ? new AlarmDefinition(Key, "AI0", AlarmKind.Above, 3, 0) : null);
        await lab.Work;
        Assert.Equal(["0:00.0001", "0:00.0003"], lab.Limits.Rows.Select(r => r.Start));
    }

    /// <summary>The table has an end, and the sums are of all.</summary>
    [Fact]
    public void ManyEvents_AreAllCounted()
    {
        double[] values = [.. Enumerable.Range(0, 1000).Select(n => n % 2 == 0 ? 0.0 : n)];
        var search = Search(AlarmKind.Above, 0.5, 0, values, most: 10);
        Assert.Equal((10, 500, 999.0), (search.Events.Count, search.Count, search.Farthest!.Extreme));
        // The last one has no sample after it.
        Assert.Equal(499 * Ms, search.TotalTicks);
    }

    [Fact]
    public async Task Lab_StartsWithTheAlarmOfTheChannel_AndMarksTheRowThatTheUserSelects()
    {
        var lab = Lab(new ArrayRecording(Pulses()), key => key == Key ? new AlarmDefinition(Key, "AI0", AlarmKind.Above, 3, 0.5) : null);
        await lab.Work;
        Assert.Equal(("3", "0.5"), (lab.Limits.LevelText, lab.Limits.HysteresisText));
        Assert.Equal(["0:01.000", "0:03.000", "0:05.000"], lab.Limits.Rows.Select(r => r.Start));
        Assert.Equal("100.00 ms", lab.Limits.Rows[0].Duration);
        Assert.Equal(("3", "300.00 ms", "100.00 ms", "5.000 V", "HIGHEST"),
            (lab.Limits.Count, lab.Limits.Total, lab.Limits.Longest, lab.Limits.Farthest, lab.Limits.FarthestTitle));
        Assert.True(double.IsNaN(lab.MarkerAt));

        lab.Limits.Selected = lab.Limits.Rows[1];
        Assert.Equal((3000.0, 3100.0), (lab.MarkerAt, lab.MarkerTo));

        // Another level finds the same pulse, so it stays the one to look at.
        lab.Limits.LevelText = "4";
        await lab.Work;
        Assert.Equal("0:03.000", lab.Limits.Selected?.Start);
        Assert.Equal(3000, lab.MarkerAt);

        lab.IsSpectrum = true;
        Assert.True(double.IsNaN(lab.MarkerAt));
        lab.SelectedSignal = lab.Signals[1];
        Assert.Empty(lab.Limits.LevelText);
    }

    /// <summary>On a phone the lab is in the place of the plot, so it must go away and leave the mark there.</summary>
    [Fact]
    public async Task ShowOnPlot_ClosesTheLab_AndLeavesTheMark()
    {
        var lab = Lab(new ArrayRecording(Pulses()), key => key == Key ? new AlarmDefinition(Key, "AI0", AlarmKind.Above, 3, 0.5) : null);
        await lab.Work;
        Assert.False(lab.ShowOnPlotCommand.CanExecute(null));
        lab.Limits.Selected = lab.Limits.Rows[1];
        Assert.True(lab.HasPlace && lab.ShowOnPlotCommand.CanExecute(null));
        lab.ShowOnPlotCommand.Execute(null);
        Assert.Equal((false, 3000.0, 3100.0), (lab.IsOpen, lab.MarkerAt, lab.MarkerTo));

        // The same table and the same row, to go on with the next one.
        lab.IsOpen = true;
        await lab.Work;
        Assert.Equal((3, "0:03.000"), (lab.Limits.Rows.Count, lab.Limits.Selected?.Start));
        lab.IsOpen = false;
        Assert.True(double.IsNaN(lab.MarkerAt));

        lab.IsOpen = true;
        await lab.Work;
        lab.ShowOnPlotCommand.Execute(null);
        lab.SetRecording(null, []);
        Assert.True(double.IsNaN(lab.MarkerAt));
    }

    [Fact]
    public async Task Lab_SaysWhyThereIsNoRow()
    {
        var recording = new ArrayRecording(Pulses());
        var lab = Lab(recording, _ => null);
        await lab.Work;
        Assert.Contains("Give a level", lab.Limits.Message);
        Assert.Equal(0, recording.Reads);

        lab.Limits.LevelText = "6";
        await lab.Work;
        Assert.Equal("The signal is never above 6.000 V in this part. Its highest value is 5.000 V.", lab.Limits.Message);

        lab.Limits.LevelText = "no number";
        Assert.Equal("6", lab.Limits.LevelText);

        recording.IsGone = true;
        lab.Limits.LevelText = "4";
        await lab.Work;
        Assert.Contains("not in the app any more", lab.Limits.Message);
    }

    /// <summary>The user compares two tests, and the plot is empty for a moment between them.</summary>
    [Fact]
    public async Task TheLimit_Stays_ForTheSameChannelOfTheNextRecording()
    {
        var lab = Lab(new ArrayRecording(Pulses()), _ => null);
        lab.Limits.LevelText = "4";
        lab.SetRecording(null, []);
        lab.SetRecording(new ArrayRecording(Pulses()), [new LabSignal(Key, Brushes.Red, "V")]);
        lab.SetRange(new DateTime(T0), 0, 4000);
        await lab.Work;
        Assert.Equal(("4", "2"), (lab.Limits.LevelText, lab.Limits.Count));
    }

    /// <summary>6 seconds at 1 kHz, with a pulse of 5 V for 0.1 s at 1, 3 and 5 seconds.</summary>
    private static double[] Pulses() => [.. Enumerable.Range(0, 6000).Select(n => n / 1000 % 2 == 1 && n % 1000 < 100 ? 5.0 : 0)];

    private static RecordedLabViewModel Lab(IRecording recording, Func<SignalKey, AlarmDefinition?> alarmOf)
    {
        var lab = new RecordedLabViewModel(action => action(), new CaptureLibrary(Path.Combine(Path.GetTempPath(), "no-captures")), alarmOf);
        lab.SetRecording(recording, [new LabSignal(Key, Brushes.Red, "V"), new LabSignal(new SignalKey("SN1", "AI1"), Brushes.Blue, "V")]);
        lab.IsLimits = true;
        lab.SetRange(new DateTime(T0), 0, 6000);
        lab.IsOpen = true;
        return lab;
    }
}

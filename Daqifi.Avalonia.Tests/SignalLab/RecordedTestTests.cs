using Daqifi.Desktop.Device;
using System.Text;
using Avalonia.Media;
using Avalonia.Platform;
using Daqifi.SignalLab;
using SkiaSharp;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

public sealed class RecordedTestTests : IDisposable
{
    private const string Serial = "SN1";
    private static readonly long T0 = ArrayRecording.T0;
    private readonly string _folder = Directory.CreateTempSubdirectory().FullName;

    private readonly List<RecordedLabViewModel> _labs = [];

    public void Dispose()
    {
        foreach (var lab in _labs)
        {
            // The lab writes its settings to the folder half a second after a change. The close writes them now.
            lab.IsOpen = false;
            lab.Saving.Wait();
        }

        Directory.Delete(_folder, recursive: true);
    }

    [Theory]
    [InlineData(1.0, 3.0, TestVerdict.Pass)] // A value that is equal to its limit is not past it.
    [InlineData(1.1, 3.0, TestVerdict.Fail)]
    [InlineData(1.0, 2.9, TestVerdict.Fail)]
    [InlineData(null, 3.0, TestVerdict.Pass)]
    [InlineData(1.0, null, TestVerdict.Pass)]
    [InlineData(null, null, TestVerdict.Incomplete)]
    [InlineData(3.0, 1.0, TestVerdict.Incomplete)]
    public void Verdict_IsOfEachSample(double? low, double? high, TestVerdict expected)
    {
        var result = Run(new ArrayRecording([2, 1, 2, 3, 2]), Limit("AI0", low, high));
        Assert.Equal((expected, expected), (result.Verdict, result.Channels[0].Verdict));
        Assert.Equal(expected == TestVerdict.Incomplete, result.Channels[0].Problem.Length > 0);
    }

    /// <summary>A screen reader reads this text for the test in the closed list. It read "LimitSet { Id = …".</summary>
    [Fact]
    public void A_test_reads_as_its_name() => Assert.Equal("Pump", new LimitSet(Guid.NewGuid(), "Pump", []).ToString());

    [Fact]
    public void OneSampleOfMany_FailsTheTest_AndTheResultSaysWhereItIs()
    {
        var values = Enumerable.Repeat(2.0, 10_000).ToArray();
        values[7_003] = 5.1;
        values[8_000] = values[8_001] = -1;
        var channel = Run(new ArrayRecording(values), Limit("AI0", 0, 5)).Channels[0];
        Assert.Equal((TestVerdict.Fail, 2, 3 * TimeSpan.TicksPerMillisecond), (channel.Verdict, channel.Times, channel.PastTicks));
        Assert.Equal((T0 + 7_003 * TimeSpan.TicksPerMillisecond, 5.1), (channel.First!.FromTicks, channel.First.Extreme));
        Assert.Equal((-1, 5.1, 10_000), (channel.Samples.Minimum, channel.Samples.Maximum, channel.Samples.Count));
        Assert.Contains("2 times, 3.0000 ms in all. The first time is at 0:07.003", TestText.Detail(channel, T0));
    }

    [Fact]
    public void ChannelThatCouldNotBeChecked_IsNoPass_AndAFailureWins()
    {
        var recording = new ArrayRecording([1, 2, 3]);
        var missing = Limit("AI7", 0, 5);
        Assert.Equal(TestVerdict.Incomplete, Run(recording, Limit("AI0", 0, 5), missing).Verdict);
        Assert.Equal(TestVerdict.Fail, Run(recording, Limit("AI0", 0, 2), missing).Verdict);
        // The limits are in volts, and the channel has a scale expression now.
        Assert.Equal(TestVerdict.Incomplete, Run(recording, Limit("AI1", 0, 5)).Verdict);
        Assert.Equal(TestVerdict.Incomplete, Run(new ArrayRecording([]), Limit("AI0", 0, 5)).Verdict);
        Assert.Equal(TestVerdict.Incomplete, Run(recording).Verdict);
    }

    [Fact]
    public void ImportThatStopped_IsNoPass()
    {
        var facts = new RecordingFacts("Part", new DateTime(2026, 1, 1), IsComplete: false, Missing: string.Empty);
        Assert.Equal(TestVerdict.Incomplete, Run(new ArrayRecording([1, 2]) { Facts = facts }, Limit("AI0", 0, 5)).Verdict);
        Assert.Equal(TestVerdict.Pass, Run(new ArrayRecording([1, 2]) { Facts = facts with { IsComplete = true } }, Limit("AI0", 0, 5)).Verdict);
        Assert.Equal(TestVerdict.Fail, Run(new ArrayRecording([1, 9]) { Facts = facts }, Limit("AI0", 0, 5)).Verdict);
    }

    [Fact]
    public void Gap_IsInTheResult()
    {
        var times = Enumerable.Range(0, 100).Select(n => T0 + (n < 50 ? n : n + 2000) * TimeSpan.TicksPerMillisecond).ToArray();
        var channel = Run(new ArrayRecording(Enumerable.Repeat(1.0, 100).ToArray(), times), Limit("AI0", 0, 5)).Channels[0];
        Assert.Equal((TestVerdict.Pass, 1, 2001 * TimeSpan.TicksPerMillisecond), (channel.Verdict, channel.Gaps, channel.GapTicks));
        Assert.Contains("not checked", TestText.Detail(channel, T0));
    }

    [Fact]
    public void Test_ServesAnotherBoard_ButNotTwoAtOnce()
    {
        var recording = new ArrayRecording([1, 2, 3]);
        var test = new LimitSet(Guid.NewGuid(), "Test", [new ChannelLimit("AI0", "SN1", "V", 0, 5)]);
        TestVerdict On(params string[] serials) =>
            RecordedTest.Run(recording, [.. serials.Select(s => (new SignalKey(s, "AI0"), "V"))], test, default)!.Verdict;
        Assert.Equal(TestVerdict.Pass, On("SN2"));
        Assert.Equal(TestVerdict.Pass, On("SN1", "SN2"));
        // Nobody can tell which of the two it is for.
        Assert.Equal(TestVerdict.Incomplete, On("SN2", "SN3"));
    }

    /// <summary>One board must not stand in for two, whether they have the same channel or not.</summary>
    [Theory]
    [InlineData("SN1:AI0 SN2:AI0", TestVerdict.Pass)]
    [InlineData("SN1:AI0", TestVerdict.Incomplete)]
    [InlineData("SN1:AI0 SN3:AI0", TestVerdict.Pass)]
    [InlineData("SN3:AI0", TestVerdict.Incomplete)]
    [InlineData("SN3:AI0 SN4:AI0", TestVerdict.Incomplete)]
    [InlineData("SN1:AI0 SN3:AI0 SN4:AI0", TestVerdict.Incomplete)]
    [InlineData("SN3:AI0 SN3:AI1", TestVerdict.Incomplete, "AI1")]
    [InlineData("SN1:AI0 SN1:AI1", TestVerdict.Incomplete, "AI1")]
    public void TestForTwoBoards_NeedsBoth(string recorded, TestVerdict expected, string second = "AI0")
    {
        var test = new LimitSet(Guid.NewGuid(), "Test", [new ChannelLimit("AI0", "SN1", "V", 0, 5), new ChannelLimit(second, "SN2", "V", 0, 5)]);
        var signals = recorded.Split(' ').Select(s => s.Split(':')).Select(s => (new SignalKey(s[0], s[1]), "V")).ToArray();
        var result = RecordedTest.Run(new ArrayRecording([1, 2, 3]), signals, test, default)!;
        Assert.Equal(expected, result.Verdict);
        var measured = result.Channels.Select(c => c.Signal).OfType<SignalKey>().ToArray();
        Assert.Equal(measured.Distinct(), measured);
    }

    [Fact]
    public void TwoBoardsWithOneChannelName_HaveTheirOwnResultAndName()
    {
        var test = new LimitSet(Guid.NewGuid(), "Pumps", [new ChannelLimit("AI0", "4711", "V", 0, 5), new ChannelLimit("AI0", "4712", "V", 0, 2)]);
        var recording = new ArrayRecording([1, 2, 3]);
        var result = RecordedTest.Run(recording, [(new SignalKey("4711", "AI0"), "V"), (new SignalKey("4712", "AI0"), "V")], test, default)!;
        Assert.Equal([("AI0, Board 1", TestVerdict.Pass), ("AI0, Board 2", TestVerdict.Fail)], result.Channels.Select(c => (test.NameOf(c.Limit), c.Verdict)));
        Assert.Equal([$"Board 1 {DeviceSerials.ToDisplay("4711")}", $"Board 2 {DeviceSerials.ToDisplay("4712")}"], TestReport.SerialsOf(result));

        var store = new LimitSetStore(Path.Combine(_folder, "tests.json"));
        store.Save(test);
        var editor = new TestViewModel(store);
        editor.Load();
        Assert.Equal([$"Board 1, {DeviceSerials.ToDisplay("4711")}", $"Board 2, {DeviceSerials.ToDisplay("4712")}"], editor.Rows.Select(r => r.Board));
        Assert.Equal("Highest value of AI0 of Board 2", editor.Rows[1].HighName);
        editor.Rows[1].RemoveCommand.Execute(null);
        Assert.Equal(string.Empty, Assert.Single(editor.Rows).Board);

        // For the eye: DAQIFI_KEEP_REPORT_TWO names a file for the report.
        using var fonts = Fonts();
        var pdf = TestReport.Create(recording, result, T0, new DateTime(2026, 1, 2), fonts, isA4: true, withSerial: false);
        if (Environment.GetEnvironmentVariable("DAQIFI_KEEP_REPORT_TWO") is { Length: > 0 } path) { File.WriteAllBytes(path, pdf); }
    }

    [Fact]
    public void Editor_NamesTheBoardThatWasMeasured_WhenItStandsInForAnother()
    {
        var test = new LimitSet(Guid.NewGuid(), "Pumps", [new ChannelLimit("AI0", "4711", "V", 0, 5), new ChannelLimit("AI0", "4712", "V", 0, 2)]);
        var recording = new ArrayRecording([1, 2, 3]);
        var result = RecordedTest.Run(recording, [(new SignalKey("4711", "AI0"), "V"), (new SignalKey("4713", "AI0"), "V")], test, default)!;
        var store = new LimitSetStore(Path.Combine(_folder, "tests.json"));
        store.Save(test);
        var editor = new TestViewModel(store);
        editor.Load();
        var changed = new List<string?>();
        editor.Rows[1].PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        editor.Show(recording, result, T0);
        var (one, two, three) = (DeviceSerials.ToDisplay("4711"), DeviceSerials.ToDisplay("4712"), DeviceSerials.ToDisplay("4713"));
        Assert.Equal(
            [($"Board 1, {one}", TestVerdict.Pass), ($"Board 2, {three}\nin place of {two}", TestVerdict.Fail)],
            editor.Rows.Select(r => (r.Board, r.Verdict!.Value)));
        Assert.Contains(nameof(TestLimitViewModel.Board), changed);
        Assert.Equal([$"Board 1 {one}", $"Board 2 {three}"], TestReport.SerialsOf(result));

        // Another limit takes the result away. The limit is still for the board that the user made it for.
        editor.Rows[1].HighText = "4";
        Assert.Equal(($"Board 2, {two}", "4712"), (editor.Rows[1].Board, editor.Rows[1].Limit.DeviceSerial));
    }

    [Fact]
    public void Value_ShowsOnWhichSideOfTheLimitItIs()
    {
        var limit = Limit("AI0", 0, 5);
        Assert.Equal("5.0000001 V", RecordedTest.TextOf(5.0000001, limit));
        Assert.Equal("5 V", RecordedTest.TextOf(5, limit));
        Assert.Equal("4.12346 V", RecordedTest.TextOf(4.123456789, limit));
    }

    [Fact]
    public void Store_KeepsTheTestsOfAnotherCopyOfTheApp()
    {
        var path = Path.Combine(_folder, LimitSetStore.FileName);
        var (one, other) = (new LimitSetStore(path), new LimitSetStore(path));
        var (a, b) = (new LimitSet(Guid.NewGuid(), "A", [Limit("AI0", 0.1, null)]), new LimitSet(Guid.NewGuid(), "B", []));
        one.Save(a);
        other.Save(b);
        one.Save(a with { Name = "A2" });
        Assert.Equal(["A2", "B"], other.Load().Select(t => t.Name));
        Assert.Equal(a.Limits, other.Load()[0].Limits);
        other.Delete(a.Id);
        Assert.Equal(["B"], one.Load().Select(t => t.Name));
    }

    [Fact]
    public async Task Lab_ChecksTheWholeRecording_AlsoWhenThePlotShowsAPart()
    {
        var values = Enumerable.Repeat(1.0, 1000).ToArray();
        values[900] = 9;
        var lab = NewLab();
        Open(lab, new ArrayRecording(values) { Id = Guid.NewGuid() });
        lab.SetRange(T0, T0 + 100 * TimeSpan.TicksPerMillisecond);
        lab.Test.AddLimitCommand.Execute(null);
        await lab.Work;
        Assert.Equal((TestVerdict.Incomplete, "Test 1"), (lab.Test.Verdict, lab.Test.Name));
        lab.Test.Rows[0].HighText = "5";
        // The verdict of the limits from before is not there while the app checks the new ones.
        Assert.Null(lab.Test.Verdict);
        await lab.Work;
        Assert.Equal(TestVerdict.Fail, lab.Test.Verdict);
        lab.Test.Rows[0].ShowFirstCommand.Execute(null);
        Assert.True(double.IsFinite(lab.MarkerAt) && lab.MarkerTo > lab.MarkerAt);
        lab.Test.Rows[0].HighText = "9";
        await lab.Work;
        Assert.Equal(TestVerdict.Pass, lab.Test.Verdict);
    }

    /// <summary>"1" was in the box for the highest value, and beside it was still PASS for the limit from before.</summary>
    [Fact]
    public async Task WhileALimitIsWritten_ThereIsNoResultAndNoReport()
    {
        var lab = NewLab();
        Open(lab, new ArrayRecording([3, 3, 3]) { Id = Guid.NewGuid() });
        lab.Test.AddLimitCommand.Execute(null);
        lab.Test.Rows[0].HighText = "5";
        await lab.Work;
        var row = lab.Test.Rows[0];
        Assert.True(lab.Test.IsPass && row.IsPass && lab.Test.ExportCommand.CanExecute(null));

        row.IsHighEdited = true;
        Assert.Equal((null, null, "NOT CHECKED", string.Empty), (lab.Test.Verdict, row.Verdict, lab.Test.VerdictText, row.VerdictText));
        Assert.False(lab.Test.IsPass || row.IsPass || lab.Test.ExportCommand.CanExecute(null));

        // The user goes back to the old number.
        row.IsHighEdited = false;
        Assert.True(lab.Test.IsPass && row.IsPass && lab.Test.ExportCommand.CanExecute(null));

        row.IsHighEdited = true;
        row.HighText = "1";
        await lab.Work;
        row.IsHighEdited = false;
        Assert.True(lab.Test.IsFail && row.IsFail);
    }

    [Fact]
    public async Task NextRecording_GetsTheSameTest_AndNoOldVerdict()
    {
        var lab = NewLab();
        Open(lab, new ArrayRecording([1, 1, 1]) { Id = Guid.NewGuid() });
        lab.Test.AddLimitCommand.Execute(null);
        lab.Test.Rows[0].HighText = "5";
        lab.Test.Name = "Pump";
        await lab.Work;
        Assert.Equal(TestVerdict.Pass, lab.Test.Verdict);
        Open(lab, new ArrayRecording([1, 9, 1]) { Id = Guid.NewGuid() });
        Assert.Null(lab.Test.Verdict);
        await lab.Work;
        Assert.Equal((TestVerdict.Fail, "Pump"), (lab.Test.Verdict, lab.Test.Name));
    }

    /// <summary>An older app does not know the tool, and would take the file for a damaged one.</summary>
    [Fact]
    public async Task TheFileOfTheLab_HasNoToolThatAnOlderAppDoesNotKnow()
    {
        var id = Guid.NewGuid();
        var lab = NewLab();
        Open(lab, new ArrayRecording([1, 1]) { Id = id });
        lab.Test.NewCommand.Execute(null);
        await lab.Work;
        lab.IsOpen = false;
        Assert.DoesNotContain("\"Tool\": \"Test\"", await File.ReadAllTextAsync(Path.Combine(_folder, "states.json")));
        var again = NewLab();
        again.SetRecording(new ArrayRecording([1, 1]) { Id = id }, Signals);
        Assert.True(again.IsTest);
    }

    [Fact]
    public void Report_HasEachPage_AndAnyName()
    {
        var values = Enumerable.Range(0, 20_000).Select(n => 2.5 + 2 * Math.Sin(n / 500.0) + (n == 12_345 ? 6 : 0)).ToArray();
        var recording = new ArrayRecording(values) { Facts = new RecordingFacts("Pump under load", new DateTime(2026, 1, 1, 9, 30, 0), true, "2 gaps, approximately 1.2 s in all") };
        ChannelLimit[] limits = [Limit("AI0", 0, 5), Limit("AI0", 0, 6), Limit("AI0", null, 6), Limit("AI9", 0, 1)];
        var test = new LimitSet(Guid.NewGuid(), "Pump test with a name that is so long that it does not fit in one line of the page", limits);
        var result = RecordedTest.Run(recording, [(new SignalKey(Serial, "AI0"), "V")], test, default)!;
        using var fonts = Fonts();
        var pdf = TestReport.Create(recording, result, T0, new DateTime(2026, 1, 2), fonts, isA4: true, withSerial: true);
        if (Environment.GetEnvironmentVariable("DAQIFI_KEEP_REPORT") is { Length: > 0 } path) { File.WriteAllBytes(path, pdf); }
        var text = Encoding.Latin1.GetString(pdf);
        Assert.StartsWith("%PDF-", text);
        Assert.Contains("/Count 2", text);
        recording.IsGone = true;
        Assert.Throws<RecordingGoneException>(() => TestReport.Create(recording, result, T0, DateTime.Now, fonts, isA4: true, withSerial: true));
    }

    /// <summary>A report is often sent to others, so the serial number is in it only when the user wants that.</summary>
    [Fact]
    public void Report_NamesTheDevice_OnlyWhenAsked()
    {
        using var fonts = Fonts();
        Assert.Equal(ReportOf("4711", withSerial: false), ReportOf("4712", withSerial: false));
        Assert.NotEqual(ReportOf("4711", withSerial: true), ReportOf("4712", withSerial: true));
        // The file has the time of the report and not of the clock. If not, two reports of different seconds would differ.
        Assert.Contains("D:202601", Encoding.Latin1.GetString(ReportOf("4711", withSerial: false)));

        byte[] ReportOf(string serial, bool withSerial)
        {
            var recording = new ArrayRecording([1, 2, 3]);
            var result = RecordedTest.Run(recording, [(new SignalKey(serial, "AI0"), "V")], new LimitSet(Guid.Empty, "Pump", [new ChannelLimit("AI0", serial, "V", 0, 5)]), default)!;
            return TestReport.Create(recording, result, T0, new DateTime(2026, 1, 2), fonts, isA4: true, withSerial);
        }
    }

    [Fact]
    public async Task SavingAReport_HasTheSerialOnlyInTheOneReportThatTheUserWantsItIn()
    {
        var asked = new List<bool>();
        string? problem = null;
        var tests = new TestViewModel(new LimitSetStore(Path.Combine(_folder, "tests.json")), (_, _, _, _, withSerial, saved) =>
        {
            asked.Add(withSerial);
            if (problem is null) { saved(Path.Combine(_folder, "Reports", "Pump.pdf")); }
            return Task.FromResult(problem);
        });
        var recording = new ArrayRecording([1, 2, 3]);
        tests.Show(recording, RecordedTest.Run(recording, [(new SignalKey(Serial, "AI0"), "V")], new LimitSet(Guid.Empty, "Pump", [Limit("AI0", 0, 5)]), default)!, T0);
        await tests.ExportCommand.ExecuteAsync(null);
        tests.IsSerialInReport = true;
        problem = "The report could not be written. Try again.";
        await tests.ExportCommand.ExecuteAsync(null);
        Assert.Equal([false, true], asked);
        Assert.Equal((problem, string.Empty), (tests.Problem, tests.Saved));
        problem = null;
        await tests.ExportCommand.ExecuteAsync(null);
        await tests.ExportCommand.ExecuteAsync(null);
        Assert.Equal([false, true, true, false], asked);
        Assert.Equal((string.Empty, "Saved in Reports: Pump.pdf"), (tests.Problem, tests.Saved));
    }

    /// <summary>INV-AI-9: the values are good, and the rest of the test was not recorded.</summary>
    [Fact]
    public void TestThatEndedEarly_IsNoPass()
    {
        var whole = new RecordingFacts("Pump", new DateTime(2026, 1, 1), IsComplete: true, Missing: string.Empty);
        var part = whole with { TestEndedEarly = "The person pressed STOP." };
        Assert.Equal(TestVerdict.Pass, Run(new ArrayRecording([1, 2]) { Facts = whole }, Limit("AI0", 0, 5)).Verdict);
        Assert.Equal(TestVerdict.Incomplete, Run(new ArrayRecording([1, 2]) { Facts = part }, Limit("AI0", 0, 5)).Verdict);
        Assert.Equal(TestVerdict.Fail, Run(new ArrayRecording([1, 9]) { Facts = part }, Limit("AI0", 0, 5)).Verdict);
        Assert.Equal("The test ended early. The person pressed STOP.", TestText.Recording(part));
    }

    /// <summary>A test that an AI assistant made: the user sees it when they open the recording.</summary>
    [Fact]
    public void KeptTest_IsTheOneOfItsRecording_AndIsThereOnce()
    {
        var (first, second) = (new ArrayRecording([1, 2, 3]) { Id = Guid.NewGuid() }, new ArrayRecording([1, 2, 9]) { Id = Guid.NewGuid() });
        var lab = NewLab();
        Open(lab, first);
        lab.KeepTest(second.Id!.Value, new LimitSet(Guid.NewGuid(), "Supply", [Limit("AI0", 0, 5)]));
        lab.KeepTest(second.Id!.Value, new LimitSet(Guid.NewGuid(), "Supply", [Limit("AI0", 0, 5)]));
        Assert.Null(lab.Test.Selected);

        lab.SetRecording(second, Signals);
        Assert.Equal("Supply", lab.Test.Selected?.Name);

        // On the recording that shows, at once. The test with other limits does not replace the first one.
        lab.KeepTest(second.Id!.Value, new LimitSet(Guid.NewGuid(), "Supply", [Limit("AI0", 0, 10)]));
        Assert.Equal("Supply (2)", lab.Test.Selected?.Name);
        Assert.Equal(["Supply", "Supply (2)"], lab.Test.Tests.Select(t => t.Name));
    }

    private static ReportFonts Fonts()
    {
        var assets = new StandardAssetLoader();
        return new ReportFonts(Open("Regular"), Open("SemiBold"));
        SKTypeface Open(string weight) => SKTypeface.FromStream(assets.Open(new Uri($"avares://Avalonia.Fonts.Inter/Assets/Inter-{weight}.ttf")));
    }

    private static LabSignal[] Signals => [new(new SignalKey(Serial, "AI0"), Brushes.Red, "V")];

    private RecordedLabViewModel NewLab()
    {
        var lab = new RecordedLabViewModel(
            action => action(), new CaptureLibrary(_folder), _ => null, new RecordedLabStore(Path.Combine(_folder, "states.json")), new LimitSetStore(Path.Combine(_folder, "tests.json")));
        _labs.Add(lab);
        return lab;
    }

    private static void Open(RecordedLabViewModel lab, IRecording recording)
    {
        lab.SetRecording(recording, Signals);
        (lab.IsOpen, lab.IsTest) = (true, true);
        lab.SetRange(T0, T0 + TimeSpan.TicksPerSecond);
    }

    private static ChannelLimit Limit(string channel, double? low, double? high) => new(channel, Serial, "V", low, high);

    private static RecordedTest Run(IRecording recording, params ChannelLimit[] limits) => RecordedTest.Run(
        recording, [(new SignalKey(Serial, "AI0"), "V"), (new SignalKey(Serial, "AI1"), string.Empty)], new LimitSet(Guid.NewGuid(), "Test", limits), default)!;
}

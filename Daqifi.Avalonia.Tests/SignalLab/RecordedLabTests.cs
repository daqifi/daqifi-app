using Avalonia.Media;
using Daqifi.Desktop.Logger;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

public sealed class RecordedLabTests : IDisposable
{
    private const double Rate = 1000;
    private static readonly long T0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
    private static readonly SignalKey Key = new("SN1", "AI0");
    private readonly string _folder = Directory.CreateTempSubdirectory().FullName;

    public void Dispose()
    {
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void Spectrum_IsTheMeanOfAllFrames()
    {
        var noise = Signals.Noise(100_000, rms: 0.1, seed: 4);
        var values = Signals.Add(Signals.Sine(noise.Length, Rate, 50.3, 2, dc: 1), noise);
        var spectrum = RecordedSpectrum.Of(values, Times(values.Length), new SpectrumSettings(4096))!;
        // Half of a frame is new each time: 1 + (100,000 - 4096) / 2048. One more ends with the last sample.
        Assert.Equal((48, 100_000), (spectrum.Frames, spectrum.Used));
        Assert.Equal(50.3, spectrum.Frame.Peaks[0].FrequencyHz, 0.01);
        Assert.Equal(2, spectrum.Frame.Peaks[0].Amplitude, 0.01);
        Assert.Equal(1, spectrum.Frame.Dc, 0.001);
        Assert.Equal(0.1, spectrum.Frame.BandRms(100, 500) / Math.Sqrt(400 / 500.0), 0.002);
    }

    [Fact]
    public void Spectrum_DoesNotGoAcrossAGap()
    {
        // 100 Hz has 10 samples in a cycle. The second part starts 3 samples late, which would smear the peak.
        var values = Signals.Sine(6000, Rate, 100, 1);
        var ticks = Times(6000);
        for (var n = 3000; n < 6000; n++) { ticks[n] += 5_003 * TimeSpan.TicksPerMillisecond; }
        for (var n = 3000; n < 6000; n++) { values[n] = Math.Sin(2 * Math.PI * 100 * (n + 3) / Rate); }
        var spectrum = RecordedSpectrum.Of(values, ticks, new SpectrumSettings(4096))!;
        // No part has 4096 samples, so the frames are shorter: two in each part.
        Assert.Equal(1025, spectrum.Frame.Power.Count);
        Assert.Equal((4, 6000), (spectrum.Frames, spectrum.Used));
        Assert.Single(spectrum.Frame.Peaks);
        Assert.Equal(1, spectrum.Frame.Peaks[0].Amplitude, 0.001);
    }

    /// <summary>One part is a little longer than a frame, and the 100 others are not. The frame gets shorter, so that all are in the spectrum.</summary>
    [Fact]
    public void Spectrum_UsesShorterFrames_WhenMostPartsAreShort()
    {
        const int longest = 4100, others = 3000;
        var values = Signals.Sine(longest + 100 * others, Rate, 100, 1);
        Array.Clear(values, 0, longest);
        var ticks = Times(values.Length);
        for (var n = longest; n < ticks.Length; n++) { ticks[n] += (1 + (n - longest) / others) * 5 * TimeSpan.TicksPerMillisecond; }
        var spectrum = RecordedSpectrum.Of(values, ticks, new SpectrumSettings(4096))!;
        Assert.Equal((1025, values.Length), (spectrum.Frame.Power.Count, spectrum.Used));
        Assert.Equal(100, Assert.Single(spectrum.Frame.Peaks).FrequencyHz, 0.05);
    }

    /// <summary>One long part has most of the samples. Some short ones are no reason for wide bins, but the lab says that they are not in it.</summary>
    [Fact]
    public async Task Lab_SaysHowManySamplesAreInNoFrame()
    {
        var values = Signals.Sine(20_000, Rate, 100, 1);
        var ticks = Times(values.Length);
        for (var n = 18_000; n < ticks.Length; n++) { ticks[n] += (1 + (n - 18_000) / 500) * 5 * TimeSpan.TicksPerMillisecond; }
        var lab = Lab(new ArrayRecording(values, ticks));
        lab.SetRange(T0, T0 + 60 * TimeSpan.TicksPerSecond);
        lab.IsOpen = true;
        await lab.Work;
        Assert.Equal(2049, lab.Spectrum.Frame!.Power.Count);
        Assert.StartsWith("Without 2,000 samples between gaps", lab.Warning);
    }

    /// <summary>A sound in the last second of a recording is in its spectrum.</summary>
    [Fact]
    public void Spectrum_HasTheEndOfThePart()
    {
        var values = new double[10_000];
        Signals.Sine(1_700, Rate, 100, 1).CopyTo(values, 8_300);
        var frame = RecordedSpectrum.Of(values, Times(values.Length), new SpectrumSettings(4096))!.Frame;
        // The window gives less weight to the end, so it is less than the 0.29 V of the samples. It was 0.
        Assert.InRange(frame.AcRms, 0.15, 0.3);
        Assert.Equal(100, frame.Peaks[0].FrequencyHz, 0.5);
    }

    /// <summary>The highest values of the bins are of many times. Their sum grew with the length of the recording: 2.7 V for a noise of 1 V.</summary>
    [Theory]
    [InlineData(SpectrumAveraging.None)]
    [InlineData(SpectrumAveraging.PeakHold)]
    public void Spectrum_HasTheRmsValueOfTheSignal_AlsoForItsHighestValues(SpectrumAveraging averaging)
    {
        var values = Signals.Noise(400_000, rms: 1, seed: 8);
        var frame = RecordedSpectrum.Of(values, Times(values.Length), new SpectrumSettings(1024, Averaging: averaging))!.Frame;
        Assert.Equal(1, frame.AcRms, 0.01);
    }

    [Fact]
    public async Task Lab_AsksToMoveTheCursorsApart_WhenThereIsNothingBetweenThem()
    {
        var lab = Lab(new ArrayRecording(Signals.Sine(10_000, Rate, 50, 2)));
        lab.IsOpen = true;
        lab.SetRange(T0, T0 + 5 * TimeSpan.TicksPerSecond);
        await lab.Work;
        Assert.True(lab.Spectrum.HasResult);
        lab.SetRange(T0 + 77, T0 + 77);
        Assert.Equal((false, ""), (lab.Spectrum.HasResult, lab.Range));
        Assert.Contains("Move them apart", lab.Spectrum.Message);
    }

    /// <summary>The plot has a time in milliseconds. At 3518 Hz a sample is often a part of 100 ns above what a double gives.</summary>
    [Fact]
    public async Task Lab_HasTheSampleAtTheSecondCursor()
    {
        long[] ticks = [.. Enumerable.Range(0, 2000).Select(n => T0 + (long)Math.Round(n * TimeSpan.TicksPerSecond / 3518.0))];
        var lab = Lab(new ArrayRecording(new double[2000], ticks));
        lab.IsOpen = true;
        lab.IsHistogram = true;
        for (var last = 1000; last < 1060; last++)
        {
            lab.SetRange(new DateTime(T0), 0, (ticks[last] - T0) / (double)TimeSpan.TicksPerMillisecond);
            await lab.Work;
            Assert.Equal((last + 1).ToString("N0"), lab.Histogram.Count);
        }
    }

    /// <summary>A bin of 1024 samples at 500 Hz is another frequency than one at 1000 Hz.</summary>
    [Theory]
    [InlineData(1000, 500, 5000, 3000, 5)]
    [InlineData(1000, 500, 5000, 3000, 0)]
    [InlineData(500, 1000, 3000, 5000, 0)]
    [InlineData(1000, 500, 2048, 2048, 5)]
    [InlineData(1000, 1000, 5000, 3000, 5)]
    public void Spectrum_IsOfOneSampleRate(double rate1, double rate2, int count1, int count2, double gapSeconds)
    {
        var at = Enumerable.Range(0, count1).Select(n => n / rate1).ToList();
        var second = at[^1] + 1 / rate2 + gapSeconds;
        at.AddRange(Enumerable.Range(0, count2).Select(n => second + n / rate2));
        double[] values = [.. at.Select(t => Math.Sin(2 * Math.PI * 15.625 * t))];
        long[] ticks = [.. at.Select(t => T0 + (long)Math.Round(t * TimeSpan.TicksPerSecond))];
        var spectrum = RecordedSpectrum.Of(values, ticks, new SpectrumSettings(1024))!;
        var peak = Assert.Single(spectrum.Frame.Peaks);
        Assert.Equal(15.625, peak.FrequencyHz, 0.01);
        Assert.Equal(1, peak.Amplitude, 0.001);
        if (count1 != count2) { Assert.Equal(1000, spectrum.Frame.SampleRateHz, 0.01); }
        var others = rate1 == rate2 ? 0 : Math.Min(count1, count2);
        // The sample where the rate changes is at the end of the one part and the start of the other.
        Assert.InRange(spectrum.AtOtherRates, others - 1, others + 1);
    }

    [Fact]
    public void Spectrum_PeakHold_ShowsATone_ThatIsThereForAShortTime()
    {
        var values = new double[50_000];
        Signals.Sine(2048, Rate, 200, 1).CopyTo(values, 20_480);
        SpectrumFrame Of(SpectrumAveraging averaging) =>
            RecordedSpectrum.Of(values, Times(values.Length), new SpectrumSettings(1024, Averaging: averaging))!.Frame;
        Assert.Equal(1, Of(SpectrumAveraging.PeakHold).Peaks[0].Amplitude, 0.02);
        Assert.True(Of(SpectrumAveraging.None).Peaks[0].Amplitude < 0.3);
    }

    [Fact]
    public void Spectrum_OfTooFewSamples_IsNone()
    {
        Assert.Null(RecordedSpectrum.Of([], [], new SpectrumSettings()));
        Assert.Null(RecordedSpectrum.Of(new double[255], Times(255), new SpectrumSettings()));
        // Many short parts, and no long one.
        var ticks = Times(5000);
        for (var n = 0; n < ticks.Length; n++) { ticks[n] += n / 200 * TimeSpan.TicksPerSecond; }
        Assert.Null(RecordedSpectrum.Of(new double[5000], ticks, new SpectrumSettings()));
    }

    [Fact]
    public async Task Lab_ReadsOnce_AndComputesAgainForAnotherSetting()
    {
        var recording = new ArrayRecording(Signals.Sine(10_000, Rate, 50, 2));
        var lab = Lab(recording);
        lab.SetRange(T0, T0 + 5 * TimeSpan.TicksPerSecond);
        await lab.Work;
        Assert.Equal(0, recording.Reads);

        lab.IsOpen = true;
        await lab.Work;
        Assert.Equal(1, recording.Reads);
        Assert.Equal("5,001 · 5.0000 s", lab.Range);
        Assert.Equal("50.00 Hz", lab.Spectrum.Peaks[0].Frequency);
        Assert.False(lab.IsBusy);

        lab.Spectrum.Length = SpectrumViewModel.LengthChoices[2];
        await lab.Work;
        Assert.Equal(513, lab.Spectrum.Frame!.Power.Count);
        lab.IsHistogram = true;
        await lab.Work;
        Assert.Equal("5,001", lab.Histogram.Count);
        Assert.Equal(1, recording.Reads);

        lab.SetRange(T0, T0 + 6 * TimeSpan.TicksPerSecond);
        await lab.Work;
        Assert.Equal((2, "6,001"), (recording.Reads, lab.Histogram.Count));
    }

    /// <summary>A drag of a cursor gives many ranges. Only the last one is read.</summary>
    [Fact]
    public async Task Lab_ReadsOnlyTheLastRange()
    {
        var recording = new ArrayRecording(Signals.Sine(10_000, Rate, 50, 2));
        var lab = Lab(recording);
        lab.IsOpen = true;
        for (var n = 1; n <= 50; n++) { lab.SetRange(T0, T0 + n * TimeSpan.TicksPerSecond / 10); }
        await lab.Work;
        Assert.Equal(1, recording.Reads);
        Assert.StartsWith("5,001", lab.Range);
    }

    [Fact]
    public async Task Lab_SaysWhyThereIsNothing()
    {
        var lab = Lab(new ArrayRecording(new double[1000]));
        lab.IsOpen = true;
        lab.SetRange(T0, T0 + TimeSpan.TicksPerSecond / 10);
        await lab.Work;
        Assert.False(lab.Spectrum.HasResult);
        Assert.Contains("256 samples", lab.Spectrum.Message);

        lab.SetRange(T0 + 100 * TimeSpan.TicksPerSecond, T0 + 101 * TimeSpan.TicksPerSecond);
        await lab.Work;
        Assert.Contains("no samples", lab.Spectrum.Message);
    }

    [Fact]
    public async Task Lab_ForgetsTheOldRecording_AndKeepsTheChannel()
    {
        var lab = Lab(new ArrayRecording(Signals.Sine(5000, Rate, 50, 2)));
        lab.SelectedSignal = lab.Signals[1];
        lab.IsOpen = true;
        lab.SetRange(T0, T0 + TimeSpan.TicksPerSecond);
        await lab.Work;
        Assert.True(lab.Spectrum.HasResult);
        lab.SetRecording(new ArrayRecording([1]), Channels());
        Assert.Equal("AI1", lab.SelectedSignal!.Name);
        Assert.False(lab.Spectrum.HasResult);
        Assert.Empty(lab.Range);
        lab.SetRecording(null, []);
        Assert.False(lab.HasSignal);
        lab.SetRecording(new ArrayRecording([1]), Channels());
        Assert.Equal("AI1", lab.SelectedSignal!.Name);
    }

    [Fact]
    public void Database_GivesOneChannelOfTheRange_AndSaysWhenItIsCut()
    {
        var path = Path.Combine(_folder, "DAQiFiDatabase.db");
        Seed(path);
        var recording = new DatabaseRecording(new LoggingSession(1, "Session").AsStored(path), TestDatabase.Contexts(path));
        var from = T0 + 10 * TimeSpan.TicksPerMillisecond;
        var to = T0 + 19 * TimeSpan.TicksPerMillisecond;
        var samples = recording.Read(Key, from, to, 100, CancellationToken.None)!;
        // 15 is not a number in the recording.
        Assert.Equal([10, 11, 12, 13, 14, 16, 17, 18, 19], samples.Values);
        Assert.Equal(from, samples.Ticks[0]);
        Assert.False(samples.IsCut);

        var cut = recording.Read(Key, from, to, 4, CancellationToken.None)!;
        Assert.Equal([10, 11, 12, 13], cut.Values);
        Assert.True(cut.IsCut);
        Assert.Empty(recording.Read(new SignalKey("SN1", "AI7"), from, to, 100, CancellationToken.None)!.Values);

        // The one that is not a number is next after these. It is no sample, so it must not hide that there are more.
        cut = recording.Read(Key, from, to, 5, CancellationToken.None)!;
        Assert.Equal([10, 11, 12, 13, 14], cut.Values);
        Assert.True(cut.IsCut);
        // With it in the first page, only the second page tells that there is one more.
        cut = recording.Read(Key, from, to, 8, CancellationToken.None)!;
        Assert.Equal([10, 11, 12, 13, 14, 16, 17, 18], cut.Values);
        Assert.True(cut.IsCut);
    }

    /// <summary>A capture at the first sample asks for two samples to know the interval. A gap there must not hide the next one.</summary>
    [Fact]
    public void Database_ReadsFewSamplesAcrossALongGap()
    {
        var path = Path.Combine(_folder, "DAQiFiDatabase.db");
        Seed(path);
        Add(path, 30_003, $"{T0} + i * 10");
        using (var connection = new SqliteConnection(TestDatabase.ConnectionString(path)))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Samples SET Value = 9e999 WHERE ChannelName = 'AI5' AND Value BETWEEN 1 AND 30000";
            command.ExecuteNonQuery();
        }

        var contexts = new CountedContexts(TestDatabase.Contexts(path));
        var recording = new DatabaseRecording(new LoggingSession(1, "Session").AsStored(path), contexts);
        var key = new SignalKey("SN1", "AI5");
        var samples = recording.Read(key, T0, long.MaxValue, 2, CancellationToken.None)!;
        Assert.Equal([0, 30_001], samples.Values);
        Assert.True(samples.IsCut);
        Assert.Equal(1, contexts.Count);
        samples = recording.Read(key, T0, long.MaxValue, int.MaxValue, CancellationToken.None)!;
        Assert.Equal([0, 30_001, 30_002], samples.Values);
        Assert.False(samples.IsCut);
    }

    private sealed class CountedContexts(IDbContextFactory<LoggingContext> contexts) : IDbContextFactory<LoggingContext>
    {
        public int Count { get; private set; }

        public LoggingContext CreateDbContext()
        {
            Count++;
            return contexts.CreateDbContext();
        }
    }

    /// <summary>Two pages meet inside samples that have the same time. None may be lost or come twice.</summary>
    [Theory]
    [InlineData(5)]
    [InlineData(DatabaseRecording.BlockSize)]
    [InlineData(200_000)]
    public void Database_GivesEachSampleOnce_WhenManyHaveTheSameTime(int alike)
    {
        const int count = 150_000;
        var path = Path.Combine(_folder, "DAQiFiDatabase.db");
        Seed(path);
        Add(path, count, $"{T0} + (i / {alike}) * 10");
        var recording = new DatabaseRecording(new LoggingSession(1, "Session").AsStored(path), TestDatabase.Contexts(path));
        var taken = new List<double>();
        Assert.True(recording.ReadAll(new SignalKey("SN1", "AI5"), T0, long.MaxValue, block => taken.AddRange(block.Values), CancellationToken.None));
        Assert.Equal(Enumerable.Range(0, count).Select(i => (double)i), taken);
    }

    /// <summary>Adds the channel AI5 with the values 0, 1, 2 and so on.</summary>
    private static void Add(string path, int count, string time)
    {
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(path));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            $"WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < {count - 1}) " +
            "INSERT INTO Samples (LoggingSessionID, ChannelName, DeviceName, DeviceSerialNo, Color, Type, Value, TimestampTicks) " +
            $"SELECT 1, 'AI5', 'Nq1', 'SN1', '#FFD32F2F', 1, i, {time} FROM n";
        command.ExecuteNonQuery();
    }

    /// <summary>A long part comes in blocks, with no sample lost or twice at the border of two blocks.</summary>
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(DatabaseRecording.BlockSize, 1)]
    [InlineData(DatabaseRecording.BlockSize + 1, 2)]
    [InlineData(2 * DatabaseRecording.BlockSize + 7, 3)]
    public void Database_GivesAllSamplesOfAPart_InBlocks(int count, int blocks)
    {
        var path = Path.Combine(_folder, "DAQiFiDatabase.db");
        Seed(path);
        Add(path, 140_001, $"{T0} + i * 10");
        var contexts = new CountedContexts(TestDatabase.Contexts(path));
        var recording = new DatabaseRecording(new LoggingSession(1, "Session").AsStored(path), contexts);
        var taken = new List<RecordedSamples>();
        Assert.True(recording.ReadAll(new SignalKey("SN1", "AI5"), T0, T0 + count * 10L - 1, taken.Add, CancellationToken.None));
        Assert.Equal(blocks, taken.Count);
        // To open a recording of a day takes longer than to read a block of it.
        Assert.Equal(1, contexts.Count);
        Assert.Equal(Enumerable.Range(0, count).Select(i => (double)i), taken.SelectMany(b => b.Values));
        Assert.Equal(Enumerable.Range(0, count).Select(i => T0 + i * 10L), taken.SelectMany(b => b.Ticks));
    }

    [Fact]
    public void Database_StopsWhenTheUserMovesOn()
    {
        var path = Path.Combine(_folder, "DAQiFiDatabase.db");
        Seed(path);
        var recording = new DatabaseRecording(new LoggingSession(1, "Session").AsStored(path), TestDatabase.Contexts(path));
        Assert.ThrowsAny<OperationCanceledException>(() => recording.Read(Key, T0, long.MaxValue, 100, new CancellationToken(canceled: true)));
    }

    /// <summary>A delete removes the samples after the recording, and the next recording can get its number.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Database_GivesNothingOfARecording_ThatIsNotThereAnyMore(bool isReplaced)
    {
        var path = Path.Combine(_folder, "DAQiFiDatabase.db");
        Seed(path);
        var recording = new DatabaseRecording(new LoggingSession(1, "Session").AsStored(path), TestDatabase.Contexts(path));
        Assert.NotEmpty(recording.Read(Key, T0, T0 + TimeSpan.TicksPerSecond, 100, CancellationToken.None)!.Values);
        using (var connection = new SqliteConnection(TestDatabase.ConnectionString(path)))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA foreign_keys = OFF; DELETE FROM Sessions WHERE ID = 1;";
            if (isReplaced) { command.CommandText += "INSERT INTO Sessions (ID, SessionStart, Name) VALUES (1, '2026-01-02 00:00:00', 'Next');"; }
            command.ExecuteNonQuery();
            command.CommandText = "SELECT COUNT(*) FROM Samples WHERE LoggingSessionID = 1";
            Assert.Equal(100L, command.ExecuteScalar());
        }

        Assert.Null(recording.Read(Key, T0, T0 + TimeSpan.TicksPerSecond, 100, CancellationToken.None));
        var lab = Lab(recording);
        lab.IsOpen = true;
        lab.SetRange(T0, T0 + TimeSpan.TicksPerSecond);
        await lab.Work;
        Assert.Contains("not in the app any more", lab.Spectrum.Message);
    }

    /// <summary>With too little memory, the same part fails again, and a shorter one works.</summary>
    [Fact]
    public async Task Lab_SaysToZoomIn_WhenTheMemoryIsNotEnough()
    {
        var recording = new ArrayRecording(new double[10_000]) { Failure = new OutOfMemoryException() };
        var lab = Lab(recording);
        lab.IsOpen = true;
        lab.SetRange(T0, T0 + 10 * TimeSpan.TicksPerSecond);
        await lab.Work;
        Assert.Contains("not enough memory", lab.Spectrum.Message);
        Assert.Contains("zoom in to a shorter time", lab.Spectrum.Message);

        recording.Failure = new IOException("The disk could not be read.");
        lab.SetRange(T0, T0 + 9 * TimeSpan.TicksPerSecond);
        await lab.Work;
        Assert.Contains("could not be read", lab.Spectrum.Message);

        recording.Failure = null;
        lab.SetRange(T0, T0 + 8 * TimeSpan.TicksPerSecond);
        await lab.Work;
        Assert.True(lab.Spectrum.HasResult);
    }

    /// <summary>The value at the end is in no other place. It must come when the user zooms in on the end, as the text says.</summary>
    [Fact]
    public async Task Lab_SaysThatTheEndIsLeftOut_UntilTheUserZoomsInOnIt()
    {
        var values = new double[RecordedLabViewModel.MostSamples + 5000];
        values[^10] = 9;
        var lab = Lab(new ArrayRecording(values));
        lab.IsHistogram = true;
        lab.IsOpen = true;
        var end = T0 + values.Length * TimeSpan.TicksPerMillisecond;
        lab.SetRange(T0, end);
        await lab.Work;
        Assert.Equal("0.000 V", lab.Histogram.Maximum);
        Assert.StartsWith("This is only the first 4194.3 s of the part.", lab.Warning);

        lab.SetRange(end - 6000 * TimeSpan.TicksPerMillisecond, end);
        await lab.Work;
        Assert.Equal("9.000 V", lab.Histogram.Maximum);
        Assert.Empty(lab.Warning);
    }

    /// <summary>More samples than the lab keeps. The tone is only in the last ones, which an earlier version left out.</summary>
    [Fact]
    public async Task Spectrum_HasAllOfALongRecording()
    {
        var values = new double[RecordedLabViewModel.MostSamples + 50_000];
        Signals.Sine(40_000, Rate, 200, 1).CopyTo(values, values.Length - 40_000);
        var recording = new ArrayRecording(values);
        var lab = Lab(recording);
        lab.Spectrum.IsPeakHold = true;
        lab.IsOpen = true;
        lab.SetRange(T0, T0 + values.Length * TimeSpan.TicksPerMillisecond);
        await lab.Work;
        Assert.Equal("200.00 Hz", lab.Spectrum.Peaks[0].Frequency);
        Assert.StartsWith(values.Length.ToString("N0"), lab.Range);
        Assert.Empty(lab.Warning);

        // One read for the gaps and one for the frames, which made the picture over time too.
        Assert.Equal(2, recording.Reads);
        lab.Spectrum.IsOverTime = true;
        await lab.Work;
        Assert.Equal(2, recording.Reads);
        var cells = new float[600 * Spectrogram.Rows];
        lab.Spectrum.OverTime!.Copy(cells);
        // 7 s in each column, so the 40 s of the tone are in the last seven. The window leaves little of the very last one.
        Assert.Equal([.. Enumerable.Range(593, 6)], Enumerable.Range(0, 600).Where(c => cells[c * Spectrogram.Rows + 102] > -20));
    }

    /// <summary>The user changes between the curves. The same frame stays: to compute the one of an hour again takes seconds.</summary>
    [Fact]
    public async Task Spectrum_IsNotComputedAgain_ForAnotherLook()
    {
        var lab = Lab(new ArrayRecording(Signals.Sine(10_000, Rate, 50, 2)));
        lab.SetRange(T0, T0 + 10 * TimeSpan.TicksPerSecond);
        lab.Spectrum.IsOverTime = true;
        lab.IsOpen = true;
        await lab.Work;
        var (frame, overTime) = (lab.Spectrum.Frame, lab.Spectrum.OverTime);
        lab.Spectrum.IsDecibelCurve = true;
        await lab.Work;
        lab.Spectrum.IsLinearCurve = true;
        await lab.Work;
        lab.Spectrum.IsOverTime = true;
        await lab.Work;
        Assert.Same(frame, lab.Spectrum.Frame);
        Assert.Same(overTime, lab.Spectrum.OverTime);

        lab.Spectrum.ToText = "100";
        await lab.Work;
        Assert.Equal(new FrequencyScale(0, 100, IsLog: false), lab.Spectrum.OverTime!.Copy(new float[600 * Spectrogram.Rows]).Scale);

        // The user gives another range while the curve shows. The old picture has the rows of the old range.
        lab.Spectrum.IsLinearCurve = true;
        await lab.Work;
        lab.Spectrum.ToText = "200";
        await lab.Work;
        lab.Spectrum.IsOverTime = true;
        await lab.Work;
        Assert.Equal(new FrequencyScale(0, 200, IsLog: false), lab.Spectrum.OverTime!.Copy(new float[600 * Spectrogram.Rows]).Scale);
    }

    private static void Seed(string path)
    {
        DatabaseMigrator.ApplyMigrations(TestDatabase.Contexts(path), path);
        using var connection = new SqliteConnection(TestDatabase.ConnectionString(path));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO Sessions (ID, SessionStart, Name) VALUES (1, '2026-01-01 00:00:00', 'Session');";
        for (var n = 0; n < 50; n++)
        {
            foreach (var (name, offset) in new[] { ("AI0", 0), ("AI1", 1000) })
            {
                var value = n == 15 ? "9e999" : (n + offset).ToString(System.Globalization.CultureInfo.InvariantCulture);
                command.CommandText += "INSERT INTO Samples (LoggingSessionID, ChannelName, DeviceName, DeviceSerialNo, Color, Type, Value, TimestampTicks) "
                    + $"VALUES (1, '{name}', 'Nq1', 'SN1', '#FFD32F2F', 1, {value}, {T0 + n * TimeSpan.TicksPerMillisecond});";
            }
        }

        command.ExecuteNonQuery();
    }

    private static LabSignal[] Channels() =>
        [new(Key, Brushes.Red, "V"), new(new SignalKey("SN1", "AI1"), Brushes.Blue, "V")];

    /// <summary>The results come on the thread that computes them: the tests wait for it.</summary>
    private static RecordedLabViewModel Lab(IRecording recording)
    {
        var lab = new RecordedLabViewModel(action => action(), new CaptureLibrary(Path.Combine(Path.GetTempPath(), "no-captures")));
        lab.SetRecording(recording, Channels());
        return lab;
    }

    private static long[] Times(int count) => [.. Enumerable.Range(0, count).Select(n => T0 + n * TimeSpan.TicksPerMillisecond)];
}

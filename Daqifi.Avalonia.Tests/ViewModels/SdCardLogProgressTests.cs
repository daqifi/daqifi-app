using Daqifi.Avalonia.Tests.Views;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// #1252: what the busy overlay shows for one log from the SD card. The clock moves only when the
/// test moves it, and the timer ticks only when the test fires it.
/// </summary>
public sealed class SdCardLogProgressTests : IDisposable
{
    private const string Log = "log_1.bin";
    private const long Size = 7_864_320; // 7.5 MB, as the list shows it

    private readonly ManualClock _clock = new();
    private readonly List<(string Message, int? Percent)> _shown = [];
    private SdCardLogProgress? _progress;

    public void Dispose() => _progress?.Dispose();

    [Fact]
    public void A_download_shows_the_amount_and_fills_the_bar()
    {
        var progress = Start(Size);
        Assert.Equal(($"Downloading {Log}...\n{0:0.0} of {7.5:0.0} MB", null), Assert.Single(_shown));

        progress.Report(ImportProgress.Downloading(2_202_010));
        Assert.Equal(($"Downloading {Log}...\n{2.1:0.0} of {7.5:0.0} MB", 28), Tick());

        progress.Report(ImportProgress.Downloading(Size));
        Assert.Equal(($"Downloading {Log}...\n{7.5:0.0} of {7.5:0.0} MB", 100), Tick());
    }

    [Fact]
    public void After_the_download_the_bar_moves_again_and_the_samples_count()
    {
        var progress = Start(Size, "Exporting");
        progress.Report(ImportProgress.Downloading(Size));
        Tick();

        progress.Report(new ImportProgress(0, null));
        Assert.Equal(($"Exporting {Log}...\n0 samples", null), Tick());

        progress.Report(new ImportProgress(45_360, null));
        Assert.Equal(($"Exporting {Log}...\n{45_360:N0} samples", null), Tick());

        // The database can need longer than the quiet time for a batch; the card has no part in that.
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(($"Exporting {Log}...\n{45_360:N0} samples", null), Tick());
    }

    /// <summary>An import of a day of samples takes minutes, so the bar says how much of the log is read.</summary>
    [Fact]
    public void While_the_log_is_read_the_bar_shows_how_much()
    {
        var progress = Start(Size, "Importing");

        progress.Report(new ImportProgress(45_360, null) { PercentRead = 12 });
        Assert.Equal(($"Importing {Log}...\n12 %, {45_360:N0} samples", 12), Tick());

        // The second pass reads the log again, so its percentage starts again too.
        progress.Report(new ImportProgress(90_000, null) { PercentRead = 3, IsSecondPass = true });
        Assert.Equal(($"Importing {Log}...\nDigital inputs: 3 %, {90_000:N0} samples", 3), Tick());
    }

    /// <summary>Unknown, and a log that the list shows as empty: no part of it can be shown.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    public void With_no_known_size_the_bar_moves_and_the_amount_still_counts(long? size)
    {
        var progress = Start(size);
        Assert.Equal(($"Downloading {Log}...", null), Assert.Single(_shown));

        progress.Report(ImportProgress.Downloading(2_202_010));

        Assert.Equal(($"Downloading {Log}...\n{2.1:0.0} MB", null), Tick());
    }

    /// <summary>
    /// The log grew after the listing, so its size is not known: the bar never passes 100 %, and a
    /// stall is still a stall (review of PR #1367).
    /// </summary>
    [Fact]
    public void More_bytes_than_the_list_said_make_the_size_unknown()
    {
        var progress = Start(1000);

        progress.Report(ImportProgress.Downloading(1016));
        Assert.Equal(($"Downloading {Log}...\n1016 B", null), Tick());

        _clock.Advance(SdCardLogProgress.QuietTime);
        Assert.Equal(("Waiting for the SD card...\n1016 B", null), Tick());

        progress.Report(ImportProgress.Downloading(1020));
        Assert.Equal(($"Downloading {Log}...\n1020 B", null), Tick());

        _clock.Advance(SdCardLogProgress.QuietTime);
        Tick();
        progress.Report(new ImportProgress(0, null));
        Assert.Equal(($"Importing {Log}...\n0 samples", null), Tick());
    }

    [Fact]
    public void A_stall_says_that_the_app_waits_and_the_next_byte_ends_it()
    {
        var progress = Start(Size);
        progress.Report(ImportProgress.Downloading(2_202_010));
        Tick();

        _clock.Advance(SdCardLogProgress.QuietTime - TimeSpan.FromMilliseconds(1));
        progress.Report(ImportProgress.Downloading(2_202_010)); // the same amount is no progress
        Assert.StartsWith("Downloading", Tick().Message);

        _clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(($"Waiting for the SD card...\n{2.1:0.0} of {7.5:0.0} MB", null), Tick());

        progress.Report(ImportProgress.Downloading(4_194_304));
        Assert.Equal(($"Downloading {Log}...\n{4.0:0.0} of {7.5:0.0} MB", 53), Tick());
    }

    [Fact]
    public void A_card_that_never_sends_a_byte_is_a_stall_too()
    {
        Start(Size);

        _clock.Advance(SdCardLogProgress.QuietTime);

        Assert.Equal(($"Waiting for the SD card...\n{0:0.0} of {7.5:0.0} MB", null), Tick());
    }

    /// <summary>All of it is here, so the card has nothing more to send: the app ends the transfer.</summary>
    [Fact]
    public void A_complete_download_does_not_wait_for_the_card()
    {
        var progress = Start(Size);
        progress.Report(ImportProgress.Downloading(Size));

        _clock.Advance(TimeSpan.FromMinutes(1));

        Assert.Equal(100, Tick().Percent);
    }

    [Fact]
    public void A_batch_says_which_file_of_how_many_in_each_text()
    {
        var progress = Start(Size, place: "file 3 of 12");
        Assert.Equal($"Downloading file 3 of 12: {Log}...\n{0:0.0} of {7.5:0.0} MB", Assert.Single(_shown).Message);

        _clock.Advance(SdCardLogProgress.QuietTime);
        Assert.Equal($"Waiting for the SD card (file 3 of 12)...\n{0:0.0} of {7.5:0.0} MB", Tick().Message);

        progress.Report(new ImportProgress(1000, null));
        Assert.Equal($"Importing file 3 of 12: {Log}...\n{1000:N0} samples", Tick().Message);
    }

    /// <summary>
    /// The importer reports each chunk and each batch. Only the timer updates the screen, one time
    /// for each tick, and only when the text or the bar changes.
    /// </summary>
    [Fact]
    public void Many_reports_make_one_update_for_each_tick()
    {
        var progress = Start(Size);
        for (var bytes = 0; bytes <= 2_202_010; bytes += 16_384) { progress.Report(ImportProgress.Downloading(bytes)); }
        Assert.Single(_shown);

        _clock.FireTimers();
        _clock.FireTimers();

        Assert.Equal(2, _shown.Count);
        Assert.True(SdCardLogProgress.UpdateInterval >= TimeSpan.FromMilliseconds(100));
    }

    /// <summary>A UI thread that is busy for some ticks gets one update after it, and it is the newest.</summary>
    [Fact]
    public void A_busy_UI_thread_gets_one_update_after_it()
    {
        var queue = new Queue<Action>();
        var progress = Start(Size, postToUi: queue.Enqueue);
        for (var i = 1; i <= 5; i++)
        {
            progress.Report(ImportProgress.Downloading(i * 786_432));
            _clock.FireTimers();
        }

        Assert.Single(queue);
        queue.Dequeue()();

        Assert.Equal(50, _shown[^1].Percent);
        Assert.Equal(2, _shown.Count);
        _clock.FireTimers(); // the next tick can queue again
        Assert.Single(queue);
    }

    /// <summary>The import ended: an update that waits for the UI thread must not write over what follows.</summary>
    [Fact]
    public void After_the_end_nothing_is_shown_and_the_timer_is_gone()
    {
        var queue = new Queue<Action>();
        var progress = Start(Size, postToUi: queue.Enqueue);
        progress.Report(ImportProgress.Downloading(786_432));
        _clock.FireTimers();

        progress.Dispose();
        queue.Dequeue()();

        Assert.Single(_shown);
        Assert.Equal(0, _clock.LiveTimers);
    }

    /// <summary>The total reads as the size in the card's list does, in the same unit.</summary>
    [Theory]
    [InlineData(500L, 900L, "500 of 900 B")]
    [InlineData(3_277L, 10_752L, "{3.2} of {10.5} KB")]
    [InlineData(268_435_456L, 1_342_177_280L, "{0.25} of {1.25} GB")]
    public void The_amount_is_in_the_unit_of_the_list(long received, long size, string expected)
    {
        var separator = System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator;
        expected = expected.Replace("{", "").Replace("}", "").Replace(".", separator);

        var amount = SdCardLogProgress.Amount(received, size);

        Assert.Equal(expected, amount);
        Assert.EndsWith(new SdCardFile { SizeInBytes = size }.SizeDisplay, amount);
    }

    private SdCardLogProgress Start(
        long? size, string verb = "Importing", string? place = null, Action<Action>? postToUi = null) =>
        _progress = new SdCardLogProgress(
            new SdCardFile { FileName = Log, SizeInBytes = size }, verb, place,
            (message, percent) => _shown.Add((message, percent)), postToUi ?? (update => update()), _clock);

    private (string Message, int? Percent) Tick()
    {
        _clock.FireTimers();
        return _shown[^1];
    }
}

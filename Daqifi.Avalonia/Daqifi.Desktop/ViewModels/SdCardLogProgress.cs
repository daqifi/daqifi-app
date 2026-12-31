using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Models;

namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// The busy overlay's text and bar for one log from the SD card (#1252): how much of it has arrived,
/// then how many samples are done. A 7.5 MB log takes 16 s, and a bar that only moved from side to
/// side did not say whether anything happened.
/// </summary>
/// <remarks>
/// The importer reports each chunk and each batch, hundreds in a second, on its own threads. A timer
/// looks at the newest report instead, so the UI thread gets at most one update for each
/// <see cref="UpdateInterval"/>, and a card that sends nothing is seen although it reports nothing.
/// </remarks>
internal sealed class SdCardLogProgress : IProgress<ImportProgress>, IDisposable
{
    internal static readonly TimeSpan UpdateInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>How long no byte arrives before the text says that the app waits for the card.</summary>
    internal static readonly TimeSpan QuietTime = TimeSpan.FromSeconds(3);

    private readonly string _logName;
    private readonly string? _place;
    private readonly string _verb;
    private readonly long? _size;
    private readonly TimeProvider _clock;
    private readonly Action<Action> _postToUi;
    private readonly Action<string, int?> _show;
    private readonly ITimer _timer;

    // Written by the importer's threads, read on the UI thread.
    private readonly Lock _gate = new();
    private ImportProgress _latest;
    private long _lastByteAt;

    private (string Message, int? Percent) _shown;
    private int _updateQueued;
    private volatile bool _disposed;

    /// <param name="file">The log; its size is the one that the card's list shows.</param>
    /// <param name="verb">What the app does with the log after the download: "Importing" or "Exporting".</param>
    /// <param name="place">Which log of how many, for example "file 3 of 12"; null for one log.</param>
    /// <param name="show">Shows a text and a percentage on the UI thread. No percentage: the bar moves.</param>
    /// <param name="postToUi">Runs an action on the UI thread.</param>
    /// <param name="clock">The time and the timer.</param>
    /// <param name="isOnThisComputer">There is no download: the log is a file on this computer.</param>
    internal SdCardLogProgress(
        SdCardFile file, string verb, string? place,
        Action<string, int?> show, Action<Action> postToUi, TimeProvider clock,
        bool isOnThisComputer = false)
    {
        _latest = isOnThisComputer ? new ImportProgress(0, null) : ImportProgress.Downloading(0);
        _logName = file.DisplayName;
        // Unknown, or an empty log: there is no part of it to show.
        _size = file.SizeInBytes is > 0 ? file.SizeInBytes : null;
        _verb = verb;
        _place = place;
        _show = show;
        _postToUi = postToUi;
        _clock = clock;
        _lastByteAt = clock.GetTimestamp();

        _shown = Current();
        show(_shown.Message, _shown.Percent);
        _timer = clock.CreateTimer(_ => QueueUpdate(), null, UpdateInterval, UpdateInterval);
    }

    public void Report(ImportProgress value)
    {
        lock (_gate)
        {
            if (value.BytesDownloaded != _latest.BytesDownloaded)
            {
                _lastByteAt = _clock.GetTimestamp();
            }

            _latest = value;
        }
    }

    /// <summary>Call on the UI thread. An update that waits there shows nothing after this.</summary>
    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
    }

    // One at a time: a UI thread that is busy for a second gets one update after it, not ten.
    private void QueueUpdate()
    {
        if (!_disposed && Interlocked.Exchange(ref _updateQueued, 1) == 0)
        {
            _postToUi(Update);
        }
    }

    private void Update()
    {
        Volatile.Write(ref _updateQueued, 0);
        if (_disposed) { return; }

        var current = Current();
        if (current == _shown) { return; }
        _shown = current;
        _show(current.Message, current.Percent);
    }

    private (string Message, int? Percent) Current()
    {
        ImportProgress latest;
        TimeSpan quiet;
        lock (_gate)
        {
            latest = _latest;
            quiet = _clock.GetElapsedTime(_lastByteAt);
        }

        var log = _place is null ? _logName : $"{_place}: {_logName}";
        if (latest.BytesDownloaded is not { } bytes)
        {
            var part = latest.PercentRead is { } percent ? $"{percent} %, " : "";
            return ($"{_verb} {log}...\n{(latest.IsSecondPass ? "Digital inputs: " : "")}{part}{latest.SamplesProcessed:N0} samples",
                latest.PercentRead);
        }

        // The log can be longer than the card's list said (it grew after the listing). Then its size
        // is not known: the bar never passes 100 %, and a stall is still seen.
        var size = bytes > _size ? null : _size;
        // From the start when the size is known, so that Cancel does not move at the first byte.
        var amount = bytes > 0 || size is not null ? "\n" + Amount(bytes, size) : "";
        if (bytes != size && quiet >= QuietTime)
        {
            return ($"Waiting for the SD card{(_place is null ? "" : $" ({_place})")}...{amount}", null);
        }

        return ($"Downloading {log}...{amount}",
            bytes > 0 && size is { } total ? (int)(100.0 * bytes / total) : null);
    }

    /// <summary>"2.1 of 7.5 MB", in the units of <see cref="SdCardFile.SizeDisplay"/>. Always the same
    /// number of decimals, so that the text does not change its width at each whole number.</summary>
    internal static string Amount(long received, long? size)
    {
        var (unit, name, format) = (size ?? received) switch
        {
            < 1024 => (1.0, "B", "0"),
            < 1024L * 1024 => (1024.0, "KB", "0.0"),
            < 1024L * 1024 * 1024 => (1024.0 * 1024, "MB", "0.0"),
            _ => (1024.0 * 1024 * 1024, "GB", "0.00"),
        };
        var amount = (received / unit).ToString(format);
        return size is { } total ? $"{amount} of {(total / unit).ToString(format)} {name}" : $"{amount} {name}";
    }
}

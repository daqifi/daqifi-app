using CommunityToolkit.Mvvm.ComponentModel;
using Daqifi.Desktop.Channel;
using System.ComponentModel.DataAnnotations.Schema;

namespace Daqifi.Desktop.Logger;

public class LoggingSession : ObservableObject
{
    #region Private Data
    private string _name;
    private long? _sampleCount;
    private TimeSpan? _duration;
    private SessionStatus _status = SessionStatus.Complete;
    private long? _gapCount;
    private double? _missingSeconds;
    #endregion

    #region Properties
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public int ID { get; set; }

    public DateTime SessionStart { get; set; }

    /// <summary>
    /// How much the clock that wrote the times of this session is ahead of UTC, at its start. The times are clock
    /// readings with no zone, so without this nobody can say at which instant a sample was taken when the zone of the
    /// computer is another one now, or was in the hour that comes two times in autumn. Null when it is not known: a
    /// session of an earlier version, or a log or a file that does not say it. Downstream addition.
    /// </summary>
    public int? UtcOffsetMinutes { get; set; }

    /// <summary>
    /// <paramref name="offset"/> for <see cref="UtcOffsetMinutes"/>. Null when no file can have it: an offset has whole
    /// minutes, and is not more than 14 hours.
    /// </summary>
    internal static int? ToOffsetMinutes(TimeSpan? offset) =>
        offset is { } known && known.Ticks % TimeSpan.TicksPerMinute == 0 && known.Duration() <= TimeSpan.FromHours(14)
            ? (int)known.TotalMinutes : null;

    /// <summary>
    /// Total number of samples persisted for this session, populated when the
    /// session ends and lazy-backfilled on first list load for legacy sessions.
    /// Null only for sessions that have not been counted yet. Setter notifies
    /// dependent computed properties so the list view refreshes if the count
    /// is updated after the entity is already bound.
    /// </summary>
    public long? SampleCount
    {
        get => _sampleCount;
        set
        {
            if (SetProperty(ref _sampleCount, value))
            {
                OnPropertyChanged(nameof(SampleCountDisplay));
                OnPropertyChanged(nameof(SampleCountTooltip));
                OnPropertyChanged(nameof(HasSampleCount));
                OnPropertyChanged(nameof(AccessibilitySummary));
            }
        }
    }

    /// <summary>
    /// Whether this session is finished, is being written by an import right now, or was left
    /// behind by an import that failed. Downstream addition: see <see cref="SessionStatus"/> for
    /// the full rule. Persisted, so the answer survives a restart — which is the point, since the
    /// bug it fixes is a half-imported session reloading at the next launch looking complete.
    /// </summary>
    public SessionStatus Status
    {
        get => _status;
        set
        {
            if (SetProperty(ref _status, value))
            {
                OnPropertyChanged(nameof(IsIncompleteImport));
                OnPropertyChanged(nameof(IncompleteImportTooltip));
                OnPropertyChanged(nameof(IsPartialImport));
                OnPropertyChanged(nameof(PartialImportTooltip));
                OnPropertyChanged(nameof(AccessibilitySummary));
            }
        }
    }

    /// <summary>
    /// For a session the import of earlier sessions copied, the ID of the old session's first sample
    /// in the earlier version's database; null for every other session. Only
    /// <see cref="PreviousSessionImport"/> writes it, so it can tell its own copies apart from a
    /// session that only looks like one (#511). Downstream addition.
    /// </summary>
    public long? PreviousFirstSampleId { get; set; }

    /// <summary>
    /// For a session the import of earlier sessions copied, the ID of the last old sample the copy
    /// holds; null for every other session. Only <see cref="PreviousSessionImport"/> writes it, so it
    /// can copy the samples an old session gets after its copy (#514). Downstream addition.
    /// </summary>
    public long? PreviousLastSampleId { get; set; }

    /// <summary>
    /// The identity of this recording: a GUID given once, when the session is created, and never
    /// changed (#693 review). The ID is not an identity, because the app gives a deleted session's
    /// ID to the next one, and neither is <see cref="SessionStart"/>: two boards can each log a file
    /// with the same name, and the SD importer gives both the same start. A delete compares this in
    /// its transaction (<see cref="SessionDataRepository.DeleteSession"/>), and refuses when either side
    /// has none. The database gives a row inserted without it one of its own (the migration's trigger),
    /// so a stored row always has one; a session built in memory without the creating constructor has
    /// none until it is stored and loaded again. Downstream addition.
    /// </summary>
    public Guid? RecordingId { get; set; }

    /// <summary>
    /// True when the analog values of this session are raw ADC counts, not volts: an SD log imported
    /// with no calibration to scale it with, for example a .bin file imported with no device
    /// connected (#801). The Logged Data plot and the CSV export label the values as counts on this.
    /// False for every other session. Downstream addition.
    /// </summary>
    public bool AnalogValuesAreRawCounts { get; set; }

    /// <summary>
    /// How many times a device's stream had a gap during this recording: a time with no frame, so its samples are
    /// missing (#662). Null when nobody counted them: an SD card import, a recording of an earlier version, or one
    /// whose app ended before it was saved. Downstream addition.
    /// </summary>
    public long? GapCount
    {
        get => _gapCount;
        set
        {
            if (SetProperty(ref _gapCount, value)) { OnGapsChanged(); }
        }
    }

    /// <summary>
    /// The path on the SD card of the log that this session was imported from. Null for a recording, for an
    /// import of a file on this computer, for a log whose name does not say when it was made (a later log can
    /// have the same name), and for an import by an earlier version. Downstream addition (#1209).
    /// </summary>
    public string? SourceLogPath { get; set; }

    /// <summary>
    /// How many bytes that log had when it was imported. The log on the card can have got more since then, or be another one
    /// with the same name. Null for a session that no log on an SD card is known for, or for an import before this was kept. Downstream addition (#1286).
    /// </summary>
    public long? SourceLogBytes { get; set; }

    /// <summary>
    /// The path of that log when it holds data that this session has not, such as a last record that was cut.
    /// <see cref="SourceLogPath"/> is null then, because the user must not delete such a log as one that is in the
    /// app completely. Only the name of the file for a file of this computer, and for a log whose name does not say
    /// when it was made; <see cref="SourceLogBytes"/> is null then. Null for an import by an earlier version. Downstream addition.
    /// </summary>
    public string? PartialSourceLogPath { get; set; }

    /// <summary>
    /// The later logs of the same recording that this session holds too, when the device split it: one line for each, its
    /// size and its path (<see cref="SdCardLogSource.LaterPartsText"/>). Null without one. An earlier version of the
    /// app does not know it, and shows only the first log as imported. Downstream addition.
    /// </summary>
    public string? SourceLogLaterParts { get; set; }

    /// <summary>The serial number of the device whose SD card <see cref="SourceLogPath"/> is on. Downstream addition (#1209).</summary>
    public string? SourceDeviceSerial { get; set; }

    /// <summary>
    /// The moments that the user marked, as the JSON of <see cref="SessionMarks"/>. Null without one. Only
    /// <see cref="SessionMarks.Save"/> changes it. Downstream addition.
    /// </summary>
    public string? Marks { get; set; }

    /// <summary>The database does not have <see cref="Marks"/>, because its last write failed. Downstream addition.</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public bool HasUnsavedMarks { get; internal set; }

    /// <summary>For <see cref="SessionMarks.Save"/>. Null before the first one. Downstream addition.</summary>
    internal SavedMarks? SavedMarks { get; set; }

    /// <summary>For <see cref="SessionMarks.Save"/>: its writes of this session that have not ended. Downstream addition.</summary>
    internal int WaitingMarkSaves { get; set; }

    /// <summary>The length of the gaps of <see cref="GapCount"/> together, of all devices. Downstream addition (#662).</summary>
    public double? MissingSeconds
    {
        get => _missingSeconds;
        set
        {
            if (SetProperty(ref _missingSeconds, value)) { OnGapsChanged(); }
        }
    }

    private void OnGapsChanged()
    {
        OnPropertyChanged(nameof(HasGaps));
        OnPropertyChanged(nameof(GapsTooltip));
        OnPropertyChanged(nameof(AccessibilitySummary));
    }

    /// <summary>True when the row shows the GAPS chip. Downstream addition (#662).</summary>
    [NotMapped]
    public bool HasGaps => GapCount > 0;

    /// <summary>What the GAPS chip says on hover. Empty when no gap is known. Downstream addition (#662).</summary>
    [NotMapped]
    public string GapsTooltip => HasGaps
        ? $"Samples are missing from this recording: {DescribeGaps(GapCount!.Value, MissingSeconds)}."
        : string.Empty;

    /// <summary><c>1 gap of approximately 13 ms</c>, <c>356 gaps, approximately 21 s in all</c>.</summary>
    internal static string DescribeGaps(long gaps, double? seconds)
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        var length = seconds switch
        {
            null or <= 0 => null,
            < 1 => Math.Max(1, Math.Round(seconds.Value * 1000)).ToString("N0", culture) + " ms",
            < 10 => seconds.Value.ToString("0.0", culture) + " s",
            _ => seconds.Value.ToString("N0", culture) + " s",
        };
        return (gaps == 1, length) switch
        {
            (true, null) => "1 gap",
            (true, _) => $"1 gap of approximately {length}",
            (false, null) => gaps.ToString("N0", culture) + " gaps",
            (false, _) => $"{gaps.ToString("N0", culture)} gaps, approximately {length} in all",
        };
    }

    /// <summary>
    /// True when this row came from an import that did not finish, so what it holds is a prefix of
    /// the log rather than the whole of it. Downstream addition: the session-list rows on both
    /// heads show a chip on this, which is the difference between "your import failed" and "your
    /// import failed and here is the partial session it left".
    /// </summary>
    [NotMapped]
    public bool IsIncompleteImport => Status != SessionStatus.Complete;

    /// <summary>
    /// What the incomplete-import chip says on hover. Empty when the session is complete.
    /// Downstream addition.
    /// </summary>
    [NotMapped]
    public string IncompleteImportTooltip => IsIncompleteImport
        ? "This session came from an SD card import that did not finish, so it holds only the part "
          + "of the log that had been read when the import stopped. "
          + (SourceLogPath is null
              ? "A new import of the file adds another session and does not remove this one. "
              : "You can import the same log from the SD card again. A complete import replaces this session only when it has "
                + "every reading of this one. ")
          + "If both sessions stay, compare them before you delete one."
        : string.Empty;

    /// <summary>
    /// True when the import read its file to the end and left data out, such as a row that it could not read. The
    /// report of the import says it one time; this is the mark that stays. Downstream addition.
    /// </summary>
    [NotMapped]
    public bool IsPartialImport => !IsIncompleteImport && PartialSourceLogPath != null;

    /// <summary>What the partial-import chip says on hover. Empty without the chip. Downstream addition.</summary>
    [NotMapped]
    public string PartialImportTooltip => IsPartialImport
        ? SourceLogLaterParts is null
            ? $"{LEFT_OUT_NOTE} Keep the original file, {PartialSourceLogPath}."
            : $"{LEFT_OUT_NOTE} Keep the original files, {PartialSourceLogPath} and its later parts."
        : string.Empty;

    private const string LEFT_OUT_NOTE = "Some data of the original file is not in this recording, because the app could not use it.";

    /// <summary>What an exported file says about the import of this recording, or null when nothing is missing. Downstream addition.</summary>
    [NotMapped]
    public string? ImportNote => IsIncompleteImport ? "The import of this recording did not finish, so its end is missing."
        : IsPartialImport ? LEFT_OUT_NOTE
        : null;

    public virtual ICollection<DataSample> DataSamples { get; set; } = new List<DataSample>();

    public virtual ICollection<SessionDeviceMetadata> DeviceMetadata { get; set; } = new List<SessionDeviceMetadata>();

    public string Name
    {
        get => string.IsNullOrWhiteSpace(_name) ? "Session " + ID : _name;
        set
        {
            if (SetProperty(ref _name, value))
            {
                // The row's accessible name (AutomationProperties.Name) binds to
                // AccessibilitySummary, which embeds Name — keep it fresh after a rename.
                OnPropertyChanged(nameof(AccessibilitySummary));
            }
        }
    }

    /// <summary>What is between the rates of two devices in <see cref="FrequencyDisplay"/>.</summary>
    internal const string RATE_SEPARATOR = " · ";

    /// <summary>
    /// A compact, human-readable summary of each device's sampling frequency
    /// for this session. Empty for legacy sessions that lack metadata.
    /// Single device: "10 Hz". Multi device: "Nyquist 1 E898: 10 Hz · Nyquist 1 95AC: 1 kHz", each
    /// device by its stored label (<see cref="SessionDeviceMetadata.ShownLabel"/>, issue #836).
    /// </summary>
    [NotMapped]
    public string FrequencyDisplay
    {
        get
        {
            if (DeviceMetadata == null || DeviceMetadata.Count == 0)
            {
                return string.Empty;
            }

            if (DeviceMetadata.Count == 1)
            {
                var only = DeviceMetadata.First();
                return DeviceLegendGroup.FormatFrequency(only.SamplingFrequencyHz);
            }

            var parts = new List<string>(DeviceMetadata.Count);
            var entries = DeviceMetadata.OrderBy(m => m.DeviceSerialNo, StringComparer.Ordinal).ToList();
            var labels = Daqifi.Desktop.Device.DeviceLabels.Together(
                [.. entries.Select(m => (m.ShownLabel, (string?)m.DeviceSerialNo))]);
            foreach (var (entry, label) in entries.Zip(labels))
            {
                var formatted = DeviceLegendGroup.FormatFrequency(entry.SamplingFrequencyHz);
                if (string.IsNullOrEmpty(formatted)) { continue; }
                parts.Add($"{label}: {formatted}");
            }
            return string.Join(RATE_SEPARATOR, parts);
        }
    }

    /// <summary>
    /// Number of distinct devices participating in this session, derived from
    /// device metadata. Zero for legacy sessions without metadata.
    /// </summary>
    [NotMapped]
    public int DeviceCount => DeviceMetadata?.Count ?? 0;

    /// <summary>True when <see cref="FrequencyDisplay"/> has content to show.</summary>
    [NotMapped]
    public bool HasFrequencyDisplay => !string.IsNullOrEmpty(FrequencyDisplay);

    /// <summary>True when more than one device participated in the session.</summary>
    [NotMapped]
    public bool HasMultipleDevices => DeviceCount > 1;

    /// <summary>
    /// Sample count rendered in compact magnitude notation (e.g. <c>1.23M</c>,
    /// <c>16K</c>, <c>2.4B</c>). Empty when no count has been recorded yet.
    /// The full count with thousands separators is exposed via
    /// <see cref="SampleCountTooltip"/> for hover details.
    /// </summary>
    [NotMapped]
    public string SampleCountDisplay => SampleCount.HasValue
        ? FormatAbbreviated(SampleCount.Value)
        : string.Empty;

    /// <summary>True when <see cref="SampleCountDisplay"/> has content to show. Downstream
    /// addition (mirrors <see cref="HasFrequencyDisplay"/>): the mobile session-list chip
    /// hides on false, so a legacy/crash-orphaned row with a null SampleCount doesn't show a
    /// blank "SAMPLES" chip (the desktop DataGrid renders a blank cell there, which is fine;
    /// a labelled chip is not). The phone's list read counts such a row too (#1181), so the chip is
    /// hidden only while a writer still owns the row.</summary>
    [NotMapped]
    public bool HasSampleCountDisplay => !string.IsNullOrEmpty(SampleCountDisplay);

    /// <summary>
    /// Full sample count formatted with thousands separators, intended for
    /// tooltips so the abbreviated display can be expanded on demand. It also says how many
    /// channels the count covers, as <see cref="DescribeSampleCount"/> writes it (#1220).
    /// </summary>
    [NotMapped]
    public string SampleCountTooltip => SampleCount.HasValue
        ? DescribeSampleCount(SampleCount.Value, RecordedChannelCount)
        : string.Empty;

    /// <summary>
    /// The number of channels the session lists in its device metadata, or 0 when that is not
    /// known: no metadata, a list that cannot be read, or a list from the first builds, which can
    /// leave a device out (<see cref="SessionDeviceMetadata.ListsEveryDevice"/>). Downstream
    /// addition (#1220).
    /// </summary>
    [NotMapped]
    public int RecordedChannelCount =>
        DeviceMetadata is { Count: > 0 } metadata && metadata.All(m => m.ListsEveryDevice())
            ? metadata.Sum(m => m.ReadChannels().Count)
            : 0;

    /// <summary>
    /// The full sample count and what it counts. Each channel stores one sample for each reading,
    /// so 4 channels at 100 Hz store 400 samples a second. Without the channel count the number
    /// reads as 4 times too long (#1220). <paramref name="channels"/> is 0 when it is not known.
    /// <list type="bullet">
    /// <item><c>3,824 samples from 4 channels, an average of 956 per channel</c></item>
    /// <item><c>956 samples from 1 channel</c></item>
    /// <item><c>3,824 samples</c> (channels not known)</item>
    /// </list>
    /// The figure per channel is an average, rounded, and it says so: the channels do not always
    /// have the same count (two devices at different rates, or a channel that lost readings), and
    /// a total that divides evenly does not show that they do (review of PR #1235).
    /// Downstream addition (#1220).
    /// </summary>
    public static string DescribeSampleCount(long count, int channels)
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        var total = count.ToString("N0", culture) + " samples";
        return channels switch
        {
            <= 0 => total,
            1 => total + " from 1 channel",
            _ => $"{total} from {channels} channels, an average of "
                 + Math.Round((double)count / channels, MidpointRounding.AwayFromZero).ToString("N0", culture)
                 + " per channel",
        };
    }

    public static string FormatAbbreviated(long value)
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        if (value < 1_000) { return value.ToString(culture); }
        if (value < 1_000_000) { return (value / 1_000d).ToString(value < 10_000 ? "0.0" : "0", culture) + "K"; }
        if (value < 1_000_000_000) { return (value / 1_000_000d).ToString(value < 10_000_000 ? "0.00" : "0.0", culture) + "M"; }
        return (value / 1_000_000_000d).ToString(value < 10_000_000_000L ? "0.00" : "0.0", culture) + "B";
    }

    /// <summary>
    /// When the session started, as the user's own locale writes a short date and a short time
    /// ("g"): <c>11/20/2026 9:00 AM</c> in en-US, <c>20.11.2026 09:00</c> in de-DE. The session list,
    /// the header of the open session, the mobile list and the list's search all use this one
    /// string, so the search matches the date the user can see. Before, the desktop wrote
    /// "M/d/yyyy h:mm tt" for every locale.
    /// </summary>
    [NotMapped]
    public string SessionStartDisplay => SessionStart.ToString("g", System.Globalization.CultureInfo.CurrentCulture);

    /// <summary>
    /// The time from the first to the last stored sample, or null when nobody read it. The table
    /// has no end time, so <see cref="LoggingManager"/> reads it from the samples when it lists a
    /// session: the phone's list (<see cref="LoggingManager.GetLoggingSessionsSnapshot"/>, #1008)
    /// and the desktop list, at the start, at the end of a recording and after an import (#1220).
    /// Downstream addition.
    /// </summary>
    [NotMapped]
    public TimeSpan? Duration
    {
        get => _duration;
        set
        {
            if (SetProperty(ref _duration, value))
            {
                OnPropertyChanged(nameof(DurationDisplay));
                OnPropertyChanged(nameof(HasDurationDisplay));
                OnPropertyChanged(nameof(AccessibilitySummary));
            }
        }
    }

    /// <summary>
    /// <see cref="Duration"/> as the DURATION chip shows it: <c>0:42</c>, <c>12:05</c>,
    /// <c>1:02:03</c>. Empty when there is no duration. Downstream addition (#1008).
    /// <para>Rounded to the nearest second, not cut (#1220). The duration ends at the last
    /// sample, one sample period before the recording ends, so a cut showed a 10 s recording at
    /// 100 Hz (9.99 s) as <c>0:09</c> and a 10 h one as <c>9:59:59</c>.</para>
    /// </summary>
    [NotMapped]
    public string DurationDisplay => Duration is not { } duration ? string.Empty
        : FormatDuration(TimeSpan.FromSeconds(Math.Round(duration.TotalSeconds, MidpointRounding.AwayFromZero)));

    internal static string FormatDuration(TimeSpan duration) => duration.TotalHours >= 1
        ? $"{(long)duration.TotalHours}:{duration.Minutes:00}:{duration.Seconds:00}"
        : $"{duration.Minutes}:{duration.Seconds:00}";

    /// <summary>True when <see cref="DurationDisplay"/> has content to show. Downstream addition (#1008).</summary>
    [NotMapped]
    public bool HasDurationDisplay => Duration.HasValue;

    /// <summary>
    /// True for the session that records now. Its sample count is written when it stops, and its
    /// duration still grows, so the phone's row says RECORDING in their place. Set only by
    /// <see cref="LoggingManager.GetLoggingSessionsSnapshot"/>. Downstream addition (#1008).
    /// </summary>
    [NotMapped]
    public bool IsRecording { get; set; }

    /// <summary>True when <see cref="SampleCount"/> is available.</summary>
    [NotMapped]
    public bool HasSampleCount => SampleCount.HasValue;

    /// <summary>
    /// A spoken-friendly one-line summary of the session, used as the accessible name of each
    /// row in the logged-session list (bound to <c>AutomationProperties.Name</c> on the row
    /// container). The row template renders the name/date/sample chips as plain <c>TextBlock</c>s
    /// that WPF does not surface to UI Automation, so without this a screen reader would announce
    /// only the row's unlabeled action buttons. Combines the session name, start time, and — once
    /// known — the sample count and sampling rate.
    /// </summary>
    [NotMapped]
    public string AccessibilitySummary
    {
        get
        {
            var parts = new List<string>(4)
            {
                Name,
                SessionStartDisplay
            };
            if (HasDurationDisplay)
            {
                parts.Add("duration " + DurationDisplay);
            }

            if (HasSampleCount)
            {
                parts.Add(SampleCountTooltip);
            }

            if (HasFrequencyDisplay)
            {
                parts.Add(FrequencyDisplay);
            }

            // Announced, not just drawn: the incomplete-import chip is the only thing telling a
            // sighted user this session's data is a fragment, so a screen reader has to say it too.
            if (IsIncompleteImport)
            {
                parts.Add("incomplete import");
            }

            if (IsPartialImport)
            {
                parts.Add("partial import, some data was left out");
            }

            // The same for the GAPS chip (#662).
            if (HasGaps)
            {
                parts.Add(DescribeGaps(GapCount!.Value, MissingSeconds));
            }

            return string.Join(", ", parts);
        }
    }
    #endregion

    #region Constructors
    public LoggingSession() { }

    /// <summary>A new recording: the two places that create a session row (a logging run and an SD
    /// card import) use this constructor, so this is where a recording gets its identity. EF loads a
    /// stored row through the parameterless one and sets the stored identity.</summary>
    public LoggingSession(int id, string name)
    {
        ID = id;
        SessionStart = DateTime.Now;
        Name = name;
        RecordingId = Guid.NewGuid();
    }
    #endregion

    #region Object Overrides
    // Upstream overrides Equals and GetHashCode to compare only the ID. This port does not (#680):
    // a session is equal only to itself. The next session gets the ID of a deleted session (the
    // highest ID plus 1, and 0 after DELETE ALL), so two different sessions can have the same ID.
    // With an ID comparison, the session list's ListBox gave the new session the row of the
    // deleted one and did not update the row's bindings, so the row showed the deleted session,
    // and its DELETE asked about the deleted session and then deleted the new one. #519 was the
    // same defect in LoggingManager.Session. Code that must match a session to a database row
    // compares the IDs itself.
    #endregion
}

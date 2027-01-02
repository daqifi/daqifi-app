using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.Common.Loggers;
using System.Globalization;
using System.IO;
using System.Collections.ObjectModel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using CommunityToolkit.Mvvm.ComponentModel;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Logger;

public partial class LoggingManager : ObservableObject
{
    #region Private Variables
    private readonly AppLogger AppLogger = AppLogger.Instance;
    private readonly IDbContextFactory<LoggingContext> _loggingContext;
    private readonly ConnectionManager _connectionManager;
    private readonly ProfileLibrary _profiles;

    /// <summary>
    /// Serializes writers of <see cref="SubscribedChannels"/>. Readers never take it -- they read a
    /// published snapshot -- so it is never held while calling into a logger or raising a
    /// notification, and it cannot nest inside any other lock.
    /// </summary>
    private readonly object _subscribedChannelsSync = new();

    /// <summary>
    /// Guards the fields below and the database side of each sample (#845). The transport thread
    /// takes it once per sample and once per frame end to decide and enqueue; the session open and
    /// close take it to change the flags. Never held across database work or a call into a display
    /// logger.
    /// </summary>
    private readonly object _sessionGate = new();
    private bool _hasActiveApplicationSession;
    private bool _hasActiveApplicationSamples;

    /// <summary>
    /// Moves on at each session open, so a frame that started before the open is not saved in the
    /// session, also when a close came first (#1037).
    /// </summary>
    private int _sessionEpoch;

    /// <summary>
    /// The identity of each session row that this process created for a recording (#1181). This
    /// process writes the sample count of those rows when the recording stops
    /// (<see cref="PersistSessionSampleCount"/>), so <see cref="BackfillMissingSampleCounts"/>
    /// does not count them: a count taken while the writer still adds samples is too low, and the
    /// backfill repairs only a missing count, not a low one.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> _recordingsCreatedHere = new();

    /// <summary>
    /// The frame that the calling thread delivers now (#1037). See <see cref="FrameInProgress"/>.
    /// </summary>
    private readonly ThreadLocal<FrameInProgress> _frameInProgress = new(static () => new FrameInProgress());
    #endregion

    #region Properties
    public List<ILogger> Loggers { get; }

    private IReadOnlyList<IChannel> _subscribedChannels = Array.Empty<IChannel>();

    /// <summary>
    /// Gets the channels currently subscribed for logging.
    /// </summary>
    /// <remarks>
    /// The returned list is a <b>snapshot that is never mutated</b>: every change goes through
    /// <see cref="Subscribe"/>, <see cref="Unsubscribe"/> or <see cref="ClearChannelList"/>, each of
    /// which publishes a brand-new list rather than changing this one in place (copy-on-write). That
    /// is what makes the property safe to read from a non-UI thread -- <see cref="PlotLogger"/>
    /// resolves channel visibility from the device transport thread while the UI thread subscribes
    /// and unsubscribes, and <see cref="List{T}"/> does not tolerate a read that overlaps an
    /// Add/Remove/Clear (it throws <see cref="InvalidOperationException"/> mid-enumeration, or
    /// observes a torn state). Exposed as <see cref="IReadOnlyList{T}"/>, and those three methods are
    /// the only way in, so the guarantee is a property of the API rather than of caller discipline.
    /// Written under <see cref="_subscribedChannelsSync"/> and published with <see cref="Volatile"/>
    /// so a reader on another core cannot observe a partially constructed list -- an explicit property
    /// rather than [ObservableProperty] for exactly that reason (the generated accessors do a plain
    /// field read/write).
    /// </remarks>
    public IReadOnlyList<IChannel> SubscribedChannels => Volatile.Read(ref _subscribedChannels);

    /// <summary>
    /// True while a run is on: the subscribed channels feed the loggers (Stream mode), or the
    /// devices log to their SD cards (SD-card mode).
    /// </summary>
    /// <remarks>
    /// A run records unless <see cref="IsPreview"/> is set; <see cref="IsRecording"/> answers "is a
    /// session open". Readers that lock the channel set, the rate or the profile read this one,
    /// because the device streams in a preview too (#845).
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRecording))]
    private bool _active;

    /// <summary>
    /// When true, a Stream-mode run feeds the live plot only: it opens no session and sends nothing
    /// to the <see cref="DatabaseLogger"/> (#845). It can change while the run streams: false opens
    /// a session from that moment, true closes it and the stream continues.
    /// </summary>
    /// <remarks>
    /// Put back to false when the run stops, so every start records unless its caller asks for a
    /// preview. The phone's recorder and every older caller of <see cref="Active"/> therefore keep
    /// the behaviour they had before the preview existed.
    /// </remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRecording))]
    private bool _isPreview;

    /// <summary>
    /// True while a run records: a Stream-mode run that is not a preview, or an SD-card run (the
    /// device records). Readers that guard the logged data (delete, update) read this one.
    /// </summary>
    public bool IsRecording => Active && !IsPreview;

    [ObservableProperty]
    private LoggingMode _currentMode;

    private LoggingSession _session;

    /// <summary>The current run's session.</summary>
    /// <remarks>
    /// Written by reference. A run stopped before any sample arrives is deleted and its ID is
    /// reused, and an ID comparison would keep the old object in place of the new one (#519).
    /// <see cref="LoggingSession"/> no longer compares IDs (#680); the explicit comparer keeps this
    /// setter right if it ever does again.
    /// </remarks>
    public LoggingSession Session
    {
        get => _session;
        set => SetProperty(ref _session, value, ReferenceEqualityComparer.Instance);
    }

    [ObservableProperty]
    private ObservableCollection<LoggingSession> _loggingSessions = [];

    /// <summary>
    /// Why the last attempt to start a logging session did not produce one, or <c>null</c> when the
    /// last attempt succeeded (the overwhelmingly common case).
    /// </summary>
    /// <remarks>
    /// A plain property rather than a thrown exception because the only caller that sets
    /// <see cref="Active"/> is a UI property setter reached from a two-way binding write, where a
    /// throw ends the process rather than being reported (#183). The caller reads this straight
    /// after writing <see cref="Active"/> and, when it is set, puts the toggle back to OFF and shows
    /// the sentence — so a start that failed looks like a start that failed.
    /// </remarks>
    public string? SessionStartFailure { get; private set; }
    #endregion

    partial void OnActiveChanged(bool oldValue, bool newValue)
    {
        if (!newValue && oldValue) // Was active, now stopping
        {
            CloseApplicationSession();

            // The next start records unless its caller asks for a preview again.
            IsPreview = false;
        }
        else if (newValue && !oldValue) // Was inactive, now starting
        {
            foreach (var channel in SubscribedChannels.ToList())
            {
                channel.OnChannelUpdated -= HandleChannelUpdate;
            }

            // The live graph only. A recording that is open in Logged Data stays open: an alarm can start
            // recordings one after the other while the user looks at an earlier one.
            foreach (var plotLogger in Loggers.OfType<PlotLogger>())
            {
                plotLogger.ClearPlot();
            }

            if (CurrentMode != LoggingMode.Stream)
            {
                // SD-card mode records on the device, so there is no application session to create
                // and nothing that can fail here. No session is open: the last stop closed it.
                SessionStartFailure = null;
                return;
            }

            // Before the channels are wired back up below, so no sample of this run can carry
            // another name. Once per run, preview or not: the live plot groups by this name, and a
            // session opened later in the run gives its samples the names of that moment
            // (_sessionNames).
            FixRecordedNames(SubscribedChannels);

            // Before the session opens: a frame that arrives while only some channels are connected
            // starts with no session open, so no part of it is saved (#1455). A start whose session
            // fails leaves the channels connected; HandleChannelUpdate's own
            // _hasActiveApplicationSession guard is what keeps samples out of the database.
            foreach (var channel in SubscribedChannels.ToList())
            {
                channel.OnChannelUpdated += HandleChannelUpdate;
            }

            if (IsPreview)
            {
                // A preview opens no session, so nothing can fail here.
                SessionStartFailure = null;
            }
            else
            {
                OpenApplicationSession();
            }
        }
    }

    /// <summary>
    /// Opens or closes the session while a Stream-mode run continues (#845): Record on during a
    /// preview, or Record off during a recording. Outside a run it only sets what the next start
    /// does.
    /// </summary>
    partial void OnIsPreviewChanged(bool value)
    {
        if (!Active || CurrentMode != LoggingMode.Stream)
        {
            return;
        }

        if (value)
        {
            CloseApplicationSession();
            return;
        }

        // The stream continues, and the trace on the screen stays.
        OpenApplicationSession();
    }

    /// <summary>
    /// Creates the run's session row. On failure <see cref="SessionStartFailure"/> says why, and no
    /// sample goes anywhere until the caller ends the run or goes back to a preview.
    /// </summary>
    private void OpenApplicationSession()
    {
        // The row first, outside the gate: it is database work, and the transport thread must not
        // wait for it. Samples meanwhile still reach the live plot, and none reaches the database.
        var created = TryCreateApplicationSession(out var names);
        if (created)
        {
            // Before the session takes samples, so each value agrees with the channel list.
            foreach (var channel in _recordedChannels)
            {
                channel.HoldScaling();
            }

            _gaps = new RecordingGaps();
            _gaps.Add(_recordedChannels);
        }

        lock (_sessionGate)
        {
            _sessionNames = names;
            _hasActiveApplicationSamples = false;
            _hasActiveApplicationSession = created;
            _sessionEpoch++;
        }
    }

    /// <summary>
    /// The name that <paramref name="channel"/> has in the newest recording. It is not the one on its samples when the user named
    /// the channel during the live view before.
    /// </summary>
    internal string NameInRecording(IChannel channel)
    {
        lock (_sessionGate)
        {
            return _sessionNames?.GetValueOrDefault((channel.DeviceSerialNo, channel.RecordedName)) ?? channel.RecordedName;
        }
    }

    /// <summary>The time of the newest sample of the open session. Under <see cref="_sessionGate"/>.</summary>
    private long _lastRecordedTicks;

    /// <summary>
    /// Marks this moment of the recording that runs: the time of its newest sample. Null when nothing records, or
    /// no sample came yet.
    /// </summary>
    /// <param name="name">What happened, or null for the next number.</param>
    internal SessionMark? AddMark(string? name = null)
    {
        LoggingSession session;
        long ticks;
        lock (_sessionGate)
        {
            if (!_hasActiveApplicationSession || !_hasActiveApplicationSamples) { return null; }
            (session, ticks) = (Session, _lastRecordedTicks);
        }

        var marks = SessionMarks.Read(session.Marks);
        var mark = new SessionMark(ticks, name ?? SessionMarks.NextName(marks));
        SessionMarks.Save(_loggingContext, session, [.. marks, mark]);
        return mark;
    }

    /// <summary>The channels whose scaling the open session holds. Empty when no session is open.</summary>
    private IReadOnlyList<IChannel> _recordedChannels = [];

    /// <summary>The gaps in the streams of the open session's devices (#662), or null when no session is open.</summary>
    private RecordingGaps? _gaps;

    /// <summary>
    /// What to tell the user when a recording opens with scaling on for a channel whose expression
    /// the app refuses, such as one saved by an earlier version: the recording has raw values, and
    /// its channel list says so (#1276). Null when there is no such channel.
    /// </summary>
    internal static string? RefusedScalingNotice(IEnumerable<IChannel> channels)
    {
        var names = RefusedScalingNames(channels);
        return names.Length == 0 ? null : RefusedScalingText(names);
    }

    /// <summary>The text of <see cref="RefusedScalingNotice"/> for the channels with these names.</summary>
    internal static string RefusedScalingText(string names) =>
        $"{names}: raw values, not scaled. The app cannot use the scale expression. "
        + "Stop the recording and correct it in the channel settings.";

    /// <summary>The names of the channels in <see cref="RefusedScalingNotice"/>, or an empty text.</summary>
    internal static string RefusedScalingNames(IEnumerable<IChannel> channels) =>
        string.Join(", ", channels.Where(c => c.ShowsScaleExpressionError)
            .OrderBy(c => c.Index)
            .Select(c => string.IsNullOrWhiteSpace(c.Name) ? c.PhysicalName : c.Name));

    /// <summary>
    /// Ends the open session, if there is one. A session with samples is listed and its sample count
    /// is saved in the background; a session with none is deleted. Idempotent.
    /// </summary>
    private void CloseApplicationSession()
    {
        // Under the gate: once it is held, every sample admitted to this session is already in the
        // writer's queue, and no later one can be admitted. The count below waits for the writer
        // to be idle, so it sees all of them (review of PR #848).
        bool hadSession, hadSamples;
        lock (_sessionGate)
        {
            hadSession = _hasActiveApplicationSession;
            hadSamples = _hasActiveApplicationSamples;
            _hasActiveApplicationSession = false;
            _hasActiveApplicationSamples = false;
        }

        foreach (var channel in _recordedChannels)
        {
            channel.ReleaseScaling();
        }

        _recordedChannels = [];
        var gaps = _gaps?.Count();
        _gaps = null;

        if (hadSession && Session != null)
        {
            // First: a crash after the stop did not cut the recording (#1181).
            RecordingMarker.Release(Session.RecordingId);
            if (hadSamples)
            {
                ListNewRecording(Session);

                // Finalize the session by recording its sample count so the
                // list view never has to count rows. Runs on a background
                // thread because COUNT(*) on a multi-million-row session
                // would otherwise block the UI thread that toggled Active.
                // The list row updates automatically when SampleCount is
                // set, since LoggingSession is INotifyPropertyChanged.
                var sessionToFinalize = Session;
                Interlocked.Increment(ref _sessionsBeingSaved);
                LastSessionSave = Task.Run(() =>
                {
                    try
                    {
                        var (count, canTryAgain) = PersistSessionSampleCount(sessionToFinalize, gaps);
                        if (canTryAgain) { _ = SaveSampleCountLaterAsync(sessionToFinalize, gaps); }
                        return count;
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _sessionsBeingSaved);
                    }
                });
            }
            else
            {
                DeleteLoggingSessionIfPresent(Session);
            }
        }
    }

    /// <summary>
    /// Fixes the name that each channel's samples carry for the session that is starting.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The live plot, the database, the CSV export and Logged Data all group a session's samples by
    /// <see cref="DataSample.ChannelName"/>, and a sample used to take it from the channel's name at
    /// the moment it arrived. The NAME box writes on every keystroke, so a rename during logging gave
    /// one input one column per keystroke, Logged Data stopped the trace at the rename, and an
    /// intermediate name equal to another channel's name put this input's readings into that
    /// channel's column (#668). The name is therefore fixed here, once per run, and for the database
    /// once per session: a rename during the session changes the label on the screen, and the next
    /// session records the new name, also in the same run (<see cref="_sessionNames"/>).
    /// </para>
    /// <para>
    /// The fixed name is also unique among the channels that share its stored serial number, which is
    /// the key the database, Logged Data and the live plot use with the name. The database stores no
    /// channel index, so two channels that the user gave one name would share one column and could
    /// not be separated again (#670). Grouping by the stored serial, not by device identity, also
    /// keeps apart two boards that reported no serial number: they share the blank serial. The first of them, in input order, keeps the name, and each other one gets its input's
    /// label after the name, for example <c>Temp (AI3)</c>. A channel with no name records under its
    /// input's label.
    /// </para>
    /// <para>
    /// The names stay fixed after the session stops, until the next session fixes them again, so the
    /// live plot of the session that ended still finds its series when the user hides or shows a
    /// channel. Nothing else reads them outside a session.
    /// </para>
    /// </remarks>
    internal static void FixRecordedNames(IEnumerable<IChannel> channels)
    {
        foreach (var (channel, name) in RecordedNamesFor(channels))
        {
            channel.SetRecordedName(name);
        }
    }

    /// <summary>
    /// The names that <see cref="FixRecordedNames"/> gives <paramref name="channels"/>, by channel,
    /// without setting them. A session row saved before its run starts takes its channel names from
    /// here, because the start fixes the names only after the row is saved (#1003).
    /// </summary>
    /// <param name="channels">The channels of the recording.</param>
    /// <param name="nameOf">
    /// The name to use for a channel, or null for the name it has now. A caller that copied the names
    /// earlier gives them here, so a rename since then has no effect (#1355).
    /// </param>
    internal static Dictionary<IChannel, string> RecordedNamesFor(
        IEnumerable<IChannel> channels, Func<IChannel, string>? nameOf = null)
    {
        nameOf ??= channel => channel.Name;
        var names = new Dictionary<IChannel, string>(ReferenceEqualityComparer.Instance);
        foreach (var device in channels.GroupBy(c => c.DeviceSerialNo ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            var taken = new HashSet<string>(StringComparer.Ordinal);
            foreach (var channel in device.OrderBy(c => c.Type).ThenBy(c => c.Index))
            {
                var label = channel.PhysicalName;
                var name = nameOf(channel);
                if (string.IsNullOrWhiteSpace(name))
                {
                    name = label;
                }

                var unique = name;
                if (!taken.Add(unique))
                {
                    // The counter only matters if the user typed that very suffix into another name.
                    unique = $"{name} ({label})";
                    for (var n = 2; !taken.Add(unique); n++)
                    {
                        unique = string.Create(CultureInfo.InvariantCulture, $"{name} ({label} {n})");
                    }
                }

                names[channel] = unique;
            }
        }

        return names;
    }

    /// <summary>
    /// Creates this run's <see cref="LoggingSession"/> row (and its device metadata) and reports
    /// whether it worked, rather than throwing.
    /// </summary>
    /// <remarks>
    /// This is database work reached from a UI property setter — <c>Active</c> is written by
    /// <c>DaqifiViewModel.IsLogging</c>, which is the target of the logging toggle's two-way
    /// binding — so anything thrown here escapes through the binding write into the dispatcher, and
    /// <c>App.OnDispatcherUnhandledException</c> only logs: it never sets <c>Handled</c>, so the
    /// process ends. Every escape route was live: <c>SqliteException</c> for a locked file, a
    /// read-only volume or (after a half-finished "Delete All") a table-less database,
    /// <see cref="DbUpdateException"/> for a UNIQUE collision on <c>Sessions.ID</c>, and
    /// <see cref="IOException"/>. That is the crash in #183; clicking a toggle must not be able to
    /// end the app. The stop path already caught its own database work
    /// (<c>DeleteLoggingSessionIfPresent</c>), which is why only the start needed this.
    /// <para>
    /// Reporting the failure instead also fixes the quieter half: the caller learns the session does
    /// not exist and can leave the toggle OFF, where before <c>_isLogging</c> and its change
    /// notification had already fired, so the toggle read ON with nothing recording and the later
    /// stop discarded the run.
    /// </para>
    /// </remarks>
    /// <param name="names">What <see cref="_sessionNames"/> has to be for the new session.</param>
    /// <returns><c>true</c> when a session row was committed and logging can proceed.</returns>
    private bool TryCreateApplicationSession(out Dictionary<(string? DeviceSerialNo, string? LiveName), string>? names)
    {
        names = null;

        // A row PrepareApplicationSession made for this start, or a new one now.
        var row = Interlocked.Exchange(ref _preparedSessionRow, null);
        if (row?.Session is { } prepared && !SameChannels(row.Channels, ChannelsForNewSession()))
        {
            // A channel was renamed, added or removed, or its scaling changed, while the row was
            // saved, so its channel list does not describe the samples (#1003, #1276). This start
            // saves its own row.
            DeleteLoggingSessionIfPresent(prepared);
            row = null;
        }

        row ??= CreateSessionRow();
        if (row.Session is { } session)
        {
            Session = session;
            _recordedChannels = [.. row.Channels!.Keys];
            foreach (var (channel, recorded) in row.Channels.Where(entry => entry.Value.Name != entry.Key.RecordedName))
            {
                (names ??= [])[(channel.DeviceSerialNo, channel.RecordedName)] = recorded.Name;
            }

            SessionStartFailure = null;
            return true;
        }

        // Cleared by the caller's next successful start. Session is left as it was rather than
        // nulled: it is a non-nullable bound property, and nothing reads it while
        // _hasActiveApplicationSession is false.
        SessionStartFailure = row.Failure;
        return false;
    }

    /// <summary>
    /// A session row that was saved, or why it could not be, and what its channel list says of each
    /// channel.
    /// </summary>
    private sealed record SessionRow(
        LoggingSession? Session, string? Failure, IReadOnlyDictionary<IChannel, RecordedChannel>? Channels = null);

    /// <summary>
    /// The names that the open session gives samples in place of the ones they carry, by device and
    /// carried name, or null when they are the same. Under <see cref="_sessionGate"/>.
    /// </summary>
    /// <remarks>
    /// The name on a sample is fixed when the run starts, because the live plot groups by it. A user
    /// who names a channel during the preview and then switches recording on expects the new name in
    /// the recording.
    /// </remarks>
    private Dictionary<(string? DeviceSerialNo, string? LiveName), string>? _sessionNames;

    /// <summary>
    /// What the channel list of a session that is created now says of each subscribed channel. A
    /// channel is scaled only when its samples are: an expression the app refuses scales nothing.
    /// </summary>
    private Dictionary<IChannel, RecordedChannel> ChannelsForNewSession() =>
        RecordedNamesFor(SubscribedChannels?.ToList() ?? []).ToDictionary(
            entry => entry.Key,
            entry => new RecordedChannel(entry.Value, entry.Key.PhysicalName, entry.Key.AppliesScaling,
                entry.Key is { IsAnalog: true, AppliesScaling: true, ScaledUnit: { Length: > 0 } unit } ? unit : null),
            (IEqualityComparer<IChannel>)ReferenceEqualityComparer.Instance);

    /// <summary>Whether two channel lists have the same channels and say the same of each.</summary>
    private static bool SameChannels(
        IReadOnlyDictionary<IChannel, RecordedChannel>? saved, Dictionary<IChannel, RecordedChannel> now) =>
        saved is not null
        && saved.Count == now.Count
        && now.All(entry => saved.TryGetValue(entry.Key, out var channel) && channel == entry.Value);

    /// <summary>The row <see cref="PrepareApplicationSession"/> made for the next start.</summary>
    private SessionRow? _preparedSessionRow;

    /// <summary>
    /// Saves the session row of the next recording start now, on any thread (#871). The next
    /// start that opens a session takes this row instead of saving its own on the UI thread.
    /// </summary>
    /// <remarks>
    /// The first row in a process held the UI thread for approximately 90 ms: Entity Framework
    /// prepares its queries and its save the first time they run. The caller makes the row before
    /// any device is told to start, so the session still exists before the first sample. A failure
    /// is kept too, and the start that takes it reports it through
    /// <see cref="SessionStartFailure"/>, as a failure on the UI thread is. After the start, the
    /// caller calls <see cref="DiscardPreparedApplicationSession"/>.
    /// </remarks>
    internal void PrepareApplicationSession() => Volatile.Write(ref _preparedSessionRow, CreateSessionRow());

    /// <summary>
    /// Deletes the prepared row if no start took it, for example because the mode changed to Log to
    /// Device while the row was saved. Does nothing when the start took it.
    /// </summary>
    internal void DiscardPreparedApplicationSession()
    {
        if (Interlocked.Exchange(ref _preparedSessionRow, null)?.Session is { } unused)
        {
            DeleteLoggingSessionIfPresent(unused);
        }
    }

    /// <summary>
    /// Stores, for the open session, the rate that each of <paramref name="devices"/> streams at now
    /// (#980). Call it after the devices started. Does nothing when no session is open.
    /// </summary>
    /// <remarks>
    /// The session row is saved before any device starts, so that the first sample has a session.
    /// But each device lowers its rate during its start to what its enabled channels can sustain
    /// (<c>StreamRate.PrepareStart</c>), so the row held the rate
    /// the user asked for: 22000 Hz for a recording made at 3518 Hz. Logged Data shows the stored
    /// rate. Only a rate that changed is written. Runs on any thread, and never throws: the
    /// recording goes on with the first rate if the write fails.
    /// </remarks>
    internal void RecordStreamingRates(IEnumerable<IStreamingDevice> devices)
    {
        LoggingSession session;
        lock (_sessionGate)
        {
            if (!_hasActiveApplicationSession)
            {
                return;
            }

            session = Session;
        }

        try
        {
            var rates = devices.ToList();
            using var context = _loggingContext.CreateDbContext();
            foreach (var metadata in session.DeviceMetadata.ToList())
            {
                var device = rates.FirstOrDefault(d => string.Equals(
                    d.DeviceSerialNo ?? string.Empty, metadata.DeviceSerialNo, StringComparison.Ordinal));
                if (device is null || device.RunningStreamingFrequency == metadata.SamplingFrequencyHz)
                {
                    continue;
                }

                var rate = device.RunningStreamingFrequency;
                context.SessionDeviceMetadata
                    .Where(m => m.LoggingSessionID == session.ID && m.DeviceSerialNo == metadata.DeviceSerialNo
                                && context.Sessions.Any(s => s.ID == session.ID && s.RecordingId == session.RecordingId))
                    .ExecuteUpdate(setters => setters.SetProperty(m => m.SamplingFrequencyHz, rate));
                metadata.SamplingFrequencyHz = rate;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warning(ex, $"Could not store the streaming rates of session {session.ID}.");
        }
    }

    /// <summary>
    /// Saves a new session row and its device metadata. It only reads this object (the subscribed
    /// channels, a snapshot) and sets nothing on it, so it can run on any thread. It never throws.
    /// </summary>
    private SessionRow CreateSessionRow()
    {
        try
        {
            using (var context = _loggingContext.CreateDbContext())
            {
                // An import that begins now waits, so it cannot take the same ID.
                using var transaction = context.Database.BeginTransaction();

                // Shared with SdCardSessionImporter — see SessionIdAllocator for why the ID has to
                // clear all three related tables and not just Sessions.
                var newId = DeletedRecordings.NextRecordingId(
                    context.Database.GetDbConnection(), SessionIdAllocator.NextSessionId(context));
                // "Session 1", "Session 2" …, not the ID: the first ID is 0 and an SD import takes
                // IDs too (issue #836).
                var name = DefaultSessionName.Next(context);

                // A fresh object, assigned to Session only once it is saved (#519). Adding the
                // previous run's object instead would attach that run's metadata, which collides
                // with this run's when a stopped-empty run's ID is reused.
                var session = new LoggingSession(newId, name) { UtcOffsetMinutes = LoggingSession.ToOffsetMinutes(DateTimeOffset.Now.Offset) };
                // Before the save, so the backfill cannot see the row before it knows the row is ours.
                _recordingsCreatedHere.TryAdd(session.RecordingId!.Value, 0);
                context.Sessions.Add(session);
                var channels = ChannelsForNewSession();

                // Capture per-device metadata (sampling frequency, name) for the
                // devices that own the subscribed channels, so the session UI can
                // display configuration without re-deriving it from sample data.
                // Failures here must not block session creation — the session is
                // still usable without metadata; the legend just won't show
                // sampling frequency.
                try
                {
                    foreach (var metadata in BuildDeviceMetadataForSession(newId, channels))
                    {
                        // EF Core's relationship fix-up automatically attaches
                        // this row to session.DeviceMetadata because the FK
                        // matches the tracked session. Adding to the nav
                        // collection explicitly would insert the same CLR
                        // reference a second time, making FrequencyDisplay show
                        // duplicate entries until the next reload.
                        context.SessionDeviceMetadata.Add(metadata);
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Error(ex, $"Failed to capture device metadata for session {newId}; continuing without it.");

                    // Without this, a row that failed part way stays attached and the save below
                    // fails too, so the session would not start after all (#519).
                    foreach (var entry in context.ChangeTracker.Entries<SessionDeviceMetadata>().ToList())
                    {
                        entry.State = EntityState.Detached;
                    }

                    session.DeviceMetadata.Clear();
                }

                context.SaveChanges();
                transaction.Commit();
                RecordingMarker.Hold(context.Database.GetDbConnection().DataSource, session.RecordingId.Value);

                return new SessionRow(session, null, channels);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error(ex, "Could not start a logging session: creating the session row failed.");

            return new SessionRow(
                null,
                "Logging could not be started because the logged-data database could not be written to. "
                + "Nothing is being recorded. Close any other copy of DAQiFi, check that the DAQiFi data "
                + "folder exists and is writable, and try again.");
        }
    }

    partial void OnCurrentModeChanged(LoggingMode value)
    {
        // If switching to SD card mode, stop streaming
        if (value == LoggingMode.SdCard && Active)
        {
            Active = false; // Setting Active will trigger OnActiveChanged
        }
    }

    #region Singleton Constructor / Initalization
    // Created on the first Instance read, not by an eager static field initializer. The private
    // constructor below resolves its dependency off App.ServiceProvider, and an eager initializer
    // runs that resolve the first time ANY static member of this type is touched, which is not
    // necessarily a moment the host has finished composing. Deferring it to the first real
    // Instance read also lets the test-only constructor create an instance without an App at all.
    //
    // LazyInitializer, not Lazy<T> (#886). Lazy<T>'s default mode caches an exception from the
    // factory and throws it again on every later read, so ONE read before the host existed made
    // Instance throw for the rest of the process, even after the host was set up. In the unit
    // suite that turned one early read into about 400 failed tests. LazyInitializer with a lock
    // still runs the constructor at most once successfully, but a constructor that throws leaves
    // the field null, so the next read tries again.
    private static LoggingManager? _instance;
    private static object? _instanceLock;

    private int _sessionsBeingSaved;

    /// <summary>
    /// The background save of the last session a stop closed with samples: it completes with the
    /// sample count committed to the database, or with null when the save could not be confirmed
    /// (the writer still held samples after its wait, or the count failed). The connection-lost
    /// notice waits on it before it says a recording was saved (issue #888). Set on the thread
    /// that stopped the session, before the stop returns.
    /// </summary>
    public Task<long?> LastSessionSave { get; private set; } = Task.FromResult<long?>(null);

    /// <summary>
    /// How long a session save waits for the database writer to finish before it gives up on the
    /// count. A seam so that a test of a writer that does not finish takes less than 10 s.
    /// </summary>
    internal TimeSpan SessionSaveWait { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How often a save that got no count tries again (<see cref="SaveSampleCountLaterAsync"/>). A seam for the tests.
    /// </summary>
    internal TimeSpan LateSaveInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The gate of the app shell, for the late tries. Each shell gives it at the start of a recording. Without it
    /// there are no late tries.
    /// </summary>
    internal SessionStoreGate? SessionStore { get; set; }

    /// <summary>With <see cref="LateSaveInterval"/> this is one hour. After that, the next start of the app counts.</summary>
    private const int LATE_SAVE_ATTEMPTS = 720;

    /// <summary>How a session save puts its result on the UI thread.</summary>
    internal UiThread UiThread { get; set; } = UiThread.App;

    /// <summary>
    /// True after logging stops until the session is fully saved: its buffered samples written and
    /// its sample count recorded, both of which run in the background. An app update waits on this,
    /// since restarting would lose that data (#503).
    /// </summary>
    public bool IsSavingSession =>
        Volatile.Read(ref _sessionsBeingSaved) > 0 || HasUnsavedSamples;

    /// <summary>
    /// True while the app's manager records, or saves a recording that stopped. Does not make the
    /// manager when nothing needed it yet, so the start-up can ask on any thread (#1039).
    /// </summary>
    internal static bool IsAppWritingSession =>
        Volatile.Read(ref _instance) is { } app && (app.IsRecording || app.IsSavingSession);

    /// <summary>True while samples are not in the database yet. They are lost if the process ends now.</summary>
    internal bool HasUnsavedSamples =>
        Loggers?.OfType<DatabaseLogger>().Any(l => l.HasUnsavedSamples) == true;

    // The app's instance reads the profiles file here, once per process, on every head (#544). A view
    // model must not do it: Android and iOS do not make the desktop's. The constructor below does not
    // read the file: its callers, the tests, load it themselves.
    private LoggingManager()
        : this(App.ServiceProvider.GetRequiredService<IDbContextFactory<LoggingContext>>())
    {
        LoadSavedProfiles();
    }

    /// <summary>
    /// Takes the context factory directly instead of resolving it from <c>App.ServiceProvider</c>,
    /// which does not exist outside the app host, so the channel subscription contract can be
    /// exercised without standing up an application.
    /// </summary>
    /// <remarks>
    /// Mirrors upstream's <c>internal LoggingManager(IDbContextFactory&lt;LoggingContext&gt;)</c>
    /// (daqifi-desktop <c>Daqifi.Desktop/Loggers/LoggingManager.cs</c>). Visible to
    /// <c>Daqifi.Avalonia.Tests</c> only, via InternalsVisibleTo in Daqifi.Avalonia.csproj.
    /// </remarks>
    /// <param name="loggingContext">Factory used to open <see cref="LoggingContext"/> sessions.</param>
    /// <param name="profileSettingsPath">
    /// Profiles XML file to read and write. Defaults to the real one under the application data
    /// directory; a test passes a throwaway path so it never touches the developer's profiles.
    /// </param>
    /// <param name="connectionManager">
    /// Holds the connected devices that a new session names; <see cref="ConnectionManager.Instance"/> when null.
    /// </param>
    internal LoggingManager(
        IDbContextFactory<LoggingContext> loggingContext,
        string? profileSettingsPath = null,
        ConnectionManager? connectionManager = null)
    {
        _connectionManager = connectionManager ?? ConnectionManager.Instance;
        Loggers = [];
        // _subscribedChannels starts empty via its field initializer; it has no setter (copy-on-write).
        _loggingContext = loggingContext;
        _profiles = new ProfileLibrary(profileSettingsPath ?? ProfileLibrary.DefaultFilePath);
    }

    public static LoggingManager Instance =>
        LazyInitializer.EnsureInitialized(ref _instance, ref _instanceLock, static () => new LoggingManager());

    #endregion

    #region Profile Subscription
    // ProfileLibrary has the profiles and their file. The panes and the import use them through here.

    /// <inheritdoc cref="ProfileLibrary.Profiles"/>
    public ObservableCollection<Profile> SubscribedProfiles => _profiles.Profiles;

    /// <inheritdoc cref="ProfileLibrary.Add"/>
    public bool SubscribeProfile(Profile profile) => _profiles.Add(profile);

    /// <inheritdoc cref="ProfileLibrary.Update"/>
    public bool UpdateProfileInXml(Profile profile) => _profiles.Update(profile);

    /// <summary>
    /// Deletes a profile from the file and from <see cref="SubscribedProfiles"/>, and empties the
    /// channel selection.
    /// </summary>
    /// <returns><c>true</c> when the profile is gone from both, also when it was not there.</returns>
    public bool UnsubscribeProfile(Profile profile)
    {
        try
        {
            if (SubscribedProfiles.FirstOrDefault(x => x.ProfileId == profile.ProfileId) is not { } saved) { return true; }
            if (!_profiles.Remove(saved)) { return false; }

            ClearChannelList();
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error(ex, "Error Unsubscribe Profile");
            return false;
        }
    }

    /// <inheritdoc cref="ProfileLibrary.Load"/>
    public List<Profile> LoadProfilesFromXml() => _profiles.Load();

    /// <inheritdoc cref="ProfileLibrary.LoadAtStartup"/>
    internal void LoadSavedProfiles() => _profiles.LoadAtStartup();

    /// <inheritdoc cref="ProfileLibrary.TakeRecoveryNotice"/>
    public string? TakeProfileRecoveryNotice() => _profiles.TakeRecoveryNotice();

    /// <inheritdoc cref="ProfileLibrary.FilePath"/>
    internal string ProfilesFilePath => _profiles.FilePath;

    /// <inheritdoc cref="ProfileLibrary.AddNotYetSaved"/>
    internal List<Profile> AddProfilesNotYetSaved(IEnumerable<Profile> candidates) => _profiles.AddNotYetSaved(candidates);

    /// <inheritdoc cref="ProfileLibrary.HasImportRecord"/>
    internal bool HasEarlierVersionImportRecord() => _profiles.HasImportRecord();

    /// <inheritdoc cref="ProfileLibrary.RecordImport"/>
    internal bool RecordEarlierVersionImport() => _profiles.RecordImport();

    #endregion

    #region Channel Subscription
    public void Subscribe(IChannel channel)
    {
        lock (_subscribedChannelsSync)
        {
            var current = _subscribedChannels;

            // By input, not by name: two channels of one device can share a name, and the second one
            // was skipped here, so nothing it sent was recorded (#670).
            if (current.Any(x => AbstractChannel.IsSameInput(x, channel)))
            {
                return;
            }

            // Core 2.0 owns the channel's enabled state; the caller enabled it on the device
            // (AddChannel) before subscribing it here.

            // A channel that joins an open recording follows its channel list (#1276).
            if (_recordedChannels is { Count: > 0 } recorded)
            {
                channel.HoldScalingOf(recorded.FirstOrDefault(x => AbstractChannel.IsSameInput(x, channel)));
                _recordedChannels = [.. recorded, channel];
                _gaps?.Add([channel]);
            }

            // Only attach streaming handlers if in Stream mode
            if (CurrentMode == LoggingMode.Stream)
            {
                channel.OnChannelUpdated += HandleChannelUpdate;
            }

            // Copy-on-write: publish a new immutable snapshot (AsReadOnly wraps the fresh list so a
            // caller cannot downcast the published value back to List and mutate it) instead of
            // Add-ing to the one a reader on the transport thread may be enumerating right now. See
            // SubscribedChannels' remarks.
            List<IChannel> updated = [.. current, channel];
            Volatile.Write(ref _subscribedChannels, updated.AsReadOnly());
        }

        // Raised outside the lock so a binding handler can never re-enter under it.
        OnPropertyChanged(nameof(SubscribedChannels));
    }

    /// <summary>
    /// Subscribes <paramref name="channel"/>, first dropping any subscription to a DIFFERENT
    /// instance of the same input (<see cref="AbstractChannel.IsSameInput"/>).
    /// </summary>
    /// <remarks>
    /// Downstream-only (mobile, #597). <see cref="Subscribe"/> treats a channel as subscribed when
    /// any entry is the same input, so an instance left over from an earlier
    /// connection to the same board makes it a no-op: the new instance is never wired, and a
    /// recording of it keeps no samples. The desktop clears those leftovers when a device leaves
    /// (<c>DaqifiViewModel.UpdateUi</c>, "ConnectedDevices"); the mobile shell has no such hook,
    /// so it replaces them here instead. <see cref="Unsubscribe"/> cannot do it: it removes one
    /// instance, the one it is given or the active one first, and leaves the others.
    /// </remarks>
    public void SubscribeReplacingStale(IChannel channel)
    {
        var removed = false;
        lock (_subscribedChannelsSync)
        {
            var current = _subscribedChannels;
            var stale = current
                .Where(x => !ReferenceEquals(x, channel) && AbstractChannel.IsSameInput(x, channel))
                .ToList();
            if (stale.Count > 0)
            {
                foreach (var old in stale)
                {
                    old.OnChannelUpdated -= HandleChannelUpdate;
                }

                var updated = new List<IChannel>(current);
                updated.RemoveAll(x => stale.Any(s => ReferenceEquals(s, x)));
                Volatile.Write(ref _subscribedChannels, updated.AsReadOnly());
                removed = true;
            }
        }

        if (removed)
        {
            OnPropertyChanged(nameof(SubscribedChannels));
        }

        Subscribe(channel);
    }

    public void Unsubscribe(IChannel channel)
    {
        lock (_subscribedChannelsSync)
        {
            var current = _subscribedChannels;

            // This instance first, then an active instance of the same input, then any instance of
            // it. Not filtered on IsActive alone: Core 2.0 records a channel as enabled only when
            // its command goes out, so a channel whose enable is still parked behind another
            // operation is subscribed but not yet active, and an IsActive-only lookup left it
            // subscribed for good (review of PR #706). The active preference keeps the choice
            // #670 made when a leftover instance of the same input sits earlier in the list.
            var subscribedChannel =
                current.FirstOrDefault(x => ReferenceEquals(x, channel))
                ?? current.FirstOrDefault(x => AbstractChannel.IsSameInput(x, channel) && x.IsActive)
                ?? current.FirstOrDefault(x => AbstractChannel.IsSameInput(x, channel));

            if (subscribedChannel == null)
            {
                return;
            }

            // Core 2.0 owns the channel's enabled state; the caller disables it on the device
            // (RemoveChannel) after unsubscribing it here.

            // Remove event handler if it's attached
            subscribedChannel.OnChannelUpdated -= HandleChannelUpdate;

            // Copy-on-write -- see SubscribedChannels' remarks. AsReadOnly so the published snapshot
            // cannot be downcast to List and mutated outside the lock.
            //
            // Remove by reference, not by value. The lookup above already resolved the exact
            // instance to drop, and List.Remove would re-match it with the default comparer --
            // which lands on AbstractChannel.Equals. That compared Name only when this was
            // written, so a value-based removal dropped whichever same-named channel of another
            // device sat earliest in the list. It compares the input now, but a leftover instance
            // of the same input can still sit earlier in the list.
            var updated = new List<IChannel>(current);
            updated.RemoveAll(x => ReferenceEquals(x, subscribedChannel));
            Volatile.Write(ref _subscribedChannels, updated.AsReadOnly());
        }

        // Raised outside the lock so a binding handler can never re-enter under it.
        OnPropertyChanged(nameof(SubscribedChannels));
    }
    #endregion

    /// <summary>
    /// Builds <see cref="SessionDeviceMetadata"/> rows for every device that has
    /// at least one subscribed channel at the start of a logging session.
    /// </summary>
    /// <param name="sessionId">The id of the session being created.</param>
    /// <param name="channels">
    /// The subscribed channels, each as the session's channel list has it
    /// (<see cref="ChannelsForNewSession"/>).
    /// </param>
    /// <returns>One materialized metadata entry per distinct device serial number.</returns>
    /// <remarks>
    /// Takes the subscribed channels from <paramref name="channels"/>, a snapshot of
    /// <see cref="SubscribedChannels"/>, and snapshots
    /// <see cref="ConnectionManager.ConnectedDevices"/> up front so the result is
    /// computed against stable copies — these collections can otherwise mutate
    /// concurrently (e.g., from device-connection background threads) and throw
    /// during enumeration. Returns a fully materialized list rather than yielding
    /// lazily so the caller is never iterating against the live collections.
    /// Uses <see cref="StringComparer.Ordinal"/> for serial-number deduplication
    /// because device serials are opaque identifiers, not culture-sensitive text.
    /// </remarks>
    private List<SessionDeviceMetadata> BuildDeviceMetadataForSession(
        int sessionId, IReadOnlyDictionary<IChannel, RecordedChannel> channels)
    {
        var result = new List<SessionDeviceMetadata>();

        // Snapshot inputs before iterating to avoid concurrent-modification
        // exceptions on the underlying mutable lists.
        var subscribedChannelsSnapshot = channels.Keys.ToList();
        var connectedDevicesSnapshot = _connectionManager.ConnectedDevices?.ToList()
            ?? new List<IStreamingDevice>();

        // A device with a blank serial gets a row too, under the blank serial its samples carry, so
        // the channel list names every device that records (Logged Data trusts it, #677). Two such
        // devices share the blank serial, as their samples do, and so share one row.
        var subscribedSerials = subscribedChannelsSnapshot
            .Select(c => c.DeviceSerialNo ?? string.Empty)
            .ToHashSet(StringComparer.Ordinal);

        if (subscribedSerials.Count == 0)
        {
            return result;
        }

        var emittedSerials = new HashSet<string>(StringComparer.Ordinal);

        foreach (var device in connectedDevicesSnapshot)
        {
            if (device == null)
            {
                continue;
            }

            var serial = device.DeviceSerialNo ?? string.Empty;
            if (!subscribedSerials.Contains(serial))
            {
                continue;
            }

            // Defensive: ConnectedDevices can briefly contain two entries with the
            // same serial (e.g., during USB re-enumeration). The composite primary
            // key on (LoggingSessionID, DeviceSerialNo) would otherwise reject the
            // second row and abort the session start.
            if (!emittedSerials.Add(serial))
            {
                continue;
            }

            result.Add(new SessionDeviceMetadata
            {
                LoggingSessionID = sessionId,
                DeviceSerialNo = serial,
                DeviceName = device.Name ?? string.Empty,
                // The name the live screens show, kept for Logged Data (issue #836).
                DeviceLabel = device.ShortLabel,
                // The rate the device runs at: a REC during a preview opens this row without a new
                // start, so no later correction comes (review of #1258). Before a start it is the
                // rate that was set, and RecordStreamingRates corrects it after the start.
                SamplingFrequencyHz = device.RunningStreamingFrequency,
                // The name this device's samples will carry, also for a row saved before the start
                // fixes the names (#1003).
                Channels = SessionDeviceMetadata.SerializeChannels(subscribedChannelsSnapshot
                    .Where(c => string.Equals(c.DeviceSerialNo ?? string.Empty, serial, StringComparison.Ordinal))
                    .Select(c => channels[c]))
            });
        }

        return result;
    }

    public void HandleDeviceMessage(object sender, DeviceMessage sample)
    {
        if (!Active || CurrentMode != LoggingMode.Stream || sample == null)
        {
            return;
        }

        // The same split as HandleChannelUpdate (#845): the database only while a session is open,
        // the Summary always, so its flyout refreshes in a preview too.
        lock (_sessionGate)
        {
            // A stream frame's device message comes after the last sample of the frame, on the same
            // thread, so it ends the frame that HandleChannelUpdate holds (#1037).
            CommitFrameInProgress();

            if (_hasActiveApplicationSession)
            {
                sample.LoggingSessionID = Session.ID;
                foreach (var logger in Loggers)
                {
                    if (logger is DatabaseLogger) { logger.Log(sample); }
                }
            }
        }

        foreach (var logger in Loggers)
        {
            if (logger is not DatabaseLogger) { logger.Log(sample); }
        }
    }

    /// <remarks>
    /// <para>
    /// Since #845 a session can open and close while the stream runs, so the database side is
    /// decided and enqueued under <see cref="_sessionGate"/>, which the open and the close also
    /// take. A close therefore never finalises a session while a sample admitted to it is still on
    /// its way to the writer, and <see cref="Session"/> cannot change under an admitted sample.
    /// The enqueue does not block (the writer's queue is unbounded), so the lock is short.
    /// </para>
    /// <para>
    /// The database takes whole frames only (#1037). A device frame arrives here as one call for
    /// each channel, and a stop on the UI thread can come between two of them. So a sample is held
    /// in <see cref="FrameInProgress"/> until the frame's device message (<see
    /// cref="HandleDeviceMessage"/>) ends the frame, and the frame is saved only when the session
    /// that was open at its first sample is still open at its end.
    /// </para>
    /// <para>
    /// The live plot and the other display loggers get every sample of a Stream-mode run, outside
    /// the lock and whether or not a session is open: a preview, the moment REC opens a session,
    /// and a recording all draw one continuous trace.
    /// </para>
    /// </remarks>
    public void HandleChannelUpdate(object sender, DataSample sample)
    {
        if (!Active || CurrentMode != LoggingMode.Stream || sample == null)
        {
            return;
        }

        lock (_sessionGate)
        {
            var frame = _frameInProgress.Value!;
            if (!frame.IsOpen || frame.TimestampTicks != sample.TimestampTicks)
            {
                // The first sample of a frame decides the frame's session. Samples still held are
                // of a frame that got no device message: Core stopped it part way, so it is dropped.
                frame.Samples.Clear();
                frame.IsOpen = true;
                frame.TimestampTicks = sample.TimestampTicks;
                frame.SessionEpoch = _hasActiveApplicationSession ? _sessionEpoch : null;

                // Only until the session has its first frame of this thread. After that, the
                // handler sees each frame from its first sample.
                if (frame.SessionEpoch is { } epoch && frame.LastStartedEpoch != epoch)
                {
                    if (StartedBeforeThisSample(sender, sample)) { frame.SessionEpoch = null; }
                    else { frame.LastStartedEpoch = epoch; }
                }
            }

            if (frame.SessionEpoch == _sessionEpoch)
            {
                frame.Samples.Add(sample);
            }
        }

        foreach (var logger in Loggers)
        {
            if (logger is not DatabaseLogger) { logger.Log(sample); }
        }
    }

    /// <summary>
    /// Whether the device already sent another channel's sample of the frame that
    /// <paramref name="sample"/> is in (#1455).
    /// </summary>
    /// <remarks>
    /// The phone's device streams before a recording, with nothing connected to its channels. A
    /// start in the middle of a frame then sees one of its later samples first. A channel keeps its
    /// last sample also when nothing listens, and the thread that delivers this sample wrote it, so
    /// a channel with this timestamp had its sample of the frame before. Only channels of the same
    /// device count: two devices can send the same timestamp.
    /// </remarks>
    private bool StartedBeforeThisSample(object sender, DataSample sample)
    {
        if (sender is not IChannel channel) { return false; }

        foreach (var other in SubscribedChannels)
        {
            if (AbstractChannel.IsSameDevice(channel, other)
                && !AbstractChannel.IsSameInput(channel, other)
                && other.ActiveSample?.TimestampTicks == sample.TimestampTicks)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Ends the calling thread's frame: gives its samples to the database when the session they
    /// started in is still open, and drops them when not. Call it under <see cref="_sessionGate"/>.
    /// </summary>
    private void CommitFrameInProgress()
    {
        var frame = _frameInProgress.Value!;
        if (frame.Samples.Count > 0 && _hasActiveApplicationSession && frame.SessionEpoch == _sessionEpoch)
        {
            _hasActiveApplicationSamples = true;
            _lastRecordedTicks = frame.Samples[^1].TimestampTicks;
            foreach (var sample in frame.Samples)
            {
                sample.LoggingSessionID = Session.ID;
                // A copy: the live plot has the sample too, and it draws under the name of the run.
                var stored = _sessionNames is { } names && names.TryGetValue((sample.DeviceSerialNo, sample.ChannelName), out var name)
                    ? sample.WithChannelName(name)
                    : sample;
                foreach (var logger in Loggers)
                {
                    if (logger is DatabaseLogger) { logger.Log(stored); }
                }
            }
        }

        frame.Samples.Clear();
        frame.IsOpen = false;
    }

    /// <summary>
    /// The samples of one device frame that one thread delivers, held until the frame ends (#1037).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A frame is the samples with one timestamp, the unit the export's averaging counts in
    /// (<c>CsvExportOptions.AverageWindow</c>, daqifi-core#1184). Core raises the samples of a
    /// frame one channel at a time and then <c>StreamFrameDecoded</c>, which the device sends here
    /// as its <see cref="DeviceMessage"/>, all on the device's consumer thread. So one object for
    /// each thread follows the frames of the device on that thread, and no device identity has to
    /// match between a sample and a message.
    /// </para>
    /// <para>
    /// Read and written only under <see cref="_sessionGate"/>, by the thread that owns it.
    /// </para>
    /// </remarks>
    private sealed class FrameInProgress
    {
        /// <summary>True from the first sample of a frame until the frame's device message.</summary>
        public bool IsOpen;

        /// <summary>The timestamp of the frame's samples. A sample with another one starts a new frame.</summary>
        public long TimestampTicks;

        /// <summary>
        /// The <see cref="_sessionEpoch"/> of the session that was open at the frame's first
        /// sample, or null when none was: a frame that started before Record holds nothing.
        /// </summary>
        public int? SessionEpoch;

        /// <summary>
        /// The <see cref="_sessionEpoch"/> of the last session that has a frame of this thread from
        /// the frame's first sample on (<see cref="StartedBeforeThisSample"/>).
        /// </summary>
        public int? LastStartedEpoch;

        /// <summary>The samples to save when the frame ends.</summary>
        public readonly List<DataSample> Samples = [];
    }

    public void AddLogger(ILogger logger)
    {
        Loggers.Add(logger);
    }

    public ObservableCollection<LoggingSession> LoadPersistedLoggingSessions()
    {
        using var context = _loggingContext.CreateDbContext();

        RemoveAbandonedEmptySessions(context);
        MarkAbandonedImportsFailed(context);

        // Sweep orphan SessionDeviceMetadata rows whose Sessions row is gone.
        // SQLite cascade delete only fires when PRAGMA foreign_keys=ON for the
        // active connection; if any prior delete ran without it, metadata for
        // long-gone sessions can linger and collide with future session IDs
        // (the composite PK rejects the new insert with UNIQUE constraint
        // failed on SessionDeviceMetadata). Clearing them at startup makes
        // the database self-heal on the next launch.
        try
        {
            context.Database.ExecuteSqlRaw(
                "DELETE FROM SessionDeviceMetadata WHERE LoggingSessionID NOT IN (SELECT ID FROM Sessions)");
        }
        catch (Exception ex)
        {
            AppLogger.Error(ex, "Failed to clean orphan SessionDeviceMetadata rows on startup.");
        }

        // One-time backfill: any session created before the SampleCount column
        // existed (or whose count was lost mid-run) gets counted in a single
        // GROUP BY query, then UPDATEd. Subsequent loads pay no cost.
        BackfillMissingSampleCounts(context);

        var chunked = SampleChunkStore.ReadSessionIds(context);
        var sessions = context.Sessions
            .AsNoTracking()
            .Include(session => session.DeviceMetadata)
            .Where(session => chunked.Contains(session.ID) || context.Samples.Any(sample => sample.LoggingSessionID == session.ID))
            .OrderBy(session => session.ID)
            .ToList();
        SetDurations(context, sessions);
        return new ObservableCollection<LoggingSession>(sessions);
    }

    /// <summary>
    /// Removes the session rows with no samples that a crash left behind. Downstream addition.
    /// </summary>
    /// <remarks>
    /// A recording saves its row before its first sample, so the row of a live run in another window
    /// looks the same. Removing that one lost the recording: its ID went to the next recording, and the
    /// samples of the run went into that one. An import also saves its row first. So only rows with no
    /// writer left go (<see cref="RecordingsWithNoWriter"/>); the others wait for a later start. No list
    /// shows an empty row meanwhile.
    /// </remarks>
    private void RemoveAbandonedEmptySessions(LoggingContext context)
    {
        try
        {
            // A recording of SampleChunkStore is not empty. If one comes after this read, the store refuses the delete.
            var chunked = SampleChunkStore.ReadSessionIds(context);
            var ended = RecordingsWithNoWriter(context, context.Sessions
                .Where(s => !chunked.Contains(s.ID) && !context.Samples.Any(sample => sample.LoggingSessionID == s.ID)));
            if (ended.Count == 0) { return; }

            context.Sessions
                .Where(s => ended.Contains(s.RecordingId) && !chunked.Contains(s.ID)
                            && !context.Samples.Any(sample => sample.LoggingSessionID == s.ID))
                .ExecuteDelete();
        }
        catch (Exception ex)
        {
            AppLogger.Error(ex, "Failed to remove empty sessions on startup.");
        }
    }

    /// <summary>
    /// The identities of those <paramref name="sessions"/> that nothing writes to any more: no import
    /// owns the row, this process did not create it for a recording, and no other window is open.
    /// With another window open there are none, because only that window knows if it still records.
    /// </summary>
    private List<Guid?> RecordingsWithNoWriter(LoggingContext context, IQueryable<LoggingSession> sessions)
    {
        // Read the rows first, and the identities and the windows second. A row that this process
        // creates has its identity recorded before it is saved, and a window is registered before it
        // saves one, so any row this query sees is checked.
        var ended = sessions
            .Where(s => s.Status != SessionStatus.Importing)
            .Select(s => s.RecordingId)
            .ToList()
            .Where(recording => recording is { } id && !_recordingsCreatedHere.ContainsKey(id))
            .ToList();

        return ended.Count > 0 && DatabaseMigrator.AnotherWindowCanWrite(context.Database.GetDbConnection().DataSource)
            ? []
            : ended;
    }

    /// <summary>
    /// Marks every session still recorded as <see cref="SessionStatus.Importing"/> as
    /// <see cref="SessionStatus.ImportFailed"/>. Downstream addition.
    /// </summary>
    /// <param name="context">The context the caller already opened for this load.</param>
    /// <remarks>
    /// <para>A row is left in the importing state only while an import is writing it, so one that
    /// is still importing when the app starts belongs to an import that never finished — the
    /// process was killed mid-file. <c>SdCardSessionImporter</c>'s own failure path cannot cover
    /// that case, because no catch block runs when the process dies; without this, the samples
    /// that import did land would reload as a complete session.</para>
    /// <para>Deliberately runs AFTER the empty-session purge above, not before: a second instance
    /// importing right now would otherwise have its row relabelled and then immediately deleted by
    /// that purge. As ordered, its row survives this pass untouched but for the label, which the
    /// live import overwrites when it finishes; a genuinely abandoned empty row is purged on the
    /// next launch. (Kept as a second defence behind the lease below.)
    /// </para>
    /// <para>One conditional UPDATE, not a read followed by a save of tracked entities: an import
    /// finishing in another instance between the two would otherwise have its <c>Complete</c>
    /// overwritten by a stale <c>ImportFailed</c>. As a single statement the only rows touched are
    /// the ones the database still shows as importing at that instant, and a live import writes
    /// its own status afterwards.</para>
    /// <para>Only when no import is running in any copy of the app (#510). Every import holds
    /// <see cref="ImportLease"/> while it can leave an <c>Importing</c> row, and this flags rows
    /// only while holding that lease alone. Otherwise a second instance would flag the first's live
    /// import, and its next import of earlier sessions would write into the session being copied. When
    /// an import is running, flagging waits for a later launch. There is no timer to wait out: a
    /// crashed import's handle is closed by the OS, so its rows are flagged at the next launch.
    /// </para>
    /// <para>Best-effort: a session list that loads is worth more than this bookkeeping, so a
    /// failure here is logged and swallowed rather than taking startup down with it.</para>
    /// <para>Static, because the phone runs it too: its start-up calls it from
    /// <c>App.PrepareMobileDatabase</c>, as the phone never loads the list through
    /// <see cref="LoadPersistedLoggingSessions"/>.</para>
    /// </remarks>
    internal static void MarkAbandonedImportsFailed(LoggingContext context)
    {
        try
        {
            using var lease = ImportLease.TryReclaim(context.Database.GetDbConnection().DataSource);
            if (lease is null)
            {
                AppLogger.Instance.Information("An import is running; sessions left mid-import are checked at the next launch.");
                return;
            }

            var flagged = context.Sessions
                .Where(session => session.Status == SessionStatus.Importing)
                .ExecuteUpdate(setters => setters.SetProperty(s => s.Status, SessionStatus.ImportFailed));

            if (flagged > 0)
            {
                AppLogger.Instance.Warning($"Marked {flagged} session(s) left mid-import as incomplete.");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error(ex, "Failed to flag sessions left mid-import on startup.");
        }
    }

    /// <summary>
    /// Read of the persisted sessions-with-samples list — no purge, no orphan sweep (unlike
    /// <see cref="LoadPersistedLoggingSessions"/>). Safe to call repeatedly and concurrently with
    /// a live writer, and used by the mobile Storage pane, which re-reads on every visit.
    /// </summary>
    /// <remarks>
    /// <para>An in-flight SD card import commits its <c>Sessions</c> row with zero samples before it
    /// parses any, and this variant deletes nothing, so a refresh can never destroy it. The purge in
    /// <see cref="LoadPersistedLoggingSessions"/> no longer would either — it exempts
    /// <see cref="SessionStatus.Importing"/> rows — but a read that cannot delete is still the
    /// right thing for a pane that refreshes on every visit.</para>
    /// <para>Its one write is <see cref="BackfillMissingSampleCounts"/> (#1181). A recording that
    /// ends with the process (a force-stop, a crash, or Android killing the app) never writes its
    /// count, so the phone listed it with no SAMPLES chip. The backfill counts only rows that no
    /// writer can still add to, so a count it writes is final.</para>
    /// </remarks>
    public ObservableCollection<LoggingSession> GetLoggingSessionsSnapshot()
    {
        using var context = _loggingContext.CreateDbContext();
        BackfillMissingSampleCounts(context);
        context.Database.OpenConnection();
        using var snapshot = SessionDataRepository.BeginSnapshot(context.Database.GetDbConnection());
        var chunked = SampleChunkStore.ReadSessionIds(context);
        var sessions = context.Sessions
            .AsNoTracking()
            .Include(session => session.DeviceMetadata)
            .Where(session => chunked.Contains(session.ID) || context.Samples.Any(sample => sample.LoggingSessionID == session.ID))
            .OrderBy(session => session.ID)
            .ToList();
        SetDurations(context, sessions);
        return new ObservableCollection<LoggingSession>(sessions);
    }

    /// <summary>
    /// Gives each session its <see cref="LoggingSession.Duration"/> for the DURATION chip of both
    /// session lists (#1008, #1220). The session that records now gets
    /// <see cref="LoggingSession.IsRecording"/> instead: its duration still grows.
    /// </summary>
    private void SetDurations(LoggingContext context, IReadOnlyCollection<LoggingSession> sessions)
    {
        var durations = LoadDurations(context, sessions.Select(session => session.ID).ToList());
        var recording = RecordingSessionId();
        foreach (var session in sessions)
        {
            if (recording != null && session.RecordingId == recording)
            {
                session.IsRecording = true;
            }
            else if (durations.TryGetValue(session.ID, out var duration))
            {
                session.Duration = duration;
            }
        }
    }

    /// <summary>
    /// The time from the first to the last stored sample of each session that has samples.
    /// Each MIN and MAX is one seek on IX_Samples_SessionTime (LoggingSessionID, TimestampTicks),
    /// so the cost grows with the number of sessions, not of samples. A value no DateTime can
    /// hold is left out, as the plot leaves it out (#237).
    /// </summary>
    private static Dictionary<int, TimeSpan> LoadDurations(LoggingContext context, IReadOnlyCollection<int> sessionIds)
    {
        if (sessionIds.Count == 0)
        {
            return [];
        }

        context.Database.OpenConnection();
        using var snapshot = SessionDataRepository.BeginSnapshot(context.Database.GetDbConnection());
        long lowest = DateTime.MinValue.Ticks, highest = DateTime.MaxValue.Ticks;
        var chunked = SampleChunkStore.ReadTotals(context.Database.GetDbConnection(), sessionIds.Count == 1 ? sessionIds.First() : null)
            .Where(session => sessionIds.Contains(session.Key))
            .ToDictionary(session => session.Key, session => TimeSpan.FromTicks(session.Value.LastTicks - session.Value.FirstTicks));
        var inRows = sessionIds.Where(id => !chunked.ContainsKey(id)).ToList();
        return context.Sessions
            .Where(session => inRows.Contains(session.ID))
            .Select(session => new
            {
                session.ID,
                First = context.Samples
                    .Where(s => s.LoggingSessionID == session.ID && s.TimestampTicks >= lowest && s.TimestampTicks <= highest)
                    .Min(s => (long?)s.TimestampTicks),
                Last = context.Samples
                    .Where(s => s.LoggingSessionID == session.ID && s.TimestampTicks >= lowest && s.TimestampTicks <= highest)
                    .Max(s => (long?)s.TimestampTicks),
            })
            .AsEnumerable()
            .Where(b => b.First.HasValue && b.Last.HasValue)
            .Select(b => KeyValuePair.Create(b.ID, TimeSpan.FromTicks(b.Last!.Value - b.First!.Value)))
            .Concat(chunked)
            .ToDictionary();
    }

    /// <summary>An import removed this session, because the new session has all its samples (#1209). On the UI thread.</summary>
    internal event Action<LoggingSession>? RecordingReplaced;

    /// <summary>
    /// Adds a session that an import has finished to <see cref="LoggingSessions"/>, with its
    /// duration and, when the object has none, its device metadata, as a load of the list gives
    /// them. The importer writes the metadata in a context of its own, so its object has none.
    /// Call on the UI thread. Downstream addition (#1220).
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="replaced">The incomplete imports that the import removed from the database (#1209).</param>
    public void AddImportedSession(LoggingSession session, IReadOnlyCollection<LoggingSession>? replaced = null)
    {
        foreach (var gone in replaced ?? [])
        {
            foreach (var listed in LoggingSessions.Where(s => s.RecordingId == gone.RecordingId).ToList())
            {
                LoggingSessions.Remove(listed);
            }

            RecordingReplaced?.Invoke(gone);
        }

        try
        {
            using var context = _loggingContext.CreateDbContext();
            if (session.DeviceMetadata.Count == 0)
            {
                session.DeviceMetadata = context.SessionDeviceMetadata
                    .AsNoTracking()
                    .Where(m => m.LoggingSessionID == session.ID)
                    .ToList();
            }

            SetDurations(context, [session]);
        }
        catch (Exception ex)
        {
            // The row is still worth listing without its duration.
            AppLogger.Error(ex, $"Failed to read the duration of imported session {session.ID}");
        }

        ListNewRecording(session);
    }

    /// <summary>
    /// Lists a recording that this window stored, once. An entry of another recording with its ID goes:
    /// another window deleted that recording, and the plot reads by ID, so the entry would show the
    /// samples of the new recording under the old name.
    /// </summary>
    private void ListNewRecording(LoggingSession session)
    {
        var sameId = LoggingSessions.Where(s => s.ID == session.ID).ToList();
        if (sameId.Any(s => s.RecordingId is not null && s.RecordingId == session.RecordingId))
        {
            return;
        }

        foreach (var stale in sameId)
        {
            LoggingSessions.Remove(stale);
        }

        LoggingSessions.Add(session);
    }

    /// <summary>The identity of the session open now, or null when no session is open.</summary>
    private Guid? RecordingSessionId()
    {
        lock (_sessionGate)
        {
            return _hasActiveApplicationSession ? Session?.RecordingId : null;
        }
    }

    /// <summary>
    /// Persists the user-entered <see cref="LoggingSession.Name"/> for one session.
    /// </summary>
    /// <remarks>
    /// <para>Throws rather than swallowing, unlike <see cref="DeleteLoggingSessionIfPresent"/>: the
    /// caller debounces keystrokes, so it is the one that knows whether a failure means "the user is
    /// still typing" (<see cref="OperationCanceledException"/>) or "the rename did not stick".</para>
    /// <para>"No name" is stored as <see cref="string.Empty"/>, never as <c>null</c>.
    /// <c>Sessions.Name</c> is <c>nullable: false</c> and EF writes the backing field rather than
    /// <c>LoggingSession.Name</c>'s substituting getter, so a <c>null</c> here used to throw
    /// <c>NOT NULL constraint failed: Sessions.Name</c> and leave the row holding its old name while
    /// the pane already showed the default (issue #427). The getter renders a blank stored name as
    /// <c>"Session {ID}"</c>, so an empty string reloads as the default label — which is what an
    /// emptied name box asks for — without a schema migration on databases that are already out
    /// there. A caller that still sends <c>null</c> is normalized here rather than rejected: it
    /// means the same thing.</para>
    /// </remarks>
    /// <param name="session">The session to rename. Nothing is written when its row is not in the
    /// database any more, also when another recording has its ID now.</param>
    /// <param name="name">The new name. <c>null</c> or blank stores <see cref="string.Empty"/>, which
    /// reloads as the default <c>"Session {ID}"</c> label.</param>
    /// <param name="cancellationToken">Cancelled by the caller when another keystroke supersedes this write.</param>
    public async Task PersistSessionNameAsync(
        LoggingSession session, string? name, CancellationToken cancellationToken = default)
    {
        await using var context = await _loggingContext.CreateDbContextAsync(cancellationToken);

        // The write below runs on the caller's thread, the UI thread, so it must not wait there (#1039).
        await DeletedSamplePurge.StopRewrite(context.Database.GetDbConnection().DataSource).WaitAsync(cancellationToken);
        var stored = string.IsNullOrWhiteSpace(name) ? string.Empty : name;
        await context.Sessions
            .Where(s => s.ID == session.ID && s.RecordingId != null && s.RecordingId == session.RecordingId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.Name, stored), cancellationToken);
    }

    /// <summary>Keeps why the test of a recording ended early, or null for one that ran to its end (<see cref="LoggingSession.TestEndedEarly"/>).</summary>
    // Downstream-only: no upstream counterpart.
    internal async Task PersistTestEndAsync(LoggingSession session, string? why)
    {
        // SQLite waits for other writes on the thread that calls it, and STOP must work then.
        await Task.Run(async () =>
        {
            await using var context = await _loggingContext.CreateDbContextAsync();
            await DeletedSamplePurge.StopRewrite(context.Database.GetDbConnection().DataSource);
            await context.Sessions
                .Where(s => s.ID == session.ID && s.RecordingId != null && s.RecordingId == session.RecordingId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.TestEndedEarly, why));
        });
        session.TestEndedEarly = why;
    }

    /// <summary>
    /// Persists <see cref="LoggingSession.SampleCount"/> for the given session
    /// by running a single COUNT against the Samples table. Called when a
    /// session ends so the list view can surface the count without a query. It also stores
    /// <paramref name="gaps"/> (#662).
    /// </summary>
    /// <returns>
    /// The committed count, or null when it is not confirmed: the writer still held samples after
    /// the wait (slow or failing writes), or the count itself failed. Then no count is stored, and
    /// <see cref="SaveSampleCountLaterAsync"/> tries again. When the app ends before that,
    /// <see cref="BackfillMissingSampleCounts"/> counts at the next start (not before: it does not
    /// count a recording of this process, see #1181). A recording that was deleted needs no other try.
    /// </returns>
    private (long? Count, bool CanTryAgain) PersistSessionSampleCount(
        LoggingSession session, (long Gaps, TimeSpan Time)? gaps, bool isLate = false)
    {
        try
        {
            // Wait for any buffered samples in DatabaseLogger to be flushed to
            // disk before counting. Without this, the COUNT can race the
            // background consumer and persist a permanent undercount, since
            // BackfillMissingSampleCounts only repairs null values.
            // Only for this session: the next recording can have started, and its samples come all the time.
            var dbLogger = Loggers?.OfType<DatabaseLogger>().FirstOrDefault();
            if (dbLogger?.WaitForIdle(SessionSaveWait, session.ID) == false)
            {
                // The writer did not drain within the wait (slow or failing writes). A count now would be an
                // undercount, and the backfill only repairs a null count. So the count stays null for now.
                AppLogger.Warning(
                    $"Sample count for session {session.ID} left unset: the database writer did not drain within {SessionSaveWait.TotalSeconds:0.#} s.");
                return (null, true);
            }

            long? gapCount = gaps?.Gaps;
            var missingSeconds = gaps?.Time.TotalSeconds;
            using var context = _loggingContext.CreateDbContext();
            var count = SampleChunkStore.CountSamples(context, session.ID);

            // A plain UPDATE, not SaveChanges. SaveChanges reads a row back ("RETURNING"), and then the
            // library does not wait when the commit finds the database locked: the save failed at once
            // and the count was lost. That occurs in a database that could not switch to WAL (#1315).
            // Only into the row of this recording: another writer can delete it while the save waits,
            // and its ID can go to a new recording (as in SessionDataRepository.DeleteSession).
            var updated = session.RecordingId is { } recording
                ? context.Sessions
                    .Where(s => s.ID == session.ID && s.RecordingId == recording)
                    .ExecuteUpdate(setters => setters
                        .SetProperty(s => s.SampleCount, (long?)count)
                        .SetProperty(s => s.GapCount, gapCount)
                        .SetProperty(s => s.MissingSeconds, missingSeconds))
                : 0;
            if (updated != 1)
            {
                AppLogger.Warning($"Sample count for session {session.ID} not saved: its row is not in the database any more.");
                return (null, false);
            }

            // The desktop list shows the row from the stop on, so it reads the duration here (#1220).
            TimeSpan? duration = LoadDurations(context, [session.ID]).TryGetValue(session.ID, out var d) ? d : null;

            // Surface the finalized count so a session end is observable out-of-process
            // (the UI-test harness reads this line to learn the persisted sample count it
            // then cross-checks against an exported CSV). All buffered samples are already
            // flushed (WaitForIdle above), so this is the authoritative per-session total.
            AppLogger.Information($"Persisted sample count {count} for session {session.ID}");

            // Test-mode-only companion oracle for the CSV export harness: the number of
            // DISTINCT (timestamp, device, serial, channel) positions. The device occasionally
            // re-emits a frame with a duplicated timestamp tick mid-session, and the CSV
            // exporters intentionally collapse same-position duplicates into one cell
            // (last value wins) — so the raw sample count overstates the exported cell count
            // whenever a session contains such a frame. This DISTINCT can cost ~a second on
            // million-sample sessions, so it never runs in production.
            if (Daqifi.Desktop.Common.AppDataPaths.IsTestMode)
            {
                context.Database.OpenConnection();
                using var chunked = ChunkedSession.TryOpen(context.Database.GetDbConnection(), session.ID);
                var distinctPositions = chunked?.CountPositions() ?? context.Samples
                    .Where(s => s.LoggingSessionID == session.ID)
                    .Select(s => new { s.TimestampTicks, s.DeviceName, s.DeviceSerialNo, s.ChannelName })
                    .Distinct()
                    .LongCount();
                AppLogger.Information(
                    $"Persisted distinct sample positions {distinctPositions} for session {session.ID}");
            }

            // Marshal the in-memory mutation onto the UI thread so the
            // PropertyChanged notification fires on the dispatcher and
            // bindings update safely.
            UiThread.Invoke(() =>
            {
                session.SampleCount = count;
                session.Duration = duration;
                session.GapCount = gapCount;
                session.MissingSeconds = missingSeconds;
            });

            return (count, false);
        }
        catch (Exception ex)
        {
            // One report is enough: a full storage fails each later try too.
            if (!isLate) { AppLogger.Error(ex, $"Failed to persist sample count for session {session.ID}"); }
            return (null, true);
        }
    }

    /// <summary>
    /// Saves the count of a recording that could not get one at its stop, for example because the storage was
    /// full (#1676). It waits until the writer has stored the last sample. Before, the recording stayed
    /// without a count until the next start of the app, and its gaps were never stored.
    /// </summary>
    /// <remarks>
    /// Each try holds a claim on the store, so DELETE ALL can't replace the database file under it. Nothing is held
    /// between the tries.
    /// </remarks>
    private async Task SaveSampleCountLaterAsync(LoggingSession session, (long Gaps, TimeSpan Time)? gaps)
    {
        for (var attempt = 0; attempt < LATE_SAVE_ATTEMPTS; attempt++)
        {
            await Task.Delay(LateSaveInterval).ConfigureAwait(false);
            if (Loggers.OfType<DatabaseLogger>().Any(logger => logger.HasUnsavedSamplesOf(session.ID))) { continue; }

            using var claim = SessionStore?.TryBeginLateSave();
            if (claim is null) { continue; }

            // DELETE ALL then says that a recording is being saved, and not that an import runs.
            Interlocked.Increment(ref _sessionsBeingSaved);
            try
            {
                if (!PersistSessionSampleCount(session, gaps, isLate: true).CanTryAgain) { return; }
            }
            finally
            {
                Interlocked.Decrement(ref _sessionsBeingSaved);
            }
        }
    }

    /// <summary>
    /// Lazily backfills <see cref="LoggingSession.SampleCount"/> for any
    /// session whose count is null, with one UPDATE that counts each session's
    /// samples. Runs at most once per session over the lifetime of the database.
    /// </summary>
    /// <remarks>
    /// A session counted here must have no writer left: a count taken while samples still arrive
    /// is too low, and nothing repairs a low count. So three kinds of row wait (#1181). A row that this
    /// process created for a recording gets its count from this process when the recording stops.
    /// A row that an import writes (<see cref="SessionStatus.Importing"/>) gets its count when the
    /// import ends. While another window is open, every row waits for a later start, because that
    /// window can record into it. What is left (<see cref="RecordingsWithNoWriter"/>) is a row whose
    /// writer has ended, for example a recording that a force-stop or a crash cut.
    /// </remarks>
    private void BackfillMissingSampleCounts(LoggingContext context)
    {
        try
        {
            // An older build counts only the marker of a recording of SampleChunkStore, so it can have saved a count of 1.
            var chunked = SampleChunkStore.ReadSessionIds(context);
            var ended = RecordingsWithNoWriter(
                context, context.Sessions.Where(s => s.SampleCount == null || (s.SampleCount <= 1 && chunked.Contains(s.ID))));
            if (ended.Count == 0) { return; }

            foreach (var (id, totals) in SampleChunkStore.ReadTotals(context.Database.GetDbConnection()))
            {
                context.Sessions
                    .Where(s => s.ID == id && ended.Contains(s.RecordingId) && (s.SampleCount == null || s.SampleCount <= 1)
                                && s.Status != SessionStatus.Importing)
                    .ExecuteUpdate(setters => setters.SetProperty(s => s.SampleCount, (long?)totals.Rows));
            }

            // One UPDATE that counts and writes together, and only while the row still has no count
            // and no import owns it. A count that another writer saved after the read above stays.
            context.Sessions
                .Where(s => ended.Contains(s.RecordingId)
                            && s.SampleCount == null
                            && s.Status != SessionStatus.Importing)
                .ExecuteUpdate(setters => setters.SetProperty(
                    s => s.SampleCount,
                    s => context.Samples.LongCount(sample => sample.LoggingSessionID == s.ID)));
        }
        catch (Exception ex)
        {
            AppLogger.Error(ex, "Failed to backfill SampleCount for legacy sessions");
        }
    }

    /// <summary>
    /// Reloads persisted logging sessions from storage and repopulates the current collection in place.
    /// </summary>
    public void ReloadPersistedLoggingSessions()
    {
        var persistedSessions = LoadPersistedLoggingSessions();
        LoggingSessions.Clear();

        foreach (var session in persistedSessions)
        {
            LoggingSessions.Add(session);
        }
    }

    /// <summary>
    /// Brings <see cref="LoggingSessions"/> up to date with sessions another writer changed in the
    /// database (the import of earlier sessions, #353): drops the ones it deleted, then adds or
    /// replaces the ones it wrote. Only those IDs are touched. A full reload would replace the live
    /// session object while logging, and could list the live session before it has finished.
    /// Downstream addition.
    /// </summary>
    public void ApplyPersistedSessionChanges(IReadOnlyCollection<int> removedIds, IReadOnlyCollection<int> writtenIds)
    {
        foreach (var stale in LoggingSessions.Where(s => removedIds.Contains(s.ID) || writtenIds.Contains(s.ID)).ToList())
        {
            LoggingSessions.Remove(stale);
        }

        if (writtenIds.Count == 0)
        {
            return;
        }

        // The session open now is listed when it stops, not before.
        var recording = RecordingSessionId();
        using var context = _loggingContext.CreateDbContext();
        var written = context.Sessions
            .AsNoTracking()
            .Include(session => session.DeviceMetadata)
            .Where(session => writtenIds.Contains(session.ID) && session.RecordingId != recording)
            .OrderBy(session => session.ID)
            .ToList();
        SetDurations(context, written);

        foreach (var session in written)
        {
            var index = 0;
            while (index < LoggingSessions.Count && LoggingSessions[index].ID < session.ID)
            {
                index++;
            }

            LoggingSessions.Insert(index, session);
        }
    }

    /// <summary>
    /// Deletes the row of a session that got no samples, if the row is still in the database.
    /// </summary>
    /// <remarks>
    /// The row must still be this recording, as in <see cref="SessionDataRepository.DeleteSession"/>.
    /// A second window removes an empty row when it starts, and its next recording gets the ID. A
    /// delete by ID alone removed that recording.
    /// </remarks>
    private void DeleteLoggingSessionIfPresent(LoggingSession session)
    {
        RecordingMarker.Release(session.RecordingId);
        var listed = LoggingSessions.FirstOrDefault(s => s.RecordingId == session.RecordingId);
        if (listed != null)
        {
            LoggingSessions.Remove(listed);
        }

        try
        {
            using var context = _loggingContext.CreateDbContext();
            using var transaction = context.Database.BeginTransaction();

            // Before the session row, which is kept while the recording has chunks. Without the commit, they stay.
            SampleChunkStore.Delete(context.Database.GetDbConnection(), session.ID);

            // The check and the delete are one statement. SQL never finds a missing identity equal.
            if (context.Database.ExecuteSql(
                    $"DELETE FROM Sessions WHERE ID = {session.ID} AND RecordingId = {session.RecordingId}") == 0)
            {
                AppLogger.Information($"Empty session {session.ID} was not deleted: its row is not in the database any more.");
                return;
            }

            // The foreign keys delete these too, but only on a connection that has them on.
            context.Database.ExecuteSql($"DELETE FROM SessionDeviceMetadata WHERE LoggingSessionID = {session.ID}");
            context.Database.ExecuteSql($"DELETE FROM Samples WHERE LoggingSessionID = {session.ID}");
            transaction.Commit();
        }
        catch (Exception ex)
        {
            AppLogger.Error(ex, $"Failed to delete logging session {session.ID}");
        }
    }

    private void ClearChannelList()
    {
        lock (_subscribedChannelsSync)
        {
            foreach (var channel in _subscribedChannels)
            {
                channel.OnChannelUpdated -= HandleChannelUpdate;
            }

            // Copy-on-write -- see SubscribedChannels' remarks. Clear() would empty the very list a
            // reader on the transport thread may be enumerating; the empty array is immutable.
            Volatile.Write(ref _subscribedChannels, Array.Empty<IChannel>());
        }

        // Raised outside the lock so a binding handler can never re-enter under it.
        OnPropertyChanged(nameof(SubscribedChannels));
    }
}

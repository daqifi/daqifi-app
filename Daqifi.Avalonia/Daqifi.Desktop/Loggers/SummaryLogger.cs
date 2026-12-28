using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CoreAcquisitionStatistics = Daqifi.Core.Device.AcquisitionStatistics;
using CoreChannelStatistics = Daqifi.Core.Device.ChannelAcquisitionStatistics;
using CoreStatisticsSnapshot = Daqifi.Core.Device.AcquisitionStatisticsSnapshot;

namespace Daqifi.Desktop.Logger;

/// <summary>
/// Provides summary data for incoming samples — the Log Summary flyout's view-model.
/// </summary>
/// <remarks>
/// <para>
/// The statistics themselves are <b>not computed here</b>. Every count, rate, interval, latency
/// and value extreme comes from Core's <see cref="CoreAcquisitionStatistics"/> (daqifi-core#518,
/// released in 1.6.0), which was itself ported out of upstream daqifi-desktop's copy of this
/// class so that every Core consumer gets the measurement rather than just one app. This type
/// feeds it and hands the flyout its snapshot, bound as Core's own records; that is the whole job.
/// </para>
/// <para>
/// <b>What adopting Core's aggregator changed for the user.</b> The per-channel sample rate this
/// class used to report was derived from the sample <em>timestamps</em>, which are reconstructed
/// from the device's own clock — so it reported the rate the device believed it was streaming at
/// and could not, even in principle, reveal that samples were going missing. Core measures both:
/// <see cref="CoreChannelStatistics.MeasuredSampleRateHz"/> against the host clock (what actually
/// arrived) and <see cref="CoreChannelStatistics.DeviceClockSampleRateHz"/> against the device
/// clock (what the device claims). The two agreeing but below the requested rate means samples
/// were lost; the two disagreeing means the clocks have parted company.
/// </para>
/// <para>
/// <b>Samples are handed over rather than observed.</b> Core can attach itself to a device and
/// watch its channels directly, but the value extremes have to describe what the user configured
/// this app to show: <see cref="AbstractChannel.ActiveSample"/> applies the channel's scale
/// expression before the sample reaches the logging pipeline, and a device-attached aggregator
/// would see the pre-expression volts instead. Feeding it from <see cref="Log(DataSample)"/> —
/// the hand-fed mode Core documents — keeps the reported minimum, mean and maximum in whatever
/// unit the channel is configured to report, which is what this panel has always shown.
/// </para>
/// <para>
/// <b>One aggregator per device.</b> Core keys its per-channel accumulators by channel type and
/// number, so a single shared aggregator would fold two devices' channel 0 into one row. Each
/// device therefore gets its own <see cref="CoreAcquisitionStatistics"/> and its own set of
/// figures, which also means nothing here has to merge statistics across devices — every number
/// on screen comes straight out of one device's snapshot. Device status codes are the one figure
/// Core does not carry, since they are a property of the device message rather than of any
/// sample; they are accumulated here, per device. So are the live path's loss counters — the
/// stream gaps and the refused non-finite readings — which the device counts and reports on its
/// messages (#334).
/// </para>
/// </remarks>
public partial class SummaryLogger : ObservableObject, ILogger
{
    #region Constants
    /// <summary>
    /// How many device messages arrive between refreshes of the flyout by default. Purely a
    /// display cadence: the measurement window itself runs until <see cref="Reset"/>.
    /// </summary>
    private const int DEFAULT_REFRESH_INTERVAL_MESSAGES = 1000;

    /// <summary>
    /// The longest time between refreshes while messages arrive (#1182). At the default 1000
    /// messages, a 100 Hz stream refreshed every 10 s and a 10 Hz stream every 100 s.
    /// </summary>
    internal static readonly TimeSpan MaximumRefreshInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long a device must stream before its rates and latencies show (#1182). One frame gives
    /// no interval, so its rate is 0, and its one latency is the minimum, the mean and the maximum.
    /// </summary>
    internal static readonly TimeSpan MeasuringTime = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How early a message can come and still count as one <see cref="MaximumRefreshInterval"/> or
    /// one <see cref="MeasuringTime"/> later. At 1 Hz the messages came a few ms less than 1 s
    /// apart, so a strict test skipped every second one: the figures refreshed every 2 s, and the
    /// first one came after 2.4 s (#1182, measured on a Nyquist).
    /// </summary>
    internal static readonly TimeSpan TimingTolerance = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// The format of a rate or a latency: three decimals, as "Gap interval (s)". The raw double
    /// showed as "400.38524558175664".
    /// </summary>
    internal const string FigureFormat = "F3";

    /// <summary>What a figure shows while its device is still measuring.</summary>
    internal const string MeasuringText = "Measuring…";

    /// <summary>What a latency cell shows while its device is still measuring.</summary>
    internal const string NoFigureText = "—";

    /// <summary>
    /// What a latency cell shows for a latency below zero (#1182). A sample cannot arrive before it
    /// was taken: below zero means that the device clock is ahead of the host clock.
    /// </summary>
    internal const string BelowZeroLatencyText = "< 0";
    #endregion

    #region Nested Types
    /// <summary>
    /// One device's section of the flyout, projected from that device's own Core snapshot.
    /// </summary>
    /// <remarks>
    /// Everything here reads off a single <see cref="CoreStatisticsSnapshot"/>, so no figure is
    /// combined across devices — a merged total would be this class computing statistics again,
    /// which is exactly what adopting Core's aggregator removed.
    /// </remarks>
    public sealed class DeviceSummary
    {
        internal DeviceSummary(
            string name,
            string serialNumber,
            CoreStatisticsSnapshot snapshot,
            string statuses,
            LiveLosses losses = default,
            bool isMeasuring = false)
        {
            Name = name;
            IsMeasuring = isMeasuring;
            SerialNumber = serialNumber;
            Snapshot = snapshot;
            StatusList = statuses;
            StreamGapCount = losses.StreamGaps;
            StreamGapTime = TimeSpan.FromTicks(losses.StreamGapTicks);
            RefusedReadingCount = losses.RefusedReadings;
        }

        /// <summary>The device's display name.</summary>
        public string Name { get; }

        /// <summary>The device's serial number — what distinguishes two boards of the same model.</summary>
        public string SerialNumber { get; }

        /// <summary>Name and serial together, for the section header.</summary>
        public string Title => string.IsNullOrWhiteSpace(SerialNumber)
            ? Name
            : $"{Name}  (S/N {DeviceSerials.ToDisplay(SerialNumber)})";

        // An elapsed-milliseconds row was dropped along with its column: it is Samples divided by
        // Total Samples/s, both of which are shown, and Updated already conveys recency.

        /// <summary>
        /// This device's reading, straight from Core. The flyout binds its figures directly —
        /// <see cref="CoreStatisticsSnapshot.LastReceivedAt"/>, the latencies, and one
        /// <see cref="CoreChannelStatistics"/> row per channel in the device's own channel order —
        /// rather than through a copy of each one here.
        /// </summary>
        public CoreStatisticsSnapshot Snapshot { get; }

        /// <summary>
        /// The combined rate samples arrived from this device at, in Hz, measured against the host
        /// clock — every one of its channels together. The per-channel rates are in the rows below.
        /// </summary>
        /// <remarks>
        /// Core's <see cref="CoreStatisticsSnapshot.MeasuredSampleRateHz"/> (daqifi-core#1109): the
        /// sum of the per-channel rates, not a rate derived from the combined sample count.
        /// Deriving it was wrong: <c>(TotalSampleCount - 1) / Duration</c> assumes one evenly
        /// spaced sequence, but a frame delivers one sample on every channel at the same instant,
        /// so <c>C</c> channels over <c>F</c> frames give <c>C x F</c> samples spanning only
        /// <c>F - 1</c> intervals — about +94% for sixteen channels over two frames, which is
        /// exactly the short window a small refresh interval produces. Up to Core 2.0 the app
        /// added up the per-channel rates itself.
        /// </remarks>
        public double SampleRate => Snapshot.MeasuredSampleRateHz;

        /// <summary>
        /// True until this device has streamed for <see cref="MeasuringTime"/> (#1182). Until then
        /// the rates and latencies are not figures yet: the first frame alone read "0" samples/s and
        /// a latency below zero.
        /// </summary>
        public bool IsMeasuring { get; }

        /// <summary>The Total Samples/s cell: <see cref="SampleRate"/>, or "Measuring…".</summary>
        public string SampleRateText => IsMeasuring
            ? MeasuringText
            : SampleRate.ToString(FigureFormat, CultureInfo.CurrentCulture);

        /// <summary>The Min latency cell, in ms. See <see cref="FormatLatency"/>.</summary>
        public string MinimumLatencyText => FormatLatency(Snapshot.MinimumLatency, IsMeasuring);

        /// <summary>The Avg latency cell, in ms. See <see cref="FormatLatency"/>.</summary>
        public string MeanLatencyText => FormatLatency(Snapshot.MeanLatency, IsMeasuring);

        /// <summary>The Max latency cell, in ms. See <see cref="FormatLatency"/>.</summary>
        public string MaximumLatencyText => FormatLatency(Snapshot.MaximumLatency, IsMeasuring);

        /// <summary>
        /// The distinct status codes this device reported in the current window, or "-" if none.
        /// </summary>
        public string StatusList { get; }

        /// <summary>
        /// How many gaps Core found in this device's stream in the current window: times the device
        /// sent no frames, so those samples are in neither the live graph nor the session (#334).
        /// </summary>
        public long StreamGapCount { get; }

        /// <summary>
        /// The time between the frames on each side of those gaps, added together. Core measures the
        /// whole interval between the two received frames, so each gap adds one normal sample period
        /// more than the samples that are missing (at 100 Hz, a gap with 2 missing samples reads 0.030 s).
        /// </summary>
        public TimeSpan StreamGapTime { get; }

        /// <summary>
        /// How many analog readings this device sent in the current window that were not finite
        /// (NaN or infinity), and so were refused before the graph, the session and the figures
        /// above (#295, #334).
        /// </summary>
        public long RefusedReadingCount { get; }
    }

    /// <summary>
    /// The live path's loss counters for one device, summed over the window's device messages
    /// (#334). Core's <c>LiveCsvRecordingResult</c> counts what a direct live-to-CSV recording lost;
    /// this is the same idea for the app's live path. Of Core's four counters, the out-of-order count
    /// is already a channel row (Core's <see cref="CoreChannelStatistics.OutOfOrderSampleCount"/>), and
    /// none is "unmapped": a session records every channel enabled during it, so no sample arrives
    /// for a channel it has no place for.
    /// </summary>
    internal readonly record struct LiveLosses(long StreamGaps, long StreamGapTicks, long RefusedReadings)
    {
        internal LiveLosses Add(DeviceMessage message) => new(
            StreamGaps + message.StreamGaps,
            StreamGapTicks + message.StreamGapTicks,
            RefusedReadings + message.RefusedReadings);
    }

    /// <summary>
    /// What is accumulated for one device: Core's aggregator and the status codes Core does not
    /// carry.
    /// </summary>
    private sealed class DeviceState
    {
        internal readonly CoreAcquisitionStatistics Statistics = new();

        internal readonly HashSet<int> Statuses = [];

        /// <summary>The loss counters of the device messages in the window (#334).</summary>
        internal LiveLosses Losses;

        /// <summary>
        /// The serial number, once a sample or a device message has carried a real one. It is the
        /// key too — see <see cref="IdentityOf"/>.
        /// </summary>
        internal string SerialNumber = string.Empty;

        /// <summary>The device's name for the section header: the latest one it reported.</summary>
        internal string DisplayName = string.Empty;

        /// <summary>The device's label from its latest message (#816). The header shows it in place of <see cref="DisplayName"/>.</summary>
        internal string? Label;

        /// <summary>
        /// The clock timestamps of the first and the latest device message in the window. The
        /// device is measuring until they are <see cref="MeasuringTime"/> apart (#1182).
        /// </summary>
        internal long? FirstMessageAt;
        internal long LastMessageAt;
    }
    #endregion

    #region Private Data
    /// <summary>
    /// Serializes this logger's window lifecycle: the per-device state, the refresh counter and
    /// the published reading, and — so that they are ordered against a reset rather than racing it
    /// — the <see cref="Enabled"/> test that admits a sample, Core's <c>Record</c>, Core's
    /// <c>Reset</c>, and taking a reading.
    /// </summary>
    /// <remarks>
    /// Core's aggregators have their own locks; this one sits outside them and is always taken
    /// first, so the two nest in one direction only. No change notification is ever raised while
    /// it is held.
    /// </remarks>
    private readonly object _gate = new();

    /// <summary>
    /// One entry per device that has reported, keyed by <see cref="IdentityOf"/>. Core's aggregator is used
    /// in its hand-fed mode: it subscribes to nothing and records only what
    /// <see cref="Log(DataSample)"/> passes it.
    /// </summary>
    private readonly Dictionary<string, DeviceState> _devices = new(StringComparer.Ordinal);

    /// <summary>
    /// The most recently published reading. Replaced wholesale on the message thread and read on
    /// the UI thread, so the bound view sees one internally consistent set of figures rather than
    /// values taken at different instants.
    /// </summary>
    private volatile IReadOnlyList<DeviceSummary> _summaries = [];

    /// <summary>
    /// Device messages seen since the last publish. Counts messages, not samples, matching what
    /// <see cref="SampleSize"/> has always meant.
    /// </summary>
    private int _messagesSinceRefresh;

    /// <summary>The clock timestamp of the last publish from a device message (#1182).</summary>
    private long _lastRefreshAt;

    /// <summary>
    /// The one-shot timer that publishes the messages that came after the last refresh, or null
    /// when there are none. See <see cref="PublishAfterLastMessage"/>.
    /// </summary>
    private ITimer? _lastMessageTimer;

    [ObservableProperty]
    private int _sampleSize = DEFAULT_REFRESH_INTERVAL_MESSAGES;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyStateTitle))]
    [NotifyPropertyChangedFor(nameof(EmptyStateBody))]
    private bool _enabled;
    #endregion

    #region Properties
    /// <summary>
    /// The clock that times the refresh and the measuring time. A test replaces it.
    /// </summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>
    /// One section per reporting device, each carrying its own totals and channel rows.
    /// </summary>
    public IEnumerable<DeviceSummary> Devices => _summaries;

    /// <summary>
    /// True once at least one device has reported into the current window. Drives the flyout's
    /// device-list / empty-state swap, the same way <c>HasNotifications</c> drives the
    /// notifications flyout's.
    /// </summary>
    /// <remarks>
    /// It has to be a property with its own notification rather than something the view derives.
    /// <see cref="Devices"/> is an <see cref="IEnumerable{T}"/> over a list that is replaced
    /// wholesale on every publish, not an observable collection, so a binding has nothing to watch
    /// for the transition back to empty — which is exactly the transition that matters, because
    /// <see cref="Reset"/> clears the window and the empty state has to come back with it.
    /// Raising it from <see cref="NotifyResultsChanged"/> covers every mutation by construction:
    /// <c>_summaries</c> is assigned in one place, <see cref="PublishSnapshot"/>, which calls that
    /// method immediately afterwards.
    /// </remarks>
    public bool HasDevices => _summaries.Count > 0;

    /// <summary>
    /// The heading of the flyout's empty state: why no device section shows.
    /// </summary>
    /// <remarks>
    /// Stopped is the default, and while it is stopped this logger admits no sample, so no device
    /// can report however much data arrives. "No devices reporting" told a user whose board was
    /// streaming to wait for it to stream (#1154); the stopped text points at the switch instead.
    /// </remarks>
    public string EmptyStateTitle => Enabled ? "NO DEVICES REPORTING" : "SUMMARY STOPPED";

    /// <summary>The body of the flyout's empty state: what the user does next.</summary>
    public string EmptyStateBody => Enabled
        ? "Sample counts, rates and latencies appear here once a connected device starts streaming."
        : "Turn on Status above to count samples, rates and latencies.";
    #endregion

    #region ILogger
    /// <summary>
    /// Records one sample into its device's aggregator.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Samples without a Core channel — an SD card import, or a row rehydrated from the database —
    /// are skipped: this panel describes a live acquisition, and Core keys its per-channel
    /// accumulators by channel type and number, which only a live channel can supply.
    /// </para>
    /// <para>
    /// The <see cref="Enabled"/> test and the record are one atomic step under <see cref="_gate"/>,
    /// which <see cref="StartNewWindow"/> also holds while it clears the window. Tested outside it,
    /// a sample admitted moments before a <see cref="Reset"/> could record <em>after</em> the
    /// window was cleared and leave the supposedly empty, no-longer-recording panel showing a
    /// straggler from the discarded acquisition indefinitely. Ordering the two makes the outcome
    /// the same either way: record first and the reset clears it, or arrive after and find
    /// <see cref="Enabled"/> already false.
    /// </para>
    /// </remarks>
    public void Log(DataSample dataSample)
    {
        if (dataSample?.CoreChannel is not { } coreChannel)
        {
            return;
        }

        lock (_gate)
        {
            if (!Enabled)
            {
                return;
            }

            var state = GetDeviceState(dataSample.DeviceName, dataSample.DeviceSerialNo);
            state.Statistics.Record(coreChannel, dataSample);
        }
    }

    /// <summary>
    /// Consumes a device message: records its status code against its device and, every
    /// <see cref="SampleSize"/> messages or <see cref="MaximumRefreshInterval"/>, whichever comes
    /// first, republishes the reading the flyout is bound to.
    /// </summary>
    public void Log(DeviceMessage dataSample)
    {
        if (dataSample == null)
        {
            return;
        }

        lock (_gate)
        {
            if (!Enabled)
            {
                return;
            }

            var state = GetDeviceState(dataSample.DeviceName, dataSample.DeviceSerialNo);
            state.Statuses.Add(dataSample.DeviceStatus);
            state.Losses = state.Losses.Add(dataSample);

            var now = Clock.GetTimestamp();
            state.FirstMessageAt ??= now;
            state.LastMessageAt = now;
            state.Label = dataSample.DeviceLabel;

            // SampleSize is live-editable from the flyout and can drop below the count already
            // accumulated, so this compares with >= rather than == — an equality test would sail
            // past the new threshold and stop refreshing until the counter wrapped all the way
            // round through the old one.
            //
            // The first message of a window publishes at once (#1154). Otherwise the empty state
            // says no device reports while one streams: at the default 1000 messages that is ten
            // seconds at 100 Hz, and over sixteen minutes at 1 Hz. The device message ends its
            // frame, so the frame's samples are already recorded and the first section has figures.
            //
            // A refresh also comes at least once a second (#1182). Otherwise a slow stream kept the
            // first reading, which says "Measuring…", for minutes: 100 s at 10 Hz.
            if (++_messagesSinceRefresh < Math.Max(1, SampleSize)
                && _summaries.Count > 0
                && !HasElapsed(Clock.GetElapsedTime(_lastRefreshAt, now), MaximumRefreshInterval))
            {
                // The stream can stop before the next refresh, and then no message publishes these.
                _lastMessageTimer ??= Clock.CreateTimer(
                    _ => PublishAfterLastMessage(), null, MaximumRefreshInterval, Timeout.InfiniteTimeSpan);
                return;
            }

            CountFromRefresh();
            _lastRefreshAt = now;
        }

        PublishSnapshot();
    }
    #endregion

    #region Commands
    [RelayCommand]
    private void ToggleEnabled()
    {
        if (Enabled)
        {
            Stop();
        }
        else
        {
            Start();
        }
    }

    /// <summary>
    /// Stops recording, restores the default refresh interval, and discards the current window.
    /// </summary>
    [RelayCommand]
    private void Reset()
    {
        Enabled = false;
        SampleSize = DEFAULT_REFRESH_INTERVAL_MESSAGES;
        StartNewWindow();
        PublishSnapshot();
    }
    #endregion

    #region Private Methods
    /// <summary>
    /// The accumulators for one device, created on first sight. Must be called under
    /// <see cref="_gate"/>.
    /// </summary>
    /// <remarks>
    /// Keyed by <see cref="IdentityOf"/>, so two devices with the same name but different serials
    /// get a section each (#955). Discovered serial and WiFi boards can share a name, and keyed by
    /// name their counts were added together under one serial.
    /// </remarks>
    private DeviceState GetDeviceState(string name, string serialNumber)
    {
        var key = IdentityOf(name, serialNumber);
        if (!_devices.TryGetValue(key, out var state))
        {
            state = new DeviceState();
            _devices[key] = state;
        }

        if (IsRealSerial(serialNumber))
        {
            state.SerialNumber = serialNumber;
        }

        if (!string.IsNullOrWhiteSpace(name))
        {
            state.DisplayName = name;
        }

        return state;
    }

    /// <summary>
    /// Which device a sample or a device message came from: its serial number when that is a real
    /// one, otherwise its name.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Serial number was tried as the key once before and split one board into two sections: the
    /// samples carried the device's serial (copied onto each channel), but the device messages
    /// carried the streaming frame's <c>DeviceSn</c>, which frames leave out, so it read
    /// <c>"0"</c>. The device messages now carry the device's own serial as well
    /// (<c>AbstractStreamingDevice.OnCoreStreamFrameDecoded</c>), so the two inputs agree.
    /// </para>
    /// <para>
    /// The name is the fallback for a device whose serial is not known yet: blank, or the
    /// <c>"0"</c> an absent <c>DeviceSn</c> decodes to.
    /// </para>
    /// </remarks>
    internal static string IdentityOf(string name, string serialNumber) =>
        IsRealSerial(serialNumber)
            ? "serial:" + serialNumber
            : "name:" + (string.IsNullOrWhiteSpace(name) ? string.Empty : name);

    /// <summary>
    /// False for blank and for <c>"0"</c>, which is what a streaming frame's absent <c>DeviceSn</c>
    /// decodes to.
    /// </summary>
    private static bool IsRealSerial(string serialNumber) =>
        !string.IsNullOrWhiteSpace(serialNumber) && serialNumber != "0";

    /// <summary>
    /// Takes a fresh reading of every device and tells the bindings to re-read it.
    /// </summary>
    /// <remarks>
    /// Reading and publishing are one step under <see cref="_gate"/> so that publishes from the
    /// device thread and from <see cref="Reset"/> cannot interleave. Split, a device-thread
    /// publish could be preempted between taking its reading and storing it, let Reset store the
    /// empty one, and then overwrite it — leaving the panel showing the discarded window for good,
    /// since Reset has also stopped recording. Whichever publish takes the lock last now wins, and
    /// after a reset every reading is of the cleared window regardless of order.
    /// <para>
    /// The change notification is deliberately raised OUTSIDE the lock: it runs binding handlers,
    /// and those must never re-enter this logger while it is held.
    /// </para>
    /// </remarks>
    private void PublishSnapshot()
    {
        lock (_gate)
        {
            var summaries = new List<DeviceSummary>(_devices.Count);
            foreach (var state in _devices.Values)
            {
                summaries.Add(new DeviceSummary(
                    !string.IsNullOrWhiteSpace(state.Label) ? state.Label
                        : string.IsNullOrWhiteSpace(state.DisplayName) ? "Device" : state.DisplayName,
                    state.SerialNumber,
                    state.Statistics.Snapshot(),
                    FormatStatuses(state.Statuses),
                    state.Losses,
                    StillMeasuring(state)));
            }

            // Stable order so the sections do not shuffle between refreshes. Two devices can share
            // a name (#955), so the serial breaks the tie.
            summaries.Sort(static (left, right) =>
            {
                var byName = string.CompareOrdinal(left.Name, right.Name);
                return byName != 0 ? byName : string.CompareOrdinal(left.SerialNumber, right.SerialNumber);
            });

            _summaries = summaries;
        }

        NotifyResultsChanged();
    }

    /// <summary>
    /// Publishes the messages that no refresh showed, because the stream stopped or paused before
    /// the next one. Without it the panel missed up to the last second of a run.
    /// </summary>
    private void PublishAfterLastMessage()
    {
        lock (_gate)
        {
            // Zero: a refresh or a new window came while this callback waited for the lock.
            if (!Enabled || _messagesSinceRefresh == 0)
            {
                return;
            }

            CountFromRefresh();
            _lastRefreshAt = Clock.GetTimestamp();
        }

        PublishSnapshot();
    }

    /// <summary>
    /// Starts the count to the next refresh again. Must be called under <see cref="_gate"/>.
    /// </summary>
    private void CountFromRefresh()
    {
        _messagesSinceRefresh = 0;
        _lastMessageTimer?.Dispose();
        _lastMessageTimer = null;
    }

    /// <summary>
    /// Renders the status codes seen for one device, or "-" when none have been.
    /// Internal rather than private so the rendering can be pinned by a test, the same seam
    /// <c>SdCardImportReport.BuildImportAllSummary</c> and <c>DiskSpaceMonitor.ClassifyLevel</c>
    /// already use.
    /// </summary>
    internal static string FormatStatuses(HashSet<int> statuses)
    {
        return statuses.Count == 0
            ? "-"
            : string.Join(", ", statuses.Select(status => status.ToString(CultureInfo.CurrentCulture)));
    }

    /// <summary>
    /// A latency cell, in ms (#1182): "—" while the device is measuring, and "&lt; 0" for a
    /// latency below zero.
    /// </summary>
    /// <remarks>
    /// Core measures latency as host arrival time minus the device timestamp, and allows a value
    /// below zero when the device clock is ahead of the host clock. A negative number of
    /// milliseconds looked like a defect in the measurement, so the cell says what it means.
    /// </remarks>
    internal static string FormatLatency(TimeSpan latency, bool isMeasuring)
    {
        if (isMeasuring)
        {
            return NoFigureText;
        }

        return latency < TimeSpan.Zero
            ? BelowZeroLatencyText
            : latency.TotalMilliseconds.ToString(FigureFormat, CultureInfo.CurrentCulture);
    }

    /// <summary>
    /// True until the device's first and latest device messages are <see cref="MeasuringTime"/>
    /// apart. Must be called under <see cref="_gate"/>.
    /// </summary>
    private bool StillMeasuring(DeviceState state) =>
        state.FirstMessageAt is not { } first
        || !HasElapsed(Clock.GetElapsedTime(first, state.LastMessageAt), MeasuringTime);

    /// <summary>True when <paramref name="elapsed"/> is <paramref name="period"/>, less <see cref="TimingTolerance"/>, or more.</summary>
    private static bool HasElapsed(TimeSpan elapsed, TimeSpan period) => elapsed >= period - TimingTolerance;

    /// <summary>
    /// Discards everything accumulated so far and begins a new measurement window.
    /// </summary>
    /// <remarks>
    /// Core's aggregators are dropped along with their devices, under <see cref="_gate"/>, so the
    /// clearing is ordered against the recording in <see cref="Log(DataSample)"/> rather than
    /// racing it. Devices reappear as soon as they report again.
    /// </remarks>
    private void StartNewWindow()
    {
        lock (_gate)
        {
            _devices.Clear();
            CountFromRefresh();
        }
    }

    private void NotifyResultsChanged()
    {
        OnPropertyChanged(nameof(Devices));
        OnPropertyChanged(nameof(HasDevices));
    }

    /// <summary>
    /// Discards the previous window and begins recording a new one.
    /// </summary>
    /// <remarks>
    /// The cleared state is published before recording resumes, so the flyout empties immediately.
    /// Without it the panel would keep showing the previous acquisition until
    /// <see cref="SampleSize"/> further messages happened to arrive — at the default cadence, some
    /// twelve seconds of a stale window presented as the new one.
    /// </remarks>
    private void Start()
    {
        Enabled = false;
        StartNewWindow();
        PublishSnapshot();
        Enabled = true;
    }

    /// <summary>
    /// Stops recording and publishes what the window finished with.
    /// </summary>
    /// <remarks>
    /// The final publish matters because <see cref="SampleSize"/> is only a refresh cadence:
    /// stopping partway through one would otherwise leave the panel showing the reading from the
    /// last threshold crossing and silently discard everything measured since.
    /// </remarks>
    private void Stop()
    {
        Enabled = false;
        PublishSnapshot();
    }
    #endregion
}

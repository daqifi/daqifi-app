using OxyPlot;

namespace Daqifi.Desktop.Logger;

/// <summary>A channel of the open recording that wants the same channel of another recording.</summary>
/// <param name="Unit">The unit of its values, as <see cref="LoggedSeriesLegendItem.Unit"/>.</param>
internal sealed record ComparedChannel(string DeviceSerialNo, string ChannelName, bool IsDigital, string? Unit)
{
    public (string DeviceSerialNo, string ChannelName) Key => (DeviceSerialNo, ChannelName);
}

/// <summary>
/// The samples of a recording that a viewer compares with the open one. Each channel has the key that it has in the
/// open recording, which can be of another board. The times are milliseconds from the first sample of this recording,
/// so a viewer that moves it adds the shift itself. It does not change after the read, so any thread can use it.
/// </summary>
// Downstream-only: no upstream counterpart.
internal sealed class ComparedRecording
{
    private readonly Dictionary<(string, string), (string DeviceSerialNo, string ChannelName)> _sources;
    private readonly Dictionary<(string, string), bool> _holdsValue;
    private readonly SessionDataRepository.SampleEnvelope _all;
    private readonly DateTime _firstTime;

    private ComparedRecording(
        LoggingSession session, DateTime firstTime, Dictionary<(string, string), (string, string)> sources,
        Dictionary<(string, string), bool> holdsValue, IReadOnlyList<string> otherUnits, SessionDataRepository.SampleEnvelope all, bool isExact)
    {
        Session = session;
        OtherUnits = otherUnits;
        IsExact = isExact;
        _firstTime = firstTime;
        _sources = sources;
        _holdsValue = holdsValue;
        _all = all;
        var lines = all.Points.Values.Where(points => points.Count > 0).ToList();
        Start = lines.Count == 0 ? 0 : lines.Min(points => points[0].X);
        End = lines.Count == 0 ? 0 : lines.Max(points => points[^1].X);
    }

    public LoggingSession Session { get; }

    /// <summary>The channels with no line because their unit is another one, in words: "AI0 (V, here °C)".</summary>
    public IReadOnlyList<string> OtherUnits { get; }

    /// <summary>True when this holds every sample, and false for the lowest and the highest of each part of the time.</summary>
    public bool IsExact { get; }

    /// <summary>The time of the first and of the last sample of the compared channels.</summary>
    public double Start { get; }
    public double End { get; }

    /// <summary>The channels of the open recording that this one has too.</summary>
    public IReadOnlyCollection<(string DeviceSerialNo, string ChannelName)> Channels => _sources.Keys;

    /// <summary>The time of 0 in this recording.</summary>
    internal DateTime FirstTime => _firstTime;

    /// <summary>The channel of this recording for each channel of the open one.</summary>
    internal IReadOnlyDictionary<(string DeviceSerialNo, string ChannelName), (string DeviceSerialNo, string ChannelName)> Sources => _sources;

    /// <summary>The name that a channel of the open recording has in this one.</summary>
    internal string NameOf((string, string) key) => _sources[key].ChannelName;

    /// <summary>
    /// Reads the channels of <paramref name="session"/> that belong to <paramref name="wanted"/>. That is the channel
    /// of the same name on the same board. A board that is not in the recording is replaced by the one with its label: an
    /// import of a CSV file knows the label of a board, but not its serial number. Without that one too, the name must be
    /// there only once in both, for two boards that measure the same thing. A channel with no partner of its name gets the one
    /// of the same input: the user can name a channel between two recordings. A channel with another unit is left out,
    /// because both recordings have one axis. It reads the database, so call it on a background thread.
    /// </summary>
    /// <param name="parts">The parts of the time range that a long recording is reduced to.</param>
    /// <returns>Null when the database does not hold this recording any more.</returns>
    internal static ComparedRecording? Read(
        SessionDataRepository repository, LoggingSession session, LoggingSession open, IReadOnlyList<ComparedChannel> wanted, int parts,
        CancellationToken token)
    {
        var initial = repository.LoadInitialSession(session.ID, drawsPartialBatch: false);
        token.ThrowIfCancellationRequested();
        if (initial.IsEmpty || initial.FirstTime is not { } first)
        {
            return repository.IsStillStored(session) ? new(session, default, [], [], [], new([], new(), []), isExact: true) : null;
        }

        var (sources, otherUnits) = Match(initial.Channels, repository.LoadRecordedChannels(session.ID), session, wanted, repository.LoadRecordedChannels(open.ID),
            SameLabel(wanted, initial.Channels, repository.LoadSessionDeviceLabels(open.ID), repository.LoadSessionDeviceLabels(session.ID)));
        var holdsValue = new Dictionary<(string, string), bool>();
        foreach (var channel in wanted)
        {
            if (sources.TryGetValue(channel.Key, out var source)) { holdsValue[source] = channel.IsDigital; }
        }

        SessionDataRepository.SampleEnvelope? all;
        if (initial.ReadWholeSession)
        {
            var points = holdsValue.Keys.ToDictionary(key => key, key => initial.Points.GetValueOrDefault(key) ?? []);
            all = new(points, LoggedPlotGaps.Find(points, repository.LoadSessionDeviceFrequency(session.ID)), []);
            if (!repository.IsStillStored(session)) { return null; }
        }
        else
        {
            all = repository.LoadEnvelope(session, first, holdsValue, parts, token);
        }

        return all is null ? null : new(session, first, sources, holdsValue, otherUnits, all, initial.ReadWholeSession);
    }

    private static (Dictionary<(string, string), (string, string)> Sources, List<string> OtherUnits) Match(
        IReadOnlyList<SessionChannelInfo> channels, IReadOnlyDictionary<(string DeviceSerialNo, string Name), RecordedChannel> recorded,
        LoggingSession session, IReadOnlyList<ComparedChannel> wanted,
        IReadOnlyDictionary<(string DeviceSerialNo, string Name), RecordedChannel> recordedOpen, IReadOnlyDictionary<string, string> sameLabel)
    {
        var sameName = Partners(wanted, channels, sameLabel, channel => channel.ChannelName, other => other.ChannelName);
        // With all channels, or an input that two boards have would look like the only one.
        var sameInput = Partners(
            wanted, channels, sameLabel,
            channel => recordedOpen.GetValueOrDefault(channel.Key)?.Input,
            other => recorded.GetValueOrDefault((other.DeviceSerialNo, other.ChannelName))?.Input);
        // A name that both recordings have wins: these channels are not there for the inputs.
        var named = sameName.Values.ToHashSet();
        foreach (var (channel, other) in sameInput.ToList())
        {
            if (sameName.ContainsKey(channel) || named.Contains(other)) { sameInput.Remove(channel); }
        }

        var sources = new Dictionary<(string, string), (string, string)>();
        var otherUnits = new List<string>();
        foreach (var channel in wanted)
        {
            if ((sameName.GetValueOrDefault(channel) ?? sameInput.GetValueOrDefault(channel)) is not { } source) { continue; }

            var unit = source.RecordedUnit(recorded, session.AnalogValuesAreRawCounts ? DatabaseLogger.RAW_COUNTS_STATS_UNIT : null);
            if (unit == channel.Unit) { sources[channel.Key] = (source.DeviceSerialNo, source.ChannelName); }
            else
            {
                var name = source.ChannelName == channel.ChannelName ? string.Empty : $"{source.ChannelName}, ";
                otherUnits.Add($"{channel.ChannelName} ({channel.Unit ?? "no unit"}, here {name}{unit ?? "no unit"})");
            }
        }

        return (sources, otherUnits);
    }

    /// <summary>For each board of the open recording that is not in the other one: the only board with its label there.
    /// A board that is in both belongs to itself, also when its label has changed.</summary>
    private static Dictionary<string, string> SameLabel(
        IReadOnlyList<ComparedChannel> wanted, IReadOnlyList<SessionChannelInfo> channels,
        Dictionary<string, string> openLabels, Dictionary<string, string> labels)
    {
        var boards = channels.Select(channel => channel.DeviceSerialNo).ToHashSet();
        var openBoards = wanted.Select(channel => channel.DeviceSerialNo).Concat(openLabels.Keys).ToHashSet();
        var missing = wanted.Select(channel => channel.DeviceSerialNo).Distinct().Where(board => !boards.Contains(board));
        var partners = new Dictionary<string, string>();
        foreach (var board in missing)
        {
            if (openLabels.GetValueOrDefault(board) is not { } label || openLabels.Values.Count(other => other == label) > 1) { continue; }
            var same = boards.Where(other => labels.GetValueOrDefault(other) == label).ToList();
            if (same.Count == 1 && !openBoards.Contains(same[0])) { partners[board] = same[0]; }
        }

        return partners;
    }

    /// <summary>
    /// The channel with the same text for each wanted one: of the same board, or of another board when the text is there
    /// only once in both. A null text has no partner.
    /// </summary>
    private static Dictionary<ComparedChannel, SessionChannelInfo> Partners(
        IReadOnlyList<ComparedChannel> wanted, IReadOnlyList<SessionChannelInfo> channels, IReadOnlyDictionary<string, string> sameLabel,
        Func<ComparedChannel, string?> textOf, Func<SessionChannelInfo, string?> otherTextOf)
    {
        var partners = new Dictionary<ComparedChannel, SessionChannelInfo>();
        foreach (var channel in wanted)
        {
            if (textOf(channel) is not { } text) { continue; }
            var same = channels.Where(other => otherTextOf(other) == text
                && other.Type == Daqifi.Core.Channel.ChannelType.Digital == channel.IsDigital).ToList();
            var board = sameLabel.GetValueOrDefault(channel.DeviceSerialNo, channel.DeviceSerialNo);
            var partner = same.Find(other => other.DeviceSerialNo == board)
                ?? (same.Count == 1 && wanted.Count(other => textOf(other) == text) == 1 ? same[0] : null);
            if (partner is not null) { partners[channel] = partner; }
        }

        return partners;
    }

    /// <summary>
    /// Reads every sample from <paramref name="from"/> to <paramref name="to"/>, for a zoom that shows more than
    /// <see cref="IsExact"/> = false has. On a background thread.
    /// </summary>
    /// <returns>Null when the database does not hold this recording any more.</returns>
    internal Detail? ReadDetail(SessionDataRepository repository, double from, double to, int parts, CancellationToken token)
    {
        // One percent more on each side, for the ends of the line.
        var padding = Math.Max((to - from) / 100, 1);
        var window = repository.LoadRange(Session, _firstTime, from - padding, to + padding, _holdsValue, parts, from, to, token);
        return window is null ? null : new Detail(from, to, window);
    }

    /// <summary>Every sample of a short time, as <see cref="ReadDetail"/> read it.</summary>
    internal sealed record Detail(double From, double To, SessionDataRepository.SampleEnvelope Samples)
    {
        /// <summary><paramref name="line"/>, a whole line with the breaks at its gaps, with these samples in their place.</summary>
        internal List<DataPoint> Into(List<DataPoint> line, (string, string) channel)
        {
            if (Samples.Points.GetValueOrDefault(channel) is not { Count: > 0 } points) { return line; }

            // A break has no time. It stays with the point after it, which is where it belongs.
            var (first, last) = (points[0].X, points[^1].X);
            var start = line.FindIndex(point => point.X >= first);
            var end = line.FindIndex(point => point.X > last);
            if (end > 0 && !line[end - 1].IsDefined()) { end--; }
            return
            [
                .. start < 0 ? line : line[..start],
                .. Samples.Gaps.Apply(channel, points),
                .. end < 0 ? [] : line[end..],
            ];
        }
    }

    /// <summary>The points of a channel of the open recording, over all of this one or over <paramref name="detail"/>, with the breaks at its gaps.</summary>
    internal IReadOnlyList<DataPoint> Points((string, string) key, Detail? detail = null)
    {
        var samples = detail?.Samples ?? _all;
        return _sources.TryGetValue(key, out var source) && samples.Points.GetValueOrDefault(source) is { } points
            ? samples.Gaps.Apply(source, points)
            : [];
    }

    /// <summary>The samples to draw and to compute with: those of <paramref name="detail"/> when it is for this range.</summary>
    private SessionDataRepository.SampleEnvelope SamplesFor(double from, double to, Detail? detail) =>
        detail is not null && detail.From <= from && detail.To >= to ? detail.Samples : _all;

    /// <summary>
    /// The line of a channel of the open recording from <paramref name="from"/> to <paramref name="to"/>, in at most
    /// about two points for each of <paramref name="buckets"/>, with its gaps, moved by <paramref name="shift"/>.
    /// Empty without this channel.
    /// </summary>
    internal List<DataPoint> Line(
        (string, string) key, double from, double to, double shift, int buckets, Detail? detail = null)
    {
        if (!_sources.TryGetValue(key, out var source)) { return []; }
        var samples = SamplesFor(from, to, detail);
        if (samples.Points.GetValueOrDefault(source) is not { Count: > 0 } points) { return []; }
        var line = new List<DataPoint>();
        MinMaxVisible.Reduce(line, points, _holdsValue[source], from, to, buckets);
        line = samples.Gaps.Apply(source, line);
        // For a plot that has the whole line at any zoom: its part with every sample goes into it.
        if (detail is not null && double.IsNegativeInfinity(from)) { line = detail.Into(line, source); }
        return shift == 0 ? line : line.ConvertAll(point => point.IsDefined() ? new DataPoint(point.X + shift, point.Y) : point);
    }

    /// <summary>The statistics of a channel of the open recording in this one, or null when it does not have it.</summary>
    internal VisibleRangeStats? Stats((string, string) key, double from, double to, Detail? detail = null)
    {
        if (!_sources.TryGetValue(key, out var source)) { return null; }
        var samples = SamplesFor(from, to, detail);
        var stats = VisibleRangeStats.Compute(samples.Points.GetValueOrDefault(source) ?? [], from, to, IsExact);
        return stats.Count > 0 && samples.Means.GetValueOrDefault(source) is { } means
            ? stats with { Mean = PartMean.Over(means, from, to) ?? stats.Mean }
            : stats;
    }
}

using System.IO;
using Avalonia.Media;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using NCalc;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Loggers;

/// <summary>Where the channel number of each analog value in an imported log came from (#777).</summary>
internal enum AnalogChannelSource
{
    /// <summary>The log held no analog values.</summary>
    None,

    /// <summary>
    /// Core named them: from the log itself, or from the record this app kept when it started
    /// the log (<see cref="SdCardParseOptions.AnalogChannelNumbers"/>).
    /// </summary>
    Named,

    /// <summary>The log holds a value for every analog channel the connected device has.</summary>
    AllChannels,

    /// <summary>Nothing: the values are named by their position.</summary>
    Position
}

/// <summary>
/// Writes the readings of one SD card log into its session: it gives each reading its channel, name,
/// colour, scale and unit, commits the samples in batches, and counts what it wrote and what it left
/// out. One object is for one import. The caller reads the log, and says which entries give digital rows.
/// </summary>
internal sealed class SdCardSampleWriter(
    ImportedSessionStore store,
    IAppLogger logger,
    LoggingSession session,
    SdCardLogSession log,
    SdCardSessionImporter.ImportChannelHints hints,
    IProgress<ImportProgress>? progress,
    CancellationToken ct)
{
    /// <summary>What the import knows of one channel. Two inputs with one name are one channel, as in the rows.</summary>
    private sealed class Channel(string name)
    {
        public string Name { get; } = name;

        /// <summary>The input it reads, for the channel list.</summary>
        public required string Input { get; set; }

        /// <summary>The colour text of its samples, or <c>null</c> until it has one.</summary>
        public string? Color { get; set; }

        /// <summary>Its samples are values of the scale expression, not volts.</summary>
        public bool Scaled { get; set; }
    }

    private readonly string _deviceSerialNo = log.DeviceConfig?.DeviceSerialNumber ?? DeviceSerials.NotStated;
    private readonly string _deviceName = log.DeviceConfig?.DevicePartNumber ?? Path.GetFileNameWithoutExtension(log.FileName);

    private readonly Dictionary<string, Channel> _byName = new(StringComparer.Ordinal);

    // The scale is of the input and not of the name: compiled one time, on the first reading, or null.
    private readonly Dictionary<(ChannelType Type, int Number), (Channel Channel, Expression? Scale)> _byNumber = [];

    // In the order of their first sample. The first _committed of them have a committed row: a commit
    // takes all of the batch, so a later one can only be new in the batch that waits.
    private readonly List<Channel> _sampled = [];
    private int _committed;

    // Decided at the first entry that holds analog values.
    private IReadOnlyList<int>? _analogChannels;

    // Whether the analog values are raw ADC counts (#801). Core scales a raw count only when it has a
    // full-scale count, from the file or the connected device, and says whether it did
    // (RawAdcCodesScaled). A value the device calibrated itself (a .bin float, a CSV value in volts or
    // millivolts) is not in raw ADC codes, so it is volts either way (daqifi-core#1089). The session has
    // one mark for all its rows, so the first analog reading sets the unit of the log, and an analog
    // value in the other unit is left out (#1345). Null until that reading.
    private bool? _logIsRawCounts;

    // What the Sessions row says now. The row is created in volts; each batch that changes the answer
    // writes it in the transaction that commits the batch, so a session whose import stops (a crash, or
    // a failed final update) never shows raw counts as volts. The final update writes it again.
    private bool _storedRawCounts;

    private readonly List<DataSample> _batch = [];
    private bool _commitFailed;

    /// <summary>
    /// What to add to a UTC time of the log to get the clock reading to store. One offset for the whole
    /// log, so the distances between its samples stay as they are.
    /// </summary>
    internal TimeSpan UtcOffset { get; init; }

    /// <summary>Gives how much of the log is read, for the progress.</summary>
    internal Func<int?>? PercentRead { get; init; }

    /// <summary>See <see cref="ImportProgress.IsSecondPass"/>.</summary>
    internal bool IsSecondPass { get; set; }

    /// <summary>How many samples are committed.</summary>
    internal long Written { get; private set; }

    /// <summary>How many channels got a sample.</summary>
    internal int ChannelCount => _sampled.Count;

    /// <summary>Where the analog channel numbers came from.</summary>
    internal AnalogChannelSource AnalogSource { get; private set; }

    /// <summary>Whether the analog values of the session are raw ADC counts, not volts.</summary>
    internal bool RawCounts => _logIsRawCounts == true;

    /// <summary>How many NaN readings were left out.</summary>
    internal long NaNDropped { get; private set; }

    /// <summary>How many readings were left out because the log starts in the other unit.</summary>
    internal long OtherUnit { get; private set; }

    /// <summary>A channel of the log has a recorded scale expression that was not used.</summary>
    internal bool ScalingNotUsed { get; private set; }

    /// <summary>How many readings were left out because their scale expression had no valid result.</summary>
    internal long NotScaled { get; private set; }

    /// <summary>Why, for the first of them.</summary>
    internal string FirstNotScaled { get; private set; } = string.Empty;

    /// <summary>Adds the analog readings of <paramref name="entry"/>, without those that cannot be stored.</summary>
    internal void AddAnalog(SdCardLogEntry entry)
    {
        var values = entry.AnalogValues;
        if (values.Count == 0)
        {
            return;
        }

        _analogChannels ??= ResolveAnalogChannels(values.Count, entry.AnalogChannelNumbers);
        var isRawCounts = !log.RawAdcCodesScaled && entry.SourceAnalogValueUnit == SdCardAnalogValueUnit.RawAdcCodes;
        _logIsRawCounts ??= isRawCounts;
        if (isRawCounts != _logIsRawCounts)
        {
            OtherUnit += values.Count;
            return;
        }

        // A JSON log names the channels reading by reading, so each entry's own list wins.
        var channels = entry.AnalogChannelNumbers ?? _analogChannels;
        for (var i = 0; i < values.Count; i++)
        {
            // The live path's rule (#294, SessionSampleWriter.Add): SQLite's REAL has no NaN and
            // Microsoft.Data.Sqlite refuses to bind one, so a NaN in the batch failed the whole import
            // (#412). Core's parsers pass one through: the CSV parser accepts "NaN"/"nan", and the .bin
            // float leg takes the float as-is. NaN only, like #294: an infinity stores and reads back.
            if (double.IsNaN(values[i]))
            {
                NaNDropped++;
                continue;
            }

            // A value past the width of the first entry has no channel number; it keeps its position
            // rather than being dropped. Firmware writes every enabled channel in each analog entry, so
            // this does not occur in a device log.
            AddAnalog(i < channels.Count ? channels[i] : i, values[i], entry);
        }
    }

    private void AddAnalog(int number, double value, SdCardLogEntry entry)
    {
        var (channel, scale) = ChannelOf(ChannelType.Analog, number);
        if (scale != null)
        {
            if (RawCounts)
            {
                // The expression is for volts, and this value is a raw count (#801).
                ScalingNotUsed = true;
            }
            else if (ScaleExpressionReader.TryScale(scale, value, out var scaled, out var reason))
            {
                value = scaled;
                channel.Scaled = true;
            }
            else
            {
                // Left out, as in a live recording (#540): the volts must not go in a column of scaled values.
                if (NotScaled++ == 0)
                {
                    FirstNotScaled = $"AI{number}, {reason}";
                }

                return;
            }
        }

        AddSample(channel, ChannelType.Analog, number, value, entry);
    }

    /// <summary>
    /// Adds a sample for each of <paramref name="bits"/> of the digital port in <paramref name="entry"/>,
    /// or none when the entry has no digital data: its port reads as 0 then, and that is not a reading.
    /// </summary>
    internal void AddDigital(SdCardLogEntry entry, IReadOnlyList<int> bits)
    {
        if (!entry.HasDigitalData)
        {
            return;
        }

        foreach (var bit in bits)
        {
            AddSample(
                ChannelOf(ChannelType.Digital, bit).Channel, ChannelType.Digital, bit,
                (entry.DigitalData & (1u << bit)) != 0 ? 1.0 : 0.0, entry);
        }
    }

    /// <summary>Commits the samples that wait, when they are a full batch.</summary>
    internal void CommitFullBatch()
    {
        if (_batch.Count >= SdCardSessionImporter.NextBatchSize(Written))
        {
            Commit();
        }
    }

    /// <summary>Commits the samples that wait, if any.</summary>
    internal void Commit()
    {
        if (_batch.Count == 0)
        {
            return;
        }

        // A channel is scaled or not from its first row, so the first batch with a new channel also
        // writes the list that says so, when a channel is scaled. A session whose import stops then
        // never shows scaled values as volts (#1345), as for raw counts.
        var list = _sampled.Count > _committed && _sampled.Any(channel => channel.Scaled) ? ChannelList(_sampled, 0) : null;
        _commitFailed = true; // until it did not
        store.CommitBatch(session, _batch, ct, RawCounts == _storedRawCounts ? null : RawCounts, list);
        _commitFailed = false;
        _storedRawCounts = RawCounts;
        _committed = _sampled.Count;
        Written += _batch.Count;
        _batch.Clear();
        progress?.Report(new ImportProgress(Written, null) { PercentRead = PercentRead?.Invoke(), IsSecondPass = IsSecondPass });
    }

    /// <summary>
    /// Commits the samples that wait when the read of the log stopped, so that a damaged log keeps all that was
    /// read before the damage. It does not throw: the caller reports what stopped the import. A batch that the
    /// database refused is not tried again.
    /// </summary>
    internal void CommitAfterFailure()
    {
        if (_commitFailed)
        {
            return;
        }

        try
        {
            Commit();
        }
        catch (Exception ex)
        {
            logger.Warning(ex, $"The last {_batch.Count} samples read from '{log.FileName}' could not be stored.");
        }
    }

    /// <summary>
    /// Lists the channels that have a committed row (#1158), and no other: a channel whose rows still
    /// wait when an import stops has no row, and a listed channel with no row makes Logged Data search
    /// the whole session for it.
    /// </summary>
    /// <param name="samplingFrequencyHz">
    /// The rate, from the steps between the timestamps (<see cref="ImportedSampleRate"/>, #1214): the
    /// log states its timestamp clock, not the rate it was recorded at. 0 when they are not regular,
    /// which every reader takes as not known.
    /// </param>
    internal void ListChannels(int samplingFrequencyHz) =>
        store.ListChannels(session, _committed == 0 ? null : ChannelList(_sampled.Take(_committed), samplingFrequencyHz));

    /// <summary>
    /// The device row of the import. A scaled channel has the mark that a recording to the app gives it,
    /// so its CSV header and its unit are the same (#1345).
    /// </summary>
    private SessionDeviceMetadata ChannelList(IEnumerable<Channel> channels, int samplingFrequencyHz) => new()
    {
        LoggingSessionID = session.ID,
        DeviceSerialNo = _deviceSerialNo,
        DeviceName = _deviceName,
        DeviceLabel = hints.DeviceLabel,
        SamplingFrequencyHz = samplingFrequencyHz,
        Channels = SessionDeviceMetadata.SerializeChannels(
            channels.Select(channel => new RecordedChannel(channel.Name, channel.Input, channel.Scaled)))
    };

    private void AddSample(Channel channel, ChannelType type, int number, double value, SdCardLogEntry entry)
    {
        if (channel.Color == null)
        {
            channel.Color = ColorFor(type, number, hints.Colors);
            _sampled.Add(channel);
        }

        _batch.Add(new DataSample
        {
            LoggingSessionID = session.ID,
            ChannelName = channel.Name,
            DeviceName = _deviceName,
            DeviceSerialNo = _deviceSerialNo,
            Color = channel.Color,
            Type = type,
            Value = value,
            TimestampTicks = entry.Timestamp.Kind == DateTimeKind.Utc
                ? entry.Timestamp.Ticks + UtcOffset.Ticks
                : entry.Timestamp.Ticks
        });
    }

    /// <summary>
    /// The channel of an input, and the scale expression of the recording for it (#1345). The name is the
    /// one the channel had when the recording started, as in a recording to the app (#1355). With no names
    /// in the record, a channel is "AI5" or "DI0".
    /// </summary>
    private (Channel Channel, Expression? Scale) ChannelOf(ChannelType type, int number)
    {
        if (_byNumber.TryGetValue((type, number), out var known))
        {
            return known;
        }

        var input = InputOf(type, number);
        if (hints.Names?.TryGetValue(input, out var name) != true)
        {
            name = input = type == ChannelType.Digital ? $"DI{number}" : input;
        }

        if (_byName.TryGetValue(name!, out var channel))
        {
            channel.Input = input;
        }
        else
        {
            _byName[name!] = channel = new Channel(name!) { Input = input };
        }

        return _byNumber[(type, number)] = (channel, type == ChannelType.Analog ? ScaleOf(number) : null);
    }

    /// <summary>
    /// The recording's own scale expression (#1345), or <c>null</c>. A sample of a live recording is
    /// scaled by the same evaluator.
    /// </summary>
    private Expression? ScaleOf(int number)
    {
        if (hints.Scales?.TryGetValue(number, out var text) != true)
        {
            return null;
        }

        if (!AbstractChannel.TryReadScaleExpression(text!, out var scale, out var error))
        {
            ScalingNotUsed = true;
            logger.Warning(
                $"SD card file '{log.FileName}': the recorded scale expression of AI{number} " +
                $"was refused ({error}), so the values of that channel are not scaled.");
        }

        return scale;
    }

    /// <summary>
    /// The channel number of each analog value in an entry of <paramref name="valueCount"/> values
    /// (#777). The device writes only the enabled channels' values, in ascending channel order.
    /// </summary>
    /// <param name="valueCount">How many analog values the entry holds.</param>
    /// <param name="named">The channel numbers Core gave the entry, or <c>null</c> when it named none.</param>
    /// <remarks>
    /// <para>Core scales each raw count with the coefficients of the channel it names, so a name and
    /// a calibration always agree (daqifi-core#1088).</para>
    /// <para>The port count is the connected device's, never the one the log states: a CSV or JSON
    /// log states the number of columns it has, which is the width, not the device's channel count.
    /// The channels enabled on the device now are never used; they can have changed since the log.</para>
    /// </remarks>
    private IReadOnlyList<int> ResolveAnalogChannels(int valueCount, IReadOnlyList<int>? named)
    {
        var channels = named ?? [.. Enumerable.Range(0, valueCount)];
        AnalogSource = named != null ? AnalogChannelSource.Named
            // Every channel the device has was in the log, so the position IS the channel number.
            : valueCount == hints.DeviceAnalogPortCount ? AnalogChannelSource.AllChannels
            : AnalogChannelSource.Position;

        var names = string.Join(", ", channels.Select(channel => $"AI{channel}"));
        logger.Information(
            $"SD card file '{log.FileName}': {valueCount} analog value(s) per entry, named {names} (source: {AnalogSource})");
        return channels;
    }

    /// <summary>The input of a channel as a record of the log names it: "AI5", "DIO0".</summary>
    private static string InputOf(ChannelType type, int number) =>
        type == ChannelType.Digital ? $"DIO{number}" : $"AI{number}";

    /// <summary>
    /// The colour of a channel in an import: the one it had when the recording started (#1378), or else
    /// the default colour of its channel number, the one the live channel has (#863). Not the present
    /// colour of the device, which can be of another test.
    /// </summary>
    /// <param name="type">Analog or digital.</param>
    /// <param name="number">The channel number.</param>
    /// <param name="recorded">The colours in the record of the log, by input. One that is not a colour is not used.</param>
    internal static string ColorFor(ChannelType type, int number, IReadOnlyDictionary<string, string>? recorded = null)
    {
        if (recorded?.TryGetValue(InputOf(type, number), out var color) == true && Color.TryParse(color, out _))
        {
            return color!;
        }

        // The recorded #AARRGGBB dialect shared with DataSample. A blank colour is one the readers
        // already replace with a fallback (#231).
        var brush = ChannelColorManager.Instance.ColorFor(type, number);
        return brush is ISolidColorBrush solid ? solid.Color.ToString() : brush.ToString() ?? string.Empty;
    }
}

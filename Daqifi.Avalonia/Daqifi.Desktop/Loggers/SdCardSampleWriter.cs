using System.IO;
using Avalonia.Media;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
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

/// <summary>Writes the readings of one SD card log into its session. One object is for one import.</summary>
internal sealed class SdCardSampleWriter(
    ImportedSessionStore sessions,
    IAppLogger logger,
    LoggingSession session,
    SdCardLogSession logSession,
    SdCardSessionImporter.ImportChannelHints hints,
    IProgress<ImportProgress>? progress,
    CancellationToken ct)
{
    private const int BatchSize = SdCardSessionImporter.BatchSize;

    private readonly string deviceSerialNo = logSession.DeviceConfig?.DeviceSerialNumber ?? "Unknown";
    private readonly string deviceName = logSession.DeviceConfig?.DevicePartNumber
                     ?? Path.GetFileNameWithoutExtension(logSession.FileName);

    // Decided at the first entry that holds analog values.
    private IReadOnlyList<int>? analogChannels;
    internal AnalogChannelSource analogSource = AnalogChannelSource.None;

    // Whether the analog values are raw ADC counts (#801). Core scales a raw count only when it
    // has a full-scale count, from the file or the connected device, and says whether it did
    // (RawAdcCodesScaled). A value the device calibrated itself (a .bin float, a CSV value in
    // volts or millivolts) is not in raw ADC codes, so it is volts either way (daqifi-core#1089).
    // The session has one mark for all its rows, so the first analog reading sets the unit of the
    // log, and an analog value in the other unit is left out (#1345). Null until that reading.
    private bool? logIsRawCounts;
    internal long otherUnit;
    internal bool RawCounts() => logIsRawCounts == true;

    // The scale expression of each channel of the log, compiled one time on first use, or null.
    // The recording's own (#1345): a sample of a live recording is scaled by the same evaluator.
    private readonly Dictionary<int, Expression?> scaleOf = [];
    private readonly HashSet<string> scaledChannels = new(StringComparer.Ordinal);
    internal bool scalingNotUsed;
    internal long scaleRejected;
    internal string firstRejection = string.Empty;

    // What the Sessions row says now. The row is created in volts; each batch that changes the
    // answer writes it in the transaction that commits the batch, so a session whose import
    // stops (a crash, or a failed final update) never shows raw counts as volts (review of
    // PR #1189). The final update writes it again.
    private bool persistedRawCounts;

    // The colour text of each channel that gets a sample, rendered once on first use.
    internal readonly Dictionary<string, string> channelColors = [];

    // The channels that have a committed row, for the session's channel list (#1158).
    private readonly HashSet<string> committedChannels = new(StringComparer.Ordinal);

    // Bulk-insert samples
    private readonly List<DataSample> batch = [];
    internal long samplesProcessed;
    internal long readingsDropped;

    // The name of each channel, and the input it reads for the channel list. The name is the one the
    // channel had when the recording started, as in a recording to the app (#1355). The record never
    // has two equal names. With no names in it, a channel is "AI5" or "DI0".
    private readonly Dictionary<string, string> inputOf = new(StringComparer.Ordinal);
    private readonly Dictionary<(ChannelType, int), string> nameOf = [];

    private string NameOf(ChannelType type, int channel)
    {
        if (!nameOf.TryGetValue((type, channel), out var name))
        {
            var input = InputOf(type, channel);
            if (hints.Names?.TryGetValue(input, out name) != true)
            {
                name = input = type == ChannelType.Digital ? $"DI{channel}" : input;
            }

            nameOf[(type, channel)] = name!;
            inputOf[name!] = input;
        }

        return name!;
    }

    private void AddSample(string channelName, ChannelType type, int channel, double value, SdCardLogEntry entry) =>
        batch.Add(new DataSample
        {
            LoggingSessionID = session.ID,
            ChannelName = channelName,
            DeviceName = deviceName,
            DeviceSerialNo = deviceSerialNo,
            Color = ColorFor(channelColors, channelName, type, channel, hints.Colors),
            Type = type,
            Value = value,
            TimestampTicks = entry.Timestamp.Ticks
        });

    internal void AddDigitalSamples(SdCardLogEntry entry, IReadOnlyList<int> bits)
    {
        foreach (var bit in bits)
        {
            AddSample(NameOf(ChannelType.Digital, bit), ChannelType.Digital, bit, (entry.DigitalData & (1u << bit)) != 0 ? 1.0 : 0.0, entry);
        }
    }

    internal void Flush(bool onlyIfFull)
    {
        if (batch.Count == 0 || (onlyIfFull && batch.Count < BatchSize))
        {
            return;
        }

        // A channel is scaled or not from its first row, so the first batch with a new scaled
        // channel also writes the list that says so. A session whose import stops then never
        // shows scaled values as volts (#1345), as for raw counts below.
        SessionDeviceMetadata? scaledList = null;
        if (scaledChannels.Count > 0)
        {
            var listed = committedChannels.Union(batch.Select(sample => sample.ChannelName), StringComparer.Ordinal).ToList();
            if (listed.Count > committedChannels.Count)
            {
                scaledList = ChannelList(session.ID, deviceSerialNo, deviceName, listed, inputOf, scaledChannels, samplingFrequencyHz: 0);
            }
        }

        var rawCounts = RawCounts();
        sessions.CommitBatch(session, batch, ct, rawCounts == persistedRawCounts ? null : rawCounts, scaledList);
        persistedRawCounts = rawCounts;
        // Only a committed row puts its channel in the list (#1158): a channel whose rows are
        // still in the buffer when an import stops has no row, and a listed channel with no row
        // makes Logged Data search the whole session for it. A colour is given when a sample is
        // buffered, so a new channel in this batch shows as a colour that is not committed yet.
        if (committedChannels.Count < channelColors.Count)
        {
            foreach (var sample in batch)
            {
                committedChannels.Add(sample.ChannelName);
            }
        }

        samplesProcessed += batch.Count;
        batch.Clear();
        progress?.Report(new ImportProgress(samplesProcessed, null));
    }

    private Expression? ScaleFor(int channel)
    {
        if (hints.Scales is not { Count: > 0 } recorded)
        {
            return null;
        }

        if (!scaleOf.TryGetValue(channel, out var scale))
        {
            if (recorded.TryGetValue(channel, out var text)
                && !AbstractChannel.TryReadScaleExpression(text, out scale, out var error))
            {
                scalingNotUsed = true;
                logger.Warning(
                    $"SD card file '{logSession.FileName}': the recorded scale expression of AI{channel} " +
                    $"was refused ({error}), so the values of that channel are not scaled.");
            }

            scaleOf[channel] = scale;
        }

        return scale;
    }

    internal void AddAnalogSamples(SdCardLogEntry entry)
    {
        if (analogChannels == null && entry.AnalogValues.Count > 0)
        {
            (analogChannels, analogSource) = ResolveAnalogChannels(
                entry.AnalogValues.Count, entry.AnalogChannelNumbers, hints.DeviceAnalogPortCount);
            LogAnalogChannels(logSession.FileName, entry.AnalogValues.Count, analogChannels, analogSource);
        }

        // A JSON log names the channels reading by reading, so each entry's own list wins.
        var entryChannels = entry.AnalogChannelNumbers ?? analogChannels;

        var isRawCounts = !logSession.RawAdcCodesScaled
                          && entry.SourceAnalogValueUnit == SdCardAnalogValueUnit.RawAdcCodes;
        if (entry.AnalogValues.Count > 0)
        {
            logIsRawCounts ??= isRawCounts;
        }

        // Create analog samples
        for (var i = 0; i < entry.AnalogValues.Count; i++)
        {
            if (isRawCounts != logIsRawCounts)
            {
                otherUnit++;
                continue;
            }

            // The live path's rule (#294, SessionSampleWriter.Add): SQLite's REAL has no
            // NaN and Microsoft.Data.Sqlite refuses to bind one, so a NaN in the batch
            // failed the whole import — everything the parser had not reached yet was
            // lost with it (#412). Core's parsers pass one through: the CSV parser accepts
            // "NaN"/"nan", and the .bin float leg takes the float as-is. NaN only, like
            // #294: an infinity stores and reads back, so dropping it would discard a
            // reading the database would have kept.
            if (double.IsNaN(entry.AnalogValues[i]))
            {
                readingsDropped++;
                continue;
            }

            // A value past the width of the first entry has no channel number; it keeps its
            // position rather than being dropped. Firmware writes every enabled channel in
            // each analog entry, so this does not occur in a device log.
            var channel = i < entryChannels!.Count ? entryChannels[i] : i;
            var name = NameOf(ChannelType.Analog, channel);
            var value = entry.AnalogValues[i];
            if (ScaleFor(channel) is { } scale)
            {
                if (RawCounts())
                {
                    // The expression is for volts, and this value is a raw count (#801).
                    scalingNotUsed = true;
                }
                else if (ScaleExpressionReader.TryScale(scale, value, out var scaled, out var reason))
                {
                    value = scaled;
                    scaledChannels.Add(name);
                }
                else
                {
                    // Left out, as in a live recording (#540): the volts must not go in a
                    // column of scaled values.
                    if (scaleRejected++ == 0)
                    {
                        firstRejection = $"AI{channel}, {reason}";
                    }

                    continue;
                }
            }

            AddSample(name, ChannelType.Analog, channel, value, entry);
        }
    }

    internal void ListChannels(int samplingFrequencyHz) =>
        sessions.ListChannels(session, ChannelList(
            session.ID, deviceSerialNo, deviceName, committedChannels, inputOf, scaledChannels, samplingFrequencyHz));

    /// <summary>
    /// The device row of an import, or <c>null</c> with no channel to list. <paramref name="inputOf"/>
    /// gives the input of each name. A channel in <paramref name="scaledChannels"/> has the mark that a
    /// recording to the app gives a scaled channel, so its CSV header and its unit are the same (#1345).
    /// The log states its timestamp clock, not the rate it was recorded at, so the rate comes from the
    /// steps between its timestamps (<see cref="ImportedSampleRate"/>, #1214); 0 when they are not
    /// regular, which every reader takes as not known.
    /// </summary>
    private static SessionDeviceMetadata? ChannelList(
        int sessionId, string deviceSerialNo, string deviceName,
        ICollection<string> channelNames, Dictionary<string, string> inputOf, HashSet<string> scaledChannels,
        int samplingFrequencyHz) =>
        channelNames.Count == 0
            ? null
            : new SessionDeviceMetadata
            {
                LoggingSessionID = sessionId,
                DeviceSerialNo = deviceSerialNo,
                DeviceName = deviceName,
                SamplingFrequencyHz = samplingFrequencyHz,
                Channels = SessionDeviceMetadata.SerializeChannels(
                    channelNames.Select(name => new RecordedChannel(name, inputOf[name], scaledChannels.Contains(name))))
            };

    /// <summary>
    /// The channel number of each analog value in an entry of <paramref name="valueCount"/> values,
    /// and where it came from (#777). The device writes only the enabled channels' values, in
    /// ascending channel order.
    /// </summary>
    /// <param name="valueCount">How many analog values the entry holds.</param>
    /// <param name="named">The channel numbers Core gave the entry, or <c>null</c> when it named none.</param>
    /// <param name="deviceAnalogPortCount">How many analog channels the connected device has, or <c>0</c>.</param>
    /// <remarks>
    /// <para>Core scales each raw count with the coefficients of the channel it names, so a name and
    /// a calibration always agree (daqifi-core#1088).</para>
    /// <para>The port count is the connected device's, never the one the log states: a CSV or JSON
    /// log states the number of columns it has, which is the width, not the device's channel count.
    /// The channels enabled on the device now are never used; they can have changed since the log.</para>
    /// </remarks>
    internal static (IReadOnlyList<int> Numbers, AnalogChannelSource Source) ResolveAnalogChannels(
        int valueCount,
        IReadOnlyList<int>? named,
        int deviceAnalogPortCount)
    {
        if (named != null)
        {
            return (named, AnalogChannelSource.Named);
        }

        var byPosition = Enumerable.Range(0, valueCount).ToArray();
        return deviceAnalogPortCount > 0 && valueCount == deviceAnalogPortCount
            // Every channel the device has was in the log, so the position IS the channel number.
            ? (byPosition, AnalogChannelSource.AllChannels)
            : (byPosition, AnalogChannelSource.Position);
    }

    /// <summary>Writes where an import's analog names came from (#777).</summary>
    private void LogAnalogChannels(
        string fileName,
        int valueCount,
        IReadOnlyList<int> channels,
        AnalogChannelSource source)
    {
        var names = string.Join(", ", channels.Select(channel => $"AI{channel}"));
        logger.Information(
            $"SD card file '{fileName}': {valueCount} analog value(s) per entry, named {names} (source: {source})");
    }

    /// <summary>The input of a channel as a record of the log names it: "AI5", "DIO0".</summary>
    private static string InputOf(ChannelType type, int channel) =>
        type == ChannelType.Digital ? $"DIO{channel}" : $"AI{channel}";

    /// <summary>
    /// The colour of <paramref name="channelName"/> in this import: the one it had when the recording
    /// started (#1378), or else the default colour of its channel number, the one the live channel has
    /// (#863). Not the present colour of the device, which can be of another test.
    /// </summary>
    /// <param name="recorded">The colours in the record of the log, by input. One that is not a colour is not used.</param>
    // @port: Daqifi.Desktop.Loggers.SdCardSessionImporter.AssignChannelColors
    internal static string ColorFor(
        Dictionary<string, string> channelColors, string channelName, ChannelType type, int channel,
        IReadOnlyDictionary<string, string>? recorded = null)
    {
        if (!channelColors.TryGetValue(channelName, out var color))
        {
            if (recorded?.TryGetValue(InputOf(type, channel), out color) == true && Color.TryParse(color, out _))
            {
                return channelColors[channelName] = color;
            }

            // WPF Brush.ToString(culture) → ISolidColorBrush.Color.ToString(), the
            // recorded #AARRGGBB dialect shared with DataSample.
            var brush = ChannelColorManager.Instance.ColorFor(type, channel);
            // A blank colour is one the readers already replace with a fallback (#231).
            color = brush is ISolidColorBrush solid
                ? solid.Color.ToString()
                : brush.ToString() ?? string.Empty;
            channelColors[channelName] = color;
        }

        return color;
    }
}

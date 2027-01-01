using Daqifi.Desktop.Channel;
using Daqifi.Avalonia.Services;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Views;

/// <summary>The part of one device in a stream: how its samples are counted, plotted and watched.</summary>
internal sealed record BoardRun(
    StreamSilenceWatchdog Watchdog,
    EventHandler SampleHandler,
    OnChannelUpdatedHandler PlotHandler,
    IReadOnlyDictionary<(ChannelType Type, int Index), ChannelSeries> SeriesByInput,
    string LegendSuffix)
{
    public IEnumerable<ChannelSeries> Series => SeriesByInput.Values;
}

/// <summary>
/// Counts the samples of the phone's stream as they arrive, puts each into its trace, and arms the
/// watchdog that notices silence.
/// </summary>
/// <param name="boards">The connected devices. A device of the stream has a <see cref="MobileConnectedBoard.Run"/>.</param>
/// <param name="onSample">Gets each published sample, on the thread of the device.</param>
/// <param name="pollIsOverdue">Called on a timer thread when nothing has polled the watchdog for a while.</param>
internal sealed class StreamSampleCounter(
    IReadOnlyCollection<MobileConnectedBoard> boards, Action<DataSample> onSample, Action pollIsOverdue)
{
    private StreamSilenceWatchdog _watchdog = new(TimeProvider.System);

    /// <summary>Whether a sample of the stream that counts now has been published, or null without one.</summary>
    private Func<bool>? _hasPublishedSample;

    // Channels whose samples are being counted. REFERENCE identity, not AbstractChannel.Equals
    // — that compares the input, so a replacement instance for the same channel would look like
    // one already subscribed and its samples would never be counted. Guarded by its own lock:
    // the teardown paths can be reached from a device property-change raised off the UI thread,
    // while the render poll re-arms from the UI thread.
    private readonly Dictionary<IChannel, BoardRun> _countedChannels = new(ReferenceEqualityComparer.Instance);
    // The value is the part of its device in the run, which has the handlers.
    // One generation per stream, and one handler delegate per device closed over it. Unsubscribing cannot
    // stop a SampleReceived invocation that has already read the channel's delegate field, so
    // a callback from the previous stream can still be in flight while the next stream resets the
    // total to zero — and would then credit its sample to the new stream. Checking the generation
    // is how such a callback recognises that it is stale. Both fields are guarded by
    // _countedChannels; the generation is also read unlocked from the receive thread.
    private int _countingGeneration;
    private long _totalSamples;

    /// <summary>
    /// Samples acquired since streaming started, summed over every streamed channel.
    /// </summary>
    /// <remarks>
    /// Counted at the source — <see cref="IChannel.SampleReceived"/>, which fires once per
    /// channel per parsed streaming frame on the Core receive thread — so this is the number of
    /// samples the device actually delivered.
    /// <para>
    /// That includes the samples a scale expression drops, which the logging path's
    /// <see cref="IChannel.OnChannelUpdated"/> never sees. This count is also the watchdog's proof
    /// that the connection is alive, and an expression with no valid result (<c>x / 0</c>) must
    /// not make a device that is still sending data look dead (#540).
    /// </para>
    /// <para>
    /// It used to be incremented inside <see cref="MobileShellViewModel.PollActiveSamples"/>, which can only ever
    /// observe the LATEST value per channel per render tick. That capped it at 20 samples per
    /// channel per second whatever the device was streaming at: at 16 channels / 100 Hz it
    /// reported about a fifth of the samples acquired, on a screen that calls them samples
    /// (#120). The plot is still fed from the poll — that decimation is a rendering concern,
    /// tracked with the rest of the render-path work in #122 — but the count no longer inherits
    /// the render rate.
    /// </para>
    /// </remarks>
    public long TotalSamples => Interlocked.Read(ref _totalSamples);

    /// <summary>Whether the stream has delivered a sample that a recording keeps. False without a stream.</summary>
    public bool HasPublishedSample => _hasPublishedSample?.Invoke() == true;

    /// <summary>The clock that silence is measured with. Assign it before streaming starts.</summary>
    public TimeProvider WatchdogClock
    {
        get => _watchdog.Clock;
        set
        {
            _watchdog.Dispose();
            _watchdog = new StreamSilenceWatchdog(value);
        }
    }

    /// <summary>
    /// Arms sample counting for a stream that is about to start, on a fresh generation.
    /// </summary>
    /// <remarks>
    /// The handler is built here, once per stream, rather than being a method group, so that it
    /// carries the generation it belongs to. Detaching a handler cannot cancel an invocation that
    /// has already read the channel's delegate field, so a callback from the previous stream can
    /// still run after <see cref="Stop"/> — and, if the user restarts quickly
    /// enough, after the total has been reset for the next one. Comparing generations is what
    /// lets that callback tell it is stale and drop its sample instead of crediting it to a
    /// stream it did not belong to.
    /// </remarks>
    /// <param name="starts">The devices of the stream, each with a series for each of its inputs.</param>
    /// <returns>The device time of the first sample of this stream. Null before that sample, and after the stream.</returns>
    public Func<long?> Begin(
        List<(MobileConnectedBoard Board, Dictionary<(ChannelType, int), ChannelSeries> SeriesByInput, string LegendSuffix)> starts)
    {
        lock (_countedChannels)
        {
            var generation = Interlocked.Increment(ref _countingGeneration);
            Interlocked.Exchange(ref _totalSamples, 0);
            // Every published sample goes into its channel's series, at its DEVICE time since the
            // first sample of this stream (#799). Device time, not arrival time: WiFi delivers in
            // bursts, and a UI stall delays nothing here, so the plot's gap rule sees the real
            // spacing of the samples. Published samples only (OnChannelUpdated): a sample the scale
            // expression drops is not drawn, as it is not logged (#540). The map and the origin
            // belong to this stream, so a stale callback cannot draw into the next one.
            var origin = long.MinValue;
            // This flag belongs to this run. A late callback cannot confirm a later recording.
            // Count digital inputs too, but exclude raw samples rejected by scaling (#540).
            var published = false;
            _hasPublishedSample = () => Volatile.Read(ref published);
            // The first device has the watchdog that lives as long as the shell.
            var watchdog = _watchdog;
            foreach (var (board, seriesByInput, legendSuffix) in starts)
            {
                var watch = watchdog;
                board.Run = new BoardRun(
                    watch, (_, _) => CountSample(watch), PlotInto(seriesByInput), seriesByInput, legendSuffix);
                // The watchdog's backstop lives exactly as long as the count it judges: every path
                // that ends a stream already stops the count.
                watch.Start(pollIsOverdue);
                watchdog = new StreamSilenceWatchdog(_watchdog.Clock);
            }

            return () => Volatile.Read(ref _countingGeneration) == generation && Interlocked.Read(ref origin) is var first and not long.MinValue
                ? first
                : null;

            OnChannelUpdatedHandler PlotInto(Dictionary<(ChannelType, int), ChannelSeries> seriesByInput) => (sender, sample) =>
            {
                if (Volatile.Read(ref _countingGeneration) != generation) { return; }
                if (!Volatile.Read(ref published)) { Volatile.Write(ref published, true); }
                if (sender is not IChannel { IsOutput: false } channel
                    || !seriesByInput.TryGetValue((channel.Type, channel.Index), out var series)) { return; }
                if (sample.IsScaled)
                {
                    series.ScaledDecimals = sample.ScaledDecimals;
                    if (!ReferenceEquals(series.ScaledUnit, sample.ScaledUnit)) { series.ScaledUnit = sample.ScaledUnit; }
                }
                var ticks = sample.TimestampTicks;
                var start = Interlocked.CompareExchange(ref origin, ticks, long.MinValue);
                if (start == long.MinValue) { start = ticks; }
                series.Append(sample.Value, TimeSpan.FromTicks(ticks - start).TotalSeconds, sample.IsScaled);
                onSample(sample);
            };

            void CountSample(StreamSilenceWatchdog watch)
            {
                // Raised on the Core receive thread, once per channel per streaming frame —
                // 1,600 times a second at 16 channels / 100 Hz — so this must stay a compare, a
                // timestamp and two interlocked writes. Anything touching bound state belongs on
                // the render tick.
                if (Volatile.Read(ref _countingGeneration) != generation) { return; }
                watch.SampleArrived();
                Interlocked.Increment(ref _totalSamples);
            }
        }
    }

    /// <summary>
    /// Starts counting <paramref name="channel"/>'s samples toward <see cref="TotalSamples"/>.
    /// Idempotent per channel INSTANCE, so it is safe to call every render tick.
    /// </summary>
    /// <remarks>
    /// The null-handler gate is what makes the render tick's re-arm safe against a teardown
    /// running at the same time. <c>HandleStreamLost</c> and
    /// <c>HandleConnectionLost</c> can be reached from a device property-change raised on
    /// the Core thread; without the gate, a poll already inside its channel loop could re-attach
    /// a subscription immediately after <see cref="Stop"/> had detached it, and
    /// that one would keep counting — and keep this view-model reachable from the channel — for
    /// a stream that is over.
    /// </remarks>
    public void CountFrom(IChannel channel, BoardRun run)
    {
        lock (_countedChannels)
        {
            if (!boards.Any(board => ReferenceEquals(board.Run, run))) { return; }
            if (_countedChannels.TryAdd(channel, run))
            {
                channel.SampleReceived += run.SampleHandler;
                channel.OnChannelUpdated += run.PlotHandler;
            }
        }
    }

    private static void Uncount(IChannel channel, BoardRun run)
    {
        channel.SampleReceived -= run.SampleHandler;
        channel.OnChannelUpdated -= run.PlotHandler;
    }

    /// <summary>
    /// Disarms counting, detaches every sample subscription and stops the watchdog's backstop.
    /// Called on every path that ends a stream, so a stopped or lost stream cannot keep advancing
    /// the count.
    /// </summary>
    public void Stop()
    {
        lock (_countedChannels)
        {
            // Advance first: this is what makes any callback still in flight a no-op, including
            // the ones the detach below cannot reach.
            Interlocked.Increment(ref _countingGeneration);
            _watchdog.Stop();
            _hasPublishedSample = null;
            foreach (var board in boards)
            {
                board.Run?.Watchdog.Stop();
                board.Run = null;
            }
            foreach (var (channel, run) in _countedChannels) { Uncount(channel, run); }
            _countedChannels.Clear();
        }
    }

    /// <summary>Takes <paramref name="board"/> out of the stream. The other devices count on.</summary>
    public void Leave(MobileConnectedBoard board)
    {
        lock (_countedChannels)
        {
            if (board.Run is not { } run) { return; }
            board.Run = null;
            run.Watchdog.Stop();
            foreach (var channel in _countedChannels.Where(c => ReferenceEquals(c.Value, run)).Select(c => c.Key).ToList())
            {
                Uncount(channel, run);
                _countedChannels.Remove(channel);
            }
        }
    }
}

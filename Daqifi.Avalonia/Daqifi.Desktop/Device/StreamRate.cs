using Daqifi.Core.Device;
using Daqifi.Core.Device.Capabilities;
using Daqifi.Desktop.Common.Loggers;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Desktop.Device;

/// <summary>
/// The streaming rate of one device: the rate that was set, and the rate that the latest start sent.
/// </summary>
/// <param name="capabilities">What the device says that it can do now.</param>
/// <param name="deviceName">The name of the device for the log.</param>
/// <param name="changed">Runs after <see cref="RequestedHz"/> changed, on the thread that changed it.</param>
internal sealed class StreamRate(
    Func<DeviceCapabilities> capabilities, IAppLogger logger, Func<string> deviceName, Action changed)
{
    private int _requestedHz = AbstractStreamingDevice.DefaultStreamingFrequency;

    /// Gets the highest streaming rate in Hz this device says it can run at — the upper bound of
    /// <see cref="RequestedHz"/>, and the bound the rate controls offer the user.
    /// </summary>
    /// <remarks>
    /// This is <see cref="DeviceCapabilities.MaximumSampleRateHz"/>, floored at 1 the way Core floors
    /// it: Core's is a mutable, unvalidated property, and a zero there would otherwise describe an
    /// impossible "1..0" range that rejects every rate.
    /// <para>
    /// It is emphatically not a constant. Core seeds it from its board table before the device has
    /// described itself, and the capability document read during
    /// <c>DaqifiDevice.InitializeAsync</c> replaces it with the device's own answer — on the bench
    /// Nq1 (fw 3.7.2) that is 22000 Hz, against a board-table 1000. A reconnect re-describes it
    /// again. Anything that shows a ceiling must read it from here rather than write a number down.
    /// </para>
    /// </remarks>
    public int MaximumHz => Math.Max(1, capabilities().MaximumSampleRateHz);

    /// <summary>
    /// Gets or sets the streaming rate in Hz, held to the range the device says it can run at:
    /// 1 to <see cref="DeviceCapabilities.MaximumSampleRateHz"/>. A value outside that range is
    /// brought to the nearest end of it rather than stored.
    /// </summary>
    /// <remarks>
    /// This value is not private state — every path that starts acquisition assigns it straight
    /// onto the Core device (see <c>AbstractStreamingDevice.InitializeStreaming</c> and
    /// <c>AbstractStreamingDevice.StartSdCardLogging</c>), and Core's setter validates against the same range and
    /// throws <see cref="ArgumentOutOfRangeException"/> outside it. Storing a rate Core will not
    /// take therefore does not produce a wrong rate at the hardware; it makes the device refuse
    /// to start recording, several screens away from wherever the rate was set. The Devices pane's
    /// FREQUENCY slider offers exactly <see cref="MaximumHz"/> so it cannot cause that,
    /// but a profile can: an applied profile assigns its saved <c>SamplingFrequency</c> here
    /// unfiltered, and that number comes from an XML file on disk.
    /// <para>
    /// The ceiling is <see cref="MaximumHz"/> — the device's own advertised maximum,
    /// never a figure written down here: a board that describes itself as faster is entitled to be
    /// driven faster, and Core validates against the advertised figure too.
    /// </para>
    /// </remarks>
    public int RequestedHz
    {
        get => _requestedHz;
        set
        {
            var ceiling = MaximumHz;
            var clamped = Math.Clamp(value, 1, ceiling);
            if (clamped != value)
            {
                logger.Warning(
                    $"Streaming frequency {value} Hz is outside device {deviceName()}'s " +
                    $"1-{ceiling} Hz range; using {clamped} Hz.");
            }

            if (_requestedHz == clamped)
            {
                return;
            }

            _requestedHz = clamped;
            changed();
        }
    }

    /// <summary>
    /// The rate in Hz the latest start sent to the device: <see cref="RequestedHz"/>, or less
    /// when the enabled channels could not sustain it (<see cref="HoldToCurrentConfigurationCap(CoreStreamingDevice)"/>).
    /// Zero before the first start.
    /// </summary>
    private int _startedHz;

    /// <summary>
    /// Gets the rate in Hz the device runs at: while it streams or logs to its SD card, the rate its
    /// start sent, which the start lowers below <see cref="RequestedHz"/> when the enabled
    /// channels cannot sustain that (#980); otherwise <see cref="RequestedHz"/>.
    /// </summary>
    /// <remarks>
    /// The start lowers a copy, never <see cref="RequestedHz"/> itself, which stays the rate
    /// the user or a profile set (#1254). When the start lowered the stored rate, 22000 Hz with
    /// sixteen inputs became 3518 Hz for the rest of the connection, and a later start with one
    /// input ran at 3518 Hz where 7746 Hz was possible.
    /// </remarks>
    public int RunningHz(bool isStreaming)
    {
        var started = Volatile.Read(ref _startedHz);
        return isStreaming && started > 0 ? started : RequestedHz;
    }

    /// <summary>
    /// Brings the stored streaming rate back under the ceiling the device advertises right now.
    /// </summary>
    /// <remarks>
    /// The ceiling moves. Core re-hydrates capabilities on every <c>ChannelsPopulated</c>, and a
    /// reconnect re-describes the device onto this same wrapper while keeping the rate the user
    /// already chose, so a rate that fitted when it was chosen can stop fitting later. This runs in
    /// two places for two different reasons: from <c>AbstractStreamingDevice.HydrateDeviceMetadata</c>, so the
    /// stored rate follows a ceiling that has just moved; and immediately before each handoff to
    /// Core, which is the only moment where being out of range costs the user anything — and which
    /// closes the window between capabilities being replaced and the rate being corrected.
    /// <para>
    /// It assigns the ceiling itself, never a value re-read from the field: hydration runs on
    /// Core's callback thread while the UI and profile apply write this property from theirs, and a
    /// read-then-write would let a rate chosen in between be overwritten by the stale one. Losing
    /// that race to the ceiling costs a rate the hardware could not have run at anyway. A rate that
    /// still fits writes nothing at all.
    /// </para>
    /// <para>
    /// A residual interleaving is not closable at this layer: Core reads its own copy of the
    /// ceiling inside its own setter, so capabilities changing between this call and that read
    /// would still be rejected there. This removes the systematic case — a stored rate that is
    /// permanently out of range — not every possible ordering of an unsynchronized wrapper.
    /// </para>
    /// </remarks>
    public void HoldToCeiling()
    {
        var advertisedCeiling = MaximumHz;
        if (_requestedHz > advertisedCeiling)
        {
            RequestedHz = advertisedCeiling;
        }
    }

    /// <summary>
    /// The longest time <see cref="HoldToCurrentConfigurationCap"/> waits for the capability
    /// read before it refuses the start with <see cref="DeviceBusyException"/> (#547).
    /// </summary>
    /// <remarks>
    /// <para>
    /// An uncontended read takes approximately 1.1 s over USB on Core 1.9.1 (bench Nq1: 1,075 ms,
    /// 1,126 ms and 1,127 ms), nearly all of it the consumer swap of a text exchange
    /// (daqifi-core#900). A longer wait is almost always the operation lock: an SD card download
    /// holds it for all of its duration, which can be minutes.
    /// </para>
    /// <para>
    /// Five seconds, not less, because a time-out <i>refuses</i> the start. The limit must outlast
    /// Core's own handling of a device that is free but does not answer: the consumer swap
    /// (≈0.8 s) plus Core's 3,000 ms wait for the first reply, after which Core returns
    /// <c>null</c> and the start continues with a Warning, as it did before #547. A shorter limit
    /// would end that read first and refuse a start that works today. The margin also covers a
    /// slower WiFi exchange.
    /// </para>
    /// </remarks>
    public static readonly TimeSpan CapabilityRefreshTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Holds the rate about to be handed to <paramref name="coreDevice"/> under the cap the device
    /// will accept for the channel set enabled <i>right now</i>, re-reading its capability document
    /// first so that cap describes this configuration and not the one that existed at connect.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="HoldToCeiling"/> is not enough on its own, and the bench says so.
    /// <see cref="DeviceCapabilities.MaximumSampleRateHz"/> is the sampling ISR's absolute ceiling —
    /// 22000 Hz on the bench Nq1 (fw 3.7.2) — reachable only with almost nothing enabled. What the
    /// device will actually start is <c>streaming.current_max_rate_hz</c>, which moves with the
    /// enabled set: 3518 Hz on that board with all sixteen analog inputs on. Since firmware v3.5.0
    /// a start above it is refused outright with SCPI <c>-222</c> and nothing streams. Measured
    /// there: four seconds at 7036 Hz produced <b>zero</b> analog frames; the same run at 3518 Hz
    /// produced 11160. What a user sees is a session that records nothing — the failure #248/#255
    /// existed to remove.
    /// </para>
    /// <para>
    /// The re-read is the fix, not a refinement of it. Core reads the document once, inside
    /// <c>AbstractStreamingDevice.Connect</c>, and at that moment nothing is enabled — the bench board answers
    /// <c>current_max_rate_hz: 0</c> there. Zero is a real answer ("nothing to stream") which
    /// <c>SampleRateCap.Enforce</c> deliberately reads as "leave the rate alone", so the
    /// connect-time figure is not merely stale, it is inert. One text exchange here is also
    /// strictly fresher than re-reading on every channel toggle would be: this is the last moment
    /// before the rate leaves the app, so no toggle can get behind it.
    /// </para>
    /// <para>
    /// A device that publishes no document — every firmware below v3.5.0 — has said nothing about
    /// how its channel set affects the rate, so Core reports the board ceiling for it and this is a
    /// no-op. Nothing that starts today starts less often afterwards.
    /// </para>
    /// <para>
    /// The lowering is silent in the sense #255 settled on for the absolute ceiling: the rate is
    /// brought to one the hardware will run at rather than the session being refused. It is not
    /// invisible — <see cref="RunningHz"/> reads the lowered rate once the start
    /// succeeds, so the RATE chip shows what the session is really running at, and both figures are
    /// logged. <see cref="RequestedHz"/> keeps the rate that was set (#1254).
    /// </para>
    /// <para>
    /// <b>When the refresh brings nothing back.</b> Core answers <c>null</c> — it does not throw —
    /// for an unanswered query, an unparseable reply or a schema this parser does not know, and
    /// throws only for a device that is no longer connected or a cancelled read. Both outcomes are
    /// treated the same here and neither stops the start, except a read cancelled by the time limit
    /// below, which refuses it. Refusing to record over a failed read
    /// would newly block sessions that work today: the document is documented enrichment ("a device
    /// that cannot supply one is fully usable"), and the great majority of sessions run far below
    /// any cap. So the last figure the device stated is applied, the fact that it is not fresh is
    /// logged with the rate about to be used, and a device that then refuses the start has an
    /// explanation waiting in the log rather than none at all. This is exactly where the code stood
    /// before this method existed, so nothing regresses; it is simply the one case the cap cannot
    /// cover.
    /// </para>
    /// <para>
    /// <b>The read has a time limit (#547).</b> This runs on the thread that starts the session,
    /// and on the desktop and mobile heads that is the UI thread: the LOGGING toggle's setter.
    /// The read is a text exchange, so it must first get Core's operation lock, and an SD card
    /// download holds that lock for all of its duration. Without a limit, a start during an SD
    /// import froze the window until the download ended. So the read gets
    /// <see cref="CapabilityRefreshTimeout"/>. A read that does not finish in that time is
    /// cancelled and the start is <b>refused</b> with <see cref="DeviceBusyException"/>. It is not
    /// handled like the failed reads above, because here the device is not unable to describe
    /// itself, only busy: the last cap it stated is usually the inert connect-time zero, so a start
    /// sent now would carry the chosen rate unchecked, wait behind the download, and be refused by
    /// the firmware if the channel set cannot sustain it. The user would see LOGGING on and no
    /// samples. A refusal keeps the toggle off and says to try again when the operation ends.
    /// </para>
    /// <para>
    /// Must be called after the rate has been assigned to <paramref name="coreDevice"/> (Core
    /// enforces against its own live rate) and before streaming starts: the document read is a
    /// text-mode exchange, which pauses Core's protobuf consumer for its duration.
    /// </para>
    /// </remarks>
    public void HoldToCurrentConfigurationCap(CoreStreamingDevice coreDevice) =>
        HoldToCurrentConfigurationCap(coreDevice, busyDeadline: null);

    /// <param name="coreDevice">The device whose cap to read.</param>
    /// <param name="busyDeadline">
    /// A deadline the caller has already started for its own waits on the device, so the read
    /// shares it rather than adding another <see cref="CapabilityRefreshTimeout"/>; null for a
    /// read that starts its own.
    /// </param>
    public void HoldToCurrentConfigurationCap(CoreStreamingDevice coreDevice, CancellationTokenSource? busyDeadline)
    {
        ArgumentNullException.ThrowIfNull(coreDevice);

        // Whether this device publishes a document at all. Core's own gate — the same predicate
        // ReadCapabilityDocumentAsync consults before it sends anything — and deliberately NOT
        // "did we already have one": a v3.5.0+ board whose connect-time read also came back empty
        // has nothing cached either, and reading the cache as the support signal would file it as
        // legacy firmware and swallow the one warning that explains the refusal it is heading for.
        var deviceDescribesItself = coreDevice.Supports(DeviceFeature.CapabilityDocument);
        var readAnswered = false;
        using var ownTimeout = busyDeadline is null ? new CancellationTokenSource(CapabilityRefreshTimeout) : null;
        var refreshTimeout = busyDeadline ?? ownTimeout!;

        try
        {
            // Blocking here is the choice the surrounding handoff already makes — StartSdCardLogging
            // does the same with StartSdCardLoggingAsync — and Task.Run keeps Core's continuations
            // off the caller's synchronization context. The token is what bounds the block: Core
            // observes it while it waits for the operation lock and during the exchange (#547).
            var refreshToken = refreshTimeout.Token;
            readAnswered =
                Task.Run(() => coreDevice.ReadCapabilityDocumentAsync(refreshToken)).GetAwaiter().GetResult() != null;
        }
        catch (OperationCanceledException ex) when (refreshTimeout.IsCancellationRequested)
        {
            // Refused, not started against the last stated cap: that cap is usually the inert
            // connect-time zero, and a start queued behind the download at an unsustainable rate
            // is refused by the firmware after the download, leaving LOGGING on with no samples.
            // The caller reports the refusal and logs it; see DeviceBusyException.
            throw new DeviceBusyException(CapabilityRefreshTimeout, ex);
        }
        catch (Exception ex)
        {
            // The exception itself, not its Message: the type and stack are the whole reason a
            // failed refresh is worth logging, and Warning(Exception, string) keeps them in the
            // local log without raising a Sentry event.
            logger.Warning(
                ex, $"Could not read device {deviceName()}'s capability document before starting.");
        }

        if (!readAnswered && deviceDescribesItself)
        {
            logger.Warning(
                $"Device {deviceName()} did not supply a fresh capability document, so the rate " +
                $"its current channel set can sustain is unknown; starting at {coreDevice.SampleRateHz} Hz " +
                "against the last cap it stated. A device that refuses this start is refusing it for " +
                "that reason.");
        }

        // Core 2.0 removed EnforceStreamingFrequencyCap and caps the rate itself inside
        // StartStreaming. It is applied here first anyway, from the same two numbers, so the rate
        // the UI shows and the session records is the rate the device will run at, and the user is
        // told before the start rather than finding out from the file.
        var (cappedRateHz, adjustedFromHz) = SampleRateCap.Enforce(
            coreDevice.SampleRateHz, coreDevice.CurrentMaximumSampleRateHz);
        Volatile.Write(ref _startedHz, cappedRateHz);
        if (adjustedFromHz is not { } requestedRateHz)
        {
            return;
        }

        // The copy that Core sends, not StreamingFrequency: the next start caps the rate the user
        // set again, for the channels of that start (#1254).
        coreDevice.SampleRateHz = cappedRateHz;
        logger.Warning(
            $"Device {deviceName()} cannot stream at {requestedRateHz} Hz with the channels " +
            $"it has enabled; recording at {cappedRateHz} Hz instead.");
    }

    /// <summary>
    /// The sentence that tells the user a start lowered the rate they set (#980), for example "The
    /// 22 kHz you set is too fast for the enabled channels, so the device runs at 3.52 kHz."
    /// </summary>
    public static string DescribeLowered(int requestedHz, int actualHz) =>
        $"The {Daqifi.Desktop.Logger.DeviceLegendGroup.FormatFrequency(requestedHz)} you set is too fast " +
        $"for the enabled channels, so the device runs at {Daqifi.Desktop.Logger.DeviceLegendGroup.FormatFrequency(actualHz)}.";
}

using Daqifi.Core.Device;
using Daqifi.Core.Device.Capabilities;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Logger;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Desktop.Device;

/// <summary>
/// The streaming rate of one device: the rate that was requested, and the rate that the latest start
/// sent, which is lower when the enabled channels cannot sustain the request.
/// </summary>
/// <remarks>
/// <para>
/// There are two limits. The ceiling (<see cref="MaximumHz"/>) is what the board can do with almost
/// nothing enabled: 22000 Hz on an Nq1. The cap is what it can do with the channels that are enabled
/// now: 3518 Hz with all sixteen analog inputs. Firmware 3.5.0 and later refuses a start above the
/// cap (SCPI -222), and the session then has no samples.
/// </para>
/// <para>
/// A start lowers a copy and not the request. If it lowered the request, a later start with fewer
/// channels would run slower than it can (#1254).
/// </para>
/// </remarks>
/// <param name="capabilities">What the device says that it can do now.</param>
/// <param name="deviceName">The name of the device for the log.</param>
/// <param name="changed">Runs after <see cref="RequestedHz"/> changed, on the thread that changed it.</param>
internal sealed class StreamRate(
    Func<DeviceCapabilities> capabilities, IAppLogger logger, Func<string> deviceName, Action changed)
{
    /// <summary>
    /// How long a start waits for a busy device before it is refused with <see cref="DeviceBusyException"/>.
    /// An SD card download can hold the device for minutes (#547).
    /// </summary>
    /// <remarks>
    /// Not shorter: a device that is free but does not answer needs approximately 0.8 s for the change
    /// to text mode, and then Core waits 3 s for the reply. That start must go on, with a warning.
    /// </remarks>
    public static readonly TimeSpan BusyLimit = TimeSpan.FromSeconds(5);

    private int _requestedHz = AbstractStreamingDevice.DefaultStreamingFrequency;

    /// <summary>The rate that the latest start sent. Zero before the first start.</summary>
    private int _startedHz;

    /// <summary>
    /// The highest rate that the device says it can run at. It changes: Core first has a value from its
    /// board table, and then the value that the device reports. At least 1, as in Core.
    /// </summary>
    public int MaximumHz => Math.Max(1, capabilities().MaximumSampleRateHz);

    /// <summary>
    /// The rate that the user or a profile set, held to 1 to <see cref="MaximumHz"/>. Core throws for a
    /// rate outside that range, so such a rate would stop the next start. A profile file can hold one.
    /// </summary>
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

            if (_requestedHz != clamped)
            {
                _requestedHz = clamped;
                changed();
            }
        }
    }

    /// <summary>The rate that the device runs at: the rate of its start while it streams, else the request.</summary>
    public int RunningHz(bool isStreaming)
    {
        var started = Volatile.Read(ref _startedHz);
        return isStreaming && started > 0 ? started : RequestedHz;
    }

    /// <summary>Lowers the request to the ceiling that the device reports now.</summary>
    /// <remarks>
    /// Core's thread runs this while the UI thread can set a rate. So it writes the ceiling and never a
    /// rate that it read before: that would undo a rate set in between.
    /// </remarks>
    public void HoldToCeiling()
    {
        var ceiling = MaximumHz;
        if (_requestedHz > ceiling)
        {
            RequestedHz = ceiling;
        }
    }

    /// <summary>
    /// Gives <paramref name="coreDevice"/> the rate for a start: the request, or the cap for the
    /// channels that are enabled now if that is lower.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The cap must be read again here. At the connect no channel is enabled, and the device then
    /// reports a cap of 0, which Core takes as "no cap". Do it before the stream starts, because the
    /// read is a text exchange and stops the decode of frames.
    /// </para>
    /// <para>
    /// A device that is busy refuses the start. A read that fails or brings nothing does not: a device
    /// with no capability document (firmware before 3.5.0) works, and the last cap applies.
    /// </para>
    /// <para>This blocks the calling thread.</para>
    /// </remarks>
    /// <param name="busyDeadline">
    /// Ends after <see cref="BusyLimit"/>. A start that also waits for something else uses one deadline
    /// for both, because both waits are for the same busy device.
    /// </param>
    /// <exception cref="DeviceBusyException"><paramref name="busyDeadline"/> ended before the read.</exception>
    public void PrepareStart(CoreStreamingDevice coreDevice, CancellationTokenSource busyDeadline)
    {
        HoldToCeiling();
        coreDevice.SampleRateHz = RequestedHz;
        ReadCapabilities(coreDevice, busyDeadline);

        // Core's own start applies the same cap. It is applied here first, so that the app shows and
        // records the rate that the device runs at.
        var (cappedHz, adjustedFromHz) = SampleRateCap.Enforce(
            coreDevice.SampleRateHz, coreDevice.CurrentMaximumSampleRateHz);
        Volatile.Write(ref _startedHz, cappedHz);
        if (adjustedFromHz is { } requestedHz)
        {
            coreDevice.SampleRateHz = cappedHz;
            logger.Warning(
                $"Device {deviceName()} cannot stream at {requestedHz} Hz with the channels " +
                $"it has enabled; recording at {cappedHz} Hz instead.");
        }
    }

    private void ReadCapabilities(CoreStreamingDevice coreDevice, CancellationTokenSource busyDeadline)
    {
        var answered = false;
        try
        {
            // Task.Run keeps Core's continuations off the caller's synchronization context, which waits here.
            var token = busyDeadline.Token;
            answered = Task.Run(() => coreDevice.ReadCapabilityDocumentAsync(token)).GetAwaiter().GetResult() != null;
        }
        catch (OperationCanceledException ex) when (busyDeadline.IsCancellationRequested)
        {
            throw new DeviceBusyException(BusyLimit, ex);
        }
        catch (Exception ex)
        {
            logger.Warning(ex, $"Could not read device {deviceName()}'s capability document before starting.");
        }

        // Ask Core's firmware rule and not the last document: a device whose read at the connect also
        // failed has no document, but it owes one.
        if (!answered && coreDevice.Supports(DeviceFeature.CapabilityDocument))
        {
            logger.Warning(
                $"Device {deviceName()} did not supply a fresh capability document, so the rate " +
                $"its current channel set can sustain is unknown; starting at {coreDevice.SampleRateHz} Hz " +
                "against the last cap it stated. A device that refuses this start is refusing it for " +
                "that reason.");
        }
    }

    /// <summary>
    /// The sentence that tells the user a start lowered the rate they set (#980), for example "The
    /// 22 kHz you set is too fast for the enabled channels, so the device runs at 3.52 kHz."
    /// </summary>
    public static string DescribeLowered(int requestedHz, int actualHz) =>
        $"The {DeviceLegendGroup.FormatFrequency(requestedHz)} you set is too fast " +
        $"for the enabled channels, so the device runs at {DeviceLegendGroup.FormatFrequency(actualHz)}.";
}

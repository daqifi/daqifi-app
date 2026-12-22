using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Desktop.Device;

/// <summary>
/// The digital pins of one device as outputs: their direction, level and PWM. Holds the PWM frequency,
/// which all pins of a board share.
/// </summary>
/// <param name="currentDevice">The Core device in use now, or null.</param>
/// <param name="execute">
/// Runs a command for a target on the Core device. Logs an error and does not throw. Returns whether
/// Core took the command.
/// </param>
/// <param name="deviceName">The name of the device for the log.</param>
/// <param name="frequencyChanged">Announces <see cref="PwmFrequencyHz"/>.</param>
internal sealed class DigitalOutputs(
    Func<CoreStreamingDevice?> currentDevice,
    Func<string, string, Action<CoreStreamingDevice>, bool> execute,
    ParkedCommandFollower parkedCommands,
    IAppLogger logger,
    Func<string> deviceName,
    Action frequencyChanged)
{
    private const int DEFAULT_PWM_FREQUENCY_HZ = 1000;

    private int _pwmFrequencyHz = DEFAULT_PWM_FREQUENCY_HZ;

    public void SetOutputValue(IChannel channel, double value)
    {
        if (channel.Type != ChannelType.Digital)
        {
            return;
        }

        var sent = ExecuteDioCommand(channel, "drive output",
            (coreDevice, coreChannel) => coreDevice.SetDioValue(coreChannel, value >= 0.5));

        // Core sends in order, so a parked PWM disable handed over before this goes out first, and
        // its output reset must not undo this level; see DigitalChannel.OnPwmCommandLanded.
        if (sent && channel is DigitalChannel digital)
        {
            digital.NoteOutputCommand();
        }
    }

    public void SetDirection(IChannel channel, ChannelDirection direction)
    {
        if (channel.Type != ChannelType.Digital)
        {
            return;
        }

        var sent = ExecuteDioCommand(channel, "set direction",
            (coreDevice, coreChannel) => coreDevice.SetDioDirection(coreChannel, direction));

        // Parked behind another operation: the drawer shows the pin's state again once it lands.
        // See ParkedCommandFollower.
        if (sent && channel is DigitalChannel digital)
        {
            parkedCommands.Follow([digital], nameof(DigitalChannel.Direction),
                pin => pin.CoreChannel.Direction == direction, _ => digital.RefreshCommandedState());
        }
    }

    public void SetPwmEnabled(IChannel channel, bool enabled)
    {
        if (channel.Type != ChannelType.Digital)
        {
            return;
        }

        var dutyCyclePercent = channel.PwmDutyCyclePercent;
        var frequencyHz = PwmFrequencyHz;
        var outputCommandsBefore = (channel as DigitalChannel)?.OutputCommands ?? 0;

        var sent = ExecuteDioCommand(channel, enabled ? "enable PWM" : "disable PWM", (coreDevice, coreChannel) =>
        {
            if (enabled)
            {
                // A frequency stored before this device's floor was known (set while
                // disconnected, or before the capability document arrived) can sit below it, and
                // Core 1.10.0 refuses that, which stopped the enable at this step with the error
                // only in the log (issue #584). Raise it to the floor, and show the raised value.
                var floorHz = coreDevice.PwmFrequencyFloorHz;
                if (frequencyHz < floorHz)
                {
                    logger.Information(
                        $"PWM frequency {frequencyHz} Hz is below device {deviceName()}'s floor of " +
                        $"{floorHz} Hz; using {floorHz} Hz.");
                    frequencyHz = floorHz;
                    _pwmFrequencyHz = floorHz;
                    frequencyChanged();
                }

                // Core-documented call order: duty, then the shared frequency, then enable
                // (issue #664). Duty and frequency are resent on every enable so the device
                // runs exactly what the UI shows — a device keeps its PWM state across host
                // disconnects, so the session bookkeeping alone cannot be trusted.
                coreDevice.SetPwmDutyCycle(coreChannel, dutyCyclePercent);
                coreDevice.SetPwmFrequency(frequencyHz);
                coreDevice.SetPwmEnabled(coreChannel, true);
            }
            else
            {
                coreDevice.SetPwmEnabled(coreChannel, false);
            }
        });

        // Parked behind another operation; see ParkedCommandFollower.
        if (sent && channel is DigitalChannel digital)
        {
            parkedCommands.Follow([digital], nameof(DigitalChannel.IsPwmEnabled),
                pin => pin.CoreChannel.IsPwmEnabled == enabled,
                _ => digital.OnPwmCommandLanded(enabled, outputCommandsBefore));
        }
    }

    public void SetPwmDutyCycle(IChannel channel, int dutyCyclePercent)
    {
        if (channel.Type != ChannelType.Digital)
        {
            return;
        }

        var sent = ExecuteDioCommand(channel, "set PWM duty cycle",
            (coreDevice, coreChannel) => coreDevice.SetPwmDutyCycle(coreChannel, dutyCyclePercent));

        // Parked behind another operation; see ParkedCommandFollower.
        if (sent && channel is DigitalChannel digital)
        {
            parkedCommands.Follow([digital], nameof(DigitalChannel.PwmDutyCyclePercent),
                pin => pin.CoreChannel.PwmDutyCyclePercent == dutyCyclePercent, _ => digital.RefreshCommandedState());
        }
    }

    public int PwmFrequencyHz
    {
        get => _pwmFrequencyHz;
        set
        {
            // The device's own floor, not the fixed 6 Hz: Core 1.10.0 refuses a value below the
            // floor a firmware 3.9.0 device advertises, and the refusal reached only the log
            // (issue #584). Clamping here snaps the bound control to a value the device accepts.
            var clamped = Math.Clamp(value, PwmFrequencyFloorHz, CoreStreamingDevice.MaximumPwmFrequencyHz);
            if (_pwmFrequencyHz != clamped)
            {
                _pwmFrequencyHz = clamped;
                execute("set PWM frequency", $"device {deviceName()}",
                    coreDevice => coreDevice.SetPwmFrequency(clamped));
            }

            // Always notify so an out-of-range edit snaps the bound control back.
            frequencyChanged();
        }
    }

    public int PwmFrequencyFloorHz => currentDevice()?.PwmFrequencyFloorHz ?? CoreStreamingDevice.MinimumPwmFrequencyHz;

    /// <summary>
    /// Runs a Core DIO command against the wrapped Core channel, with the same
    /// log-and-no-op-when-unavailable semantics as <c>ExecuteDeviceCommand</c> of the device.
    /// </summary>
    /// <returns>Whether the command was handed to Core without an error.</returns>
    private bool ExecuteDioCommand(
        IChannel channel,
        string operation,
        Action<CoreStreamingDevice, Daqifi.Core.Channel.IDigitalChannel> command)
    {
        if (channel is not DigitalChannel digitalChannel)
        {
            logger.Warning($"Ignored {operation} for {channel.Name}: not a digital channel wrapper.");
            return false;
        }

        return execute(operation, $"digital channel {channel.Name}",
            coreDevice => command(coreDevice, digitalChannel.CoreChannel));
    }
}

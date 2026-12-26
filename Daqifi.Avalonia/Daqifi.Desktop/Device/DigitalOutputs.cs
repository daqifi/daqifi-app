using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Common.Loggers;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
using ChannelType = Daqifi.Core.Channel.ChannelType;
using CoreDigitalChannel = Daqifi.Core.Channel.IDigitalChannel;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Desktop.Device;

/// <summary>
/// The digital pins of one device as outputs: their direction, level and PWM. Holds the PWM frequency,
/// which all pins of a board share.
/// </summary>
/// <remarks>
/// Each method does nothing for a channel that is not digital. Core can hold a command until another
/// operation ends. The app then shows the state of the pin again when the command has gone out
/// (<see cref="ParkedCommandFollower"/>).
/// </remarks>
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
    private int _pwmFrequencyHz = CoreStreamingDevice.DefaultPwmFrequencyHz;

    /// <summary>
    /// The lowest frequency that the device takes. Firmware 3.9.0 and later reports its own. Core
    /// refuses a lower one, and the user does not see that error (#584).
    /// </summary>
    public int PwmFrequencyFloorHz => currentDevice()?.PwmFrequencyFloorHz ?? CoreStreamingDevice.MinimumPwmFrequencyHz;

    public int PwmFrequencyHz
    {
        get => _pwmFrequencyHz;
        set
        {
            var clamped = Math.Clamp(value, PwmFrequencyFloorHz, CoreStreamingDevice.MaximumPwmFrequencyHz);
            if (_pwmFrequencyHz != clamped)
            {
                _pwmFrequencyHz = clamped;
                execute("set PWM frequency", $"device {deviceName()}",
                    coreDevice => coreDevice.SetPwmFrequency(clamped));
            }

            // Always, also when nothing changed. KeptNumber puts the text of the box right.
            frequencyChanged();
        }
    }

    public void SetOutputValue(IChannel channel, double value)
    {
        (channel as DigitalChannel)?.NoteOutputLevel();
        var pin = Send(channel, "drive output", (coreDevice, corePin) => coreDevice.SetDioValue(corePin, value >= 0.5));

        // Core sends in order, so a parked PWM disable handed over before this goes out first, and
        // its output reset must not undo this level; see DigitalChannel.OnPwmCommandLanded.
        pin?.NoteOutputCommand();
    }

    public void SetDirection(IChannel channel, ChannelDirection direction)
    {
        if (Send(channel, "set direction", (coreDevice, corePin) =>
            {
                if (direction == ChannelDirection.Output)
                {
                    // The board keeps the last level of a pin while it is an input, also when the app
                    // disconnects, and drives it as soon as the pin is an output. So the level that the
                    // app shows goes first.
                    coreDevice.SetDioValue(corePin, channel.IsDigitalOn);
                }

                coreDevice.SetDioDirection(corePin, direction);
            }) is { } pin)
        {
            if (direction == ChannelDirection.Output)
            {
                pin.NoteOutputCommand();
            }

            parkedCommands.Follow([pin], nameof(DigitalChannel.Direction),
                p => p.CoreChannel.Direction == direction, _ => pin.RefreshCommandedState());
        }
    }

    public void SetPwmDutyCycle(IChannel channel, int dutyCyclePercent)
    {
        if (Send(channel, "set PWM duty cycle",
                (coreDevice, corePin) => coreDevice.SetPwmDutyCycle(corePin, dutyCyclePercent)) is { } pin)
        {
            parkedCommands.Follow([pin], nameof(DigitalChannel.PwmDutyCyclePercent),
                p => p.CoreChannel.PwmDutyCyclePercent == dutyCyclePercent, _ => pin.RefreshCommandedState());
        }
    }

    public void SetPwmEnabled(IChannel channel, bool enabled)
    {
        var dutyCyclePercent = channel.PwmDutyCyclePercent;
        var outputCommandsBefore = (channel as DigitalChannel)?.OutputCommands ?? 0;

        if (Send(channel, enabled ? "enable PWM" : "disable PWM", (coreDevice, corePin) =>
            {
                if (enabled)
                {
                    RaiseFrequencyToFloor(coreDevice.PwmFrequencyFloorHz);

                    // Core's order: duty cycle, frequency, enable. Always give Core all three: the board
                    // keeps its PWM state after a disconnect, and Core knows if it must send the frequency.
                    coreDevice.SetPwmDutyCycle(corePin, dutyCyclePercent);
                    coreDevice.SetPwmFrequency(_pwmFrequencyHz);
                }

                coreDevice.SetPwmEnabled(corePin, enabled);
            }) is { } pin)
        {
            pin.NotePwmCommand(enabled);
            parkedCommands.Follow([pin], nameof(DigitalChannel.IsPwmEnabled),
                p => p.CoreChannel.IsPwmEnabled == enabled,
                _ => pin.OnPwmCommandLanded(enabled, outputCommandsBefore));
        }
    }

    /// <summary>
    /// Makes the board and the screen agree after a reconnect that the user did not see. The board
    /// keeps its outputs, but a command from around the drop can be lost, so this sends again what the
    /// app shows.
    /// </summary>
    /// <remarks>
    /// It never sends PWM ON. The board can have restarted in the meantime, for example because a
    /// person cut its power to stop a motor, and Core does not report that. The app then shows PWM as
    /// on until the user switches it off. A level does not drive a pin that the board has as an input,
    /// which each pin is after a restart.
    /// </remarks>
    public void SendAgain(IReadOnlyList<DigitalChannel> pins)
    {
        foreach (var pin in pins)
        {
            if (pin.IsPwmKeptOn)
            {
                SetPwmDutyCycle(pin, pin.PwmDutyCyclePercent);
            }
            else
            {
                if (pin.CanRepeatPwmOff)
                {
                    SetPwmEnabled(pin, false);
                }

                if (pin.HasOutputLevel)
                {
                    SetOutputValue(pin, pin.IsDigitalOn ? 1 : 0);
                }
            }

            // The status of the new connection can have changed the direction.
            pin.RefreshCommandedState();
        }

        if (pins.Any(pin => pin.IsPwmKeptOn))
        {
            execute("set PWM frequency", $"device {deviceName()}",
                coreDevice => coreDevice.SetPwmFrequency(_pwmFrequencyHz));
        }
    }

    /// <summary>
    /// Corrects a frequency that was set before the floor of this device was known, for example while
    /// it was not connected.
    /// </summary>
    private void RaiseFrequencyToFloor(int floorHz)
    {
        if (_pwmFrequencyHz >= floorHz)
        {
            return;
        }

        logger.Information(
            $"PWM frequency {_pwmFrequencyHz} Hz is below device {deviceName()}'s floor of " +
            $"{floorHz} Hz; using {floorHz} Hz.");
        _pwmFrequencyHz = floorHz;
        frequencyChanged();
    }

    /// <summary>Sends a command for a pin. Returns the pin if Core took the command, else null.</summary>
    private DigitalChannel? Send(
        IChannel channel, string operation, Action<CoreStreamingDevice, CoreDigitalChannel> command)
    {
        if (channel.Type != ChannelType.Digital)
        {
            return null;
        }

        if (channel is not DigitalChannel pin)
        {
            logger.Warning($"Ignored {operation} for {channel.Name}: not a digital channel wrapper.");
            return null;
        }

        return execute(operation, $"digital channel {channel.Name}", coreDevice => command(coreDevice, pin.CoreChannel))
            ? pin
            : null;
    }
}

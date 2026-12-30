using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Helpers;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// The button of the board puts it in standby, and over USB it stays connected. It refuses each
/// start until it gets a power-on. Only the phone sent one, so on the computer STOP and START, which
/// the Live Graph tells the user to do, never helped.
/// </summary>
public sealed class StartWakesTheBoardTests
{
    private const string ExFatEntry = "[SD] Unsupported filesystem (type=0) - reformat as FAT32";

    private const string RefusalEntry =
        "[SD] STR:START refused: the write arm was torn down before the file opened (SD now state=INIT mode=NONE) - retry";

    private const string FallbackEntry =
        "SD unavailable - streaming interface was 2 (SD); falling back to USB so the stream still has somewhere to go (#759)";

    private static readonly string PowerOn = ScpiMessageProducer.TurnDeviceOn.Data;
    private const string PowerQuestion = "SYSTem:POWer:STATe?";

    [Fact]
    public void Each_stream_start_sends_the_power_on_first()
    {
        // Not usb: over USB, Core asks about the SD card in the connect, which this device does not have.
        using var device = new CoreBackedBenchDevice(analogInputs: 1);

        device.InitializeStreaming();
        device.StopStreaming();
        device.InitializeStreaming();

        Assert.Equal([PowerOn, "start", PowerOn, "start"], PowerOnsAndStarts(device));
    }

    [Fact]
    public void A_log_on_the_SD_card_sends_the_power_on_first()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 1, usb: true, answersErrorQueue: true);
        device.AddChannel(device.AddAnalogInput(0, "AI0"));
        device.SwitchMode(DeviceMode.LogToDevice);

        device.StartSdCardLogging();

        Assert.Equal([PowerOn, "start"], PowerOnsAndStarts(device));
    }

    /// <summary>
    /// The board takes the power-on at once, but it refuses a start until it is awake (measured on an
    /// Nq1, firmware 3.10.0: refused after 0.5 s, taken after 1 s). The first start gave no data then.
    /// </summary>
    [Fact]
    public void A_stream_start_waits_until_the_board_is_awake()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 1);
        device.StandbyAnswers = 3;

        device.InitializeStreaming();

        Assert.True(device.IsStreaming);
        Assert.Equal(
            [PowerQuestion, PowerOn, PowerQuestion, PowerQuestion, PowerQuestion, PowerOn, "start"],
            PowerCommandsAndStarts(device));
    }

    /// <summary>In standby the board can refuse the settings of a stream, so they go out after it is awake.</summary>
    [Fact]
    public void The_settings_of_a_stream_go_out_after_the_board_is_awake()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 1);
        device.StandbyAnswers = 2;

        device.InitializeStreaming();

        var sent = device.Sent.ToList();
        Assert.True(sent.LastIndexOf(PowerQuestion) < sent.IndexOf(ScpiMessageProducer.SetProtobufStreamFormat.Data));
    }

    [Fact]
    public void A_log_on_the_SD_card_waits_until_the_board_is_awake()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 1, usb: true, answersErrorQueue: true);
        device.AddChannel(device.AddAnalogInput(0, "AI0"));
        device.SwitchMode(DeviceMode.LogToDevice);
        device.StandbyAnswers = 2;

        device.StartSdCardLogging();

        Assert.Equal(
            [PowerQuestion, PowerOn, PowerQuestion, PowerQuestion, PowerOn, "start"],
            PowerCommandsAndStarts(device));
    }

    /// <summary>
    /// The time to wake is not a part of the 5 s that a start waits for another operation. With it, the
    /// question for the highest rate had too little time left, and the log did not start (review of PR #1644).
    /// </summary>
    [Fact]
    public void A_log_on_the_SD_card_starts_after_a_slow_wake()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 1, usb: true, answersErrorQueue: true);
        // With this firmware, the start asks for the capability document. This board never answers that.
        device.Core.UpdateMetadataForTest(metadata => metadata with { PartNumber = "Nq1", FirmwareVersion = "3.10.0" });
        device.AddChannel(device.AddAnalogInput(0, "AI0"));
        device.SwitchMode(DeviceMode.LogToDevice);
        device.StandbyAnswers = 7;

        device.StartSdCardLogging();

        Assert.True(device.IsLoggingToSdCard);
        Assert.Equal("start", PowerCommandsAndStarts(device).Last());
    }

    /// <summary>
    /// Right after standby, the board often refuses the log, because it cannot open its card yet. The
    /// user saw a message about the card, and a second press worked (#1641).
    /// </summary>
    [Fact]
    public void A_log_that_is_refused_after_standby_is_started_once_more()
    {
        using var device = CardLogDevice(standbyAnswers: 2, refusedStarts: 1);
        var retriesSeen = new List<bool>();
        device.AfterSend = command => { if (IsStart(command)) { retriesSeen.Add(device.IsRetryingSdCardLog); } };

        device.StartSdCardLogging();

        Assert.True(device.IsLoggingToSdCard);
        Assert.Equal([false, true], retriesSeen);
        Assert.False(device.IsRetryingSdCardLog);
    }

    /// <summary>A missing or a full card refuses each start, and the user must hear that.</summary>
    [Fact]
    public void A_log_that_is_refused_twice_is_reported()
    {
        using var device = CardLogDevice(standbyAnswers: 2, refusedStarts: int.MaxValue);

        Assert.Throws<SdCardLogStartRefusedException>(device.StartSdCardLogging);

        Assert.Equal(2, device.Sent.Count(IsStart));
        Assert.False(device.IsLoggingToSdCard);
        Assert.False(device.IsRetryingSdCardLog);
    }

    [Fact]
    public void A_board_that_was_on_gets_one_start_of_the_log()
    {
        using var device = CardLogDevice(standbyAnswers: 0, refusedStarts: 1);

        Assert.Throws<SdCardLogStartRefusedException>(device.StartSdCardLogging);

        Assert.Equal(1, device.Sent.Count(IsStart));
    }

    /// <summary>
    /// #1653: the refusal gives no reason, but the board's log can. Only the newest entry that says something about the card
    /// counts. The first two are of firmware 3.10.0: with an exFAT card, and with a card that it could not mount.
    /// </summary>
    [Theory]
    [InlineData(ExFatEntry + "\n" + RefusalEntry + "\nSCPI Error -200: Execution error", true)]
    [InlineData("[SD] Mount failed after 10 attempts - check SD card is FAT32 formatted\n"
                + "[SD] SD disabled - re-run SYST:STOR:SD:ENAble 1 after inserting/fixing the card\n" + FallbackEntry + "\n"
                + RefusalEntry + "\nSCPI Error -200: Execution error", false)]
    [InlineData(ExFatEntry + "\n" + RefusalEntry, true)]
    [InlineData(ExFatEntry + "\n" + RefusalEntry + "\n" + RefusalEntry, true)]
    [InlineData(ExFatEntry + "\n" + FallbackEntry + "\n" + RefusalEntry + "\nWSPI tx add fail: sz=8 n=7 +2 unlogged", true)]
    [InlineData(ExFatEntry + "\n[SD] Mount failed after 10 attempts\n" + RefusalEntry, false)]
    [InlineData(ExFatEntry + "\nSD - No SD card detected\n" + RefusalEntry, false)]
    [InlineData(ExFatEntry + "\n[SD] STR:START refused: another reason", false)]
    [InlineData(RefusalEntry, false)]
    [InlineData("[SD] Unsupported filesystem (type=0) - reformat as FAT32", true)]
    [InlineData("[WIFI] started\n[SD] Unsupported filesystem (type=0) - reformat as FAT32", true)]
    [InlineData("[SD] Unsupported filesystem (type=0) - reformat as FAT32\n[SD] Mount failed after 10 attempts", false)]
    [InlineData("[SD] Mount failed after 10 attempts", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void A_refused_log_says_when_the_board_cannot_read_the_card(string? deviceLog, bool notReadable)
    {
        using var device = CardLogDevice(standbyAnswers: 0, refusedStarts: 1);
        device.DeviceLog = deviceLog;

        var refusal = Assert.ThrowsAny<SdCardLogStartRefusedException>(device.StartSdCardLogging);

        Assert.Equal(notReadable, refusal is SdCardNotReadableException);
        Assert.False(device.IsLoggingToSdCard);
        Assert.False(device.IsStreaming);
    }

    /// <summary>
    /// The entries have no time. When the board refuses this start and logs nothing, the last entry is still the one about an
    /// earlier card. So the text does not say that this card has the wrong format, and it does not tell the user to format a good one.
    /// </summary>
    [Fact]
    public void An_old_last_entry_and_a_silent_refusal_do_not_tell_the_user_to_format_a_good_card()
    {
        using var device = CardLogDevice(standbyAnswers: 0, refusedStarts: 1);
        device.DeviceLog = "[SD] Unsupported filesystem (type=0) - reformat as FAT32";

        var text = FailureText.Describe(Assert.ThrowsAny<SdCardLogStartRefusedException>(device.StartSdCardLogging));

        Assert.Contains("possibly has a format", text);
        Assert.Contains("If it is FAT32 already,", text);
        Assert.True(text.IndexOf("look at its format", StringComparison.Ordinal) is >= 0 and var look
                    && look < text.IndexOf("format the card as FAT32", StringComparison.Ordinal));
    }

    /// <summary>The user leaves the app or the device, so nothing more is asked.</summary>
    [Fact]
    public void A_refused_log_asks_for_no_reason_when_the_user_leaves()
    {
        using var device = CardLogDevice(standbyAnswers: 0, refusedStarts: 1);
        device.MayRetrySdCardLog = false;

        Assert.Throws<SdCardLogStartRefusedException>(device.StartSdCardLogging);

        Assert.DoesNotContain(ScpiMessageProducer.GetSystemLog.Data, device.Sent);
    }

    private static CoreBackedBenchDevice CardLogDevice(int standbyAnswers, int refusedStarts)
    {
        var device = new CoreBackedBenchDevice(analogInputs: 1, usb: true, answersErrorQueue: true);
        device.AddChannel(device.AddAnalogInput(0, "AI0"));
        device.SwitchMode(DeviceMode.LogToDevice);
        device.StandbyAnswers = standbyAnswers;
        device.RefusedStarts = refusedStarts;
        return device;
    }

    private static bool IsStart(string command) => command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal);

    /// <summary>A board that does not wake gets the start all the same, as before, and the graph says that no data comes.</summary>
    [Fact]
    public void A_board_that_does_not_wake_is_started_in_the_end()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 1);
        device.StandbyAnswers = int.MaxValue;

        device.InitializeStreaming();

        Assert.Equal("start", PowerCommandsAndStarts(device).Last());
    }

    private static IEnumerable<string> PowerCommandsAndStarts(CoreBackedBenchDevice device) => device.Sent
        .Select(command => command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal) ? "start" : command)
        .Where(command => command == PowerOn || command == PowerQuestion || command == "start");

    private IEnumerable<string> PowerOnsAndStarts(CoreBackedBenchDevice device) => device.Sent
        .Select(command => command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal) ? "start" : command)
        .Where(command => command == PowerOn || command == "start");
}

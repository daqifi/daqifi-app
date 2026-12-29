using System.Reflection;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Communication.Consumers;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Helpers;
using Xunit;

namespace Daqifi.Avalonia.Tests.Helpers;

/// <summary>
/// What the user reads for each state of the exceptions that Daqifi.Core throws for a command (#1439).
/// Each text says if the command had an effect, where Core knows it, and what to do next.
/// </summary>
public sealed class FailureTextTests
{
    private const string Command = "SYSTem:StartStreamData 100";
    private const string Refusal = "-200,\"Execution error\"";

    private const string PowerCycle =
        " Try again. If that does not help, switch the device off and then on, and connect to it again.";

    private const string Refused = "The device refused the command, so the command had no effect." + PowerCycle;
    private const string NotSent = "The app could not send the command. Check the device connection and try again.";
    private const string NotConfirmed =
        "The device did not confirm the command, so the app does not know if the command took effect." + PowerCycle;
    private const string StillBusy =
        "The device is still busy with an earlier operation, so the app did not send the command. Wait a few seconds " +
        "and try again. If that does not help, disconnect the device and connect it again.";
    private const string CardBusy =
        "The SD card in the device can still be busy. Wait a few seconds and try again. If that does not help, " +
        "disconnect the device and connect it again.";
    private const string CardError = "The device could not complete the operation on its SD card." + PowerCycle;

    private static readonly (string State, Exception Error, string Text)[] States =
    [
        ("refused with a code", new DeviceCommandFailedException(Command, -200, Refusal), Refused),
        // Core makes this state for a pulse measurement only, which the app does not use yet.
        ("Refused", Made("Refused", Command, -200, Refusal, "Only some terminals can count."), Refused),
        ("an answer of 0, no error", new DeviceCommandFailedException(Command, 0, "0,\"No error\""), NotConfirmed),
        ("an answer with no code", new DeviceCommandFailedException(Command, "ERROR"), NotConfirmed),
        ("no answer", new DeviceCommandFailedException(Command), NotConfirmed),
        ("Unconfirmed, no answer", Made("Unconfirmed", Command, null), NotConfirmed),
        ("Unconfirmed, an answer that cannot be read", Made("Unconfirmed", Command, "?"), NotConfirmed),
        // Core knows that this command had no effect, but it says so only in its message.
        ("Contradicted", Made("Contradicted", Command, "reports that it is not streaming", "0"), NotConfirmed),
        // Core says this only in its message too. Only StartStreamingAsync gives it, and the app does not
        // use that: it asks the board itself and says StartRefusedWithoutAnswer.
        ("StreamOwnerUnknown", Made("StreamOwnerUnknown", Command), NotConfirmed),
        ("NotSent, the error queue did not answer", Made("NotSent", Command, new TimeoutException("queue")), NotSent),
        ("NotSent, too many commands wait", Made("NotSent", Command, new InvalidOperationException("backlog")), NotSent),
        ("a refusal at the connect", new ScpiInitializationErrorException("init", [Refusal], Refusal), Refused),
        ("the reader still waits", new ConsumerThreadNotExitedException("reader"), StillBusy),
        ("the writer still waits", new ProducerThreadNotExitedException("writer"), StillBusy),

        ("the card is busy", new SdCardBusyException([]), CardBusy),
        ("a download holds the card", new SdCardBusyException("A previous SD card download is still in flight"), CardBusy),
        ("another program uses the card", new SdCardInUseByOtherClientException(),
            "Another program streams or records on the device, so the app did not use the SD card. Let that end, or stop " +
            "it in that program, then try again."),
        ("another program streams, so a start was not sent", new DeviceInUseByOtherClientException(Command),
            AbstractStreamingDevice.StartRefusedForAnotherProgram),
        ("no card", new SdCardNotPresentException([]), "No SD card is installed in the device. Insert a card and try again."),
        ("not by USB", new SdCardRequiresUsbException("usb"), "Logging to the SD card works only when the device is connected by USB."),
        ("the log start is refused", new SdCardLogStartRefusedException("log.bin", [Refusal]),
            "The device refused to start the log, so it does not record. Make sure that the SD card is installed and has " +
            "free space, and try again. If that does not help, try a lower sample rate."),
        ("the card is not readable", new SdCardNotReadableException(new SdCardLogStartRefusedException("log.bin", [Refusal])),
            "The device refused to start the log, so it does not record. The SD card possibly has a format that the device cannot " +
            "read: it needs FAT32, and many large cards are sold as exFAT. Put the card in a computer and look at its format. If it " +
            "is not FAT32, copy the recordings to the computer, then format the card as FAT32. Formatting erases the card. If it is " +
            "FAT32 already, make sure that it has free space, or try a different card."),
        ("an SD card error with no type", new SdCardOperationException("list failed", [], Refusal), CardError),
        ("a file system error", new SdCardFilesystemException([], Refusal, Refusal), CardError),
        ("no directory", new SdCardDirectoryNotFoundException([], null, "[Error:5]", null), CardError),
        ("no file", new SdCardFileNotFoundException("log.bin", -256, [], null), CardError),
        ("a list that did not end", new SdCardListIncompleteException([]), CardError),
        ("an empty download", new SdCardEmptyTransferException("log.bin"), CardError),
        ("a download with no end", new SdCardAmbiguousTransferException("log.bin", 1), CardError),
        ("a short download", new SdCardTruncatedTransferException("log.bin", 2, 1), CardError),
        ("a read error", new SdCardTransferErrorException("log.bin", 1), CardError),
        ("a stalled download", new SdCardTransferStalledException("log.bin", 0, SdCardTransferStallReason.NoDataReceived, null, null), CardError),
    ];

    public static TheoryData<string> StateNames => [.. States.Select(row => row.State)];

    [Theory]
    [MemberData(nameof(StateNames))]
    public void Each_state_of_a_Core_exception_has_its_text(string state)
    {
        var (_, error, text) = Assert.Single(States, row => row.State == state);

        Assert.Equal(text, FailureText.Describe(error));
        Assert.Equal(text, FailureText.DescribeWithDetails(error));
    }

    /// <summary>A type or a factory method that a later Core adds fails here, so that it gets a row.</summary>
    [Fact]
    public void The_table_has_each_type_and_each_factory_method_of_Core()
    {
        var types = typeof(SdCardOperationException).Assembly.GetTypes()
            .Where(type => type.IsAssignableTo(typeof(SdCardOperationException)) || type.IsAssignableTo(typeof(DeviceCommandFailedException)));
        Assert.Empty(types.Except(States.Select(row => row.Error.GetType())));

        var factories = typeof(DeviceCommandFailedException)
            .GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(method => method.ReturnType == typeof(DeviceCommandFailedException))
            .Select(method => method.Name);
        Assert.Equal(["Contradicted", "NotSent", "Refused", "StreamOwnerUnknown", "Unconfirmed"], factories.Order());
    }

    /// <summary>
    /// Review of PR #1452: Core empties the error queue before a log start. When the device does not
    /// answer, Core sends no start, and the user must not read that a log can run.
    /// </summary>
    [Fact]
    public void A_log_start_that_was_not_sent_says_so()
    {
        using var device = new CoreBackedBenchDevice(analogInputs: 2, usb: true, answersErrorQueue: false);
        device.AddChannel(device.AddAnalogInput(0, "AI0"));
        device.SwitchMode(DeviceMode.LogToDevice);

        var start = LoggingFleet.Start([device], DeviceMode.LogToDevice, new RecordingAppLogger());

        Assert.EndsWith(": " + NotSent, Assert.Single(start.Refusals).Description, StringComparison.Ordinal);
    }

    /// <summary>Makes a state that only Core can make.</summary>
    private static DeviceCommandFailedException Made(string factory, params object?[] arguments) =>
        (DeviceCommandFailedException)typeof(DeviceCommandFailedException)
            .GetMethod(factory, BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, arguments)!;
}

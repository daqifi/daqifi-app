using System.Net.Sockets;
using System.Text.RegularExpressions;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Communication.Transport;
using Daqifi.Desktop.Device;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #1177: on seven failure paths the phone put the exception's own text on the status line,
/// for example "Connect failed: A task was canceled.". That text is for a developer and gives no
/// next step. <see cref="MobileFailureText.DescribeFailure"/> gives plain words and a next step,
/// and the log keeps the exception.
/// </summary>
public sealed class MobileShellFailureTextTests
{
    private const string Internal = "internal text";

    /// <summary>
    /// #1262: the board's WiFi console can stop answering with the connection open. Only switching
    /// the board off and on brings it back, so "try again" alone sent the user to a dead end.
    /// </summary>
    private const string NoAnswer =
        "The device did not answer. If it is on and in range, switch it off and then on, wait 30 s, " +
        "and connect again.";

    public static TheoryData<Exception, string> KnownFailures => new()
    {
        { new TimeoutException(Internal), NoAnswer },
        { new TaskCanceledException(Internal), NoAnswer },
        { new SocketException((int)SocketError.NetworkUnreachable), "A network error occurred. Check the WiFi connection and try again." },
        { new TransportNotConnectedException(Internal), "The connection to the device closed. Connect to the device again." },
        { new Daqifi.Core.Device.DeviceNotConnectedException(Internal), "The connection to the device closed. Connect to the device again." },
        { new IOException(Internal), "The connection to the device closed. Connect to the device again." },
        { new Daqifi.Core.Device.SdCard.SdCardNotPresentException(["No SD Card Detected"], ""), "No SD card is installed in the device. Insert a card and try again." },
        { new InvalidOperationException(Internal), MobileFailureText.UnexpectedFailure },
        { new NullReferenceException(Internal), MobileFailureText.UnexpectedFailure },
        // Found through the inner exceptions, as a wrapped socket error is for a connect (#593).
        { new AggregateException(Internal, new TimeoutException(Internal)), NoAnswer },
    };

    [Theory]
    [MemberData(nameof(KnownFailures))]
    public void A_failure_is_described_in_plain_words_with_a_next_step(Exception error, string expected)
    {
        var text = MobileFailureText.DescribeFailure(error);

        Assert.Equal(expected, text);
        Assert.DoesNotContain(Internal, text, StringComparison.Ordinal);
    }

    /// <summary>
    /// The app writes these for a person, with the next step in them, so their words stay: an SD
    /// card import that holds the device, an SD operation during a stream, and a start during an
    /// SD operation (review of PR #1191).
    /// </summary>
    [Fact]
    public void An_exception_the_app_writes_for_a_person_keeps_its_words()
    {
        var busy = new DeviceBusyException(TimeSpan.FromSeconds(5), new OperationCanceledException(Internal));
        var blocked = new SdOperationBlockedException(SdOperationBlockedReason.Streaming);
        var startBlocked = new CaptureStartBlockedException("Wait for the SD card operation to finish, then try again.");

        Assert.Equal(busy.Message, MobileFailureText.DescribeFailure(busy));
        Assert.Equal(blocked.Message, MobileFailureText.DescribeFailure(blocked));
        Assert.Equal(startBlocked.Message, MobileFailureText.DescribeFailure(startBlocked));
    }

    /// <summary>
    /// No path may put an exception's own text on the status line or the recording banner again.
    /// Every <c>.Message</c> read in the shell and its failure text is one of the three below, whose text the app writes
    /// for a person. A new one fails here, so that a reviewer decides whether a person can read it.
    /// </summary>
    [Fact]
    public void The_shell_reads_no_exception_message_but_the_ones_written_for_a_person()
    {
        var views = Path.Combine(BindingFacts.RepoRoot(), "Daqifi.Avalonia", "Views");

        var reads = new[] { "MobileShellViewModel.cs", "MobileFailureText.cs", "ConnectDefault.cs", "DiscoverySweep.cs" }
            .SelectMany(file => File.ReadLines(Path.Combine(views, file)))
            .Where(line => Regex.IsMatch(line, @"\.Message\b"))
            .Select(line => line.Trim())
            .ToList();

        Assert.Equal(
            [
                "Status = result.Message;",                                       // MobileUsbConnector's own text
                "Status = $\"{mismatch.Message} Scan again and select your device.\";", // WifiIdentityException
                "return ex.Message;",                                             // DeviceBusyException, SdOperationBlockedException, CaptureStartBlockedException
            ],
            reads);
    }
}

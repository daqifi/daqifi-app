using System.Runtime.Versioning;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.ViewModels;
using Sentry;
using Sentry.Extensibility;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// Pins the Linux permission message (#1240). A new Linux user is not in the serial group, so the
/// open of the Nyquist's port fails. The USB tab said that another program had the port open, and
/// Manual USB said that the port may be in use. Neither was true.
/// </summary>
public class SerialPortPermissionTests
{
    private const string Port = "/dev/ttyACM0";
    private const string Guess = "The port may be in use by another application or the device is not responding.";

    private static readonly Func<string, bool> Denied = _ => true;
    private static readonly Func<string, bool> Allowed = _ => false;

    [Fact]
    public void The_message_names_the_port_the_command_and_the_new_login()
    {
        Assert.Equal(
            "Linux does not let this user open /dev/ttyACM0. To get access, run " +
            "\"sudo usermod -aG dialout $USER\" in a terminal, then log out of all sessions or restart the computer.",
            SerialPortPermission.Describe(Port, "dialout"));
    }

    /// <summary>Debian and Ubuntu have both groups; there <c>dialout</c> owns the ports.</summary>
    [Fact]
    public void The_serial_group_is_dialout_when_it_exists()
    {
        Assert.Equal("dialout", SerialPortPermission.SerialGroupFrom("root:x:0:\nuucp:x:10:\ndialout:x:20:\n"));
    }

    /// <summary>Arch has no <c>dialout</c>: its serial ports belong to <c>uucp</c>.</summary>
    [Fact]
    public void The_serial_group_is_uucp_when_only_uucp_exists()
    {
        Assert.Equal("uucp", SerialPortPermission.SerialGroupFrom("root:x:0:root\nuucp:x:14:\nwheel:x:998:\n"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("root:x:0:\nwheel:x:10:\n")]
    public void The_serial_group_is_dialout_when_the_file_names_neither(string? etcGroup)
    {
        Assert.Equal("dialout", SerialPortPermission.SerialGroupFrom(etcGroup));
    }

    /// <summary>
    /// A node with no permissions at all is denied on Linux. On macOS it is not, because only Linux
    /// asks: that guard keeps Windows and macOS as they were.
    /// </summary>
    [UnixOnlyFact("Windows has no Unix file mode to remove.")]
    public void A_node_without_permission_is_denied_on_linux_only()
    {
        if (OperatingSystem.IsWindows()) { Assert.Fail("No UnixFileMode on Windows."); return; }
        Assert.NotEqual("root", Environment.UserName); // root passes every access check.

        WithUnreadableFile(path => Assert.Equal(OperatingSystem.IsLinux(), SerialPortPermission.IsDenied(path)));
    }

    /// <summary>The control: on Linux a node that this user may read and write is not denied.</summary>
    [LinuxOnlyFact("access(2) is asked only on Linux.")]
    public void On_linux_a_node_with_permission_is_not_denied()
    {
        var path = Path.Combine(Path.GetTempPath(), $"daqifi-test-1240-{Guid.NewGuid():N}");
        File.WriteAllText(path, string.Empty);
        try
        {
            Assert.False(SerialPortPermission.IsDenied(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_port_that_does_not_exist_is_not_denied()
    {
        Assert.False(SerialPortPermission.IsDenied("/dev/daqifi-test-1240-missing"));
    }

    /// <summary>The USB tab (#1240): a busy port that this user may not open gets the permission text.</summary>
    [Fact]
    public void The_discovery_hint_for_a_port_this_user_may_not_open_says_how_to_get_access()
    {
        var hint = SerialPortHolderCheck.DescribeBusyPorts([Busy(Port)], ownProcessId: 1, deniedPorts: [Port]);

        Assert.Equal(SerialPortPermission.Describe(Port), hint);
    }

    /// <summary>
    /// Without access, closing a program does not help, so the permission text comes before a
    /// named holder.
    /// </summary>
    [Fact]
    public void The_permission_hint_comes_before_a_named_holder()
    {
        var hint = SerialPortHolderCheck.DescribeBusyPorts(
            [Busy("/dev/ttyACM1", "cat"), Busy(Port)], ownProcessId: 1, deniedPorts: [Port]);

        Assert.Equal(SerialPortPermission.Describe(Port), hint);
    }

    /// <summary>The control: a user with access keeps the "another program" text (#1145).</summary>
    [Fact]
    public void A_busy_port_this_user_may_open_keeps_the_in_use_hint()
    {
        var hint = SerialPortHolderCheck.DescribeBusyPorts([Busy(Port)], ownProcessId: 1, deniedPorts: []);

        Assert.Equal(
            "Another program has /dev/ttyACM0 open. If your DAQiFi device is on this port, close that program to find the device.",
            hint);
    }

    [Fact]
    public void A_port_that_this_app_has_connected_gives_no_permission_hint()
    {
        Assert.Null(SerialPortHolderCheck.DescribeBusyPorts(
            [Busy(Port)], ownProcessId: 1, ownPorts: [Port], deniedPorts: [Port]));
    }

    /// <summary>Manual USB (#1240): Core's AccessDenied that the check confirms gets the permission text.</summary>
    [Fact]
    public void A_connect_denied_by_permission_says_how_to_get_access()
    {
        var text = ConnectionDialogViewModel.DescribeSerialConnectFailure(
            ConnectFailure(SerialPortConnectFailure.AccessDenied), Guess, Denied);

        Assert.Equal(SerialPortPermission.Describe(Port), text);
    }

    /// <summary>
    /// On Linux Core also reports AccessDenied for a port that another program holds for exclusive
    /// use. When this user may open the port, the permission text would be false.
    /// </summary>
    [Fact]
    public void A_connect_denied_to_a_user_with_access_keeps_the_guess()
    {
        var text = ConnectionDialogViewModel.DescribeSerialConnectFailure(
            ConnectFailure(SerialPortConnectFailure.AccessDenied), Guess, Allowed);

        Assert.Equal(Guess, text);
    }

    [Theory]
    [InlineData(SerialPortConnectFailure.InUse)]
    [InlineData(SerialPortConnectFailure.NotFound)]
    [InlineData(SerialPortConnectFailure.Unknown)]
    public void Only_access_denied_can_give_the_permission_text(SerialPortConnectFailure reason)
    {
        var text = ConnectionDialogViewModel.DescribeSerialConnectFailure(ConnectFailure(reason), Guess, Denied);

        Assert.Equal(Guess, text);
    }

    [Fact]
    public void A_named_holder_still_names_the_program()
    {
        var text = ConnectionDialogViewModel.DescribeSerialConnectFailure(
            new SerialPortInUseException(Port, ["cat"]), Guess, Denied);

        Assert.Equal("cat has this port open. Close it, then connect again.", text);
    }

    private static SerialPortConnectException ConnectFailure(SerialPortConnectFailure reason) =>
        new(Port, reason, $"Access to the port '{Port}' is denied.", new UnauthorizedAccessException());

    private static BusySerialPort Busy(string portName, params string[] holderNames) =>
        new()
        {
            PortName = portName,
            Holders = [.. holderNames.Select((name, i) => new SerialPortHolder { ProcessId = 100 + i, ProcessName = name })],
        };

    [UnsupportedOSPlatform("windows")]
    private static void WithUnreadableFile(Action<string> test)
    {
        var path = Path.Combine(Path.GetTempPath(), $"daqifi-test-1240-{Guid.NewGuid():N}");
        File.WriteAllText(path, string.Empty);
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.None);
            test(path);
        }
        finally
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Delete(path);
        }
    }
}

/// <summary>
/// A failed open is a user condition, so it is a Warning, not an Error that goes to Sentry
/// (#1240). Core 2.0 wraps it in <see cref="SerialPortConnectException"/>, which the connect's
/// failure logging did not match.
/// </summary>
/// <remarks>
/// The device logs through <c>AppLogger.Instance</c>, which has no NLog target under the test
/// runner, so the Sentry breadcrumb of a Warning and the Sentry event of an Error are what is read
/// (see <c>CurrentRateCapEnforcementTests.TheNoFreshDocumentWarning</c>).
/// </remarks>
[Collection(SentryHubCollection.Name)]
public sealed class SerialConnectFailureLoggingTests : IDisposable
{
    private readonly List<string> _breadcrumbs = [];
    private readonly List<SentryEvent> _events = [];
    private readonly IDisposable _sentry;

    public SerialConnectFailureLoggingTests()
    {
        _sentry = SentrySdk.Init(options =>
        {
            options.Dsn = "https://0123456789abcdef0123456789abcdef@o0.ingest.us.sentry.invalid/1";
            options.BackgroundWorker = new DiscardingWorker();
            options.AutoSessionTracking = false;
            options.DisableAppDomainUnhandledExceptionCapture();
            options.DisableUnobservedTaskExceptionCapture();
            options.SetBeforeBreadcrumb(breadcrumb =>
            {
                lock (_breadcrumbs) { _breadcrumbs.Add(breadcrumb.Message ?? string.Empty); }
                return null;
            });
            options.SetBeforeSend(sentryEvent =>
            {
                lock (_events) { _events.Add(sentryEvent); }
                return null;
            });
        });
    }

    public void Dispose() => _sentry.Dispose();

    [Theory]
    [InlineData(SerialPortConnectFailure.AccessDenied, "access to the port is denied")]
    [InlineData(SerialPortConnectFailure.InUse, "port is in use by another process")]
    [InlineData(SerialPortConnectFailure.NotFound, "port is not available")]
    public void A_classified_open_failure_is_a_warning_and_sends_no_event(SerialPortConnectFailure reason, string text)
    {
        new LoggingProbe().Log(Failure(reason));

        lock (_breadcrumbs)
        {
            Assert.Contains(_breadcrumbs, message => message.Contains(text, StringComparison.Ordinal));
        }
        lock (_events)
        {
            Assert.Empty(_events);
        }
    }

    /// <summary>The control: an open failure that Core could not classify stays an Error.</summary>
    [Fact]
    public void An_unclassified_open_failure_is_still_an_error()
    {
        new LoggingProbe().Log(Failure(SerialPortConnectFailure.Unknown));

        lock (_events)
        {
            Assert.Single(_events);
        }
    }

    private static SerialPortConnectException Failure(SerialPortConnectFailure reason) =>
        new("/dev/ttyACM0", reason, "Access to the port '/dev/ttyACM0' is denied.", new UnauthorizedAccessException());

    private sealed class LoggingProbe() : SerialStreamingDevice("/dev/ttyACM0")
    {
        public void Log(Exception ex) => LogConnectFailure(ex);
    }

    /// <summary>Accepts envelopes and sends none, so the SDK never builds an HTTP transport.</summary>
    private sealed class DiscardingWorker : IBackgroundWorker
    {
        public int QueuedItems => 0;

        public bool EnqueueEnvelope(Sentry.Protocol.Envelopes.Envelope envelope) => true;

        public Task FlushAsync(TimeSpan timeout) => Task.CompletedTask;
    }
}

using System.ComponentModel;
using System.Net;
using System.Reflection;
using System.Xml.Linq;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop;
using Daqifi.Desktop.Device.SerialDevice;
using IStreamingDevice = Daqifi.Desktop.Device.IStreamingDevice;
using Daqifi.Desktop.ViewModels;
using Xunit;
using DiscoveryScan = Daqifi.Desktop.Device.DiscoveryScan;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Pins what the connection dialog does when device discovery keeps failing, and what the user is
/// told about it (issue #290).
///
/// <para>
/// Both discovery loops used to put their general <c>catch (Exception)</c> outside the <c>while</c>,
/// so a single faulted sweep ended discovery for the life of the dialog rather than ending that one
/// sweep; and the give-up reported its remedy only to <c>DAQifiAppLog.log</c>. In both cases the
/// bound state was indistinguishable from "still looking", so the tab kept animating "Scanning for
/// USB devices…" for ever.
/// </para>
///
/// <para>
/// The loop itself now belongs to Core's <c>ContinuousDeviceFinder</c>, which scopes a faulted pass
/// correctly on its own — it reports the fault through <c>ScanError</c> and keeps scanning. What
/// stays in the dialog, and is what these tests cover, is the give-up: a library is right to retry
/// for ever, and a UI that cannot say "this is not working" is left animating over a permanently
/// broken finder. These tests drive a real <c>ContinuousDeviceFinder</c> — only the wrapped finder is
/// a stand-in — so they exercise the same wiring production uses rather than a hand-invoked loop.
/// </para>
///
/// <para>
/// Nothing here opens a port or a socket: every finder is a scripted stand-in installed through the
/// view model's own seams.
/// </para>
/// </summary>
public class ConnectionDialogDiscoveryFailureTests
{
    /// <summary>
    /// Upper bound on how long a test waits for the dialog to reach the state under test. Generous on
    /// purpose: it is a deadlock guard, not a timing assertion. The scans are driven at
    /// <see cref="TestInterval"/> so the wait itself is milliseconds.
    /// </summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Scan cadence these tests run at. The shipped cadence is seconds per pass and the give-up needs
    /// three of them, so pinning that path at the real value would cost most of a minute in wall clock
    /// for assertions that are about ordering rather than timing.
    /// </summary>
    private static readonly TimeSpan TestInterval = TimeSpan.FromMilliseconds(5);

    #region Serial

    /// <summary>
    /// The scoping half of #290. The wrapped finder enumerates the machine's ports on every pass with
    /// no per-pass guard, so one hiccup there is one bad pass — not a reason to stop looking for the
    /// rest of the dialog's life.
    /// </summary>
    [Fact]
    public async Task A_faulting_serial_pass_ends_the_pass_not_the_scan()
    {
        var script = new SweepScript(sweep => sweep == 1
            ? Fault()
            : OneDeviceOn("COM-AFTER-FAULT"));

        using var viewModel = CreateViewModel(script);
        viewModel.Value.StartSerialDiscovery();

        // The device only ever arrives on a pass after the faulted one, so seeing it is proof the scan
        // kept going.
        await WaitUntil(
            viewModel.Value,
            vm => vm.AvailableSerialDevices.Count == 1,
            "One faulted pass must end that pass, not USB discovery.");

        Assert.Null(viewModel.Value.SerialDiscoveryError);
        Assert.NotNull(viewModel.Value.SerialFinder);
    }

    /// <summary>
    /// The other side of the same decision: tolerating a transient fault must not mean tolerating a
    /// permanently broken finder. After the third consecutive fault the scan stops — and says so.
    /// </summary>
    [Fact]
    public async Task Repeated_serial_pass_faults_stop_discovery_and_say_why()
    {
        var script = new SweepScript(_ => Fault());

        using var viewModel = CreateViewModel(script);
        viewModel.Value.StartSerialDiscovery();

        await WaitUntil(
            viewModel.Value,
            vm => vm.SerialDiscoveryError != null,
            "Three consecutive faulted passes must stop USB discovery and say so.");

        Assert.False(
            viewModel.Value.IsSerialDiscoveryScanning,
            "The animated 'Scanning for USB devices…' overlay binds to this, so it must stop making that claim.");
        Assert.Equal(
            MaxConsecutiveDiscoveryFaults,
            viewModel.Value.SerialConsecutiveFaults);
    }

    /// <summary>
    /// The give-up must also retire the scan, not merely label it. A finder left running would keep
    /// probing every COM port on the machine for the life of the dialog while the tab says discovery
    /// has stopped — and would hold the very port the user is being told to power-cycle.
    /// </summary>
    [Fact]
    public async Task Giving_up_stops_the_scan_rather_than_just_labelling_it()
    {
        var script = new SweepScript(_ => Fault());

        using var viewModel = CreateViewModel(script);
        viewModel.Value.StartSerialDiscovery();

        await WaitUntil(
            viewModel.Value,
            vm => vm.SerialDiscoveryError != null,
            "Discovery must give up before this can be checked.");

        // The stop is started from the scan-loop thread and cannot be awaited from there, so it
        // completes just after the message lands.
        await Eventually.True(
            () => viewModel.Value.SerialFinder == null,
            "The scan the dialog gave up on must be stopped, not left probing ports.");

        var sweepsAtGiveUp = script.Sweeps;
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        Assert.Equal(sweepsAtGiveUp, script.Sweeps);
    }

    /// <summary>
    /// The sharper version of the same case, and the one the overlay cannot carry: a pass found a
    /// board, so the list is no longer empty and the "Scanning…" overlay is already gone, and only
    /// then does discovery give up. The user is left with a stale tile that will never be joined by
    /// anything else, so this is exactly when they most need to be told — which means the message
    /// cannot live inside the empty-list overlay.
    /// </summary>
    [Fact]
    public async Task A_discovery_that_found_a_device_first_still_says_it_gave_up()
    {
        var script = new SweepScript(sweep => sweep == 1
            ? OneDeviceOn("COM7")
            : Fault());

        using var viewModel = CreateViewModel(script);
        viewModel.Value.StartSerialDiscovery();

        await WaitUntil(
            viewModel.Value,
            vm => vm.SerialDiscoveryError != null,
            "Discovery must still report giving up when it had already found a board.");

        // The device found by the first pass is still listed, which is the whole point of this case.
        Assert.NotEmpty(viewModel.Value.AvailableSerialDevices);
        Assert.False(viewModel.Value.IsSerialDiscoveryScanning);
    }

    /// <summary>
    /// "Consecutive" has to mean consecutive. The fault counter is reset by the wrapped finder's
    /// <c>DiscoveryCompleted</c>, which it raises only on a pass that did not fault — so a board that
    /// makes one pass in three go wrong is a nuisance, not a reason to stop looking for it.
    /// </summary>
    /// <remarks>
    /// The loop this replaced reset an in-scope local on every clean sweep. Nothing about the move to
    /// Core preserves that for free: <c>ContinuousDeviceFinder</c> reports faults but has no per-pass
    /// completion signal of its own, so the reset had to be re-derived from the wrapped finder's own
    /// event. Pinned here because getting it wrong is silent — discovery would simply give up on a
    /// device that was working.
    /// </remarks>
    [Fact]
    public async Task A_clean_pass_between_faults_stops_the_faults_adding_up()
    {
        // Never three in a row, but far more than three in total.
        var script = new SweepScript(sweep => sweep % 3 == 0
            ? OneDeviceOn("COM-FLAKY")
            : Fault());

        using var viewModel = CreateViewModel(script);
        viewModel.Value.StartSerialDiscovery();

        await Eventually.True(
            () => script.Sweeps > 4 * MaxConsecutiveDiscoveryFaults,
            "The scan must keep running long enough for the total fault count to exceed the give-up bound.");

        Assert.Null(viewModel.Value.SerialDiscoveryError);
        Assert.NotNull(viewModel.Value.SerialFinder);

        // Not IsSerialDiscoveryScanning: the clean passes list COM-FLAKY, and the "Scanning for USB
        // devices…" overlay is bound to the list being empty, so it is correctly gone by now. What
        // must hold is that discovery never gave up.
        Assert.Equal("COM-FLAKY", Assert.Single(viewModel.Value.AvailableSerialDevices).PortName);
    }

    /// <summary>
    /// A retired scan's last pass can still complete after its replacement has started, and its
    /// "that pass was clean" signal must not be applied to the replacement's fault count — otherwise
    /// a scan that is failing every pass never reaches the give-up, because a ghost keeps zeroing it.
    /// </summary>
    /// <remarks>
    /// The reset comes from the pass report the dialog hands Core in the scan's options, so it does
    /// not get the currency guard for free the way the discovery, loss and error callbacks do — it
    /// has to carry its own. The retired scan's report sink is invoked directly because the race it
    /// stands for (a bounded stop that gave up, leaving a pass in flight) is not something a test can
    /// schedule reliably. The sink is read from the retired <c>ContinuousDeviceFinder</c>'s private
    /// field, which is Core's; if Core renames it, this test fails at the lookup rather than passing
    /// without the race.
    /// </remarks>
    [Fact]
    public async Task A_retired_scans_late_clean_pass_does_not_reset_the_current_scans_faults()
    {
        using var viewModel = CreateViewModel(SilentScript());

        viewModel.Value.StartSerialDiscovery();
        var retiredScan = viewModel.Value.SerialFinder;
        Assert.NotNull(retiredScan);
        var retiredSink = Assert.IsAssignableFrom<IProgress<DiscoveryPassReport>>(
            retiredScan.GetType().GetField("_progress", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(retiredScan));
        var cleanPass = new DiscoveryPassReport
        {
            Outcome = DiscoveryPassOutcome.Completed,
            DevicesSeen = 0,
            NewDevices = 0,
            MetadataUpdates = 0,
            LostDevices = 0,
            LiveDeviceCount = 0,
            NextPassDelay = TestInterval,
        };

        await viewModel.Value.StopSerialDiscoveryAsync();

        // The replacement faults on every pass, and the retired finder — still in flight, which is
        // the whole premise — completes a pass of its own alongside each of them. Driving the retired
        // finder from the replacement's script is what makes the interleaving deterministic; the race
        // it stands for cannot be scheduled from outside.
        SetPrivateField(
            viewModel.Value,
            "_createSerialFinder",
            (Func<SerialDeviceFinder>)(() => new ScriptedSerialFinder(new SweepScript(_ =>
            {
                retiredSink.Report(cleanPass);
                return Fault();
            }))));
        viewModel.Value.StartSerialDiscovery();

        await WaitUntil(
            viewModel.Value,
            vm => vm.SerialDiscoveryError != null,
            "A retired scan's late clean pass must not keep the current scan from ever giving up.");
    }

    /// <summary>
    /// Starting discovery again is the remedy the message tells the user to reach for, so it has to
    /// clear the message it gave up with.
    /// </summary>
    [Fact]
    public void Starting_serial_discovery_again_retires_the_message_it_gave_up_with()
    {
        using var viewModel = CreateViewModel(SilentScript());
        viewModel.Value.SerialDiscoveryError = "USB discovery stopped after repeated errors.";

        viewModel.Value.StartSerialDiscovery();

        Assert.Null(viewModel.Value.SerialDiscoveryError);
        Assert.True(viewModel.Value.IsSerialDiscoveryScanning);
    }

    #endregion

    #region The life of a scan, both transports

    /// <summary>
    /// A stop unsubscribes from the finder, but it cannot call back an event that Core is raising at
    /// that moment. The handler then runs after the replacement scan started, and must not touch it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_late_event_of_a_stopped_scan_does_not_touch_the_scan_that_replaced_it(bool wifi)
    {
        using var viewModel = CreateViewModelWithOpenPasses();
        Start(viewModel.Value, wifi);
        var stopped = Finder(viewModel.Value, wifi)!;
        var lateFound = HandlerOf<DeviceDiscoveredEventArgs>(stopped, "DeviceDiscovered");
        var lateLost = HandlerOf<DeviceLostEventArgs>(stopped, "DeviceLost");
        var lateFault = HandlerOf<ContinuousDiscoveryErrorEventArgs>(stopped, "ScanError");

        await Stop(viewModel.Value, wifi);
        Start(viewModel.Value, wifi);
        var current = Finder(viewModel.Value, wifi)!;
        Assert.NotSame(stopped, current);
        HandlerOf<DeviceDiscoveredEventArgs>(current, "DeviceDiscovered")(
            current, new DeviceDiscoveredEventArgs(Board("KEEP")));

        lateFound(stopped, new DeviceDiscoveredEventArgs(Board("GHOST")));
        lateLost(stopped, new DeviceLostEventArgs(Board("KEEP")));
        for (var i = 0; i < MaxConsecutiveDiscoveryFaults; i++)
        {
            lateFault(stopped, new ContinuousDiscoveryErrorEventArgs(new IOException("late")));
        }

        Assert.Equal(["KEEP"], ListedSerialNumbers(viewModel.Value, wifi));
        Assert.Null(GiveUpMessage(viewModel.Value, wifi));
        Assert.Same(current, Finder(viewModel.Value, wifi));
    }

    /// <summary>
    /// A scan gives up on Core's thread, and its message waits for the UI thread. A firmware update
    /// can stop and restart the scan there first. The give-up must then not stop the new scan, nor
    /// put the message of the old one over it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_give_up_that_waits_for_the_ui_thread_leaves_the_scan_that_replaced_it_alone(bool wifi)
    {
        using var viewModel = CreateViewModelWithOpenPasses();
        Start(viewModel.Value, wifi);
        var failed = Finder(viewModel.Value, wifi)!;
        var fault = HandlerOf<ContinuousDiscoveryErrorEventArgs>(failed, "ScanError");
        var replaced = false;
        viewModel.Value.UiThread = new TestUiThread
        {
            BeforeInvoke = () =>
            {
                if (replaced) { return; }
                replaced = true;
                _ = Stop(viewModel.Value, wifi);
                Start(viewModel.Value, wifi);
            },
        };

        for (var i = 0; i < MaxConsecutiveDiscoveryFaults; i++)
        {
            // Only the give-up may replace the scan, or this test checks nothing.
            Assert.False(replaced);
            fault(failed, new ContinuousDiscoveryErrorEventArgs(new IOException("broken")));
        }

        Assert.True(replaced);
        Assert.NotNull(Finder(viewModel.Value, wifi));
        Assert.NotSame(failed, Finder(viewModel.Value, wifi));
        Assert.Null(GiveUpMessage(viewModel.Value, wifi));
    }

    /// <summary>
    /// The finder binds sockets or lists ports when it is made, and that can throw. The scan must
    /// not count as running then, or the next start does nothing and the dialog finds no device.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_start_that_fails_does_not_block_the_next_start(bool wifi)
    {
        using var viewModel = CreateViewModel(SilentScript());
        var field = wifi ? "_createWifiFinder" : "_createSerialFinder";
        var working = typeof(ConnectionDialogViewModel)
            .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewModel.Value);
        SetPrivateField(viewModel.Value, field, wifi
            ? (Func<WifiDeviceFinder>)(() => throw new IOException("no socket"))
            : (Func<SerialDeviceFinder>)(() => throw new IOException("no ports")));

        Assert.Throws<IOException>(() => Start(viewModel.Value, wifi));
        Assert.Null(Finder(viewModel.Value, wifi));

        SetPrivateField(viewModel.Value, field, working);
        Start(viewModel.Value, wifi);

        Assert.NotNull(Finder(viewModel.Value, wifi));
    }

    /// <summary>
    /// The user closes the dialog while the first pass still looks for devices. The scan is retired at
    /// once, what the pass finds later is dropped, and a later start (the end of a firmware update)
    /// does not bring the scan back.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_close_during_the_first_pass_retires_the_scan_for_good(bool wifi)
    {
        var passStarted = new TaskCompletionSource();
        var passCanEnd = new TaskCompletionSource<IEnumerable<IDeviceInfo>>();
        var script = new SweepScript(_ =>
        {
            passStarted.TrySetResult();
            return passCanEnd.Task;
        });
        using var viewModel = CreateViewModel(script, wifiScript: script);
        Start(viewModel.Value, wifi);
        await passStarted.Task.WaitAsync(Patience);

        viewModel.Value.Close();
        Assert.Null(Finder(viewModel.Value, wifi));
        passCanEnd.SetResult([Board("LATE")]);
        Start(viewModel.Value, wifi);
        await Task.Delay(TimeSpan.FromMilliseconds(100));

        Assert.Null(Finder(viewModel.Value, wifi));
        Assert.Empty(ListedSerialNumbers(viewModel.Value, wifi));
        Assert.Equal(1, script.Sweeps);
    }

    /// <summary>
    /// A scan that comes back after it gave up starts with a clean count. If it did not, its first
    /// fault would end it. The resume that keeps the list clears the message too.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_resume_after_a_give_up_tolerates_as_many_faults_as_the_first_scan(bool wifi)
    {
        var script = new SweepScript(sweep => sweep == 1
            ? Task.FromResult<IEnumerable<IDeviceInfo>>([Board("KEEP")])
            : Fault());
        using var viewModel = CreateViewModel(script, wifiScript: script);
        Start(viewModel.Value, wifi);
        await Eventually.True(
            () => GiveUpMessage(viewModel.Value, wifi) is not null && Finder(viewModel.Value, wifi) is null,
            "Arrangement: the first scan must give up.");
        var sweepsAtResume = script.Sweeps;

        var messages = new List<string?>();
        viewModel.Value.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ConnectionDialogViewModel.WiFiDiscoveryError)
                or nameof(ConnectionDialogViewModel.SerialDiscoveryError))
            {
                lock (messages) { messages.Add(GiveUpMessage(viewModel.Value, wifi)); }
            }
        };
        if (wifi) { viewModel.Value.ResumeWiFiDiscoveryKeepingDiscoveredDevices(); }
        else { viewModel.Value.ResumeSerialDiscoveryKeepingDiscoveredDevices(); }

        await Eventually.True(() => { lock (messages) { return messages.Count == 2; } }, "The resumed scan must give up in its turn.");
        Assert.Null(messages[0]);
        Assert.NotNull(messages[1]);
        Assert.Equal(MaxConsecutiveDiscoveryFaults, script.Sweeps - sweepsAtResume);
        Assert.Equal(["KEEP"], ListedSerialNumbers(viewModel.Value, wifi));
    }

    /// <summary>
    /// A failed connect keeps the list for a retry, but the scan that starts again is a new one: it has
    /// not seen the board, so it cannot report it lost. A board that is gone must leave the list all
    /// the same, and with it the "Scanning…" overlay comes back.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_board_that_is_gone_after_a_failed_connect_leaves_the_list(bool wifi)
    {
        var gone = false;
        var script = new SweepScript(_ => Volatile.Read(ref gone) ? NoDevices() : Boards("GONE"));
        using var viewModel = CreateViewModel(script, wifiScript: script);
        await FailToConnectAfter(viewModel.Value, wifi, () => Volatile.Write(ref gone, true));

        await PassesAfterNow(script, 4);

        Assert.Empty(ListedSerialNumbers(viewModel.Value, wifi));
        Assert.Empty(viewModel.Value.SelectedWiFiDevices);
        Assert.Empty(viewModel.Value.SelectedSerialDevices);
        Assert.True(wifi ? viewModel.Value.IsWiFiDiscoveryScanning : viewModel.Value.IsSerialDiscoveryScanning);
    }

    /// <summary>
    /// The board that failed is still there and only misses one pass, as a board that restarts does.
    /// Its row, which the user is about to retry, stays.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_board_that_answers_again_after_a_failed_connect_keeps_its_row(bool wifi)
    {
        var missNext = 0;
        var script = new SweepScript(_ => Interlocked.Exchange(ref missNext, 0) == 1 ? NoDevices() : Boards("KEEP"));
        using var viewModel = CreateViewModel(script, wifiScript: script);
        var row = await FailToConnectAfter(viewModel.Value, wifi, () => Volatile.Write(ref missNext, 1));

        await PassesAfterNow(script, 6);

        Assert.Same(row, wifi
            ? Assert.Single(viewModel.Value.AvailableWiFiDevices)
            : Assert.Single(viewModel.Value.AvailableSerialDevices));
        Assert.Same(row, wifi
            ? Assert.Single(viewModel.Value.SelectedWiFiDevices)
            : Assert.Single(viewModel.Value.SelectedSerialDevices));
    }

    /// <summary>
    /// A pass does not find a board whose port is open, in this app (a board of the same run that did
    /// connect) or in the program that the error names. The board is there, so its row stays until the
    /// port goes.
    /// </summary>
    [Fact]
    public async Task A_kept_usb_row_stays_while_its_port_is_open_somewhere()
    {
        var gone = false;
        var held = false;
        var script = new SweepScript(_ => Volatile.Read(ref gone) ? NoDevices() : Boards("HELD"));
        using var viewModel = CreateViewModel(script, busyPorts: () =>
            Volatile.Read(ref held) ? [new BusySerialPort { PortName = "COM-HELD" }] : []);
        await FailToConnectAfter(viewModel.Value, wifi: false, () =>
        {
            Volatile.Write(ref held, true);
            Volatile.Write(ref gone, true);
        });

        await PassesAfterNow(script, 6);
        Assert.Equal(["HELD"], ListedSerialNumbers(viewModel.Value, wifi: false));

        Volatile.Write(ref held, false);
        await PassesAfterNow(script, 4);
        Assert.Empty(ListedSerialNumbers(viewModel.Value, wifi: false));
    }

    /// <summary>
    /// Finds one board, then connects it from its list and fails. <paramref name="duringConnect"/> runs
    /// in the connect, while no scan runs. Returns the row.
    /// </summary>
    private static async Task<object> FailToConnectAfter(ConnectionDialogViewModel viewModel, bool wifi, Action duringConnect)
    {
        SetPrivateField(
            viewModel,
            "_connectDevice",
            (Func<IStreamingDevice, Task<ConnectionAttemptResult>>)(device =>
            {
                duringConnect();
                return Task.FromResult(new ConnectionAttemptResult(device, DAQiFiConnectionStatus.Error));
            }));
        Start(viewModel, wifi);
        await Eventually.True(
            () => (wifi ? viewModel.SelectedWiFiDevices.Count : viewModel.SelectedSerialDevices.Count) == 1,
            "Arrangement: the first scan must list the board, which picks it.");
        object row = wifi ? viewModel.SelectedWiFiDevices[0] : viewModel.SelectedSerialDevices[0];

        await (wifi
            ? viewModel.ConnectCommand.ExecuteAsync(viewModel.SelectedWiFiDevices)
            : viewModel.ConnectSerialCommand.ExecuteAsync(viewModel.SelectedSerialDevices));

        Assert.NotNull(wifi ? viewModel.WiFiConnectError : viewModel.SerialConnectError);
        return row;
    }

    /// <summary>Waits until <paramref name="count"/> more passes are complete, with what the dialog does after each.</summary>
    private static async Task PassesAfterNow(SweepScript script, int count)
    {
        // The next pass starts only after the dialog has had the report of the pass before it.
        var last = script.Sweeps + count + 1;
        await Eventually.True(() => script.Sweeps >= last, "The scan must go on.");
    }

    private static Task<IEnumerable<IDeviceInfo>> Boards(string serialNumber) =>
        Task.FromResult<IEnumerable<IDeviceInfo>>([Board(serialNumber)]);

    private static void Start(ConnectionDialogViewModel viewModel, bool wifi)
    {
        if (wifi) { viewModel.StartWiFiDiscovery(); }
        else { viewModel.StartSerialDiscovery(); }
    }

    private static Task Stop(ConnectionDialogViewModel viewModel, bool wifi) =>
        wifi ? viewModel.StopWiFiDiscoveryAsync() : viewModel.StopSerialDiscoveryAsync();

    private static ContinuousDeviceFinder? Finder(ConnectionDialogViewModel viewModel, bool wifi) =>
        wifi ? viewModel.WiFiFinder : viewModel.SerialFinder;

    private static string? GiveUpMessage(ConnectionDialogViewModel viewModel, bool wifi) =>
        wifi ? viewModel.WiFiDiscoveryError : viewModel.SerialDiscoveryError;

    private static IEnumerable<string> ListedSerialNumbers(ConnectionDialogViewModel viewModel, bool wifi) =>
        wifi
            ? viewModel.AvailableWiFiDevices.Select(device => device.DeviceSerialNo)
            : viewModel.AvailableSerialDevices.Select(device => device.DeviceSerialNo);

    /// <summary>A device that both transports can list.</summary>
    private static DeviceInfo Board(string serialNumber) => new()
    {
        Name = "Nq1",
        SerialNumber = serialNumber,
        PortName = "COM-" + serialNumber,
        IpAddress = IPAddress.Parse("192.0.2.90"),
        Port = 9760,
    };

    /// <summary>
    /// The handler that the dialog gave to one of the finder's events, taken before a stop
    /// unsubscribes it. That is what Core holds when it is raising the event at that moment.
    /// </summary>
    private static EventHandler<TArgs> HandlerOf<TArgs>(ContinuousDeviceFinder finder, string eventName) =>
        Assert.IsType<EventHandler<TArgs>>(typeof(ContinuousDeviceFinder)
            .GetField(eventName, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(finder));

    #endregion

    #region Busy USB port (#885)

    private const string BusyHint =
        "cat has /dev/cu.usbmodem1101 open. If your DAQiFi device is on this port, close cat to find the device.";

    /// <summary>
    /// What Core's pass report says when <c>cat</c> has the board's port open: the pass did not
    /// probe the port, and names the holder (daqifi-core#1098).
    /// </summary>
    private static IReadOnlyList<BusySerialPort> CatHoldsTheBoardPort() =>
    [
        new BusySerialPort
        {
            PortName = "/dev/cu.usbmodem1101",
            Holders = [new SerialPortHolder { ProcessId = 77703, ProcessName = "cat" }],
        },
    ];

    /// <summary>
    /// When another program holds the board's port, the search does not open it and does not find
    /// the board. A pass with no device must say which program has the port, under the "Scanning…"
    /// text that is still showing.
    /// </summary>
    [Fact]
    public async Task A_pass_with_no_device_names_the_program_that_has_a_usb_port_open()
    {
        using var viewModel = CreateViewModel(SilentScript(), busyPorts: CatHoldsTheBoardPort);
        viewModel.Value.StartSerialDiscovery();

        await WaitUntil(
            viewModel.Value,
            vm => vm.SerialPortBusyHint == BusyHint,
            "A pass with no device must name the program that has the USB port open.");

        Assert.True(
            viewModel.Value.IsSerialDiscoveryScanning,
            "The hint lives in the 'Scanning…' overlay, so that overlay must still show.");
    }

    /// <summary>The other side: with no busy port there is no hint.</summary>
    [Fact]
    public async Task A_pass_with_no_device_and_no_holder_gives_no_hint()
    {
        var checks = 0;
        var script = SilentScript();
        using var viewModel = CreateViewModel(
            script,
            busyPorts: () =>
            {
                Interlocked.Increment(ref checks);
                return [];
            });
        viewModel.Value.StartSerialDiscovery();

        await Eventually.True(() => Volatile.Read(ref checks) >= 1 && script.Sweeps >= 2, "The busy-port report was never read.");

        Assert.Null(viewModel.Value.SerialPortBusyHint);
    }

    /// <summary>
    /// Once the search finds the device, the hint is wrong, so a pass with a device clears it.
    /// </summary>
    [Fact]
    public async Task A_pass_that_finds_the_device_clears_the_hint()
    {
        var script = new SweepScript(sweep => sweep == 1 ? NoDevices() : OneDeviceOn("/dev/cu.usbmodem1101"));
        using var viewModel = CreateViewModel(script, busyPorts: CatHoldsTheBoardPort);
        var sawHint = false;
        viewModel.Value.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ConnectionDialogViewModel.SerialPortBusyHint) &&
                viewModel.Value.SerialPortBusyHint == BusyHint)
            {
                sawHint = true;
            }
        };

        viewModel.Value.StartSerialDiscovery();

        await WaitUntil(
            viewModel.Value,
            vm => vm.AvailableSerialDevices.Count == 1 && vm.SerialPortBusyHint is null,
            "A pass that finds the device must clear the busy-port hint.");
        Assert.True(sawHint, "Arrangement: the first pass, with no device, did not set the hint.");
    }

    /// <summary>
    /// What Core's pass report says on Windows when another program or another DAQiFi window has the
    /// board's port open: the open was refused, and the holder is not named (#1145).
    /// </summary>
    private static IReadOnlyList<BusySerialPort> SomethingHoldsCom5() =>
        [new BusySerialPort { PortName = "COM5" }];

    /// <summary>
    /// On Windows the tab used to scan for ever with no hint, because Core cannot name the holder
    /// (#1145). A pass with no device must name the port.
    /// </summary>
    [Fact]
    public async Task A_pass_with_no_device_names_a_busy_port_whose_holder_is_not_known()
    {
        using var viewModel = CreateViewModel(SilentScript(), busyPorts: SomethingHoldsCom5);
        viewModel.Value.StartSerialDiscovery();

        await WaitUntil(
            viewModel.Value,
            vm => vm.SerialPortBusyHint ==
                  "Another program has COM5 open. If your DAQiFi device is on this port, close that program to find the device.",
            "A pass with no device must name a busy port even when its holder is not known.");
    }

    /// <summary>
    /// Core reports a port that this user may not open as busy, with the reason AccessDenied
    /// (daqifi-core#1210). The tab said that another program had it open (#1240). It must say how
    /// to get access instead, and it must not also show the general help.
    /// </summary>
    [Fact]
    public async Task A_busy_port_that_this_user_may_not_open_gives_the_permission_hint()
    {
        using var viewModel = CreateViewModel(
            SilentScript(),
            busyPorts: () => [new BusySerialPort { PortName = "/dev/ttyACM0", Reason = BusySerialPortReason.AccessDenied }]);
        viewModel.Value.StartSerialDiscovery();

        await WaitUntil(
            viewModel.Value,
            vm => vm.SerialPortBusyHint == SerialPortPermission.Describe("/dev/ttyACM0"),
            "A busy port that this user may not open must get the permission hint.");
        Assert.False(viewModel.Value.SerialScanFoundNothing);
        Assert.DoesNotContain("Another program", viewModel.Value.SerialPortBusyHint, StringComparison.Ordinal);
    }

    /// <summary>
    /// Manual USB (#1240): Core's connect cannot tell a held port from a missing permission on Linux,
    /// so the message uses the reason that the last scan reported for the port.
    /// </summary>
    [Theory]
    [InlineData(BusySerialPortReason.AccessDenied, true)]
    [InlineData(BusySerialPortReason.InUse, false)]
    public async Task A_denied_manual_connect_uses_the_reason_of_the_last_scan(BusySerialPortReason reason, bool saysPermission)
    {
        const string port = "/dev/ttyACM0";
        using var viewModel = CreateViewModel(
            SilentScript(), busyPorts: () => [new BusySerialPort { PortName = port, Reason = reason }]);
        DenyEachConnect(viewModel.Value);
        viewModel.Value.StartSerialDiscovery();
        await WaitUntil(viewModel.Value, vm => vm.SerialPortBusyHint is not null, "The scan must report the port.");
        viewModel.Value.ManualPortName = port;

        await viewModel.Value.ConnectManualSerialCommand.ExecuteAsync(null);

        Assert.Equal(
            saysPermission,
            viewModel.Value.ManualPortError == $"Could not connect to '{port}'. {SerialPortPermission.Describe(port)}");
    }

    /// <summary>Each connect ends as Core reports a port that Linux does not let the app open.</summary>
    private static void DenyEachConnect(ConnectionDialogViewModel viewModel)
    {
        SetPrivateField(viewModel, "_isPortAvailable", (Func<string, bool>)(_ => true));
        SetPrivateField(
            viewModel,
            "_connectDevice",
            (Func<IStreamingDevice, Task<ConnectionAttemptResult>>)(async device =>
            {
                var serial = (SerialStreamingDevice)device;
                serial.FindOtherPortHolders = _ => [];
                serial.CreateTransport = name => throw new SerialPortConnectException(
                    name, SerialPortConnectFailure.AccessDenied, "Access is denied.", new UnauthorizedAccessException());
                await Task.Run(serial.Connect);
                return new ConnectionAttemptResult(serial, DAQiFiConnectionStatus.Error);
            }));
    }

    /// <summary>
    /// Review of PR #1483: the board is plugged in after an empty scan, and the user pushes Connect
    /// before the next one. The scan after the failed connect gives the reason.
    /// </summary>
    [Theory]
    [InlineData(BusySerialPortReason.AccessDenied, true)]
    [InlineData(BusySerialPortReason.InUse, false)]
    public async Task A_denied_manual_connect_before_a_scan_saw_the_port_gets_the_reason_of_the_next_scan(
        BusySerialPortReason reason, bool saysPermission)
    {
        const string port = "/dev/ttyACM0";
        var pluggedIn = false;
        var passesWithPort = 0;
        var thirdPassWithPort = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var viewModel = CreateViewModel(SilentScript(), busyPorts: () =>
        {
            if (!Volatile.Read(ref pluggedIn)) { return []; }

            if (Interlocked.Increment(ref passesWithPort) == 3) { thirdPassWithPort.TrySetResult(); }

            return [new BusySerialPort { PortName = port, Reason = reason }];
        });
        DenyEachConnect(viewModel.Value);
        viewModel.Value.StartSerialDiscovery();
        await WaitUntil(viewModel.Value, vm => vm.SerialScanFoundNothing, "The first scan must find nothing.");
        await viewModel.Value.StopSerialDiscoveryAsync();
        viewModel.Value.ManualPortName = port;

        await viewModel.Value.ConnectManualSerialCommand.ExecuteAsync(null);
        var guess = viewModel.Value.ManualPortError;
        Volatile.Write(ref pluggedIn, true);
        // The first two of these passes are complete then, so their text is in place.
        await thirdPassWithPort.Task.WaitAsync(Patience);

        Assert.Contains("may be in use", guess);
        Assert.Equal(
            saysPermission ? $"Could not connect to '{port}'. {SerialPortPermission.Describe(port)}" : guess,
            viewModel.Value.ManualPortError);
    }

    /// <summary>A second DAQiFi window is the likely holder, so the hint says so in plain words.</summary>
    [Fact]
    public async Task A_busy_port_whose_holder_is_not_known_names_another_daqifi_window()
    {
        using var viewModel = CreateViewModel(
            SilentScript(), busyPorts: SomethingHoldsCom5, anotherWindowIsOpen: true);
        viewModel.Value.StartSerialDiscovery();

        await WaitUntil(
            viewModel.Value,
            vm => vm.SerialPortBusyHint?.StartsWith(
                "Another DAQiFi window or another program has COM5 open.", StringComparison.Ordinal) == true,
            "With another DAQiFi window open, the hint must name it.");
    }

    /// <summary>
    /// On Windows the port of a device this app has connected is busy too, with no holder. The tab
    /// must not tell the user to close this app.
    /// </summary>
    [Fact]
    public async Task A_busy_port_that_this_app_has_connected_gives_no_hint()
    {
        var script = SilentScript();
        using var viewModel = CreateViewModel(script, busyPorts: SomethingHoldsCom5, connectedPorts: ["COM5"]);
        var sawHint = false;
        viewModel.Value.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ConnectionDialogViewModel.SerialPortBusyHint) &&
                viewModel.Value.SerialPortBusyHint is not null)
            {
                sawHint = true;
            }
        };

        viewModel.Value.StartSerialDiscovery();
        await Eventually.True(() => script.Sweeps >= 3, "The scan stopped before the third pass.");

        Assert.Null(viewModel.Value.SerialPortBusyHint);
        Assert.False(sawHint, "The port of a device this app has connected must give no hint.");
    }

    /// <summary>Starting discovery again starts with no hint, like the give-up message.</summary>
    [Fact]
    public void Starting_serial_discovery_again_clears_the_busy_port_hint()
    {
        using var viewModel = CreateViewModel(SilentScript());
        viewModel.Value.SerialPortBusyHint = BusyHint;

        viewModel.Value.StartSerialDiscovery();

        Assert.Null(viewModel.Value.SerialPortBusyHint);
    }

    #endregion

    #region The busy-port hint on the WiFi tab (#885)

    /// <summary>
    /// The dialog opens on the WiFi tab and a port that another program has open does not move it, so
    /// the hint was only on a tab that the user did not see. The WiFi tab must show it too. The
    /// dialog must not move: the busy port can belong to a device that is not a DAQiFi device.
    /// </summary>
    [Fact]
    public async Task The_wifi_tab_names_the_program_that_has_a_usb_port_open()
    {
        using var viewModel = CreateViewModel(SilentScript(), busyPorts: CatHoldsTheBoardPort);
        var shown = BoundWiFiTabHint(viewModel.Value);
        viewModel.Value.StartSerialDiscovery();

        await Eventually.True(() => shown() == BusyHint, "The WiFi tab must show the busy-port hint.");

        Assert.Equal(ConnectionDialogViewModel.WiFiTabIndex, viewModel.Value.SelectedTabIndex);
    }

    [Fact]
    public async Task The_wifi_tab_says_how_to_get_access_to_a_usb_port()
    {
        using var viewModel = CreateViewModel(
            SilentScript(),
            busyPorts: () => [new BusySerialPort { PortName = "/dev/ttyACM0", Reason = BusySerialPortReason.AccessDenied }]);
        var shown = BoundWiFiTabHint(viewModel.Value);
        viewModel.Value.StartSerialDiscovery();

        await Eventually.True(
            () => shown() == SerialPortPermission.Describe("/dev/ttyACM0"),
            "The WiFi tab must say how to get access to the port.");
    }

    /// <summary>With a WiFi device to connect to, the busy USB port is not the user's problem.</summary>
    [Fact]
    public async Task The_wifi_tab_shows_the_hint_only_while_no_wifi_device_is_listed()
    {
        using var viewModel = CreateViewModel(
            SilentScript(),
            wifiScript: new SweepScript(_ => OneWifiDevice()),
            busyPorts: CatHoldsTheBoardPort);
        var shown = BoundWiFiTabHint(viewModel.Value);
        viewModel.Value.StartSerialDiscovery();
        await Eventually.True(() => shown() == BusyHint, "The WiFi tab must show the busy-port hint.");

        viewModel.Value.StartWiFiDiscovery();

        await Eventually.True(() => shown() is null, "The WiFi tab must hide the busy-port hint.");
        Assert.Single(viewModel.Value.AvailableWiFiDevices);
        Assert.Equal(BusyHint, viewModel.Value.SerialPortBusyHint);
    }

    /// <summary>The user is on another tab and types an address: the hint must not take them away.</summary>
    [Fact]
    public async Task The_hint_does_not_move_a_user_who_chose_a_tab()
    {
        using var viewModel = CreateViewModel(SilentScript(), busyPorts: CatHoldsTheBoardPort);
        viewModel.Value.SelectedTabIndex = ConnectionDialogViewModel.ManualWiFiTabIndex;
        viewModel.Value.ManualIpAddress = "192.0.2.";
        var shown = BoundWiFiTabHint(viewModel.Value);

        viewModel.Value.StartSerialDiscovery();
        await Eventually.True(() => shown() == BusyHint, "The WiFi tab must show the busy-port hint.");

        Assert.Equal(ConnectionDialogViewModel.ManualWiFiTabIndex, viewModel.Value.SelectedTabIndex);
        Assert.Equal("192.0.2.", viewModel.Value.ManualIpAddress);
    }

    [Fact]
    public async Task The_wifi_tab_hint_goes_away_when_the_other_program_closes_the_port()
    {
        var held = 1;
        using var viewModel = CreateViewModel(
            SilentScript(),
            busyPorts: () => Volatile.Read(ref held) == 1 ? CatHoldsTheBoardPort() : []);
        var shown = BoundWiFiTabHint(viewModel.Value);
        viewModel.Value.StartSerialDiscovery();
        await Eventually.True(() => shown() == BusyHint, "The WiFi tab must show the busy-port hint.");

        Volatile.Write(ref held, 0);

        await Eventually.True(() => shown() is null, "The WiFi tab must hide the busy-port hint.");
    }

    /// <summary>
    /// When the USB search has stopped, nothing updates the hint, so the USB tab hides it. The WiFi
    /// tab must hide it too.
    /// </summary>
    [Fact]
    public async Task The_wifi_tab_hint_goes_away_when_the_usb_search_stops()
    {
        var broken = 0;
        using var viewModel = CreateViewModel(
            new SweepScript(_ => Volatile.Read(ref broken) == 1 ? Fault() : NoDevices()),
            busyPorts: CatHoldsTheBoardPort);
        var shown = BoundWiFiTabHint(viewModel.Value);
        viewModel.Value.StartSerialDiscovery();

        await Eventually.True(() => shown() == BusyHint, "The WiFi tab must show the busy-port hint.");

        Volatile.Write(ref broken, 1);

        await Eventually.True(() => shown() is null, "The WiFi tab must hide the busy-port hint.");
        Assert.NotNull(viewModel.Value.SerialDiscoveryError);
    }

    /// <summary>
    /// The hint must be on the WiFi tab, and not inside its "Scanning…" overlay: that overlay hides
    /// when WiFi discovery stops, and the user then still needs the reason.
    /// </summary>
    [Fact]
    public void The_wifi_tab_binds_the_hint_outside_its_scanning_overlay()
    {
        var hint = Assert.Single(
            XDocument.Parse(BindingFacts.Source("Daqifi.Avalonia/Daqifi.Desktop/View/ConnectionDialog.axaml")).Descendants(),
            e => (string?)e.Attribute("Text") == "{Binding WiFiTabUsbPortHint}");

        Assert.Equal(
            "{Binding WiFiTabUsbPortHint, Converter={StaticResource NotNullToVis}}",
            (string?)hint.Attribute("IsVisible"));
        Assert.Contains(
            hint.Ancestors(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "ConnTab_Wifi");
        Assert.DoesNotContain(hint.Ancestors(), e => e.Attribute("IsVisible") is not null);
    }

    /// <summary>
    /// What a binding to <see cref="ConnectionDialogViewModel.WiFiTabUsbPortHint"/> shows: the value
    /// at the last change notification for that property. Get it before the scan starts.
    /// </summary>
    private static Func<string?> BoundWiFiTabHint(ConnectionDialogViewModel viewModel)
    {
        var shown = viewModel.WiFiTabUsbPortHint;
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ConnectionDialogViewModel.WiFiTabUsbPortHint))
            {
                Volatile.Write(ref shown, viewModel.WiFiTabUsbPortHint);
            }
        };
        return () => Volatile.Read(ref shown);
    }

    #endregion

    #region USB help after an empty pass (#1118)

    /// <summary>
    /// The USB tab used to scan again and again with no hint. After one full pass with no device
    /// and no busy port, it tells the user what to check.
    /// </summary>
    [Fact]
    public async Task One_empty_usb_pass_shows_the_help()
    {
        using var viewModel = CreateViewModel(SilentScript());
        Assert.False(viewModel.Value.SerialScanFoundNothing);
        viewModel.Value.StartSerialDiscovery();

        await WaitUntil(
            viewModel.Value,
            vm => vm.SerialScanFoundNothing,
            "A completed USB pass that found nothing must show the help text.");

        Assert.True(
            viewModel.Value.IsSerialDiscoveryScanning,
            "The help lives in the 'Scanning…' overlay, so that overlay must still show.");
        Assert.Null(viewModel.Value.SerialPortBusyHint);
    }

    /// <summary>
    /// The busy-port hint names the more specific cause, so the general help must not show with it.
    /// </summary>
    [Fact]
    public async Task A_busy_port_shows_only_the_busy_port_hint()
    {
        var script = SilentScript();
        using var viewModel = CreateViewModel(script, busyPorts: CatHoldsTheBoardPort);
        var sawHelp = false;
        viewModel.Value.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ConnectionDialogViewModel.SerialScanFoundNothing) &&
                viewModel.Value.SerialScanFoundNothing)
            {
                sawHelp = true;
            }
        };

        viewModel.Value.StartSerialDiscovery();

        await WaitUntil(
            viewModel.Value,
            vm => vm.SerialPortBusyHint == BusyHint,
            "Arrangement: a pass with no device must name the program that has the USB port open.");
        await Eventually.True(() => script.Sweeps >= 3, "The scan stopped before the third pass.");

        Assert.False(viewModel.Value.SerialScanFoundNothing);
        Assert.False(sawHelp, "The general help must not show while the busy-port hint shows.");
    }

    /// <summary>
    /// The Windows side of the same rule (#1145): a busy port whose holder is not known still gives
    /// the busy-port hint, so the general help must not show with it.
    /// </summary>
    [Fact]
    public async Task A_busy_port_whose_holder_is_not_known_shows_only_the_busy_port_hint()
    {
        var script = SilentScript();
        using var viewModel = CreateViewModel(script, busyPorts: SomethingHoldsCom5);

        viewModel.Value.StartSerialDiscovery();

        await WaitUntil(
            viewModel.Value,
            vm => vm.SerialPortBusyHint is not null,
            "Arrangement: a pass with no device must name the busy port.");
        await Eventually.True(() => script.Sweeps >= 3, "The scan stopped before the third pass.");

        Assert.False(viewModel.Value.SerialScanFoundNothing);
    }

    /// <summary>
    /// A busy port that this app has connected gives no busy-port hint, so the general help shows:
    /// the search found no other device.
    /// </summary>
    [Fact]
    public async Task A_busy_port_that_this_app_has_connected_shows_the_help()
    {
        using var viewModel = CreateViewModel(SilentScript(), busyPorts: SomethingHoldsCom5, connectedPorts: ["COM5"]);

        viewModel.Value.StartSerialDiscovery();

        await WaitUntil(
            viewModel.Value,
            vm => vm.SerialScanFoundNothing,
            "With only this app's own port busy, a pass with no device must show the help text.");
        Assert.Null(viewModel.Value.SerialPortBusyHint);
    }

    /// <summary>Once the search finds the device, the help is wrong, so a pass with a device clears it.</summary>
    [Fact]
    public async Task A_usb_pass_that_finds_the_device_clears_the_help()
    {
        var script = new SweepScript(sweep => sweep == 1 ? NoDevices() : OneDeviceOn("/dev/cu.usbmodem1101"));
        using var viewModel = CreateViewModel(script);
        var sawHelp = false;
        viewModel.Value.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ConnectionDialogViewModel.SerialScanFoundNothing) &&
                viewModel.Value.SerialScanFoundNothing)
            {
                sawHelp = true;
            }
        };

        viewModel.Value.StartSerialDiscovery();

        await WaitUntil(
            viewModel.Value,
            vm => vm.AvailableSerialDevices.Count == 1 && !vm.SerialScanFoundNothing,
            "A pass that finds the device must clear the help text.");
        Assert.True(sawHelp, "Arrangement: the first pass, with no device, did not show the help.");
    }

    /// <summary>
    /// A pass that failed did not look, so it is not proof that nothing is there. Discovery that
    /// gives up says why in its own message (issue #290).
    /// </summary>
    [Fact]
    public async Task A_failed_usb_pass_is_not_an_empty_pass()
    {
        using var viewModel = CreateViewModel(new SweepScript(_ => Fault()));
        viewModel.Value.StartSerialDiscovery();

        await WaitUntil(
            viewModel.Value,
            vm => vm.SerialDiscoveryError != null,
            "Three consecutive faulted passes must stop USB discovery.");

        Assert.False(viewModel.Value.SerialScanFoundNothing);
    }

    /// <summary>
    /// Starting discovery again starts with no help, like the busy-port hint. A busy port keeps the
    /// passes of the new scan from showing the help again before the assertion.
    /// </summary>
    [Fact]
    public void Starting_serial_discovery_again_clears_the_help()
    {
        using var viewModel = CreateViewModel(SilentScript(), busyPorts: CatHoldsTheBoardPort);
        viewModel.Value.SerialScanFoundNothing = true;

        viewModel.Value.StartSerialDiscovery();

        Assert.False(viewModel.Value.SerialScanFoundNothing);
    }

    #endregion

    #region Busy port on a listed row (#902)

    private const string RowHint = "cat has /dev/cu.usbmodem1101 open. Close cat, then connect.";

    /// <summary>
    /// A program can open the board's port after the search lists the board. Core keeps the listed
    /// board and reports its port busy. The row must then say which program has the port, before
    /// the user presses Connect.
    /// </summary>
    [Fact]
    public async Task A_listed_row_names_the_program_that_has_its_port_open()
    {
        using var viewModel = CreateViewModel(
            new SweepScript(_ => OneDeviceOn("/dev/cu.usbmodem1101")),
            busyPorts: CatHoldsTheBoardPort);
        viewModel.Value.StartSerialDiscovery();

        await Eventually.True(
            () => viewModel.Value.AvailableSerialDevices.FirstOrDefault()?.PortBusyHint == RowHint,
            "A listed row whose port another program has open must name that program.");

        Assert.Null(viewModel.Value.SerialPortBusyHint);
    }

    /// <summary>The other side: a row whose port is not busy shows no hint.</summary>
    [Fact]
    public async Task A_listed_row_with_no_holder_gives_no_hint()
    {
        var checks = 0;
        using var viewModel = CreateViewModel(
            new SweepScript(_ => OneDeviceOn("/dev/cu.usbmodem1101")),
            busyPorts: () =>
            {
                Interlocked.Increment(ref checks);
                return [];
            });
        viewModel.Value.StartSerialDiscovery();

        await Eventually.True(
            () => Volatile.Read(ref checks) >= 1 && viewModel.Value.AvailableSerialDevices.Count == 1,
            "The busy-port report of the listed row was never read.");

        Assert.Null(viewModel.Value.AvailableSerialDevices[0].PortBusyHint);
    }

    /// <summary>
    /// When the other program closes the port, the hint is wrong, so the next pass clears it.
    /// </summary>
    [Fact]
    public async Task A_row_hint_clears_when_the_other_program_closes_the_port()
    {
        var held = 1;
        using var viewModel = CreateViewModel(
            new SweepScript(_ => OneDeviceOn("/dev/cu.usbmodem1101")),
            busyPorts: () => Volatile.Read(ref held) == 1 ? CatHoldsTheBoardPort() : []);
        viewModel.Value.StartSerialDiscovery();

        await Eventually.True(
            () => viewModel.Value.AvailableSerialDevices.FirstOrDefault()?.PortBusyHint == RowHint,
            "Arrangement: the row never showed the hint.");

        Volatile.Write(ref held, 0);

        await Eventually.True(
            () => viewModel.Value.AvailableSerialDevices.FirstOrDefault() is { PortBusyHint: null },
            "The row hint must clear when the other program closes the port.");
        Assert.Single(viewModel.Value.AvailableSerialDevices);
    }

    #endregion

    #region WiFi

    /// <summary>The WiFi counterpart of <see cref="A_faulting_serial_pass_ends_the_pass_not_the_scan"/>.</summary>
    [Fact]
    public async Task A_faulting_wifi_pass_ends_the_pass_not_the_scan()
    {
        var script = new SweepScript(sweep => sweep == 1 ? Fault() : NoDevices());

        using var viewModel = CreateViewModel(SilentScript(), wifiScript: script);
        viewModel.Value.StartWiFiDiscovery();

        await Eventually.True(
            () => script.Sweeps >= 3,
            "One faulted pass must end that pass, not WiFi discovery — the scan stopped instead of sweeping again.");

        Assert.Null(viewModel.Value.WiFiDiscoveryError);
    }

    /// <summary>The WiFi counterpart of <see cref="Repeated_serial_pass_faults_stop_discovery_and_say_why"/>.</summary>
    [Fact]
    public async Task Repeated_wifi_pass_faults_stop_discovery_and_say_why()
    {
        var script = new SweepScript(_ => Fault());

        using var viewModel = CreateViewModel(SilentScript(), wifiScript: script);
        viewModel.Value.StartWiFiDiscovery();

        await WaitUntil(
            viewModel.Value,
            vm => vm.WiFiDiscoveryError != null,
            "Three consecutive faulted passes must stop WiFi discovery and say so.");

        Assert.False(viewModel.Value.IsWiFiDiscoveryScanning);
    }

    #endregion

    #region WiFi help after an empty pass (issue #775)

    /// <summary>
    /// The WiFi tab used to scan again and again with no hint. After one full pass with no device,
    /// it tells the user what to check.
    /// </summary>
    [Fact]
    public async Task One_empty_wifi_pass_shows_the_help()
    {
        var script = new SweepScript(_ => NoDevices());

        using var viewModel = CreateViewModel(SilentScript(), wifiScript: script);
        Assert.False(viewModel.Value.WiFiScanFoundNothing);
        viewModel.Value.StartWiFiDiscovery();

        await WaitUntil(
            viewModel.Value,
            vm => vm.WiFiScanFoundNothing,
            "A completed WiFi pass that found nothing must show the help text.");

        Assert.True(viewModel.Value.IsWiFiDiscoveryScanning);
    }

    [Fact]
    public async Task A_wifi_pass_that_finds_a_device_shows_no_help()
    {
        var script = new SweepScript(_ => OneWifiDevice());

        using var viewModel = CreateViewModel(SilentScript(), wifiScript: script);
        viewModel.Value.StartWiFiDiscovery();

        await Eventually.True(
            () => script.Sweeps >= 3 && viewModel.Value.AvailableWiFiDevices.Count == 1,
            "The scripted device must be found.");

        Assert.False(viewModel.Value.WiFiScanFoundNothing);
    }

    /// <summary>
    /// A pass that failed did not look, so it is not proof that nothing is there. Discovery that
    /// gives up says why in its own message (issue #290).
    /// </summary>
    [Fact]
    public async Task A_failed_wifi_pass_is_not_an_empty_pass()
    {
        var script = new SweepScript(_ => Fault());

        using var viewModel = CreateViewModel(SilentScript(), wifiScript: script);
        viewModel.Value.StartWiFiDiscovery();

        await WaitUntil(
            viewModel.Value,
            vm => vm.WiFiDiscoveryError != null,
            "Three consecutive faulted passes must stop WiFi discovery.");

        Assert.False(viewModel.Value.WiFiScanFoundNothing);
    }

    private static Task<IEnumerable<IDeviceInfo>> OneWifiDevice() =>
        Task.FromResult<IEnumerable<IDeviceInfo>>(
        [
            new DeviceInfo
            {
                Name = "Nq1",
                SerialNumber = "SN-775",
                MacAddress = "AA:BB:CC:00:07:75",
                IpAddress = IPAddress.Parse("192.0.2.75"),
                Port = 9760,
                ConnectionType = ConnectionType.Wifi,
            },
        ]);

    #endregion

    #region Harness

    private const int MaxConsecutiveDiscoveryFaults = DiscoveryScan.MaxConsecutiveFaults;

    private static Task<IEnumerable<IDeviceInfo>> NoDevices() =>
        Task.FromResult(Enumerable.Empty<IDeviceInfo>());

    private static Task<IEnumerable<IDeviceInfo>> Fault() =>
        Task.FromException<IEnumerable<IDeviceInfo>>(new IOException("enumerating ports failed"));

    private static Task<IEnumerable<IDeviceInfo>> OneDeviceOn(string portName) =>
        Task.FromResult<IEnumerable<IDeviceInfo>>(
        [
            new DeviceInfo
            {
                Name = portName,
                SerialNumber = "SN-" + portName,
                FirmwareVersion = "1.0.1.24",
                PortName = portName,
                ConnectionType = ConnectionType.Serial,
            },
        ]);

    private static SweepScript SilentScript() => new(_ => NoDevices());

    /// <summary>
    /// For a test that raises the finder's events by hand: no pass of either transport ends while it
    /// runs. A pass that ends between two faults sent by hand clears the fault count, so the scan
    /// does not give up, and its report uses the marshal that the test watches.
    /// </summary>
    private static ClosingViewModel CreateViewModelWithOpenPasses()
    {
        var script = new SweepScript(_ => new TaskCompletionSource<IEnumerable<IDeviceInfo>>().Task) { EndsOnCancel = true };
        var viewModel = CreateViewModel(script, wifiScript: script);
        SetPrivateField(viewModel.Value, "_serialPassTimeout", TimeSpan.FromHours(1));
        SetPrivateField(viewModel.Value, "_wifiPassTimeout", TimeSpan.FromHours(1));
        return viewModel;
    }

    /// <summary>
    /// Waits for a bound property to reach the state under test, driven by the view model's own
    /// change notifications rather than by polling.
    /// </summary>
    private static async Task WaitUntil(
        ConnectionDialogViewModel viewModel,
        Func<ConnectionDialogViewModel, bool> reached,
        string because)
    {
        var satisfied = new TaskCompletionSource();

        void OnChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (reached(viewModel)) { satisfied.TrySetResult(); }
        }

        viewModel.PropertyChanged += OnChanged;
        try
        {
            // Cover the case where it is already true, or became true between the check and the
            // subscription.
            if (reached(viewModel)) { return; }

            await satisfied.Task.WaitAsync(Patience);
        }
        catch (TimeoutException)
        {
            Assert.Fail(because);
        }
        finally
        {
            viewModel.PropertyChanged -= OnChanged;
        }
    }

    /// <summary>
    /// A view model with no bootloader watcher, both finder seams replaced by scripted stand-ins that
    /// open nothing, the busy ports of each pass report scripted (a scripted
    /// finder cannot put them in Core's report), and the scan cadence shortened.
    /// </summary>
    private static ClosingViewModel CreateViewModel(
        SweepScript script,
        SweepScript? wifiScript = null,
        Action<ScriptedSerialFinder>? onSerialFinderCreated = null,
        Func<IReadOnlyList<BusySerialPort>>? busyPorts = null,
        IReadOnlyCollection<string>? connectedPorts = null,
        bool anotherWindowIsOpen = false)
    {
        var viewModel = new ConnectionDialogViewModel(null!, null, connectionManager: new ConnectionManager(() => [], _ => { }));
        SetPrivateField(
            viewModel,
            "_busyPortsOf",
            (Func<DiscoveryPassReport, IReadOnlyList<BusySerialPort>>)(_ => busyPorts?.Invoke() ?? []));
        SetPrivateField(
            viewModel,
            "_connectedSerialPorts",
            (Func<IReadOnlyCollection<string>>)(() => connectedPorts ?? []));
        SetPrivateField(viewModel, "_isAnotherWindowOpen", (Func<bool>)(() => anotherWindowIsOpen));
        SetPrivateField(
            viewModel,
            "_createSerialFinder",
            (Func<SerialDeviceFinder>)(() =>
            {
                var finder = new ScriptedSerialFinder(script);
                onSerialFinderCreated?.Invoke(finder);
                return finder;
            }));
        SetPrivateField(
            viewModel,
            "_createWifiFinder",
            (Func<WifiDeviceFinder>)(() => new ScriptedWiFiFinder(wifiScript ?? SilentScript())));
        SetPrivateField(viewModel, "_createMdnsFinder", (Func<Daqifi.Core.Device.Discovery.IDeviceFinder?>)(static () => null));
        SetPrivateField(viewModel, "_serialScanInterval", TestInterval);
        SetPrivateField(viewModel, "_wifiScanInterval", TestInterval);

        return new ClosingViewModel(viewModel);
    }

    /// <summary>
    /// Decides every pass from its 1-based pass number, and counts them.
    /// </summary>
    private sealed class SweepScript(Func<int, Task<IEnumerable<IDeviceInfo>>> decide)
    {
        private int _sweeps;

        public int Sweeps => Volatile.Read(ref _sweeps);

        /// <summary>A stop ends the sweep, as in Core's finders. Without it, a stop waits for the pass timeout.</summary>
        public bool EndsOnCancel { get; init; }

        public Task<IEnumerable<IDeviceInfo>> NextSweep(CancellationToken cancellationToken)
        {
            var sweep = decide(Interlocked.Increment(ref _sweeps));
            return EndsOnCancel ? sweep.WaitAsync(cancellationToken) : sweep;
        }
    }

    /// <summary>
    /// A serial finder that reports whatever the script says and opens nothing. The real one
    /// <c>SerialPort.Open</c>s every DAQiFi VID/PID port on the machine as soon as discovery starts,
    /// which a unit test must never do.
    /// </summary>
    /// <remarks>
    /// Overrides the pass, not <c>DiscoverAsync</c>, as a Core 2.0 finder does: the base class then
    /// raises <c>DiscoveryCompleted</c> after every pass, a faulted one included and before the
    /// fault reaches <c>ScanError</c>. That is the real behaviour, and the reason the dialog resets its
    /// fault counter from the pass report instead.
    /// </remarks>
    private sealed class ScriptedSerialFinder(SweepScript script) : SerialDeviceFinder
    {
        protected override async Task<IReadOnlyList<IDeviceInfo>> RunPassAsync(CancellationToken cancellationToken)
        {
            var found = await script.NextSweep(cancellationToken).ConfigureAwait(false);
            return [.. found];
        }
    }

    /// <summary>The WiFi counterpart, which likewise binds no socket.</summary>
    private sealed class ScriptedWiFiFinder(SweepScript script) : WifiDeviceFinder
    {
        protected override async Task<IReadOnlyList<IDeviceInfo>> RunPassAsync(CancellationToken cancellationToken)
        {
            var found = await script.NextSweep(cancellationToken).ConfigureAwait(false);
            return [.. found];
        }
    }

    /// <summary>
    /// Closes the view model at the end of a test, which stops the scans these tests start. Without it
    /// a scan would keep sweeping for the rest of the run.
    /// </summary>
    private sealed class ClosingViewModel(ConnectionDialogViewModel value) : IDisposable
    {
        public ConnectionDialogViewModel Value { get; } = value;

        public void Dispose() => Value.Close();
    }

    private static void SetPrivateField(ConnectionDialogViewModel viewModel, string fieldName, object? value)
    {
        var field = typeof(ConnectionDialogViewModel).GetField(
            fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(viewModel, value);
    }

    #endregion
}

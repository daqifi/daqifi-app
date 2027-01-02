using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.Device.WiFiDevice;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Pins what the connect dialog shows while a connect runs and after one fails.
///
/// <para>
/// #1131: the WiFi list's Connect closed the dialog whatever the result, so a board that refused
/// (it takes one TCP client, and a phone already held it) looked exactly like a connect that did
/// nothing. The dialog must stay open, say why in plain words, and keep the device listed for a retry.
/// </para>
///
/// <para>
/// #1134: a connect takes 2 to 12 s, and the only change on screen was a dimmed button. Every tab
/// must show "Connecting to …" with the device, address or port until the connect ends.
/// </para>
///
/// <para>
/// No test here reaches a device. The connect is replaced through the <c>_connectDevice</c> seam,
/// except in the loopback tests, which connect through a real <c>ConnectionManager</c> to a
/// local port that refuses or that accepts and closes at once. The finders that a failed attempt
/// restarts are silent stand-ins.
/// </para>
/// </summary>
public sealed class ConnectionDialogConnectFeedbackTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-connect-feedback-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task A_failed_wifi_list_connect_keeps_the_dialog_open_and_says_why()
    {
        using var viewModel = CreateViewModel();
        var closeRequested = false;
        viewModel.Value.CloseRequested += (_, _) => closeRequested = true;
        ReplaceConnect(viewModel.Value, DAQiFiConnectionStatus.Error);
        var device = WiFiDevice("Bench board");
        viewModel.Value.AvailableWiFiDevices.Add(device);

        await viewModel.Value.ConnectCommand.ExecuteAsync(new[] { device });

        Assert.False(closeRequested, "A failed connect must leave the dialog open (#1131).");
        Assert.Equal(ConnectionDialogViewModel.WiFiConnectErrorFor(device), viewModel.Value.WiFiConnectError);
        Assert.StartsWith("Could not connect to 'Bench board'.", viewModel.Value.WiFiConnectError);
        Assert.Contains("one connection at a time", viewModel.Value.WiFiConnectError);
        Assert.Contains(device, viewModel.Value.AvailableWiFiDevices);
        Assert.NotNull(viewModel.Value.WiFiFinder);
        Assert.Null(viewModel.Value.ConnectingText);
    }

    /// <summary>Declining the duplicate-device prompt is the user's choice, not a failure.</summary>
    [Fact]
    public async Task A_declined_duplicate_prompt_says_nothing_and_does_not_close()
    {
        using var viewModel = CreateViewModel();
        var closeRequested = false;
        viewModel.Value.CloseRequested += (_, _) => closeRequested = true;
        ReplaceConnect(viewModel.Value, DAQiFiConnectionStatus.Disconnected);

        await viewModel.Value.ConnectCommand.ExecuteAsync(new[] { WiFiDevice("Bench board") });

        Assert.False(closeRequested);
        Assert.Null(viewModel.Value.WiFiConnectError);
        Assert.NotNull(viewModel.Value.WiFiFinder);
    }

    /// <summary>A CANCEL leaves out only that board. The dialog stays open, because not all came.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_CANCEL_for_one_of_several_boards_connects_the_others(bool usb)
    {
        using var viewModel = CreateViewModel();
        var closeRequested = false;
        viewModel.Value.CloseRequested += (_, _) => closeRequested = true;
        IStreamingDevice[] devices = usb
            ? [new SerialStreamingDevice("COM-TEST-A", "A", "", ""), new SerialStreamingDevice("COM-TEST-B", "B", "", "")]
            : [WiFiDevice("A"), WiFiDevice("B")];
        var attempted = new List<string>();
        SetPrivateField(
            viewModel.Value,
            "_connectDevice",
            (Func<IStreamingDevice, Task<ConnectionAttemptResult>>)(device =>
            {
                attempted.Add(device.Name);
                var status = device.Name == "A" ? DAQiFiConnectionStatus.Disconnected : DAQiFiConnectionStatus.Connected;
                return Task.FromResult(new ConnectionAttemptResult(device, status));
            }));

        await (usb ? viewModel.Value.ConnectSerialCommand : viewModel.Value.ConnectCommand).ExecuteAsync(devices);

        Assert.Equal(["A", "B"], attempted);
        Assert.False(closeRequested);
        Assert.Null(viewModel.Value.WiFiConnectError);
        Assert.Null(viewModel.Value.SerialConnectError);
        Assert.Null(viewModel.Value.ConnectingText);
    }

    /// <summary>
    /// Through the real <c>ConnectionManager</c> and the real connect. This process has no window for
    /// the question, so the answer is the safe one.
    /// </summary>
    [Fact]
    public async Task A_board_in_use_that_the_user_leaves_alone_is_no_error()
    {
        using var board = new BoardInUse(ConnectionType.Wifi, "0");
        using var viewModel = CreateViewModel(realConnect: true);
        viewModel.Value.UiThread = new TestUiThread { PostTo = action => action() };
        var closeRequested = false;
        viewModel.Value.CloseRequested += (_, _) => closeRequested = true;

        await viewModel.Value.ConnectCommand.ExecuteAsync(new[] { board.Device });

        Assert.True(board.Device.WasTakeOverDeclined);
        Assert.False(closeRequested);
        Assert.Null(viewModel.Value.WiFiConnectError);
        Assert.Equal("0", board.StreamsTo);
    }

    /// <summary>Each board in use has its own question, and a Cancel leaves out only that board.</summary>
    [Fact]
    public async Task Of_several_boards_only_those_in_use_are_left_out()
    {
        using var streams = new BoardInUse(ConnectionType.Wifi, "0", serial: 501);
        using var records = new BoardInUse(ConnectionType.Wifi, "2", serial: 502);
        using var free = new BoardInUse(ConnectionType.Wifi, null, serial: 503);
        using var viewModel = CreateViewModel(realConnect: true);
        viewModel.Value.UiThread = new TestUiThread { PostTo = action => action() };
        var closeRequested = false;
        viewModel.Value.CloseRequested += (_, _) => closeRequested = true;
        try
        {
            await viewModel.Value.ConnectCommand.ExecuteAsync(new[] { streams.Device, records.Device, free.Device });

            Assert.True(streams.Device.WasTakeOverDeclined);
            Assert.True(records.Device.WasTakeOverDeclined);
            Assert.Equal([], streams.Changes.Concat(records.Changes));
            Assert.True(free.Device.IsConnected, free.Device.LastConnectError?.ToString());
            Assert.False(closeRequested);
            Assert.Null(viewModel.Value.WiFiConnectError);
        }
        finally
        {
            ConnectionManager.Instance.Disconnect(free.Device);
        }
    }

    /// <summary>
    /// The answer of the second board is late. In that time the first one is selected and the row of
    /// the second one changes. Each question must still name the board that it is for.
    /// </summary>
    [Fact]
    public async Task With_several_boards_each_question_names_its_own()
    {
        using var first = new BoardInUse(ConnectionType.Wifi, "0", serial: 511);
        using var second = new BoardInUse(ConnectionType.Wifi, "2", serial: 512);
        first.Device.FriendlyName = "Kiln rig";
        second.Device.FriendlyName = "Cold room";
        using var viewModel = CreateViewModel(realConnect: true);
        var questions = new List<string>();
        SetPrivateField(
            viewModel.Value, "_askToTakeOver", (Func<TakeOverQuestion, CancellationToken, Task<bool>>)((question, _) =>
            {
                questions.Add(question.Text);
                return Task.FromResult(false);
            }));
        second.OnAsked = () =>
        {
            viewModel.Value.SelectedWiFiDevices.Add((DaqifiStreamingDevice)first.Device);
            second.Device.FriendlyName = "Other name";
        };

        await viewModel.Value.ConnectCommand.ExecuteAsync(new[] { first.Device, second.Device });

        Assert.Equal(
            [
                "Kiln rig (127.0.0.1)\nAnother program gets data from this board now. If you take over, its stream or recording ends.",
                "Cold room (127.0.0.1)\nThis board is recording to its SD card. If you take over, that recording ends.",
            ],
            questions);
        Assert.Equal([], first.Changes.Concat(second.Changes));
    }

    /// <summary>A restart or a USB connect would end the stream of another program, so the text asks for them only when nobody uses the board.</summary>
    [Fact]
    public async Task A_board_that_does_not_say_who_uses_it_gives_the_short_text()
    {
        using var board = new BoardInUse(ConnectionType.Wifi, "0") { IsMute = true };
        using var viewModel = CreateViewModel(realConnect: true);

        await viewModel.Value.ConnectCommand.ExecuteAsync(new[] { board.Device });

        Assert.EndsWith(
            "The board did not answer. Wait 30 s and connect again. If nobody uses it or records with it, connect over " +
            "USB or switch it off and on.",
            viewModel.Value.WiFiConnectError);
    }

    /// <summary>A failed switch to WiFi kept the USB link, so the advice to connect over USB is wrong then.</summary>
    [Fact]
    public async Task A_switch_that_fails_says_that_the_board_is_still_connected()
    {
        using var viewModel = CreateViewModel();
        var manager = (ConnectionManager)typeof(ConnectionDialogViewModel)
            .GetField("_connectionManager", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(viewModel.Value)!;
        var usb = new DroppableTestDevice("SN-TEST-1", ConnectionType.Usb) { PretendConnectSucceeds = true };
        Assert.True((await manager.Connect(usb)).IsConnected);
        ReplaceConnect(viewModel.Value, DAQiFiConnectionStatus.Error);
        var wifi = WiFiDevice("Bench board");
        wifi.DeviceSerialNo = "SN-TEST-1";

        await viewModel.Value.ConnectCommand.ExecuteAsync(new[] { wifi });

        Assert.Equal(
            "Could not connect to 'Bench board' over WiFi. It is still connected over USB. " +
            "To try again, wait 1 minute and click Connect.",
            viewModel.Value.WiFiConnectError);
    }

    [Fact]
    public async Task A_connect_that_works_closes_the_dialog_and_clears_the_last_error()
    {
        using var viewModel = CreateViewModel();
        var closeRequested = false;
        viewModel.Value.CloseRequested += (_, _) => closeRequested = true;
        var device = WiFiDevice("Bench board");

        ReplaceConnect(viewModel.Value, DAQiFiConnectionStatus.Error);
        await viewModel.Value.ConnectCommand.ExecuteAsync(new[] { device });
        Assert.NotNull(viewModel.Value.WiFiConnectError);

        ReplaceConnect(viewModel.Value, DAQiFiConnectionStatus.Connected);
        await viewModel.Value.ConnectCommand.ExecuteAsync(new[] { device });

        Assert.True(closeRequested);
        Assert.Null(viewModel.Value.WiFiConnectError);
    }

    /// <summary>The first failure ends the run, so a later device cannot hide it.</summary>
    [Fact]
    public async Task A_failure_on_the_first_of_several_devices_stops_the_run()
    {
        using var viewModel = CreateViewModel();
        var attempted = new List<IStreamingDevice>();
        SetPrivateField(
            viewModel.Value,
            "_connectDevice",
            (Func<IStreamingDevice, Task<ConnectionAttemptResult>>)(device =>
            {
                attempted.Add(device);
                return Task.FromResult(new ConnectionAttemptResult(device, DAQiFiConnectionStatus.Error));
            }));
        var first = WiFiDevice("First board");

        await viewModel.Value.ConnectCommand.ExecuteAsync(new[] { first, WiFiDevice("Second board") });

        Assert.Equal([first], attempted);
        Assert.StartsWith("Could not connect to 'First board'.", viewModel.Value.WiFiConnectError);
    }

    /// <summary>
    /// PR #1139 review: with A and B picked, A connects and B fails. A second click must try only B,
    /// because A is already connected and a second try meets the duplicate-device prompt.
    /// </summary>
    [Fact]
    public async Task A_retry_after_a_partial_failure_does_not_connect_the_device_that_worked_again()
    {
        using var viewModel = CreateViewModel();
        var a = WiFiDevice("Board A");
        var b = WiFiDevice("Board B");
        var attempted = new List<string>();
        SetPrivateField(
            viewModel.Value,
            "_connectDevice",
            (Func<IStreamingDevice, Task<ConnectionAttemptResult>>)(device =>
            {
                attempted.Add(device.Name);
                var status = ReferenceEquals(device, a) ? DAQiFiConnectionStatus.Connected : DAQiFiConnectionStatus.Error;
                return Task.FromResult(new ConnectionAttemptResult(device, status));
            }));
        viewModel.Value.AvailableWiFiDevices.Add(a);
        viewModel.Value.AvailableWiFiDevices.Add(b);
        viewModel.Value.SelectedWiFiDevices.Add(a);
        viewModel.Value.SelectedWiFiDevices.Add(b);

        await viewModel.Value.ConnectCommand.ExecuteAsync(viewModel.Value.SelectedWiFiDevices);
        await viewModel.Value.ConnectCommand.ExecuteAsync(viewModel.Value.SelectedWiFiDevices);

        Assert.Equal(["Board A", "Board B", "Board B"], attempted);
        Assert.Equal([b], viewModel.Value.SelectedWiFiDevices);
    }

    /// <summary>
    /// The USB list's counterpart: a second click must not ask the duplicate-device question for A,
    /// where Cancel leaves B untried and Switch drops the connection that works.
    /// </summary>
    [Fact]
    public async Task A_usb_retry_after_a_partial_failure_does_not_connect_the_device_that_worked_again()
    {
        using var viewModel = CreateViewModel();
        var a = new SerialStreamingDevice("COM-TEST-A", "Board A", "", "");
        var b = new SerialStreamingDevice("COM-TEST-B", "Board B", "", "");
        var attempted = new List<string>();
        SetPrivateField(
            viewModel.Value,
            "_connectDevice",
            (Func<IStreamingDevice, Task<ConnectionAttemptResult>>)(device =>
            {
                attempted.Add(device.Name);
                var status = ReferenceEquals(device, a) ? DAQiFiConnectionStatus.Connected : DAQiFiConnectionStatus.Error;
                return Task.FromResult(new ConnectionAttemptResult(device, status));
            }));
        viewModel.Value.AvailableSerialDevices.Add(a);
        viewModel.Value.AvailableSerialDevices.Add(b);
        viewModel.Value.SelectedSerialDevices.Add(a);
        viewModel.Value.SelectedSerialDevices.Add(b);

        await viewModel.Value.ConnectSerialCommand.ExecuteAsync(viewModel.Value.SelectedSerialDevices);
        await viewModel.Value.ConnectSerialCommand.ExecuteAsync(viewModel.Value.SelectedSerialDevices);

        Assert.Equal(["Board A", "Board B", "Board B"], attempted);
        Assert.Equal([b], viewModel.Value.SelectedSerialDevices);
    }

    /// <summary>
    /// PR #1139 review: the list is kept across the restart after a failure, so when the restarted
    /// scan finds the same board at a new address, the row (and the retry) must use the new address.
    /// </summary>
    [Fact]
    public async Task A_kept_row_takes_the_new_address_when_the_restarted_scan_finds_the_board_there()
    {
        using var viewModel = CreateViewModel();
        var targets = new List<string>();
        SetPrivateField(
            viewModel.Value,
            "_connectDevice",
            (Func<IStreamingDevice, Task<ConnectionAttemptResult>>)(device =>
            {
                targets.Add(device.IpAddress);
                return Task.FromResult(new ConnectionAttemptResult(device, DAQiFiConnectionStatus.Error));
            }));
        var old = new DaqifiStreamingDevice(BoardAt("192.0.2.10"));
        viewModel.Value.AvailableWiFiDevices.Add(old);
        viewModel.Value.SelectedWiFiDevices.Add(old);

        await viewModel.Value.ConnectCommand.ExecuteAsync(viewModel.Value.SelectedWiFiDevices);
        viewModel.Value.HandleCoreWifiDeviceDiscovered(
            viewModel.Value.WiFiFinder, new DeviceDiscoveredEventArgs(BoardAt("192.0.2.11")));
        await viewModel.Value.ConnectCommand.ExecuteAsync(viewModel.Value.SelectedWiFiDevices);

        Assert.Equal(["192.0.2.10", "192.0.2.11"], targets);
        var row = Assert.Single(viewModel.Value.AvailableWiFiDevices);
        Assert.Equal("192.0.2.11", row.IpAddress);
        Assert.Same(row, Assert.Single(viewModel.Value.SelectedWiFiDevices));
    }

    /// <summary>The same board at the same address keeps its row (and its selection) as it is.</summary>
    [Fact]
    public async Task A_kept_row_found_again_at_the_same_address_is_left_alone()
    {
        using var viewModel = CreateViewModel();
        ReplaceConnect(viewModel.Value, DAQiFiConnectionStatus.Error);
        var row = new DaqifiStreamingDevice(BoardAt("192.0.2.10"));
        viewModel.Value.AvailableWiFiDevices.Add(row);
        viewModel.Value.SelectedWiFiDevices.Add(row);

        await viewModel.Value.ConnectCommand.ExecuteAsync(viewModel.Value.SelectedWiFiDevices);
        viewModel.Value.HandleCoreWifiDeviceDiscovered(
            viewModel.Value.WiFiFinder, new DeviceDiscoveredEventArgs(BoardAt("192.0.2.10")));

        Assert.Same(row, Assert.Single(viewModel.Value.AvailableWiFiDevices));
        Assert.Same(row, Assert.Single(viewModel.Value.SelectedWiFiDevices));
    }

    /// <summary>
    /// End to end through <c>ConnectionManager</c>: a closed loopback port refuses at once, as a
    /// board with no listener does.
    /// </summary>
    [Fact]
    public async Task A_refused_wifi_connect_through_the_real_connection_manager_shows_the_message()
    {
        using var viewModel = CreateViewModel(realConnect: true);
        var closeRequested = false;
        viewModel.Value.CloseRequested += (_, _) => closeRequested = true;
        var device = new DaqifiStreamingDevice(IPAddress.Loopback, ClosedLoopbackPort(), "Refusing board");

        await viewModel.Value.ConnectCommand.ExecuteAsync(new[] { device });

        Assert.False(closeRequested);
        Assert.StartsWith("Could not connect to 'Refusing board'.", viewModel.Value.WiFiConnectError);
        // A refusal is an answer: the network works, and no other app is the cause. Nor is it a board that
        // stopped answering (#1262).
        Assert.Contains("The network works, but the address refused the connection.", viewModel.Value.WiFiConnectError);
        Assert.DoesNotContain("other app", viewModel.Value.WiFiConnectError);
        Assert.DoesNotContain("off and then on", viewModel.Value.WiFiConnectError);
        Assert.Null(viewModel.Value.ConnectingText);
    }

    /// <summary>
    /// The case #1131 was found with: the board accepts the TCP connection and closes it at once,
    /// because another client already holds its one slot.
    /// </summary>
    [Fact]
    public async Task A_board_that_accepts_and_closes_at_once_shows_the_message()
    {
        using var board = new AcceptAndCloseListener();
        using var viewModel = CreateViewModel(realConnect: true);
        var closeRequested = false;
        viewModel.Value.CloseRequested += (_, _) => closeRequested = true;
        var device = new DaqifiStreamingDevice(IPAddress.Loopback, board.Port, "Busy board");

        await viewModel.Value.ConnectCommand.ExecuteAsync(new[] { device });

        Assert.False(closeRequested);
        // A taken slot and a mute board (PR #1263 board check) both do this: both steps, in order.
        Assert.Equal(
            "Could not connect to 'Busy board'. The device accepts one connection at a time. Close other " +
            "apps that use it, wait 1 minute, and connect again. If nobody uses it or records with it, connect " +
            "over USB or switch it off and on.",
            viewModel.Value.WiFiConnectError);
    }

    /// <summary>
    /// #1262: a board whose WiFi console stopped answering accepts the TCP connection and sends
    /// nothing. No other app holds it and the network is good, so the message must say to switch
    /// it off and on, not to close other apps.
    /// </summary>
    [Fact]
    public async Task A_board_that_accepts_and_does_not_answer_says_switch_it_off_and_on()
    {
        using var board = new SilentLoopbackBoard();
        using var viewModel = CreateViewModel(realConnect: true);
        var device = new DaqifiStreamingDevice(IPAddress.Loopback, board.Port, "Mute board")
        {
            ChannelPopulationTimeout = SilentLoopbackBoard.StatusWait,
        };

        await viewModel.Value.ConnectCommand.ExecuteAsync(new[] { device });

        Assert.Equal(
            "Could not connect to 'Mute board'. The device accepted the connection but did not answer. " +
            "Switch the device off and then on, wait 30 s, and connect again.",
            viewModel.Value.WiFiConnectError);
    }

    /// <summary>
    /// #1190: a discovered row has a serial number, and the board that accepts the connection does
    /// not confirm it. It can be a different board, so the message says to search first.
    /// </summary>
    [Theory]
    [InlineData(false, "The device accepted the connection but did not confirm its serial number. If a " +
                       "new scan finds your device and this occurs again, switch your device off and " +
                       "then on, and wait 30 s.")]
    [InlineData(true, "A different device answered at this address.")]
    public async Task A_discovered_board_that_does_not_confirm_its_serial_says_search_again(
        bool answers, string problem)
    {
        using var silent = new SilentLoopbackBoard();
        using var other = new LoopbackBoard(new DaqifiOutMessage { DeviceSn = 456, DigitalPortNum = 16 });
        using var viewModel = CreateViewModel(realConnect: true);
        var device = new DaqifiStreamingDevice(BoardAt("127.0.0.1") with
        {
            SerialNumber = "123",
            Port = answers ? other.Port : silent.Port,
        })
        {
            ChannelPopulationTimeout = answers ? null : SilentLoopbackBoard.StatusWait,
        };

        await viewModel.Value.ConnectCommand.ExecuteAsync(new[] { device });

        Assert.Equal(
            $"Could not connect to '{DeviceLabels.ForDiscovery(device)}'. {problem} " +
            "Wait until the search finds your device again, and then click Connect.",
            viewModel.Value.WiFiConnectError);
    }

    /// <summary>
    /// #1262, Manual WiFi. Manual WiFi always uses the board's port 9760, so the connect is
    /// replaced with one to a loopback port; the device is a real WiFi device that connected there.
    /// </summary>
    [Theory]
    [InlineData("silent", "The device accepted the connection but did not answer. " +
                          "Switch the device off and then on, wait 30 s, and connect again.")]
    // The real mute board on fw 3.9.1 can also accept and close at once (PR #1263 board check).
    [InlineData("closes", "The device accepts one connection at a time. Close other apps that " +
                          "use it, wait 1 minute, and connect again. If nobody uses it or records with it, " +
                          "connect over USB or switch it off and on.")]
    // It replied over this network, so the network is not the thing to look at.
    [InlineData("answers", "The device answered but did not send a status that the app can read. " +
                           "Connect again. If this occurs again, switch the device off and then on, " +
                           "wait 30 s, and connect again.")]
    // No app holds it and the network works, so neither is the thing to look at. The phone says the same.
    [InlineData("refuses", "The network works, but the address refused the connection. The device can still be " +
                           "starting, or it has a different address now. Wait 1 minute, scan again, and connect.")]
    public async Task Manual_wifi_names_the_step_for_how_the_board_failed(string boardKind, string expectedStep)
    {
        using var silent = new SilentLoopbackBoard();
        using var answering = new SilentLoopbackBoard("DAQiFi,Nyquist1,0,3.9.1");
        using var closing = new AcceptAndCloseListener();
        using var viewModel = CreateViewModel();
        var port = boardKind switch
        {
            "silent" => silent.Port,
            "answers" => answering.Port,
            "closes" => closing.Port,
            _ => ClosedLoopbackPort(),
        };
        SetPrivateField(
            viewModel.Value,
            "_connectDevice",
            (Func<IStreamingDevice, Task<ConnectionAttemptResult>>)(async _ =>
            {
                var device = new DaqifiStreamingDevice(IPAddress.Loopback, port, "Manual IP Device")
                {
                    ChannelPopulationTimeout = boardKind switch
                    {
                        "silent" => SilentLoopbackBoard.StatusWait,
                        "answers" => SilentLoopbackBoard.StatusWaitWithReply,
                        _ => null,
                    },
                };
                Assert.False(await Task.Run(device.Connect));
                return new ConnectionAttemptResult(device, DAQiFiConnectionStatus.Error);
            }));
        viewModel.Value.ManualIpAddress = "127.0.0.1";

        await viewModel.Value.ConnectManualWifiCommand.ExecuteAsync(null);

        Assert.Equal($"Could not connect to '127.0.0.1'. {expectedStep}", viewModel.Value.ManualWifiError);
    }

    [Fact]
    public async Task The_wifi_list_shows_which_device_it_is_connecting_to_until_the_connect_ends()
    {
        using var viewModel = CreateViewModel();
        var release = HoldConnects(viewModel.Value);
        var changes = RecordConnectingText(viewModel.Value);

        var running = viewModel.Value.ConnectCommand.ExecuteAsync(new[] { WiFiDevice("Bench board") });

        Assert.False(running.IsCompleted);
        Assert.Equal("Connecting to Bench board…", viewModel.Value.ConnectingText);
        Assert.True(viewModel.Value.IsCommandRunning);

        release.SetResult(DAQiFiConnectionStatus.Error);
        await running;

        Assert.Null(viewModel.Value.ConnectingText);
        Assert.Equal(["Connecting to Bench board…", null], changes);
    }

    /// <summary>A multi-select list connects one device after the other, and the text follows.</summary>
    [Fact]
    public async Task The_text_names_each_device_of_a_multi_select_in_turn()
    {
        using var viewModel = CreateViewModel();
        var seen = new List<string?>();
        SetPrivateField(
            viewModel.Value,
            "_connectDevice",
            (Func<IStreamingDevice, Task<ConnectionAttemptResult>>)(device =>
            {
                seen.Add(viewModel.Value.ConnectingText);
                return Task.FromResult(new ConnectionAttemptResult(device, DAQiFiConnectionStatus.Connected));
            }));

        await viewModel.Value.ConnectCommand.ExecuteAsync(new[] { WiFiDevice("First board"), WiFiDevice("Second board") });

        Assert.Equal(["Connecting to First board…", "Connecting to Second board…"], seen);
        Assert.Null(viewModel.Value.ConnectingText);
    }

    [Fact]
    public async Task The_usb_list_shows_the_device_it_is_connecting_to()
    {
        using var viewModel = CreateViewModel();
        var release = HoldConnects(viewModel.Value);

        var running = viewModel.Value.ConnectSerialCommand.ExecuteAsync(
            new[] { new SerialStreamingDevice("COM-TEST-A", "USB board", "", "") });

        Assert.Equal("Connecting to USB board…", viewModel.Value.ConnectingText);
        release.SetResult(DAQiFiConnectionStatus.Connected);
        await running;
        Assert.Null(viewModel.Value.ConnectingText);
    }

    [Fact]
    public async Task Manual_wifi_shows_the_address_it_is_connecting_to()
    {
        using var viewModel = CreateViewModel();
        var release = HoldConnects(viewModel.Value);
        viewModel.Value.ManualIpAddress = " 127.0.0.1 ";

        var running = viewModel.Value.ConnectManualWifiCommand.ExecuteAsync(null);

        // The address is parsed off the calling thread, so wait for the connect to be reached.
        await Eventually.True(() => viewModel.Value.ConnectingText != null);
        Assert.Equal("Connecting to 127.0.0.1…", viewModel.Value.ConnectingText);
        release.SetResult(DAQiFiConnectionStatus.Error);
        await running;
        Assert.Null(viewModel.Value.ConnectingText);
        Assert.NotNull(viewModel.Value.ManualWifiError);
    }

    [Fact]
    public async Task Manual_usb_shows_the_port_it_is_connecting_to()
    {
        using var viewModel = CreateViewModel();
        var release = HoldConnects(viewModel.Value);
        viewModel.Value.ManualPortName = "COM-TEST-MANUAL";

        var running = viewModel.Value.ConnectManualSerialCommand.ExecuteAsync(null);

        Assert.Equal("Connecting to COM-TEST-MANUAL…", viewModel.Value.ConnectingText);
        release.SetResult(DAQiFiConnectionStatus.Error);
        await running;
        Assert.Null(viewModel.Value.ConnectingText);
    }

    /// <summary>
    /// Two tabs can each run a connect. The end of one must not blank the text while the other
    /// still runs.
    /// </summary>
    [Fact]
    public async Task The_end_of_one_connect_does_not_clear_the_text_of_another_that_still_runs()
    {
        using var viewModel = CreateViewModel();
        var releases = new Dictionary<string, TaskCompletionSource<DAQiFiConnectionStatus>>();
        SetPrivateField(
            viewModel.Value,
            "_connectDevice",
            (Func<IStreamingDevice, Task<ConnectionAttemptResult>>)(async device =>
            {
                var release = new TaskCompletionSource<DAQiFiConnectionStatus>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                releases[device.Name] = release;
                return new ConnectionAttemptResult(device, await release.Task);
            }));

        var wifi = viewModel.Value.ConnectCommand.ExecuteAsync(new[] { WiFiDevice("WiFi board") });
        var usb = viewModel.Value.ConnectSerialCommand.ExecuteAsync(
            new[] { new SerialStreamingDevice("COM-TEST-B", "USB board", "", "") });
        Assert.Equal("Connecting to USB board…", viewModel.Value.ConnectingText);

        releases["USB board"].SetResult(DAQiFiConnectionStatus.Error);
        await usb;
        Assert.Equal("Connecting to WiFi board…", viewModel.Value.ConnectingText);

        releases["WiFi board"].SetResult(DAQiFiConnectionStatus.Error);
        await wifi;
        Assert.Null(viewModel.Value.ConnectingText);
    }

    #region Harness
    private ClosingViewModel CreateViewModel(bool realConnect = false)
    {
        var viewModel = new ConnectionDialogViewModel(
            null!, null, new ManualConnectionMemory(Path.Combine(_directory, "ManualConnection.xml")),
            new ConnectionManager(() => [], _ => { }));
        SetPrivateField(viewModel, "_isPortAvailable", (Func<string, bool>)(_ => true));
        SetPrivateField(viewModel, "_createSerialFinder", (Func<SerialDeviceFinder>)(() => new SilentSerialFinder()));
        SetPrivateField(viewModel, "_createWifiFinder", (Func<WifiDeviceFinder>)(() => new SilentWiFiFinder()));
        SetPrivateField(viewModel, "_createMdnsFinder", (Func<IDeviceFinder?>)(static () => null));
        SetPrivateField(
            viewModel, "_recentWifiDevices", (Func<IReadOnlyList<RecentWifiDevice>>)(static () => []));
        // One pass each: a row that a failed connect kept leaves the list after two passes with no board.
        SetPrivateField(viewModel, "_serialScanInterval", TimeSpan.FromHours(1));
        SetPrivateField(viewModel, "_wifiScanInterval", TimeSpan.FromHours(1));
        if (!realConnect)
        {
            ReplaceConnect(viewModel, DAQiFiConnectionStatus.Connected);
        }

        return new ClosingViewModel(viewModel);
    }

    private static DaqifiStreamingDevice WiFiDevice(string name) =>
        new(IPAddress.Parse("192.0.2.10"), 9760, name);

    private static DeviceInfo BoardAt(string address) => new()
    {
        Name = "Nq1",
        SerialNumber = "SN-TEST-1",
        MacAddress = "02:00:00:00:00:01",
        IpAddress = IPAddress.Parse(address),
        Port = 9760,
    };

    private static void ReplaceConnect(ConnectionDialogViewModel viewModel, DAQiFiConnectionStatus outcome) =>
        SetPrivateField(
            viewModel,
            "_connectDevice",
            (Func<IStreamingDevice, Task<ConnectionAttemptResult>>)(device =>
                Task.FromResult(new ConnectionAttemptResult(device, outcome))));

    /// <summary>Makes every connect wait until the test completes the returned source.</summary>
    private static TaskCompletionSource<DAQiFiConnectionStatus> HoldConnects(ConnectionDialogViewModel viewModel)
    {
        var release = new TaskCompletionSource<DAQiFiConnectionStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        SetPrivateField(
            viewModel,
            "_connectDevice",
            (Func<IStreamingDevice, Task<ConnectionAttemptResult>>)(async device =>
                new ConnectionAttemptResult(device, await release.Task)));
        return release;
    }

    private static List<string?> RecordConnectingText(ConnectionDialogViewModel viewModel)
    {
        var changes = new List<string?>();
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ConnectionDialogViewModel.ConnectingText))
            {
                changes.Add(viewModel.ConnectingText);
            }
        };
        return changes;
    }

    private static int ClosedLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static void SetPrivateField(ConnectionDialogViewModel viewModel, string fieldName, object? value)
    {
        var field = typeof(ConnectionDialogViewModel).GetField(
            fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(viewModel, value);
    }

    /// <summary>Closes the view model at the end of a test, which stops any discovery it restarted.</summary>
    private sealed class ClosingViewModel(ConnectionDialogViewModel value) : IDisposable
    {
        public ConnectionDialogViewModel Value { get; } = value;

        public void Dispose() => Value.Close();
    }

    /// <summary>A loopback "board" whose one client slot is taken: it accepts each connection and closes it.</summary>
    private sealed class AcceptAndCloseListener : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();

        public AcceptAndCloseListener()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    }
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (SocketException) { }
            });
        }

        public int Port { get; }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _stop.Dispose();
        }
    }

    private sealed class SilentSerialFinder : SerialDeviceFinder
    {
        protected override Task<IReadOnlyList<IDeviceInfo>> RunPassAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IDeviceInfo>>([]);
    }

    private sealed class SilentWiFiFinder : WifiDeviceFinder
    {
        protected override Task<IReadOnlyList<IDeviceInfo>> RunPassAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<IDeviceInfo>>([]);
    }
    #endregion
}

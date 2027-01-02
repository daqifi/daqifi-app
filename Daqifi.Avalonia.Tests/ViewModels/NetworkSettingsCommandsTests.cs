using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device.Network;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.UsbDevice;
using Daqifi.Desktop.DialogService;
using Daqifi.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// The exact commands that APPLY NETWORK SETTINGS puts on the wire, for the desktop drawer and the
/// phone's Device sheet. Both run the app's device wrapper over the real Core device and a transport
/// that records the bytes. A wrong command here can take a device off the user's network.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class NetworkSettingsCommandsTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    public enum Side { Desktop, Phone }

    /// <summary>What the user changes before the apply. Null is a box that the user does not touch.</summary>
    public sealed record Edit(WifiMode? Mode = null, WifiSecurityType? Security = null, string? Ssid = null, string? Password = null);

    /// <summary>
    /// The device is on the WPA network "Old net". <paramref name="KnownPassword"/> is the password that
    /// the app holds: empty after a connect, because the device never sends it, and the typed one after an
    /// apply in this session.
    /// </summary>
    public sealed record Case(string Name, string KnownPassword, Edit Edit, string[] Commands, string? Error = null);

    private static readonly string[] Commit =
    [
        "SYSTem:STORage:SD:ENAble 0",
        "SYSTem:COMMunicate:LAN:ENAbled 1",
        "SYSTem:COMMunicate:LAN:SAVE",
        "SYSTem:COMMunicate:LAN:APPLY",
    ];

    private static readonly Case[] Cases =
    [
        new("own network", "", new(WifiMode.SelfHosted, WifiSecurityType.WpaPskPhrase, "Bench AP", "bench-pass"),
            Wpa(4, "Bench AP", "bench-pass")),
        new("own network, open", "", new(WifiMode.SelfHosted, WifiSecurityType.None, "Bench AP"), Open(4, "Bench AP")),
        new("existing network", "", new(WifiMode.ExistingNetwork, WifiSecurityType.WpaPskPhrase, "Lab B", "site-pass"),
            Wpa(1, "Lab B", "site-pass")),
        new("open network", "", new(WifiMode.ExistingNetwork, WifiSecurityType.None, "Guest"), Open(1, "Guest")),
        new("open network, a password is left in the box", "old-password", new(Security: WifiSecurityType.None, Ssid: "Guest"),
            Open(1, "Guest")),
        new("name only, password known", "old-password", new(Ssid: "Lab B"), Wpa(1, "Lab B", "old-password")),
        new("name only, password not known", "", new(Ssid: "Lab B"), [], NoPassword),
        new("nothing changed", "old-password", new(), Wpa(1, "Old net", "old-password")),
    ];

    private const string NoPassword =
        "Enter a password of 8 to 63 characters. For a network with no password, set SECURITY to None (Open Network).";

    private static string[] Wpa(int mode, string ssid, string password) =>
    [
        $"SYSTem:COMMunicate:LAN:NETType {mode}",
        $"SYSTem:COMMunicate:LAN:SSID \"{ssid}\"",
        "SYSTem:COMMunicate:LAN:SECurity 3",
        $"SYSTem:COMMunicate:LAN:PASs \"{password}\"",
        .. Commit,
    ];

    private static string[] Open(int mode, string ssid) =>
    [
        $"SYSTem:COMMunicate:LAN:NETType {mode}",
        $"SYSTem:COMMunicate:LAN:SSID \"{ssid}\"",
        "SYSTem:COMMunicate:LAN:SECurity 0",
        .. Commit,
    ];

    /// <summary>The app keeps Core's wait for the WiFi module to restart, and gives a device 5 s to
    /// answer. Only the tests make these short.</summary>
    [Fact]
    public void The_app_uses_the_real_times()
    {
        var device = new ShellTestDevice("Bench");

        Assert.False(device.NetworkRestartWaitEnd.CanBeCanceled);
        Assert.Equal(TimeSpan.FromSeconds(5), device.NetworkSettingsReplyTimeout);
    }

    [Theory]
    [InlineData(Side.Desktop)]
    [InlineData(Side.Phone)]
    public async Task Apply_sends_these_commands(Side side)
    {
        var benches = Cases.Select(@case => new Bench(side, @case.KnownPassword)).ToList();
        try
        {
            await Task.WhenAll(benches.Select((bench, i) =>
            {
                bench.Enter(Cases[i].Edit);
                return bench.ApplyAsync();
            })).WaitAsync(Timeout);

            Assert.All(Cases.Zip(benches), pair =>
            {
                var (@case, bench) = pair;
                Assert.Equal(@case.Commands, bench.SentCommands);
                Assert.Equal(@case.Error, bench.Error);
                // The device reports all of an open network, and not the password of a WPA network.
                var open = bench.Device.NetworkConfiguration.SecurityType == WifiSecurityType.None;
                Assert.Equal(@case.Error is null && open, bench.Applied);
                Assert.Equal(@case.Error is null && !open, bench.Editor.Note is not null);
            });
        }
        finally
        {
            benches.ForEach(bench => bench.Dispose());
        }
    }

    /// <summary>
    /// An edit while an apply runs is refused (review of PR #950): the device gets the values read at
    /// the click, so the box would hold a name that was not sent, beside "Settings applied".
    /// </summary>
    [Theory]
    [InlineData(Side.Desktop)]
    [InlineData(Side.Phone)]
    public async Task An_edit_during_an_apply_is_refused(Side side)
    {
        using var restart = new CancellationTokenSource();
        using var bench = new Bench(side, "old-password");
        bench.Device.NetworkRestartWaitEnd = restart.Token;
        bench.Enter(new(Ssid: "Lab B"));

        var apply = bench.ApplyAsync();
        Assert.True(bench.WaitForSentText("LAN:APPLY"));
        Assert.False(apply.IsCompleted);
        bench.Enter(new(Mode: WifiMode.SelfHosted, Ssid: "Later"));
        await restart.CancelAsync();
        await apply.WaitAsync(Timeout);

        Assert.Equal(Wpa(1, "Lab B", "old-password"), bench.SentCommands);
        Assert.Equal("Lab B", bench.Device.NetworkConfiguration.Ssid);
        Assert.Equal(WifiMode.ExistingNetwork, bench.Device.NetworkConfiguration.Mode);
        Assert.Equal(NetworkSettingsEditor.PasswordNotConfirmedText, bench.Editor.Note);

        // The result stays until the next edit, and then it goes.
        bench.Enter(new(Mode: WifiMode.SelfHosted));
        Assert.Null(bench.Editor.Note);
    }

    /// <summary>The result of the last apply is not about the new values, so it goes at the next edit.</summary>
    [Theory]
    [InlineData(Side.Desktop)]
    [InlineData(Side.Phone)]
    public async Task An_edit_after_a_failed_apply_clears_the_error(Side side)
    {
        using var bench = new Bench(side, knownPassword: "");
        await bench.ApplyAsync().WaitAsync(Timeout);
        Assert.Equal(NoPassword, bench.Error);

        bench.Enter(new(Password: "site-pass"));

        Assert.Null(bench.Error);
    }

    /// <summary>The rule lines wait for the first edit (issue #985). A change of MODE is an edit.</summary>
    [Theory]
    [InlineData(Side.Desktop)]
    [InlineData(Side.Phone)]
    public void A_change_of_mode_only_shows_the_rule_lines(Side side)
    {
        using var bench = new Bench(side, knownPassword: "");
        Assert.Null(bench.PasswordError);

        bench.Enter(new(Mode: WifiMode.SelfHosted));

        Assert.Equal(NoPassword, bench.PasswordError);
    }

    /// <summary>
    /// The editor opens with APPLY disabled when the device did not send a password. A hint says why
    /// until the first edit, and then the rule line says it, so there is only one reason at a time.
    /// </summary>
    [Theory]
    [InlineData(Side.Desktop)]
    [InlineData(Side.Phone)]
    public void A_hint_says_why_apply_is_disabled_until_the_first_edit(Side side)
    {
        using var bench = new Bench(side, knownPassword: "");
        Assert.False(bench.Editor.ApplyCommand.CanExecute(null));
        Assert.Equal(NetworkSettingsEditor.PasswordNeededText, bench.Editor.ApplyHint);
        Assert.Null(bench.PasswordError);

        bench.Enter(new(Password: "short"));
        Assert.Null(bench.Editor.ApplyHint);
        Assert.NotNull(bench.PasswordError);

        bench.Enter(new(Password: "site-pass"));
        bench.Editor.StartOver();
        Assert.True(bench.Editor.ApplyCommand.CanExecute(null));
        Assert.Null(bench.Editor.ApplyHint);
    }

    /// <summary>An open network gets no password, so its box cannot take one. No box takes an edit during an apply.</summary>
    [Fact]
    public void The_password_box_follows_the_security()
    {
        using var bench = new Bench(Side.Desktop, knownPassword: "site-pass");
        var changed = new List<string?>();
        bench.Editor.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Assert.True(bench.Editor.CanEditPassword);

        bench.Enter(new(Security: WifiSecurityType.None));

        Assert.False(bench.Editor.CanEditPassword);
        Assert.Contains(nameof(NetworkSettingsEditor.CanEditPassword), changed);

        bench.Enter(new(Security: WifiSecurityType.WpaPskPhrase));
        Assert.Empty(bench.Editor.Password); // The password of the network before does not come back.
        changed.Clear();
        bench.Editor.IsApplying = true;

        Assert.False(bench.Editor.CanEditPassword);
        Assert.Contains(nameof(NetworkSettingsEditor.CanEditPassword), changed);
    }

    /// <summary>
    /// "Settings applied" needs the answer of the device: the commands of an apply get none. The real
    /// USB device and the real Core device read the status reply of a scripted board. All cases at the
    /// same time, because each one connects and waits.
    /// </summary>
    [Fact]
    public async Task Applied_shows_only_when_the_device_reports_the_settings()
    {
        var taken = Task.Run(() => ApplyOverUsbAsync("Lab B", reported: "Lab B"));
        var takenWithSpace = Task.Run(() => ApplyOverUsbAsync("Lab B ", reported: "Lab B "));
        var defaultName = Task.Run(() => ApplyOverUsbAsync("DAQiFi", reported: "DAQiFi-95AC"));
        // The status is the same before and after, also when the device refuses the password.
        var passwordOnly = Task.Run(() => ApplyOverUsbAsync("Old net", reported: "Old net"));
        var open = Task.Run(() => ApplyOverUsbAsync("Lab B", reported: "Lab B", security: WifiSecurityType.None));
        // Each of these is a different network. A space is a part of the name, and the device adds only
        // the end of its own MAC address to the default name.
        var refused = new[] { ("Lab B", "Old net"), ("Lab B ", "Lab B"), ("Lab B", "Lab B "), ("DAQiFi", "DAQiFi-Lab"), ("DAQiFi", "DAQiFi-95AD") }
            .Select(names => (Reported: names.Item2, Apply: Task.Run(() => ApplyOverUsbAsync(names.Item1, names.Item2)))).ToArray();
        var silent = Task.Run(() => ApplyOverUsbAsync("Lab B", reported: null));
        await Task.WhenAll([taken, takenWithSpace, defaultName, passwordOnly, open, silent, .. refused.Select(r => r.Apply)]);

        Assert.Equal((true, null, null), Result(await open));
        foreach (var apply in new[] { taken, takenWithSpace, defaultName, passwordOnly })
        {
            Assert.Equal((false, NetworkSettingsEditor.PasswordNotConfirmedText, null), Result(await apply));
        }
        foreach (var (reported, apply) in refused)
        {
            var editor = await apply;
            Assert.Equal((false, null, NetworkSettingsEditor.NotTakenText), Result(editor));
            Assert.Equal(reported, editor.Ssid);
        }
        Assert.Equal((false, NetworkSettingsEditor.NotConfirmedText, null), Result(await silent));
        Assert.Equal(("Lab B", "site-pass"), ((await silent).Ssid, (await silent).Password)); // "Press APPLY to send them again"

        static (bool, string?, string?) Result(NetworkSettingsEditor editor) => (editor.Applied, editor.Note, editor.Error);
    }

    /// <summary>
    /// After a refusal the boxes show the network that the device kept. The password in the box was for
    /// the refused one, so a second APPLY would send it for a network that works now.
    /// </summary>
    [Theory]
    [InlineData(Side.Desktop)]
    [InlineData(Side.Phone)]
    public async Task A_refused_apply_needs_a_new_password(Side side)
    {
        using var bench = new Bench(side, knownPassword: "");
        bench.Editor.Send = _ => Task.FromResult<string?>(null);
        bench.Device.ReportsNetworkSettings = () => new(WifiMode.ExistingNetwork, "Old net", WifiSecurityType.WpaPskPhrase);
        bench.Enter(new(Ssid: "Lab B", Password: "site-pass"));

        await bench.ApplyAsync();

        Assert.Equal(NetworkSettingsEditor.NotTakenText, bench.Error);
        Assert.Equal("Old net", bench.Editor.Ssid);
        Assert.Empty(bench.Editor.Password);
        Assert.Empty(bench.Device.NetworkConfiguration.Password);
        Assert.Equal(NetworkSettingsEditor.PasswordNeededText, bench.Editor.ApplyHint);
        Assert.False(bench.Editor.ApplyCommand.CanExecute(null));

        bench.Enter(new(Password: "old-net-pass"));
        Assert.True(bench.Editor.ApplyCommand.CanExecute(null));
    }

    /// <summary>
    /// The device refuses the settings, but its answer comes after the wait. It puts the old name in
    /// the box, so the password that was sent for the new name goes. After an edit it changes no box.
    /// </summary>
    [Fact]
    public async Task A_late_answer_never_mixes_two_networks()
    {
        var refused = Task.Run(() => ApplyOverUsbAsync("Lab B", reported: null, answersLate: "Old net"));
        var defaultName = Task.Run(() => ApplyOverUsbAsync("DAQiFi", reported: null, answersLate: "DAQiFi-95AC"));
        // The user edits a box before the answer comes. Then the boxes stay as the user made them.
        var editedPassword = Task.Run(() => ApplyOverUsbAsync("Lab B", null, "Old net", e => e.Password = "site-pass-2"));
        var editedName = Task.Run(() => ApplyOverUsbAsync("Lab B", null, "Old net", e => e.Ssid = "Lab C"));
        var editedSecurity = Task.Run(() => ApplyOverUsbAsync("Lab B", null, "Old net", e => e.SecurityType = WifiSecurityType.None));
        await Task.WhenAll(refused, defaultName, editedPassword, editedName, editedSecurity);

        var editor = await refused;
        Assert.Equal(("Old net", ""), (editor.Ssid, editor.Password));
        Assert.Null(editor.Note);
        Assert.Equal(NetworkSettingsEditor.PasswordNeededText, editor.ApplyHint);
        // The same network, with the name that the device gives it.
        Assert.Equal(("DAQiFi-95AC", "site-pass"), ((await defaultName).Ssid, (await defaultName).Password));
        Assert.Equal(("Lab B", WifiSecurityType.WpaPskPhrase, "site-pass-2"), Boxes(await editedPassword));
        Assert.Equal(("Lab C", WifiSecurityType.WpaPskPhrase, "site-pass"), Boxes(await editedName));
        Assert.Equal(("Lab B", WifiSecurityType.None, ""), Boxes(await editedSecurity));

        static (string, WifiSecurityType, string) Boxes(NetworkSettingsEditor editor) => (editor.Ssid, editor.SecurityType, editor.Password);
    }

    /// <summary>
    /// A status that comes while the apply runs answers an older request: Core sends no other command
    /// until the apply is over. It is not the answer to the apply, and it does not hide the later one.
    /// </summary>
    [Fact]
    public async Task A_status_during_the_apply_is_not_its_answer()
    {
        var taken = Task.Run(() => ApplyOverUsbAsync("Lab B", reported: "Lab B", during: "Old net"));
        var refusedLate = Task.Run(() => ApplyOverUsbAsync("Lab B", reported: null, answersLate: "Old net", during: "Old net"));
        await Task.WhenAll(taken, refusedLate);

        Assert.Equal((NetworkSettingsEditor.PasswordNotConfirmedText, null), ((await taken).Note, (await taken).Error));
        Assert.Equal(("Lab B", "site-pass"), ((await taken).Ssid, (await taken).Password));
        Assert.Equal(("Old net", ""), ((await refusedLate).Ssid, (await refusedLate).Password));
    }

    /// <summary>APPLY sends what the device object holds, so the boxes must show it on the two sides,
    /// also when the device reports a new network while they are open.</summary>
    [Theory]
    [InlineData(Side.Desktop)]
    [InlineData(Side.Phone)]
    public void The_boxes_follow_the_device_while_they_are_open(Side side)
    {
        var bench = new Bench(side, knownPassword: "site-pass");
        var editor = bench.Editor;
        var changed = new List<string?>();
        editor.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        bench.Device.NetworkConfiguration = new NetworkConfiguration { Ssid = "Other", Password = "site-pass" };

        Assert.Contains(nameof(NetworkSettingsEditor.Ssid), changed);
        Assert.Equal("Other", editor.Ssid);

        bench.Dispose();
        changed.Clear();
        bench.Device.NetworkConfiguration = new NetworkConfiguration { Ssid = "Third" };
        Assert.Empty(changed);
    }

    /// <summary>Connects, applies <paramref name="ssid"/>, and answers the status request after the
    /// apply with <paramref name="reported"/>, or not at all when it is null.</summary>
    /// <param name="answersLate">After the apply is over, one more status request gets this name.</param>
    /// <param name="edit">What the user edits before that late answer.</param>
    /// <param name="during">A status with this name comes in the two seconds that Core waits after the apply.</param>
    private static async Task<NetworkSettingsEditor> ApplyOverUsbAsync(
        string ssid, string? reported, string? answersLate = null, Action<NetworkSettingsEditor>? edit = null,
        WifiSecurityType security = WifiSecurityType.WpaPskPhrase, string? during = null)
    {
        Daqifi.Desktop.App.InitializeMobile();
        var sent = false;
        var applySent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restart = new CancellationTokenSource();
        using var transport = new ScriptedReplyTransport(command =>
        {
            if (command == "SYSTem:COMMunicate:LAN:APPLY")
            {
                sent = true;
                applySent.TrySetResult();
                // Not on this thread: it is Core's writer. A status during the apply needs the wait.
                if (during is null) { _ = restart.CancelAsync(); }
            }
            if (command == ScpiMessageProducer.GetCapabilitiesJson.Data.Trim())
            {
                // With no answer, the connect waits 3 s.
                return "**ERROR: -113,\"Undefined header\"\r\n"u8.ToArray();
            }

            using var board = ScriptedReplyTransport.Board(sent ? Status(reported, security) : Status("Old net"));
            return board.ReplyFor(command);
        }) { IsUsbConnection = true };
        var device = new UsbStreamingDevice(transport, "Bench") { NetworkRestartWaitEnd = restart.Token };
        try
        {
            // Connect and disconnect block their thread. Eleven at once on the thread pool can leave none for the answers.
            var connected = await Task.Factory.StartNew(
                device.Connect, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(connected, device.LastConnectError?.ToString());
            var editor = new NetworkSettingsEditor(() => false) { Device = device };
            editor.Ssid = ssid;
            editor.Password = "site-pass";
            editor.SecurityType = security;
            var replyTimeout = device.NetworkSettingsReplyTimeout;
            if (reported is null) { device.NetworkSettingsReplyTimeout = TimeSpan.FromMilliseconds(200); }

            var apply = editor.ApplyCommand.ExecuteAsync(null);
            if (during is not null)
            {
                await applySent.Task.WaitAsync(Timeout);
                // After Core has put the sent settings in its metadata, which follows the command at once.
                await Task.Delay(TimeSpan.FromMilliseconds(300));
                using var board = ScriptedReplyTransport.Board(Status(during));
                transport.Answer(board.ReplyFor(ScpiMessageProducer.GetDeviceInfo.Data.Trim())!);
                await Task.Delay(TimeSpan.FromMilliseconds(300));
                Assert.False(apply.IsCompleted, "The status must come during the apply.");
                await restart.CancelAsync();
            }
            await apply.WaitAsync(Timeout);

            Assert.True(sent);
            if (answersLate is not null)
            {
                edit?.Invoke(editor);
                reported = answersLate;
                device.NetworkSettingsReplyTimeout = replyTimeout;
                // The second answer comes after the device object has handled the first one.
                Assert.Equal(answersLate, (await device.ReadNetworkSettingsAsync())?.Ssid);
                Assert.Equal(answersLate, (await device.ReadNetworkSettingsAsync())?.Ssid);
                // Before the device disconnects, which also disables APPLY.
                Assert.Equal(editor.PasswordError is null && editor.ApplyHint is null, editor.ApplyCommand.CanExecute(null));
            }
            return editor;
        }
        finally
        {
            await Task.Factory.StartNew(
                device.Disconnect, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
    }

    private static DaqifiOutMessage? Status(string? ssid, WifiSecurityType security = WifiSecurityType.WpaPskPhrase) => ssid is null ? null : new DaqifiOutMessage
    {
        DevicePn = "Nq1",
        DeviceFwRev = "3.9.1",
        DeviceSn = 1001,
        TimestampFreq = 50_000_000,
        AnalogInPortNum = 16,
        DigitalPortNum = 16,
        WifiInfMode = (uint)WifiMode.ExistingNetwork,
        WifiSecurityMode = (uint)security,
        Ssid = ssid,
        MacAddr = Google.Protobuf.ByteString.CopyFrom(0xF8, 0xF0, 0x05, 0x00, 0x95, 0xAC),
    };

    /// <summary>Over WiFi the apply ends the connection, so the text says how to connect again.</summary>
    [Theory]
    [InlineData(WifiMode.ExistingNetwork, "Settings sent. The device now joins \"Lab B\"")]
    [InlineData(WifiMode.SelfHosted, "Settings sent. The device now starts its own network \"Lab B\"")]
    public async Task Over_wifi_the_result_says_what_happens_next(WifiMode mode, string start)
    {
        Daqifi.Desktop.App.InitializeMobile();
        var device = new RecordingStreamingDevice(connectionType: ConnectionType.Wifi) { ReportsNetworkSettings = () => null };
        device.NetworkConfiguration.Mode = mode;
        device.NetworkConfiguration.SecurityType = WifiSecurityType.None;
        device.NetworkConfiguration.Ssid = "Lab B";
        var editor = new NetworkSettingsEditor(() => false) { Device = device };

        await editor.ApplyCommand.ExecuteAsync(null);

        Assert.StartsWith(start, editor.Note, StringComparison.Ordinal);
        Assert.False(editor.Applied);

        editor.Ssid = "Lab C";
        Assert.Null(editor.Note);
    }

    /// <summary>One side's editor over a device with a recording transport.</summary>
    private sealed class Bench : IDisposable
    {
        private readonly CapturingTransport _transport = new() { IsUsbConnection = true };
        private readonly TestCoreDevice _core;
        private readonly DaqifiViewModel? _desktop;
        private readonly MobileShellViewModel? _phoneShell;
        private readonly MobileDeviceSheetViewModel? _phone;

        public Bench(Side side, string knownPassword)
        {
            Daqifi.Desktop.App.InitializeMobile();
            _core = new TestCoreDevice("core", _transport, NullLogger.Instance);
            _core.Connect();
            Device = new ShellTestDevice("Bench")
            {
                Connection = ConnectionType.Usb,
                NetworkRestartWaitEnd = _transport.LanApplySent,
            };
            Device.AttachCore(_core);
            Device.NetworkConfiguration = new NetworkConfiguration
            {
                Mode = WifiMode.ExistingNetwork,
                SecurityType = WifiSecurityType.WpaPskPhrase,
                Ssid = "Old net",
                Password = knownPassword,
            };

            if (side == Side.Desktop)
            {
                _desktop = new DaqifiViewModel(new NullDialogService()) { SelectedDevice = Device };
            }
            else
            {
                _phoneShell = new MobileShellViewModel { ChannelSets = new() };
                _phone = new MobileDeviceSheetViewModel(_phoneShell, Device);
            }
            _transport.ClearSent();
        }

        public ShellTestDevice Device { get; }

        public string[] SentCommands =>
            _transport.SentText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

        public bool WaitForSentText(string fragment) => _transport.WaitForSentText(fragment, Timeout);

        public NetworkSettingsEditor Editor => _desktop?.NetworkSettings ?? _phone!.NetworkSettings;

        public bool Applied => Editor.Applied;

        public string? Error => Editor.Error;

        public string? PasswordError => Editor.PasswordError;

        /// <summary>Writes each box as the view's binding does.</summary>
        public void Enter(Edit edit)
        {
            if (edit.Mode is { } mode) { Editor.Mode = mode; }
            if (edit.Security is { } security) { Editor.SecurityType = security; }
            if (edit.Ssid is { } ssid) { Editor.Ssid = ssid; }
            if (edit.Password is { } password) { Editor.Password = password; }
        }

        public Task ApplyAsync() => Editor.ApplyCommand.ExecuteAsync(null);

        public void Dispose()
        {
            _desktop?.Dispose();
            _phone?.Dispose();
            _phoneShell?.Dispose();
            _transport.CloseStream();
            _core.Dispose();
        }
    }
}

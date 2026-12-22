using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Core.Device.Network;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.DialogService;
using Daqifi.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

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
        new("name only, password not known", "", new(Ssid: "Lab B"), [], "Enter a password of 8 to 63 characters."),
        new("nothing changed", "old-password", new(), Wpa(1, "Old net", "old-password")),
    ];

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

    /// <summary>
    /// All cases at the same time: Core waits 2 s in each apply for the WiFi module to restart.
    /// </summary>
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
                Assert.Equal(@case.Error is null, bench.Applied);
            });
        }
        finally
        {
            benches.ForEach(bench => bench.Dispose());
        }
    }

    /// <summary>
    /// The two sides differ while an apply runs. The phone refuses an edit (review of PR #950). The
    /// desktop takes it: the box then holds a name that was not sent, beside "Settings applied".
    /// </summary>
    [Theory]
    [InlineData(Side.Desktop, "Later")]
    [InlineData(Side.Phone, "Lab B")]
    public async Task An_edit_during_an_apply_is_never_sent(Side side, string ssidInTheBox)
    {
        using var bench = new Bench(side, "old-password");
        bench.Enter(new(Ssid: "Lab B"));

        var apply = bench.ApplyAsync();
        Assert.False(apply.IsCompleted);
        bench.Enter(new(Ssid: "Later"));
        await apply.WaitAsync(Timeout);

        Assert.Equal(Wpa(1, "Lab B", "old-password"), bench.SentCommands);
        Assert.Equal(ssidInTheBox, bench.Device.NetworkConfiguration.Ssid);
        Assert.True(bench.Applied);
        Assert.Null(bench.Error);
    }

    /// <summary>
    /// The phone clears the result of the last apply at the next edit. The desktop keeps it: an error
    /// until the next apply, "Settings applied" for 3 s.
    /// </summary>
    [Theory]
    [InlineData(Side.Desktop, "Enter a password of 8 to 63 characters.")]
    [InlineData(Side.Phone, null)]
    public async Task An_edit_after_a_failed_apply(Side side, string? errorAfterTheEdit)
    {
        using var bench = new Bench(side, knownPassword: "");
        await bench.ApplyAsync().WaitAsync(Timeout);
        Assert.Equal("Enter a password of 8 to 63 characters.", bench.Error);

        bench.Enter(new(Password: "site-pass"));

        Assert.Equal(errorAfterTheEdit, bench.Error);
    }

    /// <summary>
    /// The rule lines wait for the first edit (issue #985). On the phone a change of MODE is an edit.
    /// The desktop's MODE box writes to the device directly, so there it is not.
    /// </summary>
    [Theory]
    [InlineData(Side.Desktop, null)]
    [InlineData(Side.Phone, "Enter a password of 8 to 63 characters.")]
    public void A_change_of_mode_only(Side side, string? passwordError)
    {
        using var bench = new Bench(side, knownPassword: "");

        bench.Enter(new(Mode: WifiMode.SelfHosted));

        Assert.Equal(passwordError, bench.PasswordError);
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
            Device = new ShellTestDevice("Bench") { Connection = ConnectionType.Usb };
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

        public bool Applied => _desktop?.NetworkSettingsApplied ?? _phone!.NetworkSettingsApplied;

        public string? Error => _desktop is not null ? _desktop.NetworkSettingsError : _phone!.NetworkSettingsError;

        public string? PasswordError => _desktop is not null ? _desktop.NetworkPasswordError : _phone!.NetworkPasswordError;

        /// <summary>Writes each box as the view's binding does.</summary>
        public void Enter(Edit edit)
        {
            if (_desktop is not null)
            {
                if (edit.Mode is { } mode) { Device.NetworkConfiguration.Mode = mode; }
                if (edit.Security is { } security) { _desktop.NetworkSecurityType = security; }
                if (edit.Ssid is { } ssid) { _desktop.NetworkSsid = ssid; }
                if (edit.Password is { } password) { _desktop.NetworkPassword = password; }
            }
            else
            {
                if (edit.Mode is { } mode) { _phone!.NetworkMode = mode; }
                if (edit.Security is { } security) { _phone!.NetworkSecurityType = security; }
                if (edit.Ssid is { } ssid) { _phone!.NetworkSsid = ssid; }
                if (edit.Password is { } password) { _phone!.NetworkPassword = password; }
            }
        }

        public Task ApplyAsync() => _desktop is not null
            ? _desktop.UpdateNetworkConfigurationCommand.ExecuteAsync(null)
            : _phone!.ApplyNetworkSettingsCommand.ExecuteAsync(null);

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

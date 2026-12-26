using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Core.Firmware;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Device.SerialDevice;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device.Firmware;

/// <summary>
/// Pins what reaches the board's serial transport during a WiFi-module flash, and when, relative
/// to the WINC flash tool (review of PR #582).
/// </summary>
/// <remarks>
/// <para>
/// Core 1.10.0 enters the USB-to-WINC bridge in its prep step: <c>POWer:STATe 1</c>,
/// <c>LAN:FWUpdate</c>, then <c>LAN:APPLY</c> (daqifi-core#877). It sends them through the device
/// the app gives it. An earlier revision gave it a bootloader-session stand-in (now Core's <c>BootloaderSessionDevice</c>),
/// whose <c>Send</c> does nothing, so the APPLY that enters the bridge never reached the board and
/// the tool found no bridge. A test that reads only the options cannot see that; these tests read
/// the wire.
/// </para>
/// <para>
/// The device is a real Core <see cref="DaqifiStreamingDevice"/> over a
/// <see cref="CapturingTransport"/>, wrapped by the app's own <see cref="SerialStreamingDevice"/>, and
/// the flash tool is a fake runner that records the wire at the moment it starts. Everything in
/// between is the coordinator's and Core's production code.
/// </para>
/// </remarks>
public sealed class WifiBridgeEntryTransportTests(WifiBridgeEntryTransportTests.SuccessfulFlash flashed)
    : IClassFixture<WifiBridgeEntryTransportTests.SuccessfulFlash>
{
    private const string FlashSucceeded = "Operation completed successfully";

    /// <summary>
    /// The finding itself: the APPLY that enters the bridge is on the wire before the tool starts,
    /// after the request it acts on, and the port has been let go so the tool can open it.
    /// </summary>
    [Fact]
    public void The_bridge_entry_apply_is_written_before_the_flash_tool_starts()
    {
        var tool = flashed.Tool;

        Assert.Equal(1, tool.Runs);
        var wire = tool.WireAtStart!;
        var powerOn = wire.IndexOf(ScpiMessageProducer.TurnDeviceOn.Data, StringComparison.Ordinal);
        var request = wire.IndexOf(ScpiMessageProducer.SetLanFirmwareUpdateMode.Data, StringComparison.Ordinal);
        var apply = wire.IndexOf(ScpiMessageProducer.ApplyNetworkLan.Data, StringComparison.Ordinal);

        Assert.True(powerOn >= 0, $"POWer:STATe 1 was not written before the tool started. Wire: {wire}");
        Assert.True(request > powerOn, $"LAN:FWUpdate was not written after POWer:STATe 1. Wire: {wire}");
        Assert.True(apply > request, $"LAN:APPLY was not written after LAN:FWUpdate. Wire: {wire}");
        Assert.False(tool.ConnectedAtStart, "The device still held the port when the tool started.");
    }

    /// <summary>
    /// The app has already decided to flash, so Core must not ask the module its version again: on
    /// a forced flash that check could skip the flash the user asked for. The device the app passes
    /// now answers chip-info queries, so this is a real risk and not a theoretical one.
    /// </summary>
    [Fact]
    public void Core_does_not_ask_the_module_its_version_before_the_flash()
    {
        var tool = flashed.Tool;

        Assert.DoesNotContain(ScpiMessageProducer.GetLanChipInfo.Data, tool.WireAtStart!, StringComparison.Ordinal);
    }

    /// <summary>
    /// After the tool, Core reconnects the same device and takes the board out of the bridge, then
    /// restores the LAN settings. Before this fix the app disconnected the device itself and Core
    /// "reconnected" the no-op adapter, so none of this reached the board through Core.
    /// </summary>
    [Fact]
    public async Task After_the_flash_the_device_leaves_the_bridge_and_restores_the_lan()
    {
        var tool = flashed.Tool;

        var afterTool = await flashed.Rig.WireAfterToolAsync(tool, ScpiMessageProducer.SaveNetworkLan.Data);
        var exit = afterTool.IndexOf(ScpiMessageProducer.SetUsbTransparencyMode(false).Data, StringComparison.Ordinal);
        var apply = afterTool.IndexOf(ScpiMessageProducer.ApplyNetworkLan.Data, StringComparison.Ordinal);
        var save = afterTool.IndexOf(ScpiMessageProducer.SaveNetworkLan.Data, StringComparison.Ordinal);

        Assert.True(exit >= 0, $"The transparent-mode exit was not written after the tool. Wire after the tool: {afterTool}");
        Assert.True(apply > exit, $"LAN:APPLY was not written after the exit. Wire after the tool: {afterTool}");
        Assert.True(save > apply, $"LAN:SAVE was not written after LAN:APPLY. Wire after the tool: {afterTool}");
        Assert.True(flashed.Rig.Device.IsConnected, "The device was not reconnected after the flash.");
    }

    /// <summary>
    /// A flash the tool did not finish is a failure, and Core's recovery takes the board out of the
    /// bridge through the same device.
    /// </summary>
    [Fact]
    public async Task A_failed_flash_leaves_the_bridge_through_the_device()
    {
        using var rig = new FlashRig();
        var tool = new WireRecordingToolRunner(rig.Transport, "Programming failed");

        await Assert.ThrowsAnyAsync<Exception>(() => rig.CreateCoordinator(tool).UpdateWifiModuleOnlyAsync(rig.Device));

        var afterTool = await rig.WireAfterToolAsync(tool, ScpiMessageProducer.ApplyNetworkLan.Data);
        var exit = afterTool.IndexOf(ScpiMessageProducer.SetUsbTransparencyMode(false).Data, StringComparison.Ordinal);
        var apply = afterTool.IndexOf(ScpiMessageProducer.ApplyNetworkLan.Data, StringComparison.Ordinal);

        Assert.True(exit >= 0, $"The transparent-mode exit was not written after the tool. Wire after the tool: {afterTool}");
        Assert.True(apply > exit, $"LAN:APPLY was not written after the exit. Wire after the tool: {afterTool}");
    }

    /// <summary>
    /// <c>winc_flash_tool.cmd</c> flashes the release folder that <c>/v</c> names, and exits
    /// without programming when it has none. Core 2.1.0 fills <c>/v {version}</c> in its default
    /// arguments from <see cref="WifiUpdateOptions.FirmwareVersion"/> (daqifi-core#1113), and
    /// refuses to start a flash without one. The version is the package's.
    /// </summary>
    [Fact]
    public void The_flash_tool_is_told_the_version_of_the_package()
    {
        var tool = flashed.Tool;

        Assert.Equal(1, tool.Runs);
        Assert.Contains("/v 19.7.7", tool.ArgumentsAtStart, StringComparison.Ordinal);
        Assert.Contains("/p COM-TEST-582", tool.ArgumentsAtStart, StringComparison.Ordinal);
    }

    /// <summary>
    /// The coordinator no longer waits for the connect-time WiFi probe before a WiFi-only flash.
    /// Core 2.1.0 holds the device's exclusive operation from the power-on to the disconnect of its
    /// prep step (daqifi-core#1114). So a chip-info query that another caller starts when the
    /// bridge apply is on the wire must wait, and it cannot reach the wire before the flash tool
    /// starts. If it did, it would go to a bridging WINC as raw data and corrupt the programming
    /// link.
    /// </summary>
    [Fact]
    public async Task A_chip_info_query_during_the_bridge_entry_does_not_reach_the_wire()
    {
        var request = ScpiMessageProducer.SetLanFirmwareUpdateMode.Data;
        var apply = ScpiMessageProducer.ApplyNetworkLan.Data;
        using var rig = new FlashRig();
        var tool = new WireRecordingToolRunner(rig.Transport, FlashSucceeded);

        var flash = rig.CreateCoordinator(tool).UpdateWifiModuleOnlyAsync(rig.Device);

        // The first LAN:APPLY after LAN:FWUpdate enters the bridge. Core then checks that the
        // console goes quiet, which takes at least one console check (1 s), and it holds the
        // exclusive operation until it disconnects.
        var applyWritten = SpinWait.SpinUntil(
            () =>
            {
                var wire = rig.Transport.SentText;
                var requestAt = wire.IndexOf(request, StringComparison.Ordinal);
                return requestAt >= 0 && wire.IndexOf(apply, requestAt, StringComparison.Ordinal) > requestAt;
            },
            TimeSpan.FromSeconds(10));
        Assert.True(applyWritten, $"LAN:APPLY was not written after LAN:FWUpdate. Wire: {rig.Transport.SentText}");
        var query = rig.Device.GetWifiChipInfoAsync();
        Assert.True(rig.Transport.IsConnected, "The query started after Core let the port go, so it tests nothing.");
        Assert.False(query.IsCompleted, "The query did not wait for Core's exclusive operation.");

        await flash.WaitAsync(TimeSpan.FromSeconds(60));
        try
        {
            await query.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception ex) when (ex is not TimeoutException)
        {
            // Expected: the query found the device disconnected. Only the wire matters here.
        }

        Assert.Equal(1, tool.Runs);
        Assert.DoesNotContain(ScpiMessageProducer.GetLanChipInfo.Data, tool.WireAtStart!, StringComparison.Ordinal);
    }

    /// <summary>
    /// A Cancel in the WiFi flash of an automatic update, after the main firmware is installed. The user
    /// must know both: the main firmware is new, and what the module has now. Core gives no answer for
    /// the module in the exception, and its flash condition is about the main firmware only.
    /// </summary>
    /// <param name="toolFinished">False: the Cancel stops the tool. True: it comes when the tool has just finished.</param>
    /// <param name="expected">What the dialog says about the module.</param>
    [Theory]
    [InlineData(false, "can be incomplete")]
    [InlineData(true, "was already installed when you canceled")]
    public async Task A_cancel_during_the_wifi_flash_says_what_is_installed(bool toolFinished, string expected)
    {
        using var rig = new FlashRig();
        var host = new FakeFirmwareUpdateHost { SelectedDevice = rig.Device };
        FirmwareUpdateCoordinator? coordinator = null;
        var tool = new WireRecordingToolRunner(rig.Transport, FlashSucceeded)
        {
            OnRun = token =>
            {
                coordinator!.CancelUpload();
                if (!toolFinished)
                {
                    token.ThrowIfCancellationRequested();
                }
            },
        };
        coordinator = rig.CreateCoordinator(tool, host, new FakeFirmwareUpdateService());

        await coordinator.UploadFirmwareAsync().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(1, tool.Runs);
        var message = Assert.Single(host.ErrorMessages);
        Assert.Contains("now has firmware 3.9.0", message, StringComparison.Ordinal);
        Assert.Contains(expected, message, StringComparison.Ordinal);
        Assert.False(host.HasErrorOccured);
        Assert.Empty(host.SuccessMessages);
    }

    #region Fakes
    /// <summary>
    /// One flash that succeeds. A flash takes about 11 s of Core's fixed waits, so the tests that only
    /// read what it left share it. They must not change it.
    /// </summary>
    public sealed class SuccessfulFlash : IAsyncLifetime
    {
        internal FlashRig Rig { get; } = new();

        internal WireRecordingToolRunner Tool { get; }

        public SuccessfulFlash() => Tool = new WireRecordingToolRunner(Rig.Transport, FlashSucceeded);

        public Task InitializeAsync() => Rig.CreateCoordinator(Tool).UpdateWifiModuleOnlyAsync(Rig.Device);

        public Task DisposeAsync()
        {
            Rig.Dispose();
            return Task.CompletedTask;
        }
    }

    /// <summary>A board on a captured wire, and the coordinator that flashes its WiFi module.</summary>
    internal sealed class FlashRig : IDisposable
    {
        private readonly DaqifiStreamingDevice _coreDevice;
        private readonly string _dataDirectory =
            Path.Combine(Path.GetTempPath(), "daqifi-wifi-bridge-entry-tests", Guid.NewGuid().ToString("N"));

        public FlashRig()
        {
            _coreDevice = new TestCoreDevice("core", Transport, NullLogger.Instance);
            _coreDevice.Connect();
            Device = new SerialStreamingDevice("COM-TEST-582", _coreDevice) { DeviceType = Daqifi.Core.Device.DeviceType.Nyquist1 };
            Device.Metadata = Device.Metadata with { Capabilities = Device.Metadata.Capabilities with { HasWincWifiModule = true } };
        }

        // Core 2.1.0 empties the error queue before LAN:APPLY and confirms the bridge when the console
        // goes quiet after it (daqifi-core#879).
        public CapturingTransport Transport { get; } = new(answersErrorQueue: true, entersWifiBridge: true);

        public SerialStreamingDevice Device { get; }

        /// <summary>
        /// What reached the wire after the tool started, once <paramref name="lastCommand"/> is there
        /// too, or after 10 s. Core's <c>Send</c> only queues a command, and Core's writer thread writes
        /// it later. The update can return before the writer has written the last commands, so a read at
        /// once found only the transparent-mode exit, which Core waits 100 ms after (#1179).
        /// </summary>
        public async Task<string> WireAfterToolAsync(WireRecordingToolRunner tool, string lastCommand)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (true)
            {
                var afterTool = Transport.SentText[tool.WireAtStart!.Length..];
                if (afterTool.Contains(lastCommand, StringComparison.Ordinal) || DateTime.UtcNow >= deadline)
                {
                    return afterTool;
                }

                await Task.Delay(10);
            }
        }

        /// <param name="tool">Stands in for the flash tool.</param>
        /// <param name="host">Null for a test that does not read what the user sees.</param>
        /// <param name="mainFirmware">Writes the main firmware. Null for a WiFi-only flash, which must not write it.</param>
        public FirmwareUpdateCoordinator CreateCoordinator(
            IExternalProcessRunner tool, FakeFirmwareUpdateHost? host = null, FakeFirmwareUpdateService? mainFirmware = null) =>
            new(host ?? new FakeFirmwareUpdateHost(),
                mainFirmware ?? new FakeFirmwareUpdateService { RefuseFlashes = true },
                new FakeFirmwareDownloadService
                {
                    LatestRelease = FakeFirmwareDownloadService.Release("3.9.0"),
                    LatestFirmwarePath = CreateMainFirmware(),
                    WifiPackage = new WifiFirmwareDownloadResult { ExtractedPath = CreateWifiPackage(), Version = "19.7.7" }
                },
                NullLogger<FirmwareUpdateService>.Instance,
                new RecordingAppLogger(),
                _dataDirectory,
                wifiUpdateModeSettleDelay: TimeSpan.Zero,
                canFlashWifiModule: true,
                readPostRestartVersion: (_, _) => Task.FromResult<string?>("3.9.0"),
                wifiFlashToolRunner: tool,
                readPostRestartNetworkSettings: (_, _) => Task.FromResult<ReportedNetworkSettings?>(null))
            {
                // One short attempt: the module here does not answer the version check.
                ChipInfoRetry = FirmwareUpdateCoordinator.WifiChipInfoRetryOptions with
                {
                    MaximumAttempts = 1,
                    TotalTimeout = TimeSpan.FromMilliseconds(100),
                },
            };

        /// <summary>A stand-in main image: the coordinator checks only that the file exists.</summary>
        private string CreateMainFirmware()
        {
            Directory.CreateDirectory(_dataDirectory);
            var path = Path.Combine(_dataDirectory, "firmware.hex");
            File.WriteAllText(path, ":00000001FF\n");
            return path;
        }

        /// <summary>The layout of the WiFi package the app downloads: the tool under <c>winc/</c>.</summary>
        private string CreateWifiPackage()
        {
            var extracted = Path.Combine(_dataDirectory, "wifi-firmware-19.7.7");
            Directory.CreateDirectory(Path.Combine(extracted, "winc"));
            File.WriteAllText(Path.Combine(extracted, "winc", "winc_flash_tool.cmd"), "@echo off\n");
            return extracted;
        }

        public void Dispose()
        {
            _coreDevice.Dispose();
            Transport.Dispose();
            if (Directory.Exists(_dataDirectory))
            {
                Directory.Delete(_dataDirectory, recursive: true);
            }
        }
    }

    /// <summary>
    /// Stands in for <c>winc_flash_tool.cmd</c>. Records what had reached the device's transport,
    /// and whether the device still held it, at the moment Core started the tool.
    /// </summary>
    internal sealed class WireRecordingToolRunner(CapturingTransport transport, string lastLine) : IExternalProcessRunner
    {
        public int Runs { get; private set; }

        public string? WireAtStart { get; private set; }

        public bool? ConnectedAtStart { get; private set; }

        public string? ArgumentsAtStart { get; private set; }

        /// <summary>Runs while the tool runs, with the token that stops it.</summary>
        public Action<CancellationToken>? OnRun { get; init; }

        public Task<ExternalProcessResult> RunAsync(
            ExternalProcessRequest request,
            CancellationToken cancellationToken = default)
        {
            Runs++;
            WireAtStart ??= transport.SentText;
            ConnectedAtStart ??= transport.IsConnected;
            ArgumentsAtStart ??= request.Arguments;
            OnRun?.Invoke(cancellationToken);
            return Task.FromResult(new ExternalProcessResult(
                exitCode: 0,
                timedOut: false,
                duration: TimeSpan.FromMinutes(1),
                standardOutputLines: ["verify passed", lastLine],
                standardErrorLines: []));
        }
    }
    #endregion
}

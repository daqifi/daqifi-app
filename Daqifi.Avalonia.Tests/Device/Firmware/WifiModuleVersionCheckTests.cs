using Daqifi.Core.Device.Network;
using Daqifi.Core.Firmware;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Device.SerialDevice;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device.Firmware;

/// <summary>A WiFi module that the board restarts must not look like one that needs a flash (#1635).</summary>
public class WifiModuleVersionCheckTests
{
    [Theory]
    [InlineData(WifiLinkState.InitializationFault)]
    [InlineData(WifiLinkState.Initializing)]
    public async Task A_module_that_restarts_is_read_when_it_has_started(WifiLinkState restarting)
    {
        var board = new RestartingBoard(restarting, restarting, WifiLinkState.NoLink);

        var probe = await ReadAsync(board);

        Assert.Equal("19.7.7", probe.ChipInfo?.FirmwareVersion);
        Assert.False(FirmwareUpdateCoordinator.WifiFirmwareNeedsFlash(probe.ChipInfo, out _));
        Assert.Equal(1, board.Waits);
    }

    [Fact]
    public async Task A_module_that_never_starts_is_reported_as_unreadable()
    {
        var board = new RestartingBoard(WifiLinkState.InitializationFault);

        var probe = await ReadAsync(board);

        Assert.Null(probe.ChipInfo);
        Assert.Equal(WifiModuleVersionCheck.MAX_QUESTIONS, board.StateQuestions);
        Assert.True(board.VersionQuestionsAfterTheLastState > 0);
    }

    [Fact]
    public async Task A_module_that_answers_only_after_the_last_question_is_not_flashed()
    {
        // The state can be behind: the last one still says that the module starts.
        var board = new RestartingBoard(WifiLinkState.Initializing)
        {
            StartsAfterQuestions = WifiModuleVersionCheck.MAX_QUESTIONS,
        };

        var probe = await ReadAsync(board);

        Assert.Equal(WifiModuleVersionCheck.MAX_QUESTIONS, board.StateQuestions);
        Assert.Equal("19.7.7", probe.ChipInfo?.FirmwareVersion);
        Assert.False(FirmwareUpdateCoordinator.WifiFirmwareNeedsFlash(probe.ChipInfo, out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(WifiLinkState.Unavailable)]
    public async Task A_board_that_does_not_say_that_its_module_restarts_is_not_waited_for(WifiLinkState? state)
    {
        var board = new RestartingBoard(state) { HasStarted = false };

        var probe = await ReadAsync(board);

        Assert.Null(probe.ChipInfo);
        Assert.Equal(1, board.StateQuestions);
        Assert.Equal(0, board.Waits);
    }

    [Fact]
    public async Task A_module_that_answers_is_not_asked_for_its_state()
    {
        var board = new RestartingBoard(WifiLinkState.NoLink) { HasStarted = true };

        Assert.NotNull((await ReadAsync(board)).ChipInfo);

        Assert.Equal(0, board.StateQuestions);
    }

    [Fact]
    public async Task The_wait_can_be_cancelled()
    {
        var board = new RestartingBoard(WifiLinkState.InitializationFault);
        using var cancel = new CancellationTokenSource();
        var read = ReadAsync(board, TimeSpan.FromMinutes(5), cancel.Token);
        await Eventually.True(() => board.Waits == 1);

        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
    }

    private static Task<WifiChipInfoProbeResult> ReadAsync(
        RestartingBoard board, TimeSpan pause = default, CancellationToken cancellationToken = default) =>
        WifiModuleVersionCheck.ReadAsync(
            board,
            board,
            WifiChipInfoProbeTests.FastPolicy(),
            NullLogger.Instance,
            pause,
            () => board.Waits++,
            cancellationToken);

    /// <summary>Gives its version only once its state is not a restart. The last state stays.</summary>
    private sealed class RestartingBoard(params WifiLinkState?[] states)
        : SerialStreamingDevice("COM-TEST-1635", "Nq1", "SN-1635", firmwareVersion: "3.10.0"), IWifiChipInfoProvider
    {
        public bool HasStarted { get; set; }

        public int StateQuestions { get; private set; }

        public int VersionQuestionsAfterTheLastState { get; private set; }

        public int StartsAfterQuestions { get; init; } = int.MaxValue;

        public int Waits { get; set; }

        protected override Task<WifiLinkState?> ReadWifiLinkStateAsync(CancellationToken cancellationToken)
        {
            var state = states[Math.Min(StateQuestions++, states.Length - 1)];
            HasStarted = state == Daqifi.Core.Device.Network.WifiLinkState.NoLink || StateQuestions >= StartsAfterQuestions;
            VersionQuestionsAfterTheLastState = 0;
            return Task.FromResult(state);
        }

        public new Task<WifiChipInfo?> GetWifiChipInfoAsync(CancellationToken cancellationToken = default)
        {
            VersionQuestionsAfterTheLastState++;
            return Task.FromResult(HasStarted
                ? new WifiChipInfo { ChipId = 0x1503A0, FirmwareVersion = "19.7.7", BuildDate = "2020-01-01" }
                : null);
        }
    }
}

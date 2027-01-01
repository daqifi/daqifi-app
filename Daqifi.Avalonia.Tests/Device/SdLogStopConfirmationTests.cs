using System.Text;
using Daqifi.Core.Communication.Producers;
using Daqifi.Core.Device;
using Daqifi.Desktop.Device;
using Xunit;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// #1318: whether the device confirms the end of an SD card log, over the real Core send path. Core
/// only queues the stop, so a stop that did not throw proves nothing.
/// </summary>
public sealed class SdLogStopConfirmationTests
{
    [Fact]
    public async Task An_answer_with_no_error_confirms_the_end_of_the_log()
    {
        using var board = new Board { Answers = () => "0\r\n" };

        Assert.True(await board.Device.ConfirmSdCardLoggingStoppedAsync(CancellationToken.None));
    }

    /// <summary>For example "SD off" refused, because the card was still busy.</summary>
    [Fact]
    public async Task An_error_in_the_queue_does_not_confirm_it()
    {
        using var board = new Board { Answers = () => "1\r\n" };

        Assert.False(await board.Device.ConfirmSdCardLoggingStoppedAsync(CancellationToken.None));
    }

    /// <summary>The firmware answers nothing while the card closes the log, up to 5 s.</summary>
    [Fact]
    public async Task A_device_that_answers_late_is_asked_again()
    {
        var asked = 0;
        using var board = new Board { Answers = () => ++asked == 1 ? null : "0\r\n" };

        Assert.True(await board.Device.ConfirmSdCardLoggingStoppedAsync(CancellationToken.None));
        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task A_device_that_is_gone_does_not_confirm_it()
    {
        using var board = new Board { Answers = () => "0\r\n" };
        board.Dispose();

        Assert.False(await board.Device.ConfirmSdCardLoggingStoppedAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_cancelled_question_ends_without_an_answer()
    {
        using var board = new Board { Answers = () => null };
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        Assert.False(await board.Device.ConfirmSdCardLoggingStoppedAsync(cancellation.Token));
    }

    /// <summary>A connected board that answers who it is, and the error count with what the test gives.</summary>
    private sealed class Board : IDisposable
    {
        private readonly ScriptedReplyTransport _transport;
        private readonly TestCoreDevice _core;

        /// <summary>Null: no answer.</summary>
        internal required Func<string?> Answers { get; init; }

        internal SdDevice Device { get; }

        internal Board()
        {
            var count = ScpiMessageProducer.GetSystemErrorCount.Data.Trim();
            _transport = new ScriptedReplyTransport(command =>
                command == count && Answers!() is { } answer ? Encoding.ASCII.GetBytes(answer)
                : command == "*IDN?" ? Encoding.ASCII.GetBytes(ScriptedReplyTransport.Identification + "\r\n")
                : null)
            {
                IsUsbConnection = true,
            };
            _core = new TestCoreDevice("sd-stop-1318", _transport);
            _core.Connect();
            Device = new SdDevice(_core);
        }

        public void Dispose()
        {
            _core.Dispose();
            _transport.Dispose();
        }
    }

    private sealed class SdDevice : AbstractStreamingDevice
    {
        internal SdDevice(TestCoreDevice core) => CoreDevice = core;

        public override ConnectionType ConnectionType => ConnectionType.Usb;

        protected override DaqifiStreamingDevice? CoreDeviceForSd => CoreDevice;

        public override bool Connect() => true;

        public override bool Disconnect() => true;
    }
}

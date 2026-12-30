using System.Text;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.UsbDevice;
using Daqifi.Desktop.Models;
using Xunit;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// A card with one damaged folder entry: the board lists the other files and then says that the list
/// is incomplete, each time. Those files must stay in reach. A list that was cut off must not pass.
/// </summary>
public sealed class SdCardPartialListingTests
{
    private const string Rows = "DAQiFi/log_20261230_101500.bin 11\r\nDAQiFi/P001/my log.csv 2048\r\n";
    private const string Incomplete = "__END_OF_LIST__ INCOMPLETE\r\n";
    private const string NoError = "0,\"No error\"";

    [Fact]
    public void The_files_that_arrived_are_read()
    {
        var files = SdCardPartialListing.Read(Lines(
            Rows + "DAQiFi/\uFFFD\uFFFD\uFFFD.bin 5\r\nDAQiFi/????.bin 5\r\nDAQiFi/log_20261230_1\r\nDAQiFi/notes.txt 3\r\n" + Incomplete + NoError));

        Assert.NotNull(files);
        Assert.Equal(["log_20261230_101500.bin", "P001/my log.csv"], files.Select(f => f.RelativePath));
        Assert.Equal([11L, 2048L], files.Select(f => f.SizeInBytes));
        Assert.Equal(new DateTime(2026, 12, 30, 10, 15, 0), files[0].CreatedDate);
        Assert.Equal("my log.csv", files[1].FileName);
    }

    [Theory]
    [InlineData(Rows)]                                         // nothing after the rows
    [InlineData(Rows + NoError)]                               // no marker
    [InlineData(Rows + Incomplete)]                            // the answer after the listing is missing
    [InlineData(Rows + "__END_OF_LIST__ FAILED\r\n" + NoError)]
    [InlineData(Rows + "__END_OF_LIST__ SOMETHING\r\n" + NoError)]
    [InlineData(Incomplete + Rows + NoError)]                  // the marker of an earlier reply
    [InlineData(Incomplete + NoError)]                         // no file at all
    public void A_reply_that_was_cut_off_or_names_no_file_is_refused(string reply) =>
        Assert.Null(SdCardPartialListing.Read(Lines(reply)));

    [Fact]
    public void The_device_shows_the_files_and_says_that_the_list_is_partial()
    {
        using var transport = Board(_ => Rows + Incomplete);
        using var link = new Link(transport);
        var device = link.Device;

        device.RefreshSdCardFiles();

        Assert.True(device.IsSdCardListPartial);
        Assert.Equal(["log_20261230_101500.bin", "P001/my log.csv"], device.SdCardFiles.Select(f => f.RelativePath));
    }

    [Fact]
    public void Two_readings_that_differ_are_refused()
    {
        using var transport = Board(reading => (reading % 2 == 0 ? Rows : "DAQiFi/other.bin 7\r\n") + Incomplete);
        using var link = new Link(transport);
        var device = link.Device;

        Assert.Throws<SdCardListIncompleteException>(device.RefreshSdCardFiles);

        Assert.False(device.IsSdCardListPartial);
        Assert.Empty(device.SdCardFiles);
    }

    [Fact]
    public void A_second_reading_that_is_complete_wins()
    {
        using var transport = Board(reading => Rows + (reading == 0 ? Incomplete : "DAQiFi/other.bin 7\r\n__END_OF_LIST__ OK\r\n"));
        using var link = new Link(transport);
        var device = link.Device;

        device.RefreshSdCardFiles();

        Assert.False(device.IsSdCardListPartial);
        Assert.Equal(3, device.SdCardFiles.Count);
    }

    [Theory]
    [InlineData("log.bin", 11, true)]
    [InlineData("LOG.BIN", 4, false)]
    [InlineData("other.bin", 4, true)]   // not in the list, so there is no size to compare
    public void A_file_of_a_partial_list_must_arrive_in_full(string name, long received, bool isGood)
    {
        var path = Path.GetTempFileName();
        try
        {
            SdCardFile[] listed = [new() { FileName = "log.bin", SizeInBytes = 11 }];
            var download = new SdCardDownloadResult { FileName = name, FilePath = path, SizeInBytes = received, Duration = TimeSpan.Zero };

            var refusal = Record.Exception(() => SdCardPartialListing.EnsureComplete(listed, name, download));

            Assert.Equal(isGood, refusal is null);
            Assert.True(refusal is null or SdCardTruncatedTransferException { ListedSizeInBytes: 11, BytesReceived: 4 });
            Assert.Equal(isGood, File.Exists(path));
        }
        finally { File.Delete(path); }
    }

    private static string[] Lines(string reply) => reply.Split("\r\n");

    /// <summary>A connected device, disconnected at the end also when the test fails.</summary>
    private sealed class Link : IDisposable
    {
        public Link(ScriptedReplyTransport transport)
        {
            Device = new UsbStreamingDevice(transport, "DAQiFi");
            Assert.True(Device.Connect(), Device.LastConnectError?.ToString());
        }

        public UsbStreamingDevice Device { get; }

        public void Dispose() => Device.Disconnect();
    }

    /// <param name="listing">The answer to each reading of the card, by its number from 0.</param>
    private static ScriptedReplyTransport Board(Func<int, string> listing)
    {
        // Below 3.5.0, so that Core does not wait at a connect for a document that this board does not send.
        var board = ScriptedReplyTransport.Board(new DaqifiOutMessage
        {
            DevicePn = "Nq1", DeviceFwRev = "3.4.0", DeviceSn = 1001, TimestampFreq = 42_000_000, AnalogInPortNum = 1,
        });
        var readings = 0;
        return new ScriptedReplyTransport(command => command switch
        {
            "*IDN?" => Encoding.ASCII.GetBytes("DAQiFi,Nq1,3E9,01-02\r\n"),
            "SYSTem:STORage:SD:ENAble?" => Encoding.ASCII.GetBytes("0\r\n"),
            "SYSTem:ECHO?" => Encoding.ASCII.GetBytes("-1\r\n"),
            "SYSTem:STORage:SD:LIST?" => Encoding.ASCII.GetBytes(listing(readings++)),
            _ => board.ReplyFor(command),
        })
        {
            IsUsbConnection = true,
        };
    }
}

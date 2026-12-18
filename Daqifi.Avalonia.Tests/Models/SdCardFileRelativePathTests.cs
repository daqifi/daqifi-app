using Daqifi.Desktop.Device;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;
using CoreSdCardFileInfo = Daqifi.Core.Device.SdCard.SdCardFileInfo;

namespace Daqifi.Avalonia.Tests.Models;

/// <summary>
/// Issue #1085: a log in a bucket folder. Once the log folder holds about 65 files, the firmware
/// writes new logs into <c>P001/</c>, and the device finds such a file only by that path. The app
/// passed the bare name, so the import of the newest log failed with "could not find this file".
///
/// <para>
/// Core 2.2.0 lists each file with its path (<c>SdCardFileInfo.RelativePath</c>, daqifi-core#1185).
/// These pin the app half: the path survives into the listing as the device identifier, and the
/// display name and the local file name are each made from the name on their own.
/// </para>
/// </summary>
public class SdCardFileRelativePathTests
{
    private const string Name = "log_20261212_102426.bin";

    /// <summary>An older log at the top of the folder: the path is the name, as before.</summary>
    [Fact]
    public void A_root_level_log_is_identified_and_shown_by_its_name()
    {
        var file = new SdCardFile { FileName = Name };

        Assert.Equal(Name, file.RelativePath);
        Assert.Null(file.Folder);
        Assert.Equal(Name, file.DisplayName);
    }

    [Fact]
    public void A_bucket_log_is_identified_by_its_path_and_shown_with_its_folder()
    {
        var file = new SdCardFile { FileName = Name, RelativePath = "P001/" + Name };

        Assert.Equal("P001/" + Name, file.RelativePath);
        Assert.Equal("P001", file.Folder);
        Assert.Equal($"{Name} (P001)", file.DisplayName);
        Assert.Equal(Name, file.FileName);
    }

    /// <summary>
    /// The mapping out of Core is where the folder was lost. Two folders that hold the same name
    /// stay two files with two identifiers and two labels.
    /// </summary>
    [Fact]
    public void The_path_core_listed_reaches_the_listing_and_keeps_same_named_logs_apart()
    {
        var mapped = AbstractStreamingDevice.MapSdCardFiles([
            new CoreSdCardFileInfo("log_20261101_090000.bin", DateTime.MinValue, sizeInBytes: 10),
            new CoreSdCardFileInfo(Name, DateTime.MinValue, sizeInBytes: 20) { RelativePath = "P001/" + Name },
            new CoreSdCardFileInfo(Name, DateTime.MinValue, sizeInBytes: 30) { RelativePath = "P002/" + Name },
        ]);

        Assert.Equal(["log_20261101_090000.bin", "P001/" + Name, "P002/" + Name], mapped.Select(f => f.RelativePath));
        Assert.Equal(["log_20261101_090000.bin", Name, Name], mapped.Select(f => f.FileName));
        Assert.Equal(["log_20261101_090000.bin", $"{Name} (P001)", $"{Name} (P002)"], mapped.Select(f => f.DisplayName));
        Assert.Equal([10, 20, 30], mapped.Select(f => f.SizeInBytes));
    }

    /// <summary>
    /// The CSV picker's suggestion is a local file name. It comes from the name alone, never from the
    /// device path, and it is made safe for every file system on its own: a folder separator or a
    /// character Windows refuses becomes <c>_</c>.
    /// </summary>
    [Theory]
    [InlineData("log_20261212_102426.bin", "P001/log_20261212_102426.bin", "log_20261212_102426")]
    [InlineData("log_20261212_102426.bin", "log_20261212_102426.bin", "log_20261212_102426")]
    [InlineData("a:b*c?.bin", "P003/a:b*c?.bin", "a_b_c_")]
    public void The_suggested_CSV_name_is_the_sanitized_file_name(string name, string path, string expected) =>
        Assert.Equal(expected, DeviceLogsViewModel.SuggestedCsvName(new SdCardFile { FileName = name, RelativePath = path }));

    /// <summary>
    /// The channels the app recorded at the log start are keyed by the bare name the device gave
    /// the log; the device chooses the bucket folder later. An import that asks by path must still
    /// find them.
    /// </summary>
    [Fact]
    public void The_recorded_channels_of_a_bucket_log_are_found_by_its_path()
    {
        var path = Path.Combine(Path.GetTempPath(), "daqifi-1085-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            var store = new SdCardLogChannelStore(path);
            store.Record("SERIAL-1", Name, new SdCardLogChannels([0, 1, 2, 3], []));

            var found = store.Find("SERIAL-1", "P001/" + Name);

            Assert.NotNull(found);
            Assert.Equal([0, 1, 2, 3], found.Analog);
        }
        finally
        {
            File.Delete(path);
        }
    }
}

using Daqifi.Desktop.Loggers;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>What an app that was killed in an import or an export leaves, and what a later start may delete.</summary>
public sealed class SdCardTempFilesTests : IDisposable
{
    private const string Id = "0b968804082d4a32a31a996b7afbd866";

    private static readonly DateTime Now = new(2027, 1, 3, 12, 0, 0, DateTimeKind.Utc);

    private readonly string _folder = Directory.CreateTempSubdirectory("daqifi-avalonia-tests-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData($"daqifi-sd-log-{Id}.bin")]
    [InlineData($"daqifi-sd-log-{Id}.csv")]
    [InlineData($"daqifi-sd-csv-{Id}/export.db")]
    public void An_old_file_of_the_app_is_deleted(string name)
    {
        Write(name, Now.AddDays(-2));

        DeleteLeftovers(isOwnFolder: false);

        Assert.Empty(Directory.EnumerateFileSystemEntries(_folder));
    }

    /// <summary>Another copy of the app can be in the middle of an import.</summary>
    [Theory]
    [InlineData($"daqifi-sd-log-{Id}.bin")]
    [InlineData($"daqifi-sd-csv-{Id}/export.db")]
    public void On_a_computer_a_new_file_stays(string name)
    {
        Write(name, Now.AddHours(-20));

        DeleteLeftovers(isOwnFolder: false);

        Assert.True(File.Exists(Path.Combine(_folder, name)));
    }

    /// <summary>A phone that kills the app three times in an hour has no space for three logs.</summary>
    [Theory]
    [InlineData($"daqifi-sd-log-{Id}.bin")]
    [InlineData($"daqifi_{Id}.bin")]
    [InlineData("daqifi-export-k3v0x1ab.q2z")]
    [InlineData($"daqifi-sd-csv-{Id}/export.db")]
    public void On_a_phone_a_new_file_is_deleted_too(string name)
    {
        Write(name, Now);

        DeleteLeftovers(isOwnFolder: true);

        Assert.Empty(Directory.EnumerateFileSystemEntries(_folder));
    }

    /// <summary>
    /// The backup can be the only copy of a file that an export replaced. Core gives the other name to each
    /// program that downloads a log, and that program can want to keep it.
    /// </summary>
    [Theory]
    [InlineData("daqifi-export-backup-k3v0x1ab.q2z", true)]
    [InlineData("daqifi-export-backup-k3v0x1ab.q2z", false)]
    [InlineData($"daqifi_{Id}.bin", false)]
    [InlineData("daqifi-export-motor-test.csv", true)]
    [InlineData("daqifi-export-20261231.csv", false)]
    [InlineData("daqifi-export-pressure.csv", false)]
    [InlineData("daqifi-export-k3v0x1ab.q2z", false)]
    [InlineData("daqifi-sd-log-of-monday.bin", true)]
    [InlineData("daqifi-sd-csv-mine/export.db", true)]
    [InlineData("log_20261222_101500.bin", true)]
    public void A_file_of_somebody_else_stays(string name, bool isOwnFolder)
    {
        Write(name, Now.AddDays(-400));

        DeleteLeftovers(isOwnFolder);

        Assert.True(File.Exists(Path.Combine(_folder, name)));
    }

    /// <summary>Only the database of the export is the app's. The name of its folder says nothing about other files.</summary>
    [Theory]
    [InlineData("my-data.csv", false)]
    [InlineData("daqifi-export-backup-k3v0x1ab.q2z", true)]
    [InlineData("export.db.csv", true)]
    [InlineData("more/export.db", true)]
    public void A_file_of_somebody_else_in_the_folder_of_an_export_stays(string other, bool isOwnFolder)
    {
        string[] database = ["export.db", "export.db-wal", "export.db-shm", "export.db-journal"];
        foreach (var name in database.Append(other)) { Write($"daqifi-sd-csv-{Id}/{name}", Now.AddDays(-2)); }
        Directory.SetLastWriteTimeUtc(Path.Combine(_folder, $"daqifi-sd-csv-{Id}"), Now.AddDays(-2));

        DeleteLeftovers(isOwnFolder);

        Assert.Equal([Path.Combine(_folder, $"daqifi-sd-csv-{Id}", other)],
            Directory.EnumerateFiles(_folder, "*", SearchOption.AllDirectories));
    }

    /// <summary>Windows lets only some users make a link.</summary>
    [Fact]
    public void A_link_stays_and_so_does_its_target()
    {
        if (OperatingSystem.IsWindows()) { return; }

        Write("target/export.db", Now.AddDays(-2));
        Directory.CreateSymbolicLink(Path.Combine(_folder, $"daqifi-sd-csv-{Id}"), Path.Combine(_folder, "target"));
        File.CreateSymbolicLink(Path.Combine(_folder, $"daqifi-sd-log-{Id}.bin"), Path.Combine(_folder, "target", "export.db"));

        DeleteLeftovers(isOwnFolder: true);

        Assert.True(File.Exists(Path.Combine(_folder, "target", "export.db")));
        Assert.Equal(3, Directory.EnumerateFileSystemEntries(_folder).Count());
    }

    [Fact]
    public void A_folder_that_does_not_exist_is_no_fault() =>
        SdCardTempFiles.DeleteLeftovers(Path.Combine(_folder, "none"), isOwnFolder: true, Now, new RecordingAppLogger());

    [Fact]
    public void A_new_log_gets_a_name_that_a_later_start_knows()
    {
        var name = Path.GetFileName(SdCardTempFiles.NewLogPath("P001/log_20261222_101500.csv"));
        Assert.EndsWith(".csv", name);
        Write(name, Now.AddDays(-2));

        DeleteLeftovers(isOwnFolder: false);

        Assert.Empty(Directory.EnumerateFileSystemEntries(_folder));
    }

    [Fact]
    public void A_log_is_refused_only_when_its_size_is_known_and_larger_than_the_free_space()
    {
        SdCardTempFiles.EnsureSpaceFor(100, _ => 100);
        SdCardTempFiles.EnsureSpaceFor(null, _ => 0);
        SdCardTempFiles.EnsureSpaceFor(100, _ => throw new IOException("no such drive"));

        var refused = Assert.Throws<NoSpaceForSdCardLogException>(() => SdCardTempFiles.EnsureSpaceFor(101, _ => 100));

        Assert.Equal((101, 100), (refused.BytesNeeded, refused.BytesFree));
    }

    private void DeleteLeftovers(bool isOwnFolder) =>
        SdCardTempFiles.DeleteLeftovers(_folder, isOwnFolder, Now, new RecordingAppLogger());

    private void Write(string name, DateTime lastWriteUtc)
    {
        var path = Path.Combine(_folder, name);
        var folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        File.WriteAllText(path, "x");
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
        if (folder != _folder) { Directory.SetLastWriteTimeUtc(folder, lastWriteUtc); }
    }
}

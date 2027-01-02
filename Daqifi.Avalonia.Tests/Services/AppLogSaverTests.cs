using System.IO.Compression;
using System.Runtime.InteropServices;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;
using Xunit;

namespace Daqifi.Avalonia.Tests.Services;

/// <summary>Settings > APP LOG on a computer: the log goes into a file that the user chose.</summary>
public sealed class AppLogSaverTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("daqifi-app-log-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Save_WritesTheCurrentAndThePreviousLogOverAnEarlierFile()
    {
        var logs = Directory.CreateDirectory(Path.Combine(_root, "Logs")).FullName;
        File.WriteAllText(Path.Combine(logs, "DAQifiAppLog.1.log"), "previous");
        File.WriteAllText(Path.Combine(logs, "DAQifiAppLog.log"), "current");
        var path = Path.Combine(_root, "log.zip");
        File.WriteAllText(path, new string('x', 10_000));

        Assert.Null(AppLogSaver.SaveTo(path, logs));

        using var zip = ZipFile.OpenRead(path);
        Assert.Equal(["DAQifiAppLog.1.log", "DAQifiAppLog.log"], zip.Entries.Select(entry => entry.Name));
    }

    /// <summary>The user sends the zip to support and believes that it holds only the log of the app.</summary>
    [Fact]
    public void OtherFilesAndLinksInTheLogFolder_StayOutOfTheZip()
    {
        var logs = Directory.CreateDirectory(Path.Combine(_root, "Logs")).FullName;
        var now = DateTime.UtcNow;
        void Write(string name, string text, int minutesAgo)
        {
            File.WriteAllText(Path.Combine(logs, name), text);
            File.SetLastWriteTimeUtc(Path.Combine(logs, name), now.AddMinutes(-minutesAgo));
        }
        Write("DAQifiAppLog.1.log", "old archive", 60);
        Write("DAQifiAppLog_08.log", "newest archive", 30);
        Write("DAQifiAppLog.log", "current", 20);
        Write("DAQifiAppLog.notes.log", "private", 0);
        var outside = Path.Combine(_root, "private.txt");
        File.WriteAllText(outside, "private");
        // Windows lets only some users make a link.
        try { File.CreateSymbolicLink(Path.Combine(logs, "DAQifiAppLog.2.log"), outside); }
        catch (IOException) when (OperatingSystem.IsWindows()) { }
        var path = Path.Combine(_root, "log.zip");

        Assert.Null(AppLogSaver.SaveTo(path, logs));

        using var zip = ZipFile.OpenRead(path);
        Assert.Equal(
            [("DAQifiAppLog_08.log", "newest archive"), ("DAQifiAppLog.log", "current")],
            zip.Entries.Select(entry =>
            {
                using var reader = new StreamReader(entry.Open());
                return (entry.Name, reader.ReadToEnd());
            }));
    }

    [Fact]
    public void WithoutALog_TheEarlierFileStaysAndTheUserIsTold()
    {
        var path = Path.Combine(_root, "log.zip");
        File.WriteAllText(path, "earlier");

        Assert.Equal("There is no app log to save yet.", AppLogSaver.SaveTo(path, Path.Combine(_root, "none")));

        Assert.Equal("earlier", File.ReadAllText(path));
    }

    [Fact]
    public void AFolderThatIsGone_IsNamedAndNothingThrows()
    {
        var logs = Directory.CreateDirectory(Path.Combine(_root, "Logs")).FullName;
        File.WriteAllText(Path.Combine(logs, "DAQifiAppLog.log"), "current");

        var problem = AppLogSaver.SaveTo(Path.Combine(_root, "gone", "log.zip"), logs);

        Assert.Contains("log.zip", problem);
    }

    /// <summary>Support needs both, and the customer had to look them up.</summary>
    [Fact]
    public void EachRunBeginsWithTheVersionAndTheSystem()
    {
        Assert.Contains($"DAQiFi {AppVersion.Informational} started on", AppLogger.StartLine());
        Assert.Contains(RuntimeInformation.OSDescription, AppLogger.StartLine());
    }
}

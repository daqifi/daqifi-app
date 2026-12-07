using Daqifi.Desktop.UpdateVersion;
using Xunit;

namespace Daqifi.Avalonia.Tests.UpdateVersion;

/// <summary>
/// Velopack's log is removed at uninstall (#948), and the shared <c>velopack</c> folder only when
/// nothing else is in it.
/// </summary>
public sealed class VelopackLogFileTests : IDisposable
{
    private const string APP_ID = "Daqifi.App";

    private readonly string _localAppData = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), $"daqifi-948-{Guid.NewGuid():N}")).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_localAppData, recursive: true); } catch (IOException) { }
    }

    private string Folder => Path.Combine(_localAppData, "velopack");

    private string Log => Path.Combine(Folder, "velopack_Daqifi.App.log");

    private void MakeLog() => File.WriteAllText(Path.Combine(Directory.CreateDirectory(Folder).FullName, "velopack_Daqifi.App.log"), "log");

    [Fact]
    public void OnlyThisLog_RemovesTheLogAndTheFolder()
    {
        MakeLog();

        VelopackLogFile.Remove(_localAppData, APP_ID);

        Assert.False(Directory.Exists(Folder));
    }

    /// <summary>Other Velopack apps, and Velopack's own updater log, use the same folder.</summary>
    [Fact]
    public void OtherFilesInTheFolder_StayWithTheFolder()
    {
        MakeLog();
        var other = Path.Combine(Folder, "velopack_Other.App.log");
        var updater = Path.Combine(Folder, "velopack.log");
        File.WriteAllText(other, "other app");
        File.WriteAllText(updater, "updater");

        VelopackLogFile.Remove(_localAppData, APP_ID);

        Assert.False(File.Exists(Log));
        Assert.True(File.Exists(other));
        Assert.True(File.Exists(updater));
    }

    /// <summary>The hook's own Velopack logger has the file open, with this share mode, while the hook runs.</summary>
    [Fact]
    public void LogOpenTheWayVelopackOpensIt_IsRemoved()
    {
        MakeLog();

        using (new FileStream(Log, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            VelopackLogFile.Remove(_localAppData, APP_ID);

            Assert.False(File.Exists(Log));
        }
    }

    /// <summary>A delete that fails must not stop the uninstall, and must leave the folder.</summary>
    [Fact]
    public void DeleteFails_DoesNotThrowAndKeepsTheFolder()
    {
        // A folder with the log's name: File.Delete cannot delete it.
        Directory.CreateDirectory(Log);

        var thrown = Record.Exception(() => VelopackLogFile.Remove(_localAppData, APP_ID));

        Assert.Null(thrown);
        Assert.True(Directory.Exists(Log));
    }

    [Fact]
    public void NoLogAndNoFolder_DoesNothing()
    {
        VelopackLogFile.Remove(_localAppData, APP_ID);

        Assert.False(Directory.Exists(Folder));
    }

    /// <summary>An empty folder left by an earlier uninstall also goes.</summary>
    [Fact]
    public void NoLogInAnEmptyFolder_RemovesTheFolder()
    {
        Directory.CreateDirectory(Folder);

        VelopackLogFile.Remove(_localAppData, APP_ID);

        Assert.False(Directory.Exists(Folder));
    }

    [Theory]
    [InlineData(null, APP_ID)]
    [InlineData("", APP_ID)]
    [InlineData("LOCAL", null)]
    [InlineData("LOCAL", "")]
    // Would reach this log through velopack_x\.. without the name check.
    [InlineData("LOCAL", "x/../velopack_Daqifi.App")]
    public void MissingOrUnsafeValues_DeleteNothing(string? localAppData, string? appId)
    {
        MakeLog();
        Directory.CreateDirectory(Path.Combine(Folder, "velopack_x"));

        VelopackLogFile.Remove(localAppData == "LOCAL" ? _localAppData : localAppData, appId);

        Assert.True(File.Exists(Log));
    }
}

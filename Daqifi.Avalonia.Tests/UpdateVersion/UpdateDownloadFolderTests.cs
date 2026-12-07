using Daqifi.Desktop.UpdateVersion;
using Xunit;

namespace Daqifi.Avalonia.Tests.UpdateVersion;

/// <summary>
/// The update download folder of an install for all users (#747): which folder goes, and that the
/// install folder of an install for one user, which has the same path, never does.
/// </summary>
public sealed class UpdateDownloadFolderTests : IDisposable
{
    private const string APP_ID = "Daqifi.App";

    private readonly string _temp = Path.Combine(Path.GetTempPath(), $"daqifi-747-{Guid.NewGuid():N}");
    private readonly string _localAppData;
    private readonly string _programFiles;

    public UpdateDownloadFolderTests()
    {
        _localAppData = Directory.CreateDirectory(Path.Combine(_temp, "LocalAppData")).FullName;
        _programFiles = Path.Combine(_temp, "Program Files", APP_ID);
    }

    public void Dispose()
    {
        try { Directory.Delete(_temp, recursive: true); } catch (IOException) { }
    }

    private string Folder => Path.Combine(_localAppData, APP_ID);

    // What Velopack leaves after an update of an install for all users (#747, measured on the VM).
    private string MakeLeftovers()
    {
        var packages = Directory.CreateDirectory(Path.Combine(Folder, "packages")).FullName;
        File.WriteAllText(Path.Combine(Folder, "Update.exe"), "updater");
        File.WriteAllText(Path.Combine(packages, "Daqifi.App-4.0.0-beta.2-full.nupkg"), "package");
        File.WriteAllText(Path.Combine(packages, ".betaId"), "id");
        File.WriteAllText(Path.Combine(packages, ".velopack_lock"), "");
        Directory.CreateDirectory(Path.Combine(packages, "VelopackTemp", "x"));
        File.WriteAllText(Path.Combine(packages, "VelopackTemp", "x", "part"), "partial");
        return Folder;
    }

    [Fact]
    public void InstallForAllUsers_FindsTheLocalAppDataFolder() =>
        Assert.Equal(Folder, UpdateDownloadFolder.Find(_localAppData, APP_ID, _programFiles));

    /// <summary>An install for one user lives in the same folder. Deleting it would break that install.</summary>
    [Fact]
    public void InstallForThisUser_RootIsTheFolder_FindsNothing() =>
        Assert.Null(UpdateDownloadFolder.Find(_localAppData, APP_ID, Folder));

    [Fact]
    public void RootIsTheFolderInOtherCaseOrWithSeparator_FindsNothing()
    {
        Assert.Null(UpdateDownloadFolder.Find(_localAppData, APP_ID, Folder.ToUpperInvariant()));
        Assert.Null(UpdateDownloadFolder.Find(_localAppData, APP_ID, Folder + Path.DirectorySeparatorChar));
    }

    [Fact]
    public void RootIsUnderOrAboveTheFolder_FindsNothing()
    {
        Assert.Null(UpdateDownloadFolder.Find(_localAppData, APP_ID, Path.Combine(Folder, "nested")));
        Assert.Null(UpdateDownloadFolder.Find(_localAppData, APP_ID, _localAppData));
    }

    /// <summary>
    /// An install for all users and an install for this user on one PC: the folder is the other
    /// install's root, and the copy for all users must not delete its updater.
    /// </summary>
    [Fact]
    public void FolderHoldsAnotherInstall_FindsNothing()
    {
        Directory.CreateDirectory(Path.Combine(Folder, "current"));

        Assert.Null(UpdateDownloadFolder.Find(_localAppData, APP_ID, _programFiles));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    public void AppIdThatIsNotAFolderName_FindsNothing(string? appId) =>
        Assert.Null(UpdateDownloadFolder.Find(_localAppData, appId, _programFiles));

    [Fact]
    public void MissingLocalAppDataOrRoot_FindsNothing()
    {
        Assert.Null(UpdateDownloadFolder.Find(null, APP_ID, _programFiles));
        Assert.Null(UpdateDownloadFolder.Find("", APP_ID, _programFiles));
        Assert.Null(UpdateDownloadFolder.Find(_localAppData, APP_ID, null));
    }

    /// <summary>
    /// Everything goes except Velopack's staged-rollout identity, which must stay the same so that
    /// a restart does not move the user to another rollout group (#933 review).
    /// </summary>
    [Fact]
    public void Remove_DeletesEverythingButTheRolloutId()
    {
        MakeLeftovers();
        var packages = Path.Combine(Folder, "packages");
        var rolloutId = Path.Combine(packages, ".betaId");

        UpdateDownloadFolder.Remove(Folder, updateWaiting: () => false);

        Assert.Equal([packages, rolloutId], Directory.GetFileSystemEntries(Folder, "*", SearchOption.AllDirectories).Order());
        Assert.Equal("id", File.ReadAllText(rolloutId));
    }

    [Fact]
    public void Remove_NoRolloutId_DeletesTheWholeFolder()
    {
        MakeLeftovers();
        File.Delete(Path.Combine(Folder, "packages", ".betaId"));

        UpdateDownloadFolder.Remove(Folder, updateWaiting: () => false);

        Assert.False(Directory.Exists(Folder));
    }

    /// <summary>A file that is not Velopack's is never deleted, so its folder stays too.</summary>
    [Fact]
    public void Remove_KeepsTheFolderWhenSomethingElseIsInIt()
    {
        MakeLeftovers();
        var other = Path.Combine(Folder, "notes.txt");
        File.WriteAllText(other, "keep");

        UpdateDownloadFolder.Remove(Folder, updateWaiting: () => false);

        Assert.True(File.Exists(other));
        Assert.False(File.Exists(Path.Combine(Folder, "Update.exe")));
        Assert.False(File.Exists(Path.Combine(Folder, "packages", "Daqifi.App-4.0.0-beta.2-full.nupkg")));
    }

    /// <summary>A download that waits for the user to install it must stay, with its updater.</summary>
    [Fact]
    public void Remove_UpdateWaiting_KeepsEverything()
    {
        MakeLeftovers();

        UpdateDownloadFolder.Remove(Folder, updateWaiting: () => true);

        Assert.True(File.Exists(Path.Combine(Folder, "Update.exe")));
        Assert.True(File.Exists(Path.Combine(Folder, "packages", "Daqifi.App-4.0.0-beta.2-full.nupkg")));
        Assert.True(File.Exists(Path.Combine(Folder, "packages", "VelopackTemp", "x", "part")));
    }

    /// <summary>Another copy holds Velopack's lock while it downloads or installs. Nothing may change under it.</summary>
    [Fact]
    public void Remove_VelopackLockHeld_KeepsEverythingAndDoesNotAsk()
    {
        MakeLeftovers();
        var asked = false;

        using (new FileStream(Path.Combine(Folder, "packages", ".velopack_lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            UpdateDownloadFolder.Remove(Folder, updateWaiting: () => asked = true);
        }

        Assert.False(asked);
        Assert.True(File.Exists(Path.Combine(Folder, "Update.exe")));
        Assert.True(File.Exists(Path.Combine(Folder, "packages", "Daqifi.App-4.0.0-beta.2-full.nupkg")));
    }

    /// <summary>
    /// While it decides and deletes, it holds Velopack's lock the way Velopack takes it, so a
    /// download in another copy cannot start or end in between.
    /// </summary>
    [Fact]
    public void Remove_HoldsVelopackLockWhileItDecides()
    {
        MakeLeftovers();
        var lockPath = Path.Combine(Folder, "packages", ".velopack_lock");
        Exception? velopackOpen = null;

        UpdateDownloadFolder.Remove(Folder, updateWaiting: () =>
        {
            velopackOpen = Record.Exception(() =>
                new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None).Dispose());
            return false;
        });

        Assert.IsType<IOException>(velopackOpen);
        Assert.False(File.Exists(Path.Combine(Folder, "Update.exe")));
    }

    [Fact]
    public void Remove_MissingFolder_DoesNothing()
    {
        UpdateDownloadFolder.Remove(Folder, updateWaiting: () => throw new InvalidOperationException("must not ask"));

        Assert.False(Directory.Exists(Folder));
    }
}

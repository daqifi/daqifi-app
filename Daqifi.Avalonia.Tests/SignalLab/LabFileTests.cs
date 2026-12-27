using Daqifi.SignalLab;
using Xunit;

namespace Daqifi.Avalonia.Tests.SignalLab;

/// <summary>The lab never writes over a file that it could not read: the settings of the user are only there.</summary>
public sealed class LabFileTests : IDisposable
{
    private const string Damaged = "{ not json";

    private readonly string _folder = Directory.CreateTempSubdirectory("daqifi-lab-").FullName;

    [EnforcedReadOnlyDirectoryFact("Needs a folder that the system does not let this user write to.")]
    public void DamagedFile_ThatCannotMove_IsNotWrittenOver()
    {
        if (OperatingSystem.IsWindows()) { Assert.Fail("The attribute skips Windows."); return; }
        var path = Path.Combine(_folder, "SignalLab.json");
        File.WriteAllText(path, Damaged);
        var store = new SignalLabSettingsStore(path);
        var mode = File.GetUnixFileMode(_folder);
        File.SetUnixFileMode(_folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.True(store.Load().IsDecibels);
        }
        finally
        {
            File.SetUnixFileMode(_folder, mode);
        }

        store.Save(new SignalLabSettings { IsDecibels = false });
        Assert.Equal(Damaged, File.ReadAllText(path));

        // The next start of the app can move it.
        store = new SignalLabSettingsStore(path);
        store.Load();
        store.Save(new SignalLabSettings { IsDecibels = false });
        Assert.False(store.Load().IsDecibels);
        Assert.Equal(Damaged, File.ReadAllText(Assert.Single(Directory.GetFiles(_folder, "*.corrupt-*"))));
    }

    [Fact]
    public void Recordings_ThatAnotherProgramHolds_AreNotWrittenOver()
    {
        var path = Path.Combine(_folder, "SignalLabRecordings.json");
        var (first, second, third) = (State(), State(), State());
        new RecordedLabStore(path).Save(first);
        var store = new RecordedLabStore(path);
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            store.Save(second);
        }

        Assert.NotNull(new RecordedLabStore(path).Of(first.Recording));

        // The file can be read again, so the next change is in it, with what was there.
        store.Save(third);
        var inFile = new RecordedLabStore(path);
        Assert.NotNull(inFile.Of(first.Recording));
        Assert.NotNull(inFile.Of(third.Recording));

        static RecordedLabState State() => new() { Recording = Guid.NewGuid() };
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}

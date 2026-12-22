using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// <see cref="ProfileLibrary"/> on its own: the list on display and the file must agree, also when
/// two app windows use one file. <see cref="LoggingManagerProfilesTests"/> covers the same library
/// through <see cref="LoggingManager"/>, as the panes use it.
/// </summary>
public sealed class ProfileLibraryTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "profile-library-" + Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(_directory, "profiles.xml");

    public ProfileLibraryTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private static Profile NewProfile(string name) =>
        new() { Name = name, ProfileId = Guid.NewGuid(), CreatedOn = new DateTime(2026, 12, 21), Devices = [] };

    private List<string> NamesOnDisk() => [.. new ProfileLibrary(FilePath).Load().Select(p => p.Name)];

    private static IEnumerable<string> Names(ProfileLibrary library) => library.Profiles.Select(p => p.Name);

    /// <summary>
    /// Each write changes only its own profile in the file, so the profiles of another window stay.
    /// The list of a window shows only what that window read and wrote.
    /// </summary>
    [Fact]
    public void Two_windows_on_one_file_keep_the_profiles_of_each_other()
    {
        var first = new ProfileLibrary(FilePath);
        var second = new ProfileLibrary(FilePath);
        var a = NewProfile("A");
        var b = NewProfile("B");

        Assert.True(first.Add(a));
        Assert.True(second.Add(b));
        Assert.Equal(["A", "B"], NamesOnDisk());

        a.Name = "A2";
        Assert.True(first.Update(a));
        Assert.Equal(["A2", "B"], NamesOnDisk());

        Assert.True(second.Remove(b));
        Assert.Equal(["A2"], NamesOnDisk());
        Assert.Equal(["A2"], Names(first));
        Assert.Empty(second.Profiles);
    }

    /// <summary>No write that fails changes the list, and each one says that it failed.</summary>
    [Fact]
    public void A_write_that_fails_leaves_the_list_and_the_file_as_they_were()
    {
        var library = new ProfileLibrary(FilePath);
        var saved = NewProfile("Saved");
        Assert.True(library.Add(saved));

        using (new FileStream(FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(library.Add(NewProfile("New")));
            Assert.False(library.Update(saved));
            Assert.False(library.Remove(saved));
            Assert.False(library.RecordImport());
            Assert.Throws<IOException>(() => library.AddNotYetSaved([NewProfile("Imported")]));
        }

        Assert.Equal(["Saved"], Names(library));
        Assert.Equal(["Saved"], NamesOnDisk());
        Assert.False(library.HasImportRecord());
    }

    /// <summary>
    /// The import adds each profile one time and records that it ran. A profile that the user then
    /// deletes does not come back.
    /// </summary>
    [Fact]
    public void An_import_runs_once()
    {
        var library = new ProfileLibrary(FilePath);
        var here = NewProfile("Here");
        var old = NewProfile("Old");
        Assert.True(library.Add(here));

        Assert.Equal([old], library.AddNotYetSaved([here, old, old]));
        Assert.Equal(["Here", "Old"], NamesOnDisk());
        Assert.True(library.HasImportRecord());

        Assert.True(library.Remove(old));
        Assert.Empty(library.AddNotYetSaved([old]));
        Assert.Equal(["Here"], NamesOnDisk());
    }
}

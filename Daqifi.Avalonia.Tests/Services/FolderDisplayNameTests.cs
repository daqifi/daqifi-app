using System;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views.Mobile;
using Xunit;

namespace Daqifi.Avalonia.Tests.Services;

/// <summary>
/// #1234: on Android, the Export all message showed the folder's document ID
/// ("primary:qa20261220exp"), because Avalonia gives that ID as the name of a picked tree URI.
/// A <c>content://</c> folder now shows only the name its provider gives, or a plain phrase.
/// </summary>
public class FolderDisplayNameTests
{
    private static readonly Uri PickedTree =
        new("content://com.android.externalstorage.documents/tree/primary%3Aqa20261220exp");

    [Theory]
    [InlineData("file:///Users/me/Documents/", "Documents")] // desktop
    [InlineData("file:///var/mobile/Containers/Data/Application/A/Documents/DAQiFi/", "DAQiFi")] // iOS
    public async Task A_folder_with_a_file_path_keeps_its_name(string path, string name) =>
        Assert.Equal(name, await FolderDisplayName.OfAsync(new Uri(path), () => name));

    [Fact]
    public async Task A_name_that_throws_gives_no_name_and_no_exception() =>
        Assert.Null(await FolderDisplayName.OfAsync(new Uri("file:///Users/me/Documents/"),
            () => throw new InvalidOperationException("provider gone")));

    [Fact]
    public async Task A_content_folder_never_reads_or_shows_the_name_avalonia_gives()
    {
        await WithResolver(null, async () =>
            Assert.Null(await FolderDisplayName.OfAsync(PickedTree, NameMustNotBeRead)));
        await WithResolver(_ => null, async () =>
            Assert.Null(await FolderDisplayName.OfAsync(PickedTree, NameMustNotBeRead)));
        await WithResolver(_ => " ", async () =>
            Assert.Null(await FolderDisplayName.OfAsync(PickedTree, NameMustNotBeRead)));
        await WithResolver(_ => throw new InvalidOperationException("SecurityException"), async () =>
            Assert.Null(await FolderDisplayName.OfAsync(PickedTree, NameMustNotBeRead)));
        Assert.Equal(0, _nameReads);
    }

    [Fact]
    public async Task A_content_folder_shows_the_name_its_provider_gives()
    {
        await WithResolver(path => path == PickedTree ? "qa20261220exp" : null, async () =>
            Assert.Equal("qa20261220exp", await FolderDisplayName.OfAsync(PickedTree, NameMustNotBeRead)));
        Assert.Equal(0, _nameReads);
    }

    /// <summary>Review of PR #1243: the provider query blocks, so it must not run on the caller's
    /// (UI) thread, and a provider that does not answer must not hold the export's busy state.</summary>
    [Fact]
    public async Task A_slow_provider_does_not_block_the_caller_and_times_out()
    {
        var release = new ManualResetEventSlim();
        var started = new ManualResetEventSlim();
        var caller = Environment.CurrentManagedThreadId;
        var queriedOn = 0;
        await WithResolver(_ =>
        {
            queriedOn = Environment.CurrentManagedThreadId;
            started.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            return "late";
        }, async () =>
        {
            var lookup = FolderDisplayName.OfAsync(PickedTree, NameMustNotBeRead, TimeSpan.FromMilliseconds(200));
            Assert.False(lookup.IsCompleted);
            // Before the await: it gives this thread back, and on a busy computer the query can then
            // start on it.
            Assert.True(started.Wait(TimeSpan.FromSeconds(30)));
            Assert.NotEqual(caller, queriedOn);
            Assert.Null(await lookup);
        });
        Assert.Equal(0, _nameReads);
        release.Set();
    }

    /// <summary>Counts reads of the Avalonia name, which for a content:// folder is a provider query
    /// on the calling thread that can throw or give a document ID.</summary>
    private int _nameReads;

    private string NameMustNotBeRead()
    {
        _nameReads++;
        throw new InvalidOperationException("Name of a content:// folder must not be read");
    }

    private static async Task WithResolver(Func<Uri, string?>? resolver, Func<Task> body)
    {
        var before = FolderDisplayName.Resolver;
        try
        {
            FolderDisplayName.Resolver = resolver;
            await body();
        }
        finally
        {
            FolderDisplayName.Resolver = before;
        }
    }

    [Fact]
    public void The_export_all_message_says_the_folder_name_and_the_count_one_time()
    {
        Assert.Equal("Exported 13 sessions to the folder qa20261220exp.",
            LoggedSessionsMobileViewModel.ExportAllStatus(new string[13], 13, "qa20261220exp"));
        Assert.Equal("Exported 1 session to the folder DAQiFi as Session 12.csv.",
            LoggedSessionsMobileViewModel.ExportAllStatus(["Session 12.csv"], 1, "DAQiFi"));
    }

    [Fact]
    public void The_export_all_message_says_the_folder_you_chose_when_there_is_no_name()
    {
        Assert.Equal("Exported 13 sessions to the folder you chose.",
            LoggedSessionsMobileViewModel.ExportAllStatus(new string[13], 13, null));
        Assert.StartsWith("Couldn't export to the folder you chose. Nothing was saved.",
            LoggedSessionsMobileViewModel.ExportAllStatus([], 2, null));
    }
}

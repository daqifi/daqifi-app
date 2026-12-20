using System;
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
    public void A_folder_with_a_file_path_keeps_its_name(string path, string name) =>
        Assert.Equal(name, FolderDisplayName.Of(new Uri(path), name));

    [Theory]
    [InlineData("primary:qa20261220exp")]
    [InlineData("1A2B-3C4D:Exports")]
    public void A_content_folder_never_shows_the_name_avalonia_gives(string documentId)
    {
        var before = FolderDisplayName.Resolver;
        try
        {
            FolderDisplayName.Resolver = null;
            Assert.Null(FolderDisplayName.Of(PickedTree, documentId));

            FolderDisplayName.Resolver = _ => null;
            Assert.Null(FolderDisplayName.Of(PickedTree, documentId));

            FolderDisplayName.Resolver = _ => " ";
            Assert.Null(FolderDisplayName.Of(PickedTree, documentId));
        }
        finally
        {
            FolderDisplayName.Resolver = before;
        }
    }

    [Fact]
    public void A_content_folder_shows_the_name_its_provider_gives()
    {
        var before = FolderDisplayName.Resolver;
        try
        {
            Uri? asked = null;
            FolderDisplayName.Resolver = path =>
            {
                asked = path;
                return "qa20261220exp";
            };

            Assert.Equal("qa20261220exp", FolderDisplayName.Of(PickedTree, "primary:qa20261220exp"));
            Assert.Equal(PickedTree, asked);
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

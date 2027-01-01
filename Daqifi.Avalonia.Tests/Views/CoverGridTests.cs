using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Daqifi.Avalonia.Views;
using Daqifi.Desktop.View;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>What a screen reader gets of pages that open over other pages.</summary>
public class CoverGridTests
{
    [Fact]
    public void ACover_TakesAwayWhatIsBelow_OnlyWhileItShows()
    {
        var (list, viewer, question) = (new Border(), new Border { ZIndex = 30, IsVisible = false }, new Border { ZIndex = 40, IsVisible = false });
        CoverGrid.SetIsCover(viewer, true);
        BusyCover.SetIsQuestion(question, true);
        // The question is before the viewer here: the ZIndex says what is on top.
        var grid = new CoverGrid { Children = { list, question, viewer } };
        Assert.Equal([list], Read(grid));

        viewer.IsVisible = true;
        Assert.Equal([viewer], Read(grid));
        question.IsVisible = true;
        Assert.Equal([question], Read(grid));
        question.IsVisible = false;
        Assert.Equal([viewer], Read(grid));
        viewer.IsVisible = false;
        Assert.Equal([list], Read(grid));
    }

    [Fact]
    public void WhatIsAboveTheCover_AndWhatIsNoCover_Stays()
    {
        var (list, cover, notice) = (new Border(), new Border(), new Border());
        CoverGrid.SetIsCover(cover, true);
        Assert.Equal([cover, notice], Read(new CoverGrid { Children = { list, cover, notice } }));
        Assert.Equal(2, Read(new CoverGrid { Children = { new Border(), new Border { ZIndex = 1 } } }).Count);
    }

    /// <summary>The list of sessions was read behind an open session.</summary>
    [Fact]
    public void EachPhonePageThatCoversAnother_IsInACoverGrid()
    {
        var covers = Directory.GetFiles(ViewsFolder(), "*.axaml", SearchOption.AllDirectories)
            .SelectMany(file => XDocument.Load(file).Descendants().Where(e => e.Parent is not null && IsCover(e)).Select(e => (File: Path.GetFileName(file), Element: e)))
            .ToList();
        Assert.True(covers.Count >= 12, $"Only {covers.Count} covers found.");
        Assert.Empty(covers.Where(c => c.Element.Parent!.Name.LocalName != nameof(CoverGrid)).Select(c => $"{c.File}: {c.Element.Name.LocalName}"));

        // The children of a StackPanel are not on top of each other, so the question of the device sheet covers nothing.
        static bool IsCover(XElement e) => e.Parent!.Name.LocalName != nameof(StackPanel) && (
            e.Name.LocalName is "ConfirmQuestion" or "SpreadsheetChoice" or "FileTypeChoice"
            || e.Attributes().Any(a => a.Name.LocalName is "CoverGrid.IsCover" or "BusyCover.IsCover" or "BusyCover.IsQuestion"
                || (a.Name.LocalName == "ZIndex" && int.Parse(a.Value) >= 30)));
    }

    private static List<Control> Read(CoverGrid grid) =>
        [.. ControlAutomationPeer.CreatePeerForElement(grid).GetChildren().Cast<ControlAutomationPeer>().Select(p => p.Owner)];

    private static string ViewsFolder([CallerFilePath] string thisFile = "") =>
        Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "Daqifi.Avalonia", "Views");
}

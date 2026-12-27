using System.Xml.Linq;
using Daqifi.Avalonia.Views.Mobile;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// #1347: the list of the DAQiFi SD CARD page showed through its busy cover, because that page had its
/// own copy without the solid card of #1336. Both phone pages show the one <c>MobileBusyCard</c> now.
/// The capture check <c>sd-card-busy-card-in-view</c> measures the card itself.
/// </summary>
public class MobileBusyCardTests
{
    [Theory]
    [InlineData("LoggedSessionsMobileView", "ShowBusyOverlay", "BusyPercent", "CanCancelBusy", "CancelBusyCommand")]
    [InlineData("DeviceLogsMobileView", "IsBusy", "BusyPercent, TargetNullValue=0", "CanCancelBusyOperation", "CancelBusyOperationCommand")]
    public void The_busy_cover_of_a_page_is_the_shared_card(string view, string shown, string percent, string canCancel, string cancel)
    {
        var root = XDocument.Parse(BindingFacts.Source($"Daqifi.Avalonia/Views/Mobile/{view}.axaml")).Root!;
        var card = Assert.Single(root.Descendants(), e => e.Name.LocalName == "MobileBusyCard");
        var cover = card.Parent!;

        Assert.Equal($"{{Binding {shown}}}", cover.Attribute("IsVisible")?.Value);
        Assert.Same(card, Assert.Single(cover.Elements()));
        Assert.Equal("{Binding BusyMessage}", card.Attribute("Message")?.Value);
        Assert.Equal($"{{Binding {percent}}}", card.Attribute("Percent")?.Value);
        Assert.Equal("{Binding IsBusyBarMoving}", card.Attribute("IsBarMoving")?.Value);
        Assert.Equal($"{{Binding {canCancel}}}", card.Attribute("CanCancel")?.Value);
        Assert.Equal($"{{Binding {cancel}}}", card.Attribute("CancelCommand")?.Value);
    }

    /// <summary>A small window has no room for a file name and a count of samples (review of PR #1349).</summary>
    [Theory]
    [InlineData("Importing log_1.bin (P001)... 45,360 samples", null, "Importing…")]
    [InlineData("Downloading log_1.bin (P001)...\n2.1 of 7.5 MB", 28, "28%")]
    [InlineData("Waiting for the SD card...\n2.1 of 7.5 MB", null, "Waiting…")]
    [InlineData("Cancelling...", null, "Cancelling…")]
    [InlineData("Deleting…", null, "Deleting…")]
    [InlineData("Preparing to share… 72%", 72, "72%")]
    [InlineData("", null, "")]
    [InlineData(null, null, "")]
    public void The_short_text_says_what_the_app_does(string? message, int? percent, string expected) =>
        Assert.Equal(expected, MobileBusyCard.Shorten(message, percent));

    /// <summary>Both the height and the width of the page select a layout (review of PR #1349).</summary>
    [Theory]
    [InlineData(412, 756, "")]
    [InlineData(220, 562, "")]
    [InlineData(300, 261, "")]
    [InlineData(651, 222, "short")]
    [InlineData(301, 230, "short")]
    [InlineData(301, 231, "")]
    [InlineData(300, 260, "short brief")]
    [InlineData(651, 160, "short brief")]
    [InlineData(132, 125, "short brief narrow")]
    [InlineData(220, 53, "short brief line")]
    [InlineData(220, 42, "short brief line tiny")]
    public void The_size_of_the_page_selects_the_layout(double width, double height, string layout) =>
        Assert.Equal(layout, string.Join(' ', MobileBusyCard.LayoutFor(new global::Avalonia.Size(width, height))));

    [Fact]
    public void The_card_opens_no_escape_hatch() =>
        BindingFacts.AssertNoEscapeHatch("Daqifi.Avalonia/Views/Mobile/MobileBusyCard.axaml");
}

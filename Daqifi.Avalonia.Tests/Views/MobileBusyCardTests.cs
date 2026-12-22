using System.Xml.Linq;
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
    [InlineData("LoggedSessionsMobileView", "ShowBusyOverlay", "IsBusyBarMoving", "CanCancelBusy", "CancelBusyCommand")]
    [InlineData("DeviceLogsMobileView", "IsBusy", "IsBusy", "CanCancelBusyOperation", "CancelBusyOperationCommand")]
    public void The_busy_cover_of_a_page_is_the_shared_card(string view, string shown, string moving, string canCancel, string cancel)
    {
        var root = XDocument.Parse(BindingFacts.Source($"Daqifi.Avalonia/Views/Mobile/{view}.axaml")).Root!;
        var card = Assert.Single(root.Descendants(), e => e.Name.LocalName == "MobileBusyCard");
        var cover = card.Parent!;

        Assert.Equal($"{{Binding {shown}}}", cover.Attribute("IsVisible")?.Value);
        Assert.Same(card, Assert.Single(cover.Elements()));
        Assert.Equal("{Binding BusyMessage}", card.Attribute("Message")?.Value);
        Assert.Equal($"{{Binding {moving}}}", card.Attribute("IsBarMoving")?.Value);
        Assert.Equal($"{{Binding {canCancel}}}", card.Attribute("CanCancel")?.Value);
        Assert.Equal($"{{Binding {cancel}}}", card.Attribute("CancelCommand")?.Value);
    }

    [Fact]
    public void The_card_opens_no_escape_hatch() =>
        BindingFacts.AssertNoEscapeHatch("Daqifi.Avalonia/Views/Mobile/MobileBusyCard.axaml");
}

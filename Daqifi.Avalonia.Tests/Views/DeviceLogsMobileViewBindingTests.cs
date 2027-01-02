using System.Globalization;
using System.Xml.Linq;
using Avalonia.Data.Converters;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Helpers;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Guards what makes <c>DeviceLogsMobileView.axaml</c>'s 44 bindings the XAML compiler's business rather
/// than nobody's (issue #327). The compiler owns the member names; what it cannot see is the declarations
/// being dropped, or an escape hatch reopened beneath them.
/// </summary>
public class DeviceLogsMobileViewBindingTests
{
    private const string View = "Daqifi.Avalonia/Views/Mobile/DeviceLogsMobileView.axaml";

    /// <summary>
    /// Delete <c>x:CompileBindings</c> and all 44 bindings go back on reflection with every head still
    /// green: <c>x:DataType</c> alone changes nothing while <c>AvaloniaUseCompiledBindingsByDefault</c>
    /// is <c>false</c> (#326). Parsed, not searched: the comment in the view names both attributes.
    /// </summary>
    [Theory]
    [InlineData("DataType", "vm:DeviceLogsViewModel")]
    [InlineData("CompileBindings", "True")]
    public void The_view_declares_its_data_type(string attribute, string value) =>
        BindingFacts.AssertRootDeclares(View, attribute, value);

    [Fact]
    public void The_view_opens_no_escape_hatch() => BindingFacts.AssertNoEscapeHatch(View);

    /// <summary>
    /// #815 on the phone, where every SD listing used to go over WiFi on its own. IMPORT ALL is
    /// enabled only with files to import (not merely with a connected device), and a WiFi device
    /// whose card was not listed yet gets a prompt to tap Refresh. Parsed, so the element that
    /// carries each binding is checked, not only the file.
    /// </summary>
    [Theory]
    [InlineData("Button", "Command", "{Binding ImportAllFilesCommand}", "IsEnabled", "{Binding HasFiles}")]
    [InlineData("Border", "IsVisible", "{Binding HasWifiRefreshPrompt}", "IsVisible", "{Binding HasWifiRefreshPrompt}")]
    // #857: Refresh is disabled with the SD gate, which is closed over WiFi on an affected firmware.
    [InlineData("Button", "Command", "{Binding RefreshFilesCommand}", "IsEnabled", "{Binding CanAccessSdCard}")]
    public void The_SD_controls_are_gated_on_the_members_that_select_them(
        string element, string keyAttribute, string keyValue, string attribute, string binding)
    {
        var root = XDocument.Parse(BindingFacts.Source(View)).Root!;
        var match = Assert.Single(root.Descendants(), e =>
            e.Name.LocalName == element && e.Attribute(keyAttribute)?.Value == keyValue);

        Assert.Equal(binding, match.Attribute(attribute)?.Value);
    }

    /// <summary>
    /// #857 on the phone: a WiFi device on a firmware with the WiFi SD defect gets a card that says
    /// to connect by USB, and the tap-Refresh prompt is a different card with its own gate.
    /// </summary>
    [Fact]
    public void The_USB_hint_shows_on_its_own_gate()
    {
        var root = XDocument.Parse(BindingFacts.Source(View)).Root!;
        var card = Assert.Single(root.Descendants(), e =>
            e.Name.LocalName == "Border" && e.Attribute("IsVisible")?.Value == "{Binding NeedsUsbForSdCard}");

        // The text depends on whether this phone can connect by USB (#983).
        var hint = Assert.Single(card.Descendants(), e => e.Name.LocalName == "TextBlock");
        Assert.Equal("{Binding NeedsUsbForSdCardHint}", hint.Attribute("Text")?.Value);
        Assert.DoesNotContain(card.Descendants(), e => e.Name.LocalName == "Button");
    }

    /// <summary>
    /// #983: the no-device text offered a USB-C cable on an iPhone, which cannot connect a device by
    /// USB. It now comes from the view model, which selects it by <c>CanUseUsb</c>, and no fixed
    /// text in the view names USB.
    /// </summary>
    [Fact]
    public void The_USB_texts_come_from_the_view_model()
    {
        var root = XDocument.Parse(BindingFacts.Source(View)).Root!;

        // The no-device hint is the body of the shared phone empty state (#1217).
        Assert.Contains(root.Descendants(), e =>
            e.Name.LocalName == "MobileEmptyState" && e.Attribute("Body")?.Value == "{Binding NoDeviceHint}");
        Assert.DoesNotContain(root.Descendants(), e =>
            (e.Attribute("Text") ?? e.Attribute("Body"))?.Value?.Contains("USB", StringComparison.Ordinal) == true);
    }

    /// <summary>The error card shows what to do, not only the terse message (#815).</summary>
    [Fact]
    public void The_error_card_shows_the_guidance()
    {
        var root = XDocument.Parse(BindingFacts.Source(View)).Root!;
        var card = Assert.Single(root.Descendants(), e =>
            e.Name.LocalName == "Border" && e.Attribute("IsVisible")?.Value == "{Binding HasSdCardError}");

        Assert.Contains(card.Descendants(), e => e.Attribute("Text")?.Value == "{Binding SdCardErrorGuidance}");
    }

    /// <summary>
    /// #850: the LINK chip bound the enum itself, so it read "Wifi". It binds through the
    /// EnumDescription converter, and the enum's descriptions are the names the app writes elsewhere.
    /// </summary>
    [Theory]
    [InlineData(ConnectionType.Usb, "USB")]
    [InlineData(ConnectionType.Wifi, "WiFi")]
    public void The_link_chip_names_the_connection_as_the_app_writes_it(ConnectionType type, string expected)
    {
        var root = XDocument.Parse(BindingFacts.Source(View)).Root!;
        var chip = Assert.Single(root.Descendants(), e =>
            e.Name.LocalName == "TextBlock" && e.Attribute("Classes")?.Value == "chipValue" &&
            e.Attribute("Text")?.Value.Contains("SelectedDevice.ConnectionType", StringComparison.Ordinal) == true);
        Assert.Equal("{Binding SelectedDevice.ConnectionType, Converter={StaticResource EnumDescription}}",
                     chip.Attribute("Text")?.Value);

        IValueConverter converter = new EnumDescriptionConverter();
        Assert.Equal(expected, converter.Convert(type, typeof(string), null, CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// #850: the status under the connection message binds the caption form (no leading " · ",
    /// empty beside the error card), not the desktop's inline line. Its old <c>sdError</c> style
    /// could never apply over the local Foreground, and with the caption empty on an error it has
    /// no job left.
    /// </summary>
    [Fact]
    public void The_status_line_binds_the_caption_form()
    {
        var root = XDocument.Parse(BindingFacts.Source(View)).Root!;
        var line = Assert.Single(root.Descendants(), e => e.Attribute("Text")?.Value == "{Binding SdCardStatusCaption}");

        Assert.Equal("{Binding SdCardStatusCaption, Converter={x:Static StringConverters.IsNotNullOrEmpty}}",
                     line.Attribute("IsVisible")?.Value);
        Assert.DoesNotContain(root.DescendantsAndSelf().Attributes(), a =>
            a.Value.Contains("SdCardStatusLine", StringComparison.Ordinal) || a.Name.LocalName == "Classes.sdError");
    }

    /// <summary>
    /// #1085, review of PR #1189: at 360 px the name of a bucket log is trimmed, so a folder at its
    /// end was lost and two logs of one name looked the same. The folder is a chip of its own, the
    /// FIRST in the row, so the cut at the end of the row never reaches it; the name shows the file
    /// name only.
    /// </summary>
    [Fact]
    public void A_bucket_folder_is_the_first_chip_of_its_row()
    {
        var root = XDocument.Parse(BindingFacts.Source(View)).Root!;
        var folder = root.Descendants().Single(e => e.Attribute("Text")?.Value == "{Binding Folder}");
        var chip = folder.Parent!;
        var row = chip.Parent!;

        Assert.Equal("chip", chip.Attribute("Classes")?.Value);
        Assert.Equal("{Binding Folder, Converter={x:Static ObjectConverters.IsNotNull}}", chip.Attribute("IsVisible")?.Value);
        Assert.Same(chip, row.Elements().First());
        // The chips wrap inside the first column; a horizontal StackPanel ran them under the buttons.
        Assert.Equal("WrapPanel", row.Name.LocalName);
        Assert.Equal("{Binding FileName}", row.ElementsBeforeSelf().Single().Attribute("Text")?.Value);
    }

    /// <summary>
    /// #1286: the row's delete button runs the pane's command for its own file, and its name for a
    /// screen reader holds that file.
    /// </summary>
    [Fact]
    public void The_delete_button_of_a_row_deletes_that_row()
    {
        var button = ById("DeleteSdCardFileButton");

        Assert.Equal("{Binding $parent[ItemsControl].DataContext.DeleteFileCommand}", button.Attribute("Command")?.Value);
        Assert.Equal("{Binding}", button.Attribute("CommandParameter")?.Value);
        Assert.Equal("{Binding DisplayName, StringFormat='Delete {0}'}", button.Attribute("AutomationProperties.Name")?.Value);
        Assert.Equal("{StaticResource DangerPillButton}", button.Attribute("Theme")?.Value);
    }

    /// <summary>
    /// #1286: Return and Escape both answer no, but only while the question is open. Avalonia sends
    /// these keys to a default or cancel button from the whole window, also when a parent hides it.
    /// </summary>
    [Fact]
    public void The_delete_question_answers_no_to_Return_and_Escape()
    {
        var cancel = ById("CancelDeleteSdCardFileButton");
        Assert.Equal("{Binding ConfirmOverlay.NegativeCommand}", cancel.Attribute("Command")?.Value);
        Assert.Equal("{Binding ConfirmOverlay.IsOpen}", cancel.Attribute("IsDefault")?.Value);
        Assert.Equal("{Binding ConfirmOverlay.IsOpen}", cancel.Attribute("IsCancel")?.Value);

        var delete = ById("ConfirmDeleteSdCardFileButton");
        Assert.Equal("{Binding ConfirmOverlay.AffirmativeCommand}", delete.Attribute("Command")?.Value);
        Assert.Equal("{StaticResource DangerPillButton}", delete.Attribute("Theme")?.Value);
        Assert.Null(delete.Attribute("IsDefault"));
    }

    private static XElement ById(string automationId) =>
        Assert.Single(XDocument.Parse(BindingFacts.Source(View)).Root!.Descendants(),
            e => e.Attribute("AutomationProperties.AutomationId")?.Value == automationId);

    /// <summary>#1286: the mark is hidden for a log that is not imported, so its row looks as before.</summary>
    [Theory]
    [InlineData("SdCardFileImportedChip", "IMPORTED", nameof(Daqifi.Desktop.Models.SdCardFile.IsImported))]
    [InlineData("SdCardFilePartlyImportedChip", "PARTIAL IMPORT", nameof(Daqifi.Desktop.Models.SdCardFile.IsOnlyPartlyImported))]
    public void The_imported_mark_shows_only_on_an_imported_log(string id, string mark, string when)
    {
        var root = XDocument.Parse(BindingFacts.Source(View)).Root!;
        var text = Assert.Single(root.Descendants(), e =>
            e.Attribute("AutomationProperties.AutomationId")?.Value == id);

        Assert.Equal(mark, text.Attribute("Text")?.Value);
        Assert.Equal($"{{Binding {when}}}", text.Parent!.Attribute("IsVisible")?.Value);
    }
}

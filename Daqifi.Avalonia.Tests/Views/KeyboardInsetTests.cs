using System.Globalization;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Input;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #589: on Android the on-screen keyboard covered the manual IP field, the port field and
/// Connect, and the user typed the address blind.
///
/// <para>
/// The first half tests <see cref="KeyboardInset.Overlap"/>, the distance the phone shell lifts its
/// content area. The numbers are the ones the Galaxy A16 reported (Android 16, 384 x 832 dp in
/// portrait). The second half reads the shell's source: this test project cannot host an Avalonia
/// control (no lifetime), and a subscription that goes away is the whole defect, so the call sites
/// are guarded as source, the way <see cref="MobileProfileEditSaveTests"/> guards #560.
/// </para>
/// </summary>
public sealed class KeyboardInsetTests
{
    private const string MainView = "Daqifi.Avalonia/Views/MobileMainView.axaml.cs";
    private const string ShellView = "Daqifi.Avalonia/Views/MobileShellView.axaml";
    private const string ShellCode = "Daqifi.Avalonia/Views/MobileShellView.axaml.cs";

    /// <summary>
    /// Portrait on the phone: the content area ends at 728.9 dp (above the bottom nav) and the
    /// keyboard starts at 473.6 dp. The area must be lifted by the difference.
    /// </summary>
    [Fact]
    public void An_open_keyboard_lifts_the_area_by_the_part_it_covers() =>
        Assert.Equal(728.9 - 473.6, KeyboardInset.Overlap(728.9, new Rect(0, 473.6, 384, 310.4)), 3);

    /// <summary>
    /// Landscape: no bottom nav, so the content area ends at the bottom of the screen, and the
    /// whole keyboard height is covered.
    /// </summary>
    [Fact]
    public void In_landscape_the_whole_keyboard_height_is_covered() =>
        Assert.Equal(208.4, KeyboardInset.Overlap(384, new Rect(0, 175.6, 832, 208.4)), 3);

    /// <summary>A closed keyboard reports an empty rectangle at the bottom edge.</summary>
    [Fact]
    public void A_closed_keyboard_lifts_nothing() =>
        Assert.Equal(0, KeyboardInset.Overlap(728.9, new Rect(0, 832, 384, 0)));

    /// <summary>
    /// A short keyboard (a floating or a hardware-assisted one) can end below the content area.
    /// The area must not be pushed down.
    /// </summary>
    [Fact]
    public void A_keyboard_below_the_area_lifts_nothing() =>
        Assert.Equal(0, KeyboardInset.Overlap(728.9, new Rect(0, 780, 384, 52)));

    /// <summary>The alarms are in a popup over the page. With room above the keyboard, all of it goes there.</summary>
    [Fact]
    public void A_popup_with_room_goes_above_the_keyboard() =>
        Assert.Equal(180, KeyboardInset.PopupLift(new Rect(100, 400, 270, 200), boxBottom: 520, keyboardTop: 420, safeTop: 24));

    /// <summary>On a phone on its side there is no room for the whole popup, and the box with the focus is what must show.</summary>
    [Theory]
    [InlineData(200, 58)]
    [InlineData(250, 83)]
    public void A_popup_without_room_shows_the_box_with_the_focus(double boxBottom, double expected) =>
        Assert.Equal(expected, KeyboardInset.PopupLift(new Rect(100, 60, 270, 220), boxBottom, keyboardTop: 175, safeTop: 2));

    [Fact]
    public void A_popup_that_the_keyboard_does_not_cover_stays() =>
        Assert.Equal(0, KeyboardInset.PopupLift(new Rect(100, 100, 270, 200), boxBottom: 220, keyboardTop: 420, safeTop: 24));

    /// <summary>
    /// The boxes for a number open the number keyboard. Android only: the number pad of an iPhone has no minus sign.
    /// </summary>
    [Theory]
    [InlineData("SignalLab/Views/AlarmEditor.axaml", 2)]
    [InlineData("SignalLab/Views/CaptureSettingsView.axaml", 2)]
    [InlineData("SignalLab/Views/LimitsView.axaml", 2)]
    [InlineData("Sensors/SensorSetupView.axaml", 1)]
    public void The_boxes_for_a_number_open_the_number_keyboard(string view, int count) =>
        Assert.Equal(count, XDocument.Parse(BindingFacts.Source("Daqifi.Avalonia/" + view)).Descendants()
            .Count(e => e.Name.LocalName == "TextBox"
                && (string?)e.Attribute("TextInputOptions.ContentType") == "{OnPlatform Normal, Android=Number}"));

    /// <summary>
    /// The shell must listen to the keyboard while it is on screen, and stop when it leaves, so a
    /// shell that is gone is not kept alive by the input pane.
    /// </summary>
    [Fact]
    public void The_shell_listens_to_the_keyboard_and_stops_when_it_leaves()
    {
        var code = BindingFacts.CodeOnly(BindingFacts.Source(MainView));
        Assert.Contains("StateChanged += OnInputPaneStateChanged", code, StringComparison.Ordinal);
        Assert.Contains("StateChanged -= OnInputPaneStateChanged", code, StringComparison.Ordinal);
        Assert.Contains("KeyboardInset.Overlap(", code, StringComparison.Ordinal);
        Assert.Contains("BringIntoView()", code, StringComparison.Ordinal);
    }

    // #1052: rotating with the keyboard already open need not raise another StateChanged.
    // Watch the slot independent of the child that has the previous keyboard margin.
    [Fact]
    public void Rotation_reads_the_current_keyboard_bounds_after_the_navigation_moves()
    {
        var code = BindingFacts.CodeOnly(BindingFacts.Source(MainView));
        Assert.Contains("ContentSlot.SizeChanged += (_, _) => RefreshKeyboardInset()", code, StringComparison.Ordinal);
        Assert.Contains("ContentSlot.TranslatePoint(", code, StringComparison.Ordinal);
        Assert.Contains("SafeAreaChanged += OnSafeAreaChanged", code, StringComparison.Ordinal);
        Assert.Contains("SafeAreaChanged -= OnSafeAreaChanged", code, StringComparison.Ordinal);
        Assert.Contains("pane.OccludedRect", code, StringComparison.Ordinal);
        Assert.Contains("ContentArea.Margin = default", code, StringComparison.Ordinal);
    }

    /// <summary>
    /// The address box must open the number pad that has the dot, and the port box a digit pad.
    /// The default letter keyboard made the user change pages for every digit.
    /// </summary>
    [Fact]
    public void The_address_and_port_boxes_open_a_number_pad()
    {
        var view = BindingFacts.Source(ShellView);
        Assert.Matches(@"Text=""\{Binding ManualIp\}""\s+TextInputOptions\.ContentType=""Number""", view);
        Assert.Matches(@"Text=""\{Binding ManualPort\}""\s+TextInputOptions\.ContentType=""Digits""", view);
    }

    // #1096. The iOS number pad can send a comma. Only the address box translates
    // a single keystroke, before the text box edits the selection and moves the caret.
    [Theory]
    [InlineData(",", ".")]
    [InlineData(".", ".")]
    [InlineData("7", "7")]
    [InlineData("127,0,0,1", "127,0,0,1")]
    [InlineData("127.0.0.010", "127.0.0.010")]
    [InlineData("::1", "::1")]
    public void Only_a_single_decimal_comma_is_translated(string input, string expected)
    {
        var key = new TextInputEventArgs { Text = input };
        MobileShellView.OnAddressTextInput(null, key);
        Assert.Equal(expected, key.Text);
        Assert.False(key.Handled);
    }

    [Fact]
    public void Only_the_iOS_address_box_intercepts_the_decimal_key_before_insertion()
    {
        var code = BindingFacts.Source(ShellCode);
        Assert.Matches(@"if \(OperatingSystem\.IsIOS\(\)\)\s*\{[^}]*ManualIpBox\.AddHandler\(TextInputEvent, OnAddressTextInput, RoutingStrategies\.Tunnel\);", code);
    }

    // ---- #783: the IP row stays in reach, and the keyboard can be closed ----------------------

    /// <summary>
    /// The number pads have no Done key on iOS, so a tap outside the focused box must close the
    /// keyboard. Handled taps too, because a button handles its own tap.
    /// </summary>
    [Fact]
    public void A_tap_outside_the_focused_box_closes_the_keyboard()
    {
        var code = BindingFacts.CodeOnly(BindingFacts.Source(MainView));
        Assert.Contains(
            "AddHandler(TappedEvent, OnTapped, RoutingStrategies.Bubble, handledEventsToo: true)",
            code, StringComparison.Ordinal);
        Assert.Contains("FindAncestorOfType<TextBox>(includeSelf: true)", code, StringComparison.Ordinal);
        Assert.Contains("focus.Focus(null)", code, StringComparison.Ordinal);
    }

    /// <summary>
    /// Enter (the Go key) in the address or the port box connects and closes the keyboard.
    /// </summary>
    [Fact]
    public void Go_in_the_address_or_the_port_box_connects()
    {
        var boxes = ShellElements().Where(e => e.Name.LocalName == "TextBox"
            && ((string?)e.Attribute("Text") is "{Binding ManualIp}" or "{Binding ManualPort}")).ToList();
        Assert.Equal(2, boxes.Count);
        foreach (var box in boxes)
        {
            Assert.Equal("Go", (string?)box.Attribute("TextInputOptions.ReturnKeyType"));
            Assert.Equal("OnManualEntryKeyDown", (string?)box.Attribute("KeyDown"));
        }

        var code = BindingFacts.CodeOnly(BindingFacts.Source(ShellCode));
        Assert.Contains("ManualConnectCommand.Execute(null)", code, StringComparison.Ordinal);
        Assert.Contains("FocusManager?.Focus(null)", code, StringComparison.Ordinal);
    }

    /// <summary>
    /// The status grows to three lines when a scan or a connect fails. Above the IP row it pushed
    /// Connect under the tab bar, or under the keyboard. It must come after the row.
    /// </summary>
    [Fact]
    public void The_status_comes_after_the_IP_row()
    {
        var elements = ShellElements().ToList();
        var ipBox = elements.FindIndex(e => (string?)e.Attribute("Text") == "{Binding ManualIp}");
        var status = elements.FindIndex(e => (string?)e.Attribute("Classes") == "status");
        Assert.True(ipBox >= 0 && status >= 0, "The IP box or the status line is gone.");
        Assert.True(ipBox < status, "The status line is above the IP row again.");
    }

    /// <summary>
    /// With no device, the empty plot card must have no height floor of its own, so the scan
    /// button, the IP row and the status fit on a phone. A local MinHeight would beat the style.
    /// </summary>
    [Fact]
    public void Without_a_device_the_empty_plot_card_has_no_height_floor()
    {
        var plotArea = Assert.Single(ShellElements(), e => e.Name.LocalName == "Panel"
            && ((string?)e.Attribute("Classes"))?.Split(' ').Contains("plotArea") == true);
        Assert.Null(plotArea.Attribute("MinHeight"));
        Assert.Equal("{Binding !IsConnected}", (string?)plotArea.Attribute("Classes.noDevice"));

        var style = Assert.Single(ShellElements(), e => e.Name.LocalName == "Style"
            && (string?)e.Attribute("Selector") == "Panel.plotArea.noDevice");
        var setter = Assert.Single(style.Elements(), e => (string?)e.Attribute("Property") == "MinHeight");
        Assert.Equal("0", (string?)setter.Attribute("Value"));
    }

    /// <summary>
    /// With no device, the status must keep the height of four lines. The plot card takes the
    /// height that is left, so a status that changed between one and three lines moved the IP row,
    /// and a tap aimed at the box missed it. The capture harness measures the row itself
    /// (<c>ip-row-holds-still</c>); this guards the markup that makes it hold.
    /// </summary>
    [Fact]
    public void Without_a_device_the_status_keeps_a_four_line_height()
    {
        var status = Assert.Single(ShellElements(), e => (string?)e.Attribute("Classes") == "status");
        Assert.Equal("{Binding Status}", (string?)status.Attribute("Text"));
        Assert.Equal("{Binding !IsConnected}", (string?)status.Attribute("Classes.noDevice"));
        Assert.Null(status.Attribute("MinHeight"));
        // Both values are tokens, so that they follow the Android font size (#865).
        Assert.Equal("{DynamicResource LineHeightLabel}", (string?)status.Attribute("LineHeight"));

        var style = Assert.Single(ShellElements(), e => e.Name.LocalName == "Style"
            && (string?)e.Attribute("Selector") == "TextBlock.status.noDevice");
        var setter = Assert.Single(style.Elements(), e => (string?)e.Attribute("Property") == "MinHeight");
        Assert.Equal("{DynamicResource MinHeightStatus}", (string?)setter.Attribute("Value"));

        var tokens = XDocument.Parse(BindingFacts.Source("Daqifi.Avalonia/Daqifi.Desktop/Resources/DesignTokens.axaml"))
            .Descendants().Where(e => e.Name.LocalName == "Double")
            .ToDictionary(e => e.Attributes().Single(a => a.Name.LocalName == "Key").Value,
                          e => double.Parse(e.Value, CultureInfo.InvariantCulture));
        Assert.Equal(4 * tokens["LineHeightLabel"], tokens["MinHeightStatus"]);
    }

    /// <summary>
    /// The address box must not grow with its text. A * column in a left-aligned grid sizes to
    /// its content, so the grid must stretch and the column must have a fixed cap.
    /// </summary>
    [Fact]
    public void The_address_box_does_not_grow_with_its_text()
    {
        var ipBox = Assert.Single(ShellElements(), e => (string?)e.Attribute("Text") == "{Binding ManualIp}");
        var grid = ipBox.Parent!;
        Assert.Equal("Grid", grid.Name.LocalName);
        Assert.Null(grid.Attribute("HorizontalAlignment"));
        var address = grid.Descendants().First(e => e.Name.LocalName == "ColumnDefinition");
        Assert.Equal("*", (string?)address.Attribute("Width"));
        Assert.Equal("380", (string?)address.Attribute("MaxWidth"));
    }

    private static IEnumerable<XElement> ShellElements() =>
        (XDocument.Parse(BindingFacts.Source(ShellView)).Root
         ?? throw new InvalidOperationException($"{ShellView} has no root element.")).Descendants();
}

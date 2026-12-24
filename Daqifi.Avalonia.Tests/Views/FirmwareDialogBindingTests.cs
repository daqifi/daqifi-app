using System.Text.RegularExpressions;
using System.Xml.Linq;
using Daqifi.Avalonia.Tests.Device.Firmware;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Guards what makes <c>FirmwareDialog.axaml</c>'s 14 bindings the XAML compiler's business rather
/// than nobody's (issue #327), and the things compiled bindings still cannot see in this dialog.
///
/// <para>
/// The dialog declared neither <c>x:DataType</c> nor <c>x:CompileBindings</c>, and
/// <c>Daqifi.Avalonia.csproj</c> sets <c>AvaloniaUseCompiledBindingsByDefault</c> to <c>false</c>, so
/// every binding on it resolved by reflection at run time. Measured on <c>origin/main</c> in a
/// <b>single</b> build carrying two defects at once: a bogus CLR property on the progress bar was
/// <c>AVLN2000</c> at line 61 of this file — which proves the file was compiled — while
/// <c>{Binding UploadFirmwareProgressTextZZY}</c>, a member that does not exist, in the same file and
/// the same compilation, produced no diagnostic at all.
/// </para>
///
/// <para>
/// On this branch five deliberately wrong bindings, each applied <b>alone</b> to a fresh edit, are each a single
/// <c>AVLN2000</c>: a negated <c>IsVisible</c>, a <c>Command</c>, and a <c>TwoWay</c>
/// <c>SelectedItem</c> against <c>FirmwareDialogViewModel</c>; and in the <c>ComboBox</c>'s
/// <c>DisplayMemberBinding</c> both a misspelled item member and a correctly spelled
/// <b>view-model</b> member (<c>HasErrorOccured</c>) against <c>Daqifi.Desktop.Models.FirmwareOption</c>
/// — the second showing that scope is inferred from the <c>ItemsSource</c> beside it and does not
/// fall back to the view model. Member names are therefore not asserted here.
/// </para>
/// </summary>
public class FirmwareDialogBindingTests
{
    private const string View = "Daqifi.Avalonia/Daqifi.Desktop/View/FirmwareDialog.axaml";

    private static XElement Root() =>
        XDocument.Parse(BindingFacts.Source(View)).Root
        ?? throw new InvalidOperationException($"{View} has no root element.");

    /// <summary>
    /// Gap 1: nothing else in the build notices either declaration being dropped. Deleting
    /// <c>x:CompileBindings</c> puts all 14 bindings back on reflection while both heads and every
    /// other test stay green. Parsed, not searched: the comment beside the declarations spells out
    /// both literals, so a substring search would pass with the attributes gone from the tag.
    /// </summary>
    [Theory]
    [InlineData("DataType", "vm:FirmwareDialogViewModel")]
    [InlineData("CompileBindings", "True")]
    public void The_dialog_declares_its_data_type(string attribute, string value) =>
        BindingFacts.AssertRootDeclares(View, attribute, value);

    /// <summary>
    /// Gap 2: <c>x:DataType</c> is a claim, and this dialog is handed its view model as an
    /// <c>object</c> by <c>ShowDialogAsync&lt;FirmwareDialog&gt;</c> in <c>ConnectionDialogViewModel</c>.
    /// See <see cref="BindingFacts.AssertDialogIsHandedItsDeclaredViewModel"/>.
    /// </summary>
    [Fact]
    public void The_declared_scope_is_the_view_model_the_dialog_is_actually_handed() =>
        BindingFacts.AssertDialogIsHandedItsDeclaredViewModel(View, typeof(FirmwareDialogViewModel));

    /// <summary>
    /// Gap 3: the <c>ComboBox</c>'s <c>DisplayMemberBinding</c> takes its scope from the element type
    /// of <c>AvailableFirmwares</c>, which the markup never names. Changing what that collection holds
    /// silently re-scopes the binding, and is a build error only if the new type happens not to carry
    /// a <c>Display</c> member — so the element type is pinned here rather than by an
    /// <c>x:DataType</c>, which a binding assigned to a property has no element to carry.
    /// </summary>
    [Fact]
    public void The_dropdown_label_is_scoped_to_the_firmware_option_it_renders()
    {
        var property = typeof(FirmwareDialogViewModel).GetProperty(nameof(FirmwareDialogViewModel.AvailableFirmwares))!;
        var itemType = property.PropertyType.GetInterfaces()
            .Concat([property.PropertyType])
            .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            .Select(i => i.GetGenericArguments()[0])
            .Distinct()
            .Single();
        Assert.Equal(typeof(FirmwareOption), itemType);

        var combo = Root().Descendants().Single(element => element.Name.LocalName == "ComboBox");
        Assert.Equal($"{{Binding {nameof(FirmwareDialogViewModel.AvailableFirmwares)}}}", combo.Attribute("ItemsSource")?.Value);
        Assert.Equal($"{{Binding {nameof(FirmwareOption.Display)}}}", combo.Attribute("DisplayMemberBinding")?.Value);
    }

    /// <summary>
    /// Gap 4: compiled bindings type-check the <i>path</i>, never which property it feeds or whether
    /// it is negated. The dialog is two full-size panels in one <c>Grid</c> cell — before and after
    /// upload — and only <c>IsVisible</c> keeps one of them off the screen. A binding that does not
    /// resolve leaves <c>IsVisible</c> at its default <c>true</c>, so a lost gate does not hide a
    /// panel, it draws it over the other; and swapping the two gates, or dropping a <c>!</c>, compiles
    /// perfectly because the path is the same member either way.
    ///
    /// <para>
    /// Each panel is identified by what it <b>contains</b> — the firmware picker, or the
    /// <c>Upload Complete</c> line — rather than by position or as a set: a set of the two gates is
    /// unchanged by swapping them, which is exactly the mistake worth catching. The count check keeps
    /// an ungated third panel from slipping past.
    /// </para>
    /// </summary>
    [Theory]
    [InlineData("ComboBox", null, false)]
    [InlineData("TextBlock", "Upload Complete", true)]
    public void The_before_and_after_panels_are_gated_by_opposite_sides_of_one_flag(
        string marker, string? text, bool shownWhenComplete)
    {
        var layout = Root().Elements().Single(element => element.Name.LocalName == "Grid");
        var panels = layout.Elements().ToList();

        Assert.True(
            panels.Count == 2 && panels.All(panel => panel.Attribute("IsVisible") is not null),
            $"{View}: the layout root holds {panels.Count} panels, "
            + $"{panels.Count(panel => panel.Attribute("IsVisible") is null)} of them ungated; expected "
            + "exactly the two upload states. They share one Grid cell, so an ungated panel draws over "
            + "the other.");

        var panel = panels.Single(candidate => candidate.Descendants().Any(
            element => element.Name.LocalName == marker
                       && (text is null || element.Attribute("Text")?.Value == text)));

        var expected = shownWhenComplete
            ? $"{{Binding {nameof(FirmwareDialogViewModel.IsUploadComplete)}}}"
            : $"{{Binding !{nameof(FirmwareDialogViewModel.IsUploadComplete)}}}";
        Assert.Equal(expected, panel.Attribute("IsVisible")?.Value);
    }

    /// <summary>
    /// Gap 4, continued, on the upload scrim (issue #241). The scrim covers every control in the
    /// before-upload panel, including the dialog's own Cancel, and its <b>Cancel Upload</b> button is
    /// the only way out of a stalled flash short of killing the app. The button's command's
    /// <c>CanExecute</c> is <c>IsFirmwareUploading</c>, so the scrim that holds it must be gated by
    /// that same flag: gated by anything else, it is either up with the button disabled — no way out —
    /// or it is <c>true</c> by default and covers the idle dialog. The button is found by its
    /// automation id rather than by position.
    /// </summary>
    [Fact]
    public void The_cancel_upload_button_lives_on_the_scrim_raised_by_the_upload_flag()
    {
        var button = Root().Descendants()
            .Single(element => element.Attributes()
                .Any(attribute => attribute.Name.LocalName == "AutomationProperties.AutomationId"
                                  && attribute.Value == "FirmwareCancelUpload"));

        Assert.Equal(
            $"{{Binding {nameof(FirmwareDialogViewModel.CancelUploadFirmwareCommand)}}}",
            button.Attribute("Command")?.Value);
        Assert.Equal(
            $"{{Binding {nameof(FirmwareDialogViewModel.IsFirmwareUploading)}}}",
            button.Parent?.Attribute("IsVisible")?.Value);
    }

    /// <summary>
    /// Issue #1122: the upload overlay used the 80 % <c>Scrim</c>, so the file text box, the Browse
    /// button and the group box borders showed through it, under the progress text. The overlay must
    /// hide the form, so its brush must be fully opaque in every theme dictionary that defines it.
    /// </summary>
    [Fact]
    public void The_upload_overlay_hides_the_form_under_it()
    {
        var overlay = Root().Descendants()
            .Single(element => element.Attribute("IsVisible")?.Value
                               == $"{{Binding {nameof(FirmwareDialogViewModel.IsFirmwareUploading)}}}");

        var background = overlay.Attribute("Background")?.Value ?? "";
        var key = Regex.Match(background, @"^\{StaticResource (\w+)\}$").Groups[1].Value;
        Assert.False(string.IsNullOrEmpty(key), $"{View}: the upload overlay background '{background}' is not a design token.");

        var colors = XDocument.Parse(BindingFacts.Source(Tokens)).Descendants()
            .Where(element => element.Name.LocalName == "SolidColorBrush"
                              && element.Attributes().Any(attribute => attribute.Name.LocalName == "Key" && attribute.Value == key))
            .Select(element => element.Attribute("Color")?.Value ?? "")
            .ToList();

        Assert.NotEmpty(colors);
        Assert.All(colors, color => Assert.True(
            color.Length == 7 || (color.Length == 9 && color.StartsWith("#FF", StringComparison.OrdinalIgnoreCase)),
            $"{Tokens}: '{key}' is {color}, which is not opaque, so the form shows through the upload overlay."));
    }

    private const string Tokens = "Daqifi.Avalonia/Daqifi.Desktop/Resources/DesignTokens.axaml";

    /// <summary>
    /// Gap 4, last: the error line is shown when an error <b>has</b> occurred, and it shows the error's
    /// own text. Negating the gate compiles, and leaves an empty red line on every healthy dialog; and
    /// since issue #672 the text is bound, so binding it to any other string member compiles too. The
    /// line is found by its automation id rather than by its text, which is no longer a literal.
    /// </summary>
    [Fact]
    public void The_error_line_follows_the_error_flag()
    {
        var line = Root().Descendants()
            .Single(element => element.Attributes()
                .Any(attribute => attribute.Name.LocalName == "AutomationProperties.AutomationId"
                                  && attribute.Value == "FirmwareUploadError"));

        Assert.Equal("TextBlock", line.Name.LocalName);
        Assert.Equal($"{{Binding {nameof(FirmwareDialogViewModel.HasErrorOccured)}}}", line.Attribute("IsVisible")?.Value);
        Assert.Equal($"{{Binding {nameof(FirmwareDialogViewModel.ErrorMessage)}}}", line.Attribute("Text")?.Value);
    }

    /// <summary>
    /// The binding mode of the file box is also not the compiler's business. The box was
    /// <c>OneWay</c>, so it took typing but the view model never got the text: UPLOAD flashed the
    /// newest release, or the file from an earlier Browse, and not the file on the screen. An empty
    /// box is the way back from a browsed file to the release in the list, as in the device drawer.
    /// </summary>
    [Theory]
    [InlineData(null, "typed.hex", "typed.hex")]
    [InlineData("browsed.hex", "typed.hex", "typed.hex")]
    [InlineData("browsed.hex", null, "newest.hex")]
    public async Task An_upload_flashes_the_file_that_the_box_shows(string? browsed, string? typed, string flashed)
    {
        var directory = Directory.CreateTempSubdirectory("daqifi-firmware-box-");
        try
        {
            string PathOf(string? name) => name is null ? string.Empty : Path.Combine(directory.FullName, name);
            foreach (var name in new[] { "browsed.hex", "typed.hex", "newest.hex" })
            {
                File.WriteAllText(PathOf(name), ":00000001FF\n");
            }

            var updates = new FakeFirmwareUpdateService { RefuseWifiFlash = true };
            var viewModel = new FirmwareDialogViewModel(
                hidDeviceName: "DAQiFi Bootloader",
                firmwareDownloadService: new FakeFirmwareDownloadService { LatestFirmwarePath = PathOf("newest.hex") },
                firmwareUpdateService: updates,
                appLogger: new RecordingAppLogger())
            {
                SelectedFirmware = new FirmwareOption { DeviceModel = "DAQiFi", Version = "3.9.1" },
                FirmwareFilePath = PathOf(browsed),
            };

            TypeInFileBox(viewModel, PathOf(typed));
            await viewModel.UploadFirmwareCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(flashed, Path.GetFileName(Assert.Single(updates.FlashedPaths)));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// What the box's binding does with typed text: the view model gets it, unless the mode is
    /// <c>OneWay</c>. (No Avalonia control can be made in this project.)
    /// </summary>
    private static void TypeInFileBox(FirmwareDialogViewModel viewModel, string text)
    {
        var binding = Root().Descendants()
            .Where(element => element.Name.LocalName == "TextBox")
            .Select(element => element.Attribute("Text")?.Value ?? "")
            .Single(value => value.StartsWith($"{{Binding {nameof(FirmwareDialogViewModel.FirmwareFilePath)}", StringComparison.Ordinal));

        if (!binding.Contains("Mode=OneWay", StringComparison.Ordinal))
        {
            viewModel.FirmwareFilePath = text;
        }
    }

    /// <summary>
    /// Gap 5: the three escape hatches — <c>x:CompileBindings</c> set to anything but <c>True</c> on a
    /// subtree, <c>{ReflectionBinding}</c>, and the <c>&lt;ReflectionBinding/&gt;</c> object element —
    /// any of which puts markup back on reflection with the root declaration in place and the build
    /// green. None exist in this file today.
    /// </summary>
    [Fact]
    public void The_view_opens_no_escape_hatch() => BindingFacts.AssertNoEscapeHatch(View);
}

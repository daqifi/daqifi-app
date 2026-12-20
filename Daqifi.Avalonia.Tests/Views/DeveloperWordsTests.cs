using System.Globalization;
using System.Xml.Linq;
using Avalonia.Data.Converters;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Converters;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #1226: some screens showed developer words — the Core enum names of the SD log formats
/// ("Protobuf", "Json", "Csv"), "SCPI" and "firmware DIO indices" in the digital pin note, and
/// "(msgs)" in Log Summary.
/// </summary>
public class DeveloperWordsTests
{
    private const string Devices = "Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/DevicesPanePrototype.axaml";
    private const string LiveGraph = "Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/LiveGraphPane.axaml";

    private static readonly string[] TextAttributes = ["Text", "Content", "ToolTip.Tip", "Watermark", "PlaceholderText"];

    /// <summary>
    /// No literal a view puts on screen uses a developer word. A markup extension
    /// ("{Binding …}") is not a literal; enum items written as element text
    /// ("&lt;sdCard:SdCardLogFormat&gt;Json&lt;/…&gt;") are values, not text, so they are not read
    /// here — the picker test below covers what they show.
    /// </summary>
    [Fact]
    public void No_view_text_uses_a_developer_word()
    {
        var root = BindingFacts.RepoRoot();
        var found = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "Daqifi.Avalonia"), "*.axaml", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            if (relative.Contains("/obj/", StringComparison.Ordinal) || relative.Contains("/bin/", StringComparison.Ordinal))
            {
                continue;
            }

            found.AddRange(XDocument.Load(file).Root!.DescendantsAndSelf()
                .SelectMany(element => TextAttributes.Select(name => (string?)element.Attribute(name)))
                .Where(text => !string.IsNullOrEmpty(text) && !text.StartsWith('{') && IsDeveloperWord(text))
                .Select(text => $"{relative}: {text}"));
        }

        Assert.Empty(found);
    }

    private static bool IsDeveloperWord(string text) =>
        text.Contains("SCPI", StringComparison.OrdinalIgnoreCase)
        || text.Contains("Protobuf", StringComparison.OrdinalIgnoreCase)
        || text.Contains("DIO indices", StringComparison.OrdinalIgnoreCase)
        || text.Contains("(msgs)", StringComparison.Ordinal)
        // "JSON" and "CSV" are the right spellings; only the enum casing is wrong.
        || text.Contains("Json", StringComparison.Ordinal)
        || text.Contains("Csv", StringComparison.Ordinal);

    [Fact]
    public void The_data_format_picker_shows_user_names_for_its_formats()
    {
        var root = XDocument.Parse(BindingFacts.Source(Devices)).Root!;
        var picker = Assert.Single(root.Descendants(),
            e => (string?)e.Attribute("AutomationProperties.AutomationId") == "SdCardFormatSelector");

        var template = Assert.Single(picker.Elements(), e => e.Name.LocalName == "ComboBox.ItemTemplate");
        var text = Assert.Single(template.Descendants(), e => e.Name.LocalName == "TextBlock");
        Assert.Equal("{Binding Converter={x:Static conv:SdCardLogFormatConverters.ChoiceLabel}}",
            (string?)text.Attribute("Text"));

        var items = picker.Elements()
            .Where(e => e.Name.LocalName == "SdCardLogFormat")
            .Select(e => Enum.Parse<SdCardLogFormat>(e.Value))
            .Select(format => Convert(SdCardLogFormatConverters.ChoiceLabel, format))
            .ToList();
        Assert.Equal(["Binary (smallest files)", "JSON", "CSV"], items);
    }

    [Fact]
    public void The_recording_readout_names_the_format_the_way_the_file_list_does()
    {
        BindingFacts.AssertBinds(LiveGraph,
            "{Binding SelectedSdCardLogFormat, Converter={x:Static conv:SdCardLogFormatConverters.DisplayName}}");
        Assert.Equal("Binary", Convert(SdCardLogFormatConverters.DisplayName, SdCardLogFormat.Protobuf));
    }

    private static object? Convert(IValueConverter converter, SdCardLogFormat format) =>
        converter.Convert(format, typeof(string), null, CultureInfo.InvariantCulture);
}

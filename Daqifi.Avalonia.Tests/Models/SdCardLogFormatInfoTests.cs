using Avalonia.Platform.Storage;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Models;
using Xunit;

namespace Daqifi.Avalonia.Tests.Models;

/// <summary>
/// Pins that the SD log format labels and the import picker's filters both come from Core's
/// <see cref="SdCardLogFile"/> rather than a list copied into this repo.
/// </summary>
/// <remarks>
/// These assertions are deliberately written against <c>SupportedExtensions</c> instead of a
/// literal <c>{ ".bin", ".json", ".csv" }</c>. A test that hardcodes the list would re-introduce
/// exactly the duplication the type exists to remove — it would keep passing after Core adds a
/// format the app then fails to offer, which is the bug (#222). Written this way, a Core release
/// that changes the set is caught here.
/// <para>
/// <see cref="FilePickerFileType"/> is a plain data type from <c>Avalonia.Platform.Storage</c>;
/// constructing one starts no application lifetime and needs no windowing platform, so this stays
/// within the project's library-code-only rule.
/// </para>
/// </remarks>
public class SdCardLogFormatInfoTests
{
    [Fact]
    public void EveryExtensionCoreSupports_HasANonUnknownLabel()
    {
        Assert.NotEmpty(SdCardLogFile.SupportedExtensions);

        foreach (var extension in SdCardLogFile.SupportedExtensions)
        {
            var display = SdCardLogFormatInfo.DisplayNameFor($"log_20260623_143217{extension}");

            Assert.NotEqual(SdCardLogFormatInfo.UNKNOWN_FORMAT_DISPLAY, display);
            Assert.False(string.IsNullOrWhiteSpace(display));
        }
    }

    [Theory]
    [InlineData("log.bin", "Binary")]
    [InlineData("log.json", "JSON")]
    [InlineData("log.csv", "CSV")]
    public void KnownFormats_GetTheirUserFacingLabel(string fileName, string expected)
    {
        Assert.Equal(expected, SdCardLogFormatInfo.DisplayNameFor(fileName));
    }

    /// <summary>
    /// Issue #1226: the DATA FORMAT picker and the recording readout showed the Core enum names
    /// ("Protobuf", "Json", "Csv"). Every value Core defines now has a user name, and the picker
    /// and the SD file list call a format by the same name.
    /// </summary>
    [Theory]
    [InlineData(SdCardLogFormat.Protobuf, "Binary", "Binary (smallest files)")]
    [InlineData(SdCardLogFormat.Json, "JSON", "JSON")]
    [InlineData(SdCardLogFormat.Csv, "CSV", "CSV")]
    public void EachFormat_HasAUserNameAndAPickerLabel(SdCardLogFormat format, string name, string choice)
    {
        Assert.Equal(name, SdCardLogFormatInfo.DisplayNameFor(format));
        Assert.Equal(choice, SdCardLogFormatInfo.ChoiceLabelFor(format));
    }

    [Fact]
    public void NoFormatCoreDefines_IsShownByItsEnumName()
    {
        foreach (var format in Enum.GetValues<SdCardLogFormat>())
        {
            Assert.NotEqual(format.ToString(), SdCardLogFormatInfo.DisplayNameFor(format));
            Assert.StartsWith(SdCardLogFormatInfo.DisplayNameFor(format),
                SdCardLogFormatInfo.ChoiceLabelFor(format), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ExtensionMatching_IsCaseInsensitive()
    {
        Assert.Equal(
            SdCardLogFormatInfo.DisplayNameFor("log.bin"),
            SdCardLogFormatInfo.DisplayNameFor("LOG.BIN"));
    }

    [Theory]
    [InlineData("readme.txt")]   // an extension Core does not parse
    [InlineData("LOG")]          // no extension at all
    [InlineData("")]
    [InlineData("   ")]
    public void UnrecognizedNames_ReadAsUnknown(string fileName)
    {
        Assert.Equal(SdCardLogFormatInfo.UNKNOWN_FORMAT_DISPLAY,
            SdCardLogFormatInfo.DisplayNameFor(fileName));
    }

    [Fact]
    public void PickerFilters_CoverEveryExtensionCoreSupports()
    {
        var types = SdCardLogFormatInfo.BuildFilePickerFileTypes();
        var everyPattern = types.SelectMany(t => t.Patterns ?? Array.Empty<string>()).ToList();

        foreach (var extension in SdCardLogFile.SupportedExtensions)
        {
            Assert.Contains($"*{extension}", everyPattern);
        }
    }

    [Fact]
    public void PickerFilters_LeadWithACombinedEntryThenOnePerFormatThenAllFiles()
    {
        var types = SdCardLogFormatInfo.BuildFilePickerFileTypes();
        var formatCount = SdCardLogFile.SupportedExtensions.Count;

        // combined + one per format + "All Files"
        Assert.Equal(formatCount + 2, types.Count);

        // The combined entry offers every extension at once, so a user who does not care about
        // the format still sees all of their logs.
        Assert.Equal(SdCardLogFile.SupportedExtensions.Select(e => $"*{e}"), types[0].Patterns!.Take(formatCount));

        // Each per-format entry is a single extension, labeled with the same name the session
        // list shows, so the two cannot disagree about what a ".bin" is called.
        foreach (var (type, extension) in types
                     .Skip(1).Take(formatCount)
                     .Zip(SdCardLogFile.SupportedExtensions))
        {
            // First, not only: Linux gets a second pattern for the other spellings (#1312).
            Assert.Equal($"*{extension}", type.Patterns![0]);
            Assert.StartsWith(SdCardLogFormatInfo.DisplayNameFor($"*{extension}"), type.Name);
        }

        Assert.Same(FilePickerFileTypes.All, types[^1]);
    }

    [Fact]
    public void SdCardFile_LabelsItselfThroughTheSameAuthority()
    {
        var file = new SdCardFile { FileName = "log_20260623_143217.json" };

        Assert.Equal(SdCardLogFormatInfo.DisplayNameFor(file.FileName), file.FormatDisplay);
        Assert.Equal("JSON", file.FormatDisplay);
    }
}

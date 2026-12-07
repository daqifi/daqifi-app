using System.Xml.Linq;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.UpdateVersion;
using Xunit;

namespace Daqifi.Avalonia.Tests.UpdateVersion;

/// <summary>
/// Which releases the updater reads (#349): the rule in <see cref="UpdateChannel"/> that the
/// desktop head's update source asks before each check, and the saved "Receive beta updates" choice
/// in <see cref="DaqifiSettings"/>.
/// </summary>
public sealed class UpdateChannelTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "update-channel-" + Guid.NewGuid().ToString("N"));

    private string SettingsPath => Path.Combine(_directory, "DAQifiConfiguration.xml");

    public UpdateChannelTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    [Theory]
    [InlineData("3.4.0-beta.1", true)]
    [InlineData("3.4.0-rc.1", true)]
    [InlineData("3.4.0", false)]
    [InlineData(null, false)]
    public void IsPrerelease_IsTrueForAVersionWithAPrereleaseSuffix(string? version, bool expected) =>
        Assert.Equal(expected, UpdateChannel.IsPrerelease(version));

    /// <summary>
    /// The source selection. With no choice saved, the installed version decides, as #503 shipped.
    /// A saved choice wins over the installed version in both directions.
    /// </summary>
    [Theory]
    [InlineData(null, "3.4.0-beta.2", true)]
    [InlineData(null, "3.4.0", false)]
    [InlineData(null, null, false)]
    [InlineData(false, "3.4.0-beta.2", false)]
    [InlineData(true, "3.4.0", true)]
    [InlineData(true, "3.4.0-beta.2", true)]
    [InlineData(false, "3.4.0", false)]
    public void ReceivesBetas_IsTheSavedChoice_ElseWhetherThisCopyIsABeta(bool? saved, string? installed, bool expected) =>
        Assert.Equal(expected, UpdateChannel.ReceivesBetas(saved, installed));

    [Fact]
    public void NoChoice_IsNotWritten_SoTheInstalledVersionKeepsDeciding()
    {
        var settings = new DaqifiSettings(SettingsPath);

        Assert.Null(settings.ReceiveBetaUpdates);
        Assert.Null(XElement.Load(SettingsPath).Element("ReceiveBetaUpdates"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AChoice_IsSaved_AndReadBackByTheNextStart(bool chosen)
    {
        new DaqifiSettings(SettingsPath).ReceiveBetaUpdates = chosen;

        Assert.Equal(chosen, new DaqifiSettings(SettingsPath).ReceiveBetaUpdates);
    }

    /// <summary>Another save, such as a delimiter change, keeps the choice in the file.</summary>
    [Fact]
    public void AnotherSave_KeepsTheChoice()
    {
        var settings = new DaqifiSettings(SettingsPath) { ReceiveBetaUpdates = false };

        settings.CsvDelimiter = ";";

        var reloaded = new DaqifiSettings(SettingsPath);
        Assert.False(reloaded.ReceiveBetaUpdates);
        Assert.Equal(";", reloaded.CsvDelimiter);
    }

    /// <summary>A hand-edited value that is not true or false is no choice, and the file stays readable.</summary>
    [Fact]
    public void AnUnreadableValue_IsNoChoice()
    {
        File.WriteAllText(SettingsPath,
            "<DAQifiSettings><CsvDelimiter>;</CsvDelimiter><ReceiveBetaUpdates>maybe</ReceiveBetaUpdates></DAQifiSettings>");

        var settings = new DaqifiSettings(SettingsPath);

        Assert.Null(settings.ReceiveBetaUpdates);
        Assert.Equal(";", settings.CsvDelimiter);
    }
}

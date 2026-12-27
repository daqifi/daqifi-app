using System.Globalization;
using System.Text.RegularExpressions;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Xunit;

namespace Daqifi.Avalonia.Tests.Helpers;

/// <summary>
/// The date in a file name that the app makes is the Gregorian one, whatever calendar the system has.
/// With the Thai calendar the year was 543 too high, and with the Persian one 621 too low.
/// </summary>
public sealed class FileNameCalendarTests : IDisposable
{
    private readonly CultureInfo _culture = CultureInfo.CurrentCulture;
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "calendar-" + Guid.NewGuid().ToString("N"));

    public FileNameCalendarTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        CultureInfo.CurrentCulture = _culture;
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    [Theory]
    [InlineData("th-TH")]
    [InlineData("fa-IR")]
    public void A_damaged_settings_file_gets_the_Gregorian_date(string culture)
    {
        var path = Path.Combine(_directory, "DAQifiConfiguration.xml");
        File.WriteAllText(path, "<DAQifiSettings><CsvDelimiter>;");
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);

        _ = new DaqifiSettings(path);

        AssertDateOfToday(Assert.Single(Directory.GetFiles(_directory, "*.corrupt-*")));
    }

    [Theory]
    [InlineData("th-TH")]
    [InlineData("fa-IR")]
    public void A_damaged_profiles_file_gets_the_Gregorian_date(string culture)
    {
        var path = Path.Combine(_directory, "DAQifiProfilesConfiguration.xml");
        File.WriteAllText(path, "<Profiles><Profile>");
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);

        Assert.False(new ProfileXmlStore(path).TryLoad(out _));

        AssertDateOfToday(Assert.Single(Directory.GetFiles(_directory, "*.corrupt-*")));
    }

    [Theory]
    [InlineData("th-TH")]
    [InlineData("fa-IR")]
    public void A_shared_log_gets_the_Gregorian_date(string culture)
    {
        var logs = Path.Combine(_directory, "Logs");
        Directory.CreateDirectory(logs);
        File.WriteAllText(Path.Combine(logs, "DAQifiAppLog.log"), "a line\n");
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);

        var path = AppLogShare.WriteShareFile(logs, Path.Combine(_directory, "share"), new DateTime(2026, 12, 23, 9, 5, 7));

        Assert.Equal("DAQiFi-app-log-20261223-090507.zip", Path.GetFileName(path));
    }

    /// <summary>One day of slack, for a run at midnight.</summary>
    private static void AssertDateOfToday(string path)
    {
        var date = DateTime.ParseExact(Regex.Match(path, @"\.corrupt-(\d{8})-\d{9}$").Groups[1].Value,
            "yyyyMMdd", CultureInfo.InvariantCulture);
        Assert.InRange(date, DateTime.UtcNow.Date.AddDays(-1), DateTime.UtcNow.Date.AddDays(1));
    }
}

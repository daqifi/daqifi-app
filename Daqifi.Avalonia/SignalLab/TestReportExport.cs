using System.Globalization;
using Avalonia.Platform;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Exporter;
using SkiaSharp;

namespace Daqifi.SignalLab;

/// <summary>Writes the report of a test to a PDF file.</summary>
internal static class TestReportExport
{
    /// <param name="saved">Gets the path of the report when it is written.</param>
    /// <returns>What to tell the user, or null when the file is written or the user went back.</returns>
    public static async Task<string?> RunAsync(string test, IRecording recording, RecordedTest result, long origin, bool withSerial, Action<string> saved)
    {
        try
        {
            return await LabExport.RunAsync("Save report as PDF", FileNameOf(test, result.Facts), LabFileKind.Pdf, () =>
            {
                using var fonts = OpenFonts();
                return TestReport.Create(recording, result, origin, DateTime.Now, fonts, RegionInfo.CurrentRegion.IsMetric, withSerial);
            }, saved);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (RecordingGoneException)
        {
            return "This recording is not in the app any more.";
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error(ex, "The signal lab could not write a test report");
            return "The report could not be written. Try again.";
        }
    }

    internal static string FileNameOf(string test, RecordingFacts? facts) => SuggestedFileNames.WithSingleExtension(
        ExportFileNamer.SafeName(facts is null ? test : $"{test} - {facts.Name}", 0), LabFileKind.Pdf.Extension);

    /// <summary>The font of the app, so that a report looks the same from each platform.</summary>
    private static ReportFonts OpenFonts()
    {
        return new ReportFonts(Open("Regular"), Open("SemiBold"));

        static SKTypeface Open(string weight)
        {
            using var stream = AssetLoader.Open(new Uri($"avares://Avalonia.Fonts.Inter/Assets/Inter-{weight}.ttf"));
            return SKTypeface.FromStream(stream);
        }
    }
}

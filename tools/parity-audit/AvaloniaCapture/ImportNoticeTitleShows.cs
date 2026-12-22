using System.Globalization;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.ViewModels;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: the title of the import notice shows whole in a small window (#1346) ----
    //
    // "Import Stopped" is the one text that says the batch did not finish. At 221x220 with 1.3x text
    // only "Import" showed (review of PR #1348). This check poses each title of an import in the full
    // phone shell. The title must show all of its text, and a line may end only between two words. It
    // runs after CheckDeviceLogsFolderShows, which leaves DEVICE LOGS open. It saves no screen.
    private static void CheckImportNoticeTitleShows(MobileMainView mobile, Window host)
    {
        const string name = "import-notice-title-shows";
        var view = (mobile.FindControl<ContentControl>("SecondaryHost")?.Content as StorageMobileView)
            ?.FindControl<ContentControl>("DeviceLogsHost")?.Content as DeviceLogsMobileView;
        if (view?.DataContext is not DeviceLogsViewModel logs)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no DEVICE LOGS view or no DeviceLogsViewModel");
            return;
        }

        try
        {
            logs.ImportOutcomeMessage = "Imported 5 of 87 files.";
            foreach (var scale in new[] { FontScale.Min, FontScale.Max })
            {
                FontScale.ApplyToApplication(scale);
                foreach (var (width, height) in new[] { (384, 800), (820, 360), (240, 220), (221, 220), (220, 220) })
                {
                    Resize(host, width, height);
                    var problems = new List<string>();
                    foreach (var title in new[]
                             {
                                 "Import Stopped", "Import Cancelled", "Import Complete", "Partial Import",
                                 "Incomplete Recordings", "Import Failed",
                             })
                    {
                        logs.ImportOutcomeTitle = title;
                        Pump();
                        var heading = view.GetVisualDescendants().OfType<TextBlock>()
                            .SingleOrDefault(t => t.Classes.Contains("outcomeHeading") && t.IsEffectivelyVisible);
                        if (heading is null) { problems.Add($"no '{title}'"); continue; }
                        var lines = heading.TextLayout.TextLines;
                        var whole = heading.TextLayout.Height <= heading.Bounds.Height + 1
                                    && lines.All(l => !l.HasCollapsed && l.Width <= heading.Bounds.Width + 1
                                                      && (l.FirstTextSourceIndex == 0 || title[l.FirstTextSourceIndex - 1] == ' '));
                        if (!whole) { problems.Add($"'{title}' is cut, or a word is split, in {heading.Bounds.Width:0} px"); }
                    }

                    if (problems.Count > 0) { _failed = true; }
                    var label = $"{width}x{height} font {scale.ToString("0.0", CultureInfo.InvariantCulture)}";
                    Console.WriteLine(problems.Count == 0
                        ? $"[OK]   {name} {label}"
                        : $"[FAIL] {name} {label}: {string.Join("; ", problems)}");
                }
            }
        }
        finally
        {
            logs.ClearImportOutcomeCommand.Execute(null);
            FontScale.ApplyToApplication(1.0);
            Resize(host, 384, 800);
            Pump();
        }
    }
}

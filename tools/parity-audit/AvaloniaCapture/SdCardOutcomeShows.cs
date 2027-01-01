using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: the result of an SD card action shows, at any place of a long list (#1286, #1347) ----
    //
    // The result was at the top of the scrolled page. A user at the end of 88 logs saw no result, and
    // the box pushed the rows down, so a log that was not deleted seemed to be gone.
    //
    // This check shows 88 logs at the end, in the middle and at the start of the list. It runs a delete
    // that fails with a listing that fails and a good delete, each with the real view model and a device
    // that needs some time. It poses a good export, an import of all logs that stopped, and an import that
    // the user cancelled. After each one the heading of the result must be whole in the pane, with its
    // colour: only a good result is green. The row of the action must show its buttons, and no row may move, also when the user
    // closes the result. Then a refresh fails, and its panel must show. It looks at a full phone, a
    // split screen and the smallest pop-up windows, with text 1.0x and 1.3x. A window that is wider than
    // high has the tabs at the left, so its pane is only 132 px wide. The words of the heading must be
    // whole, also after a scroll of the result before it and after a new size of the window. It saves no screen.
    //
    // Only the rows near the screen may exist: with all rows, a card with 500 logs stopped the page for seconds.
    private const int MostRows = 30;

    private static void CheckSdCardOutcomeShows(MobileMainView mobile, Window host)
    {
        const string name = "sd-card-outcome-shows";
        var view = mobile.GetVisualDescendants().OfType<DeviceLogsMobileView>().FirstOrDefault();
        if (view?.DataContext is not DeviceLogsViewModel logs)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: the DAQiFi SD CARD page does not show");
            return;
        }

        var device = new ScriptedCardDevice();
        logs.ConnectedDevices.Add(device);
        logs.SelectedDevice = device;
        device.SetConnected(true);
        try
        {
            foreach (var scale in new[] { 1.0, FontScale.Max })
            {
                FontScale.ApplyToApplication(scale);
                foreach (var (width, height) in new[] { (384, 800), (820, 360), (384, 250), (220, 220), (221, 220), (240, 220) })
                {
                    Resize(host, width, height);
                    var problems = SdCardOutcomeProblems(view, logs, device).ToList();
                    if (problems.Count > 0) { _failed = true; }
                    var at = string.Create(CultureInfo.InvariantCulture, $"{name} {width}x{height} font {scale:0.0}");
                    Console.WriteLine(problems.Count == 0
                        ? $"[OK]   {at}: each result shows, and the rows keep their place"
                        : $"[FAIL] {at}: {string.Join("; ", problems)}");
                }
            }
        }
        finally
        {
            FontScale.ApplyToApplication(1.0);
            logs.ClearImportOutcomeCommand.Execute(null);
            device.SetConnected(false);
            logs.SelectedDevice = null!;
            logs.ConnectedDevices.Remove(device);
            Resize(host, 384, 800);
            Pump();
        }
    }

    private static IEnumerable<string> SdCardOutcomeProblems(
        DeviceLogsMobileView view, DeviceLogsViewModel logs, ScriptedCardDevice device)
    {
        var page = view.FindControl<ScrollViewer>("Page")!;
        var rows = view.FindControl<ItemsControl>("FileRows")!;
        var outcome = view.FindControl<Border>("Outcome")!;
        var cardError = view.FindControl<Border>("CardErrorPanel")!;

        double Top(Control control) => control.TranslatePoint(default, view)?.Y ?? double.NaN;
        Control? Row(string file) => rows.GetRealizedContainers().FirstOrDefault(r => (r.DataContext as SdCardFile)?.FileName == file);
        bool Whole(Control part) => Top(part) >= -0.5 && Top(part) + part.Bounds.Height <= view.Bounds.Height + 0.5;
        // The buttons are the lowest part of a row. The pane can be lower than one row.
        bool ButtonsShow(string file) => Row(file) is { } row
            && Top(row) + row.Bounds.Height is var bottom
            && bottom > Top(page) && bottom <= Top(page) + page.Bounds.Height + 0.5;
        static Color? Colour(object? brush) => (brush as ISolidColorBrush)?.Color;
        string? HeadingProblem(string text, string colour)
        {
            var box = view.FindControl<ScrollViewer>("OutcomeScroll")!;
            bool InBox(Control part) => Top(part) >= Top(box) - 0.5 && Top(part) + part.Bounds.Height <= Top(box) + box.Bounds.Height + 0.5;
            var message = box.GetVisualDescendants().OfType<TextBlock>().First(t => AutomationProperties.GetAutomationId(t) == "ImportOutcomeText");
            var heading = outcome.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("outcomeHeading"));
            return !outcome.IsEffectivelyVisible ? "no result shows"
                : heading.Text != text ? $"the result says '{heading.Text}', not '{text}'"
                : AutomationProperties.GetName(heading) != text ? $"a screen reader says '{AutomationProperties.GetName(heading)}', not '{text}'"
                : Colour(view.FindResource(colour)) is not { } expected || Colour(heading.Foreground) != expected || Colour(outcome.BorderBrush) != expected
                    ? $"'{text}' does not have the colour {colour}"
                : !Whole(outcome) || !InBox(heading) ? $"'{text}' is not whole in the pane"
                // What is drawn: each line has room, and no line ends inside a word.
                : heading.TextLayout.TextLines.Any(l => l.Width > heading.Bounds.Width + 0.5)
                  || string.Join(" ", heading.TextLayout.TextLines.Select(l =>
                      string.Concat(l.TextRuns.Select(r => r.Text.ToString())).Trim())) != text
                    ? $"the words of '{text}' are cut"
                // The user reads the file name and the reason with no scroll. A lower pane has less room.
                : view.Bounds.Height > 500 && !InBox(message) ? $"the text of '{text}' is not whole"
                : view.Bounds.Height > 100 && Top(message) + message.TextLayout.TextLines[0].Height > Top(box) + box.Bounds.Height + 0.5
                    ? $"no line of text shows below '{text}'"
                : null;
        }

        void Wait()
        {
            for (var i = 0; i < 400 && (logs.IsBusy || i < 2); i++) { Thread.Sleep(5); Pump(); }
            Pump();
        }

        void Press(string file, string buttonId)
        {
            // The view takes note of the row from the click, and the command runs as from the button.
            var button = Row(file)!.GetVisualDescendants().OfType<Button>().First(b => AutomationProperties.GetAutomationId(b) == buttonId || b.Content as string == buttonId);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        // An operation that ends with this result. An import of all logs has no row.
        void Pose(string file, string? buttonId, string title, string message)
        {
            if (buttonId is not null) { Press(file, buttonId); }
            logs.IsBusy = true;
            Pump();
            logs.IsBusy = false;
            logs.ImportOutcomeTitle = title;
            logs.ImportOutcomeIsWarning = title is "Import Stopped" or "Import Cancelled";
            logs.ImportOutcomeMessage = message;
            Pump();
        }

        void List()
        {
            logs.ClearImportOutcomeCommand.Execute(null);
            device.Reset(88);
            logs.RefreshFilesCommand.Execute(null);
            Wait();
        }

        void Delete(string file)
        {
            Press(file, "DeleteSdCardFileButton");
            logs.DeleteFileCommand.Execute(logs.DeviceFiles.First(f => f.FileName == file));
            Pump();
            logs.ConfirmOverlay.AffirmativeCommand.Execute(null);
            Pump();
            Wait();
        }

        // The top of a row on the page, also of one that does not exist because it is far from the screen. All
        // rows here have the same height.
        double RowTop(string file) => 20 + rows.Bounds.Top
            + logs.DeviceFiles.ToList().FindIndex(f => f.FileName == file) * RowHeight();
        double RowHeight() => rows.GetRealizedContainers().First().Bounds.Height;

        // The height of the rows that do not exist is an estimate, so the end can move when they are built.
        void ToTheEnd()
        {
            for (var i = 0; i < 5; i++) { page.ScrollToEnd(); Pump(); }
        }

        // Where the user is. The page has a margin of 20 px at the top.
        var places = new (string Where, string File, Action Go)[]
        {
            ("the end", "log88.bin", ToTheEnd),
            ("the middle", "log40.bin", () => page.Offset = new Vector(0, RowTop("log40.bin") + RowHeight() - page.Viewport.Height)),
            ("a row at the top edge", "log40.bin", () => page.Offset = new Vector(0, RowTop("log40.bin"))),
            ("the start", "log01.bin", () => page.Offset = default),
        };
        // In the smallest window the result takes all of the pane until the user closes it.
        var roomForRows = view.Bounds.Height >= 200;

        foreach (var (where, file, go) in places)
        {
            foreach (var action in new[] { "a failed delete", "a good delete", "a good export", "a stopped import", "a cancelled import" })
            {
                var at = $"{action} at {where}";
                List();
                go();
                Pump();
                if (Row(file) is null) { yield return $"{at}: no row {file}"; yield break; }
                var exist = rows.GetRealizedContainers().Count();
                if (exist > MostRows) { yield return $"{at}: {exist} rows exist for 88 logs"; yield break; }
                var before = Top(Row(file)!);
                // At the start of the list, a low pane can show no row: then there is no place to keep.
                var inView = ButtonsShow(file);
                var watched = file;
                var held = before;
                var (heading, colour) = action switch
                {
                    "a failed delete" => ("Delete Failed", "StatusRed"),
                    "a good delete" => ("Log Deleted", "StatusGreen"),
                    "a good export" => ("Export Complete", "StatusGreen"),
                    "a stopped import" => ("Import Stopped", "StatusAmber"),
                    _ => ("Import Cancelled", "StatusAmber"),
                };
                if (action == "a good export")
                {
                    Pose(file, "ExportSdCardFileButton", heading, $"Exported {file} to {file}.csv — 26,208 samples from 16 channels.");
                }
                else if (action == "a stopped import")
                {
                    Pose(file, null, heading, "Imported 12 of 88 logs. The device disconnected.\n\nThe other logs are still on the SD card.");
                }
                else if (action == "a cancelled import")
                {
                    Pose(file, "Import", heading,
                        "Imported 12 of 88 files.\n\nImport stopped: you cancelled it. The imported files are kept. You can import the remaining files one at a time from the file list.");
                }
                else if (action == "a good delete")
                {
                    // The row above takes the place of the last one, and the next row that of any other.
                    watched = file == "log88.bin" ? "log87.bin" : $"log{int.Parse(file[3..5], CultureInfo.InvariantCulture) + 1:00}.bin";
                    // When the first row on the screen goes, the page holds the next one where it is.
                    if (where == "a row at the top edge" && Row(watched) is { } next) { held = Top(next); }
                    Delete(file);
                }
                else
                {
                    device.DeleteFailure = new IOException("Execution error");
                    device.ListFailure = new IOException("Execution error");
                    Delete(file);
                }

                Pump();
                if (HeadingProblem(heading, colour) is { } problem) { yield return $"{at}: {problem}"; }
                if (roomForRows)
                {
                    if (watched == file && !ButtonsShow(watched)) { yield return $"{at}: the buttons of {watched} do not show"; }
                    // A row moves only when the result would cover it: then its start, or its end if it
                    // is higher than the page, is at the edge of the page.
                    var moved = Top(Row(watched)!) - before;
                    var uncovered = watched == file && Top(Row(watched)!) <= Top(page) + 1;
                    if (inView && !uncovered && Math.Abs(moved) > 1 && Math.Abs(Top(Row(watched)!) - held) > 1) { yield return $"{at}: {watched} moved {moved:0} px"; }
                }

                var open = Top(Row(watched)!);
                logs.ClearImportOutcomeCommand.Execute(null);
                Pump();
                if (outcome.IsVisible) { yield return $"{at}: the result does not close"; }
                var closed = Top(Row(watched)!) - open;
                if (roomForRows && Math.Abs(closed) > 1) { yield return $"{at}: {watched} moved {closed:0} px when the result closed"; }
            }
        }

        // The user scrolls one result to its end. The next one must start at its heading.
        List();
        foreach (var file in new[] { "log88.bin", "log87.bin" })
        {
            ToTheEnd();
            // In the smallest windows only one row exists.
            page.Offset = new Vector(0, RowTop(file) + RowHeight() - page.Viewport.Height);
            Pump();
            (device.DeleteFailure, device.ListFailure) = (new IOException("Execution error"), new IOException("Execution error"));
            Delete(file);
            if (HeadingProblem("Delete Failed", "StatusRed") is { } problem) { yield return $"a failed delete of {file}, after a scroll: {problem}"; }
            view.FindControl<ScrollViewer>("OutcomeScroll")!.ScrollToEnd();
            Pump();
            logs.ClearImportOutcomeCommand.Execute(null);
            Pump();
        }

        // The window changes its size while a result is open.
        List();
        Pose("log88.bin", null, "Import Stopped", "Imported 12 of 88 logs. The device disconnected.\n\nThe other logs are still on the SD card.");
        var window = (Window)TopLevel.GetTopLevel(view)!;
        var size = window.ClientSize;
        foreach (var (width, height) in new[] { (384.0, 800.0), (221, 220), (820, 360), (240, 220), (size.Width, size.Height) })
        {
            Resize(window, (int)width, (int)height);
            if (HeadingProblem("Import Stopped", "StatusAmber") is { } problem) { yield return $"an open result, resized to {width}x{height}: {problem}"; }
        }

        List();
        ToTheEnd();
        device.ListFailure = new IOException("Execution error");
        logs.RefreshFilesCommand.Execute(null);
        Pump();
        Wait();
        if (!cardError.IsEffectivelyVisible || Top(cardError) < Top(page) - 1 || Top(cardError) + 20 > view.Bounds.Height)
        {
            yield return "a failed refresh: 'SD card error' does not show";
        }

        // Copy diagnostics, on the panel of the card error. The clipboard is not used here.
        foreach (var (title, message, colour) in new[]
        {
            ("Copied", "Paste the diagnostics into your message to support.", "StatusGreen"),
            ("Copy Failed", "The diagnostics were not copied. Try again, or send a screenshot of this page to support.", "StatusRed"),
        })
        {
            cardError.GetVisualDescendants().OfType<Button>().Single().BringIntoView();
            Pump();
            logs.ImportOutcomeIsFailure = colour == "StatusRed";
            Pose("", null, title, message);
            if (HeadingProblem(title, colour) is { } problem) { yield return $"Copy diagnostics: {problem}"; }
            logs.ClearImportOutcomeCommand.Execute(null);
            Pump();
        }
    }

    // ---- Desktop: the SD card list keeps its place after a delete (review of PR #1304) ----
    //
    // A list that is cleared and filled again scrolls to its start. This check shows 88 logs, scrolls to
    // a log in the middle and to the last one, and deletes it with the real view model. The log above it
    // must not move, or must be the last one. At 1440x900 and at the minimum size. It saves no screen.
    private static void CheckSdListKeepsItsPlace(Window main, DeviceLogsViewModel logs)
    {
        const string name = "sd-list-keeps-its-place";
        if (MinimumWindowSize(main) is not { } minimum) { return; }

        var posed = logs.SelectedDevice;
        var device = new ScriptedCardDevice();
        logs.ConnectedDevices.Add(device);
        logs.SelectedDevice = device;
        device.SetConnected(true);
        var list = main.GetVisualDescendants().OfType<DataGrid>().First(g => AutomationProperties.GetAutomationId(g) == "SdCardFileList");

        void Wait()
        {
            for (var i = 0; i < 400 && (logs.IsBusy || i < 2); i++) { Thread.Sleep(5); Pump(); }
            Pump();
        }

        // The top of the row in the list, or null when the row is not whole on the screen.
        double? Top(string file) => list.GetVisualDescendants().OfType<DataGridRow>()
            .Where(r => r.IsVisible && (r.DataContext as SdCardFile)?.FileName == file)
            .Select(r => (double?)r.TranslatePoint(default, list)!.Value.Y)
            .FirstOrDefault(y => y >= 0 && y < list.Bounds.Height - 20);

        var problems = new List<string>();
        foreach (var (width, height) in new[] { DesktopSize, minimum })
        {
            Resize(main, width, height);
            foreach (var (file, above) in new[] { ("log44.bin", "log43.bin"), ("log88.bin", "log87.bin") })
            {
                device.Reset(88);
                logs.RefreshFilesCommand.Execute(null);
                Wait();
                var row = logs.DeviceFiles.First(f => f.FileName == file);
                list.ScrollIntoView(row, null);
                Pump();
                var before = Top(above);
                logs.DeleteFileCommand.Execute(row);
                Pump();
                logs.ConfirmOverlay.AffirmativeCommand.Execute(null);
                Pump();
                Wait();
                var after = Top(above);
                if (before is null || logs.DeviceFiles.Count != 87) { problems.Add($"the delete of {file} did not run at {width}x{height}"); }
                // With the last row gone, the list has less to scroll: the rows go down by one row at most.
                else if (after is null || after < before - 1 || after > before + (file == "log88.bin" ? 50 : 1))
                {
                    problems.Add($"after the delete of {file}, {above} went from {before:0} to {(after is { } y ? $"{y:0}" : "out of the list")} at {width}x{height}");
                }
            }
        }

        device.SetConnected(false);
        logs.SelectedDevice = posed;
        logs.ConnectedDevices.Remove(device);
        Resize(main, DesktopSize.Width, DesktopSize.Height);
        if (problems.Count > 0) { _failed = true; }
        Console.WriteLine($"[{(problems.Count == 0 ? "OK" : "FAIL")}]{(problems.Count == 0 ? "  " : "")} {name}: " +
                          (problems.Count == 0 ? "the rows stay after a delete in the middle and at the end" : string.Join("; ", problems)));
    }

    /// <summary>A card with numbered logs. Each operation needs some time, as on a device, so the view
    /// has a layout during it.</summary>
    private sealed class ScriptedCardDevice : PosedSerialDevice, IStreamingDevice
    {
        internal Exception? DeleteFailure { get; set; }
        internal Exception? ListFailure { get; set; }

        internal void Reset(int count)
        {
            (DeleteFailure, ListFailure) = (null, null);
            // The page shows the newest log first.
            UpdateSdCardFiles([.. Enumerable.Range(1, count).Select(i => new SdCardFile
            {
                FileName = $"log{i:00}.bin", SizeInBytes = 10_752, CreatedDate = new DateTime(2026, 12, 21, 12, 0, 0).AddMinutes(-i),
            })]);
        }

        void IStreamingDevice.RefreshSdCardFiles()
        {
            Thread.Sleep(20);
            if (ListFailure is { } failure) { throw failure; }
        }

        async Task IStreamingDevice.DeleteSdCardFileAsync(string fileName, CancellationToken ct)
        {
            await Task.Delay(20, ct);
            if (DeleteFailure is { } failure) { throw failure; }
            UpdateSdCardFiles([.. SdCardFiles.Where(f => f.RelativePath != fileName)]);
        }
    }
}

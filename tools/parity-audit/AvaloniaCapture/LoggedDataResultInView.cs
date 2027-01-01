using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Logger;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: the result of an action in Logged Data shows from any place of the list (#1123) ----
    //
    // The result was the last item of the scrolled list, so with 11 sessions it was below the screen:
    // after Export, Delete or Delete all, nothing changed where the user looked.
    //
    // This check shows 11 sessions at the start, in the middle and at the end of the list. At each place
    // it taps Export with a file picker that does not open, and it poses the good and the failed results
    // of Export, Export all, Share, Delete and Delete all. Each text must be whole in the pane, with no
    // scroll, and the list must keep its place. The results of an import are on the DAQiFi SD CARD page,
    // see SdCardOutcomeShows.cs. It saves no screen.
    private static readonly string[] LoggedDataResults =
    [
        "Exported 1 session to Session 5.csv.",
        $"Couldn't export to Session 5.csv. Nothing was saved. {LoggedDataRetryHint}",
        "Exported 11 sessions to the folder Documents.",
        $"Exported 3 of 11 sessions to the folder Documents. The others failed. {LoggedDataRetryHint}",
        "Couldn't prepare the session to share. Nothing was shared. Try again, or use Export.",
        "Session deleted.",
        "Couldn't delete that session. Tap Refresh and try again.",
        "Deleted 11 sessions.",
        "Deleted 3 of 11; some couldn't be removed. Tap Delete all to try again.",
    ];

    private const string LoggedDataRetryHint = "Pick a different folder, or free some storage, and try again.";

    private static void CheckLoggedDataResultInView(MobileMainView mobile, Window host)
    {
        const string name = "logged-data-result-in-view";
        var view = (mobile.FindControl<ContentControl>("SecondaryHost")?.Content as StorageMobileView)
            ?.FindControl<LoggedSessionsMobileView>("AppLogsHost");
        var list = view?.FindControl<ScrollViewer>("SessionList");
        if (view?.DataContext is not LoggedSessionsMobileViewModel vm || list is null || vm.IsBusy)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no APP LOGS view model or list, or it is busy");
            return;
        }

        var before = vm.Sessions.ToList();
        var picker = vm.SaveFileResolver;
        var question = vm.FileTypeResolver;
        try
        {
            ShowSessions(vm, Enumerable.Range(1, 11).Select(id => new LoggingSession { ID = id, Name = $"Session {id}", SessionStart = DateTime.UtcNow }));
            vm.SaveFileResolver = _ => throw new InvalidOperationException("The picker of this check does not open.");
            vm.FileTypeResolver = null; // So the type is CSV.
            foreach (var scale in new[] { 1.0, FontScale.Max })
            {
                FontScale.ApplyToApplication(scale);
                foreach (var (width, height) in new[] { (360, 800), (384, 800), (320, 640), (820, 360) })
                {
                    Resize(host, width, height);
                    var problems = new List<string>();
                    foreach (var place in new[] { 0.0, 0.5, 1.0 })
                    {
                        vm.StatusMessage = "";
                        Pump();
                        var offset = place * (list.Extent.Height - list.Viewport.Height);
                        if (list.Extent.Height < 2 * list.Viewport.Height) { problems.Add("the list is too short for this check"); }
                        list.Offset = new Vector(0, offset);
                        Pump();
                        vm.ExportSessionCommand.Execute(vm.Sessions[5]);
                        Pump();
                        if (vm.StatusMessage.Length == 0) { problems.Add("a picker that does not open gives no result"); }
                        foreach (var result in LoggedDataResults.Prepend(vm.StatusMessage))
                        {
                            vm.StatusMessage = result;
                            Pump();
                            var shown = view.GetVisualDescendants().OfType<TextBlock>()
                                .Where(t => t.IsEffectivelyVisible && t.Text == result).ToList();
                            if (shown is not [var text] || !IsInside(text, view) || TextClipped(text, text.Bounds.Width) is not null)
                            {
                                problems.Add(string.Create(CultureInfo.InvariantCulture, $"'{result}' is not in view at {place:P0} of the list"));
                            }
                            if (Math.Abs(list.Offset.Y - offset) > 0.5) { problems.Add($"'{result}' moves the list"); }
                        }
                    }
                    if (problems.Count > 0) { _failed = true; }
                    var at = string.Create(CultureInfo.InvariantCulture, $"{name} {width}x{height} font {scale:0.0}");
                    Console.WriteLine(problems.Count == 0
                        ? $"[OK]   {at}: each result shows at the start, in the middle and at the end of 11 sessions"
                        : $"[FAIL] {at}: {string.Join("; ", problems.Distinct())}");
                }
            }
        }
        finally
        {
            vm.SaveFileResolver = picker;
            vm.FileTypeResolver = question;
            vm.StatusMessage = "";
            ShowSessions(vm, before);
            list.Offset = default;
            FontScale.ApplyToApplication(1.0);
            Resize(host, 820, 360);
        }
    }

    private static void ShowSessions(LoggedSessionsMobileViewModel vm, IEnumerable<LoggingSession> sessions)
    {
        vm.Sessions.Clear();
        foreach (var session in sessions) { vm.Sessions.Add(session); }
        vm.Loaded = false; // The list looks at its rows again when this changes.
        vm.Loaded = true;
        Pump();
    }
}

using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Logger;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: an export or a share shows its percentage in the bar, and Cancel (#1327) ----
    //
    // The bar of the phone Logged Data overlay moved from side to side while the text said 72%, and
    // there was no Cancel. This check poses a share at 72% over six rows in the full phone shell, down
    // to 220x220, the smallest window of Android, at font scale 1.0 and 1.3. The bar must be filled to
    // 72%. The bar, the whole text with the percentage, and Cancel must be on a card that is opaque and
    // inside the pane: the rows showed through, and Cancel was behind the bottom navigation (review of
    // PR #1336). A delete has no percentage: its bar must move, with no Cancel. It saves no screen.
    private static void CheckBusyOverlayInView(MobileMainView mobile, Window host)
    {
        const string name = "busy-overlay-in-view";
        const int percent = 72;
        var view = (mobile.FindControl<ContentControl>("SecondaryHost")?.Content as StorageMobileView)
            ?.FindControl<LoggedSessionsMobileView>("AppLogsHost");
        if (view?.DataContext is not LoggedSessionsMobileViewModel vm || vm.IsBusy || !vm.Loaded)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no APP LOGS view model, or it is busy");
            return;
        }

        var before = vm.Sessions.ToList();
        try
        {
            Show(Enumerable.Range(1, 6).Select(id => new LoggingSession { ID = id, Name = $"Session {id}", SessionStart = DateTime.UtcNow }));
            foreach (var scale in new[] { FontScale.Min, FontScale.Max })
            {
                FontScale.ApplyToApplication(scale);
                foreach (var (width, height) in new[] { (384, 800), (820, 360), (326, 235), (240, 280), (240, 220), (221, 220), (220, 220) })
                {
                    Resize(host, width, height);
                    foreach (var share in new[] { true, false })
                    {
                        vm.IsBusy = true;
                        vm.CanCancelBusy = share;
                        vm.IsBusyBarMoving = !share;
                        vm.BusyPercent = share ? percent : 0;
                        vm.BusyMessage = share ? $"Preparing to share… {percent}%" : "Deleting…";
                        Pump();

                        var problem = BusyOverlayProblem(view, vm.BusyMessage, share ? "LoggedSessionsCancelButton" : null, share ? percent : null);
                        if (problem is not null) { _failed = true; }
                        var label = $"{width}x{height} (pane {view.Bounds.Width:0}x{view.Bounds.Height:0}) " +
                                    $"font {scale.ToString("0.0", CultureInfo.InvariantCulture)} {(share ? "share" : "delete")}";
                        Console.WriteLine(problem is null ? $"[OK]   {name} {label}" : $"[FAIL] {name} {label}: {problem}");
                        vm.IsBusy = false;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: {ex}");
        }
        finally
        {
            vm.IsBusy = false;
            Show(before);
            FontScale.ApplyToApplication(1.0);
            Resize(host, 820, 360);
        }

        void Show(IEnumerable<LoggingSession> sessions)
        {
            vm.Sessions.Clear();
            foreach (var session in sessions) { vm.Sessions.Add(session); }
            vm.Loaded = false; // The list looks at its rows again when this changes.
            vm.Loaded = true;
            Pump();
        }
    }

    /// <summary>What is wrong with the busy cover of a phone pane, or null. <paramref name="cancelId"/> is
    /// null for an operation with no Cancel, and <paramref name="percent"/> for one with no percentage:
    /// its bar must move. Only a small pane can show the short text and not the message.</summary>
    private static string? BusyOverlayProblem(Control pane, string message, string? cancelId, int? percent)
    {
        var card = pane.GetVisualDescendants().OfType<Border>().SingleOrDefault(b => b.Name == "BusyCard" && b.IsEffectivelyVisible);
        if (card is not { Background: ISolidColorBrush { Color.A: 255, Opacity: 1 } }) { return "no card hides the rows below"; }

        if (!IsInside(card, pane)) { return "the card is not whole in the pane"; }
        var bar = card.GetVisualDescendants().OfType<ProgressBar>().Single();
        var cancel = card.GetVisualDescendants().OfType<Button>().SingleOrDefault(b => b.IsEffectivelyVisible);
        var texts = card.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("busyText") && t.IsEffectivelyVisible).ToList();
        var small = pane.Bounds.Height <= 160 || (pane.Bounds.Height <= 260 && pane.Bounds.Width <= 300);
        if (texts is not [var text]) { return $"{texts.Count} texts show"; }
        var shortText = percent is null ? message.Split(' ')[0].TrimEnd('.', '…') + "…" : $"{percent}%";
        if (text.Text != message && !(small && text.Text == shortText)) { return $"the text is '{text.Text}'"; }
        // A TextBlock drops the lines that have no room, so compare the text that it draws too.
        if (text.TextLayout.Width > text.Bounds.Width + 1 || NoSpaces(ShownText(text)) != NoSpaces(text.Text))
        {
            return $"the text '{text.Text}' is cut";
        }

        foreach (var part in new Control?[] { bar, text, cancel })
        {
            if (part is not null && !IsInside(part, card)) { return $"{part.Name} is not whole on the card"; }
        }

        if (cancelId is null != cancel is null) { return cancel is null ? "no Cancel shows" : "Cancel shows"; }
        if (cancel is not null)
        {
            if (AutomationProperties.GetAutomationId(cancel) != cancelId) { return $"Cancel is not {cancelId}"; }
            // The pane itself can be less than 44 px high.
            var least = Math.Min(44, pane.Bounds.Height - 6);
            if (cancel.Bounds.Height < least) { return $"Cancel is {cancel.Bounds.Height:0} px high, not {least:0}"; }
        }

        if (percent is null) { return bar.IsIndeterminate ? null : "the bar does not move"; }
        if (bar.IsIndeterminate) { return "the bar moves from side to side"; }
        var filled = bar.GetVisualDescendants().OfType<Border>().SingleOrDefault(b => b.Name == "PART_Indicator");
        if (filled is null) { return "the bar has no PART_Indicator"; }
        var share = 100 * filled.Bounds.Width / bar.Bounds.Width;
        return Math.Abs(share - percent.Value) > 3 ? $"the bar is filled to {share:0}%, not {percent}%" : null;
    }

    private static string NoSpaces(string? text) => string.Concat((text ?? "").Where(c => !char.IsWhiteSpace(c)));

    private static bool IsInside(Control part, Control whole) =>
        part.TransformToVisual(whole) is { } place
        && new Rect(whole.Bounds.Size).Inflate(0.5).Contains(new Rect(part.Bounds.Size).TransformToAABB(place));
}

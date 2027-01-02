using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.ViewModels;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: the question before a delete is whole, or it asks for a larger window (#1353) ----
    //
    // The card of the question did not scroll. In landscape with large text its buttons were partly off
    // the screen, and in a split screen the user saw no buttons and only a part of the text.
    //
    // This check opens the questions of Logged Data and Profiles in the real shell, with long names, at
    // text 1.0x and 1.3x. The two buttons must be whole and the title and the text must show or be in
    // reach of a scroll. In the small pop-up windows the text can have no room: then the pane must say
    // so, the yes button must be off, and a click there must answer no. The user can also make the
    // window small while the question is open. It saves no screen.
    private const string LongName = "Kiln room controller, north wall, night run of 21 December 2026";

    private static void CheckSessionQuestionsFit(MobileMainView mobile, Window host)
    {
        var view = (mobile.FindControl<ContentControl>("SecondaryHost")?.Content as StorageMobileView)
            ?.FindControl<LoggedSessionsMobileView>("AppLogsHost");
        CheckConfirmQuestionFits("logged data", view, (view?.DataContext as LoggedSessionsMobileViewModel)?.ConfirmOverlay, host,
            ("Delete session?", $"Delete “{LongName}”? This permanently removes its logged data and can't be undone.", "DELETE", true),
            ("Delete all sessions?", "Delete all 128 logged sessions? This permanently removes their data and can't be undone.", "DELETE ALL", true));
        CheckLoggedDataChoicesFit(view, host);
    }

    private static void CheckLoggedDataChoicesFit(LoggedSessionsMobileView? view, Window host)
    {
        if (view?.DataContext is not LoggedSessionsMobileViewModel vm) { return; } // reported above

        CheckChoiceFits<SpreadsheetChoice>("spreadsheet-choice-fits", 4, view, host, () =>
        {
            vm.SpreadsheetChoice.Show(LongName + ".xlsx",
                "This recording is too long for a spreadsheet, so each row is the average of 12 samples. Export has all of them.",
                () => true, () => Task.CompletedTask, () => Task.CompletedTask, () => { });
            vm.SpreadsheetChoice.OpenCommand.Execute(null);
        }, vm.SpreadsheetChoice.Close);
        CheckChoiceFits<FileTypeChoice>("file-type-choice-fits", vm.FileTypeChoice.Types.Count + 1, view, host,
            () => _ = vm.FileTypeChoice.ShowAsync("EXPORT ALL AS"), vm.FileTypeChoice.Close);
    }

    /// <summary>Each button of a card can be reached with a scroll.</summary>
    private static void CheckChoiceFits<TCard>(string name, int count, LoggedSessionsMobileView view, Window host, Action show, Action close)
        where TCard : Control
    {
        try
        {
            foreach (var scale in new[] { 1.0, FontScale.Max })
            {
                FontScale.ApplyToApplication(scale);
                foreach (var (width, height) in new[] { (384, 800), (820, 360), (320, 480) })
                {
                    Resize(host, width, height);
                    show();
                    Pump();
                    var pane = new Rect(view.Bounds.Size);
                    // Without the one behind the card, which has no content, and those of the scroll bar, which have no command.
                    var buttons = view.GetVisualDescendants().OfType<TCard>().Single()
                        .GetVisualDescendants().OfType<Button>().Where(b => b is { Content: not null, Command: not null }).ToList();
                    var hidden = buttons.Where(button =>
                    {
                        button.BringIntoView();
                        Pump();
                        var at = new Rect(button.TranslatePoint(default, view) ?? default, button.Bounds.Size);
                        return at.Height < 44 || !pane.Inflate(0.5).Contains(at) || button.DesiredSize.Width > at.Width + 0.5;
                    }).Select(b => $"{b.Content as string ?? b.DataContext}").ToList();
                    close();
                    Pump();
                    var ok = buttons.Count == count && hidden.Count == 0;
                    if (!ok) { _failed = true; }
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"{(ok ? "[OK]  " : "[FAIL]")} {name} {width}x{height} font {scale:0.0}: {(ok ? $"all {count} buttons can be reached" : $"{buttons.Count} buttons, out of reach: {string.Join(", ", hidden)}")}"));
                }
            }
        }
        finally
        {
            close();
            FontScale.ApplyToApplication(1.0);
            Resize(host, 820, 360);
        }
    }

    private static void CheckProfileQuestionsFit(MobileMainView mobile, Window host)
    {
        var view = mobile.GetVisualDescendants().OfType<ProfilesMobileView>().FirstOrDefault();
        CheckConfirmQuestionFits("profiles", view, (view?.DataContext as ProfilesPaneViewModel)?.ConfirmOverlay, host,
            ("Delete profile", $"Delete profile '{LongName}'? This can't be undone.", "DELETE", true),
            // Lower than the least height that a long text needs.
            ("Delete profile", "Delete profile 'Bench'? This can't be undone.", "DELETE", true),
            ("Switch profile?", $"'{LongName}' is currently active. Switch to '{LongName} (2)'?", "SWITCH", false));
    }

    private static void CheckConfirmQuestionFits(string pane, Control? view, ConfirmOverlayViewModel? overlay, Window host,
        params (string Title, string Message, string Label, bool Destructive)[] questions)
    {
        const string name = "confirm-question-fits";
        if (view is null || overlay is null)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name} {pane}: the pane does not show");
            return;
        }

        try
        {
            foreach (var scale in new[] { 1.0, FontScale.Max })
            {
                FontScale.ApplyToApplication(scale);
                foreach (var (width, height) in new[] { (384, 800), (820, 360), (384, 250), (326, 235), (221, 220), (220, 220) })
                {
                    Resize(host, width, height);
                    foreach (var (title, message, label, destructive) in questions)
                    {
                        _ = overlay.ShowAsync(title, message, label, destructive);
                        Pump();
                        // Only a pop-up window can be too small for the text.
                        var problem = ConfirmQuestionProblem(view, overlay, host, mustFit: width >= 384, out var fits);
                        overlay.Cancel();
                        if (problem is not null) { _failed = true; }
                        var at = string.Create(CultureInfo.InvariantCulture,
                            $"{name} {pane} '{title}' ({message.Length} characters) {width}x{height} (pane {view.Bounds.Width:0}x{view.Bounds.Height:0}) font {scale:0.0}");
                        Console.WriteLine(problem is null ? $"[OK]   {at}: {(fits ? "whole" : "asks for a larger window")}" : $"[FAIL] {at}: {problem}");
                    }
                }
            }
        }
        finally
        {
            overlay.Cancel();
            FontScale.ApplyToApplication(1.0);
            Resize(host, 820, 360);
        }
    }

    /// <summary>The question before a disconnect during a log on the SD card: its three buttons are whole on each phone.</summary>
    private static void CheckDisconnectChoiceFits(Control view, ConfirmOverlayViewModel overlay, Window host)
    {
        try
        {
            foreach (var scale in new[] { 1.0, FontScale.Max })
            {
                FontScale.ApplyToApplication(scale);
                foreach (var (width, height) in new[] { (384, 800), (820, 360), (320, 480) })
                {
                    Resize(host, width, height);
                    _ = overlay.ShowChoiceAsync(DisconnectDuringCardLogQuestion.Title, DisconnectDuringCardLogQuestion.Text(LongName),
                        DisconnectDuringCardLogQuestion.Keep.ToUpperInvariant(), DisconnectDuringCardLogQuestion.Stop.ToUpperInvariant());
                    Pump();
                    var pane = new Rect(view.Bounds.Size);
                    var question = view.GetVisualDescendants().OfType<ConfirmQuestion>().Single(q => q.DataContext == overlay);
                    var whole = question.GetVisualDescendants().OfType<Button>()
                        .Where(b => b.Content is string && b.IsEffectivelyVisible && b.IsEffectivelyEnabled && b.Bounds.Height >= 44
                            && b.DesiredSize.Width <= b.Bounds.Width + 0.5
                            && pane.Inflate(0.5).Contains(new Rect(b.TranslatePoint(default, view) ?? default, b.Bounds.Size)))
                        .Select(b => (string)b.Content!).ToList();
                    overlay.Cancel();
                    Pump();
                    var ok = whole.Count == 3;
                    if (!ok) { _failed = true; }
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"{(ok ? "[OK]  " : "[FAIL]")} disconnect-choice-fits {width}x{height} font {scale:0.0}: whole buttons: {string.Join(", ", whole)}"));
                }
            }
        }
        finally
        {
            overlay.Cancel();
            FontScale.ApplyToApplication(1.0);
            Resize(host, 820, 360);
        }
    }

    private static string? ConfirmQuestionProblem(
        Control view, ConfirmOverlayViewModel overlay, Window host, bool mustFit, out bool fits)
    {
        var size = host.ClientSize;
        var problem = ConfirmQuestionLayoutProblem(view, overlay, out fits);
        if (problem is not null) { return problem; }
        if (mustFit && !fits) { return "asks for a larger window"; }

        // The user scrolls the text to its end, and the window changes its size.
        var scroll = view.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Name == "TextScroll");
        scroll.ScrollToEnd();
        Resize(host, 384, 800);
        problem = ConfirmQuestionLayoutProblem(view, overlay, out var fitsLarge);
        if (problem is not null || !fitsLarge) { return $"in a larger window: {problem ?? "asks for a larger window"}"; }
        Resize(host, (int)size.Width, (int)size.Height);
        problem = ConfirmQuestionLayoutProblem(view, overlay, out var fitsAgain);
        if (problem is not null || fitsAgain != fits) { return $"open before the window became small: {problem ?? "not the same"}"; }

        // The next question starts at its first line.
        var (title, message, label, destructive) = (overlay.Title, overlay.Message, overlay.AffirmativeLabel, overlay.AffirmativeIsDestructive);
        scroll.ScrollToEnd();
        Pump();
        overlay.Cancel();
        Pump();
        var answer = overlay.ShowAsync(title, message, label, destructive);
        Pump();
        if (scroll.Offset.Y != 0) { return $"the next question starts {scroll.Offset.Y:0} px below its first line"; }

        if (fits)
        {
            host.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            host.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        }
        else
        {
            var middle = view.TranslatePoint(new Point(view.Bounds.Width / 2, view.Bounds.Height / 2), host) ?? default;
            host.MouseDown(middle, MouseButton.Left, RawInputModifiers.None);
            host.MouseUp(middle, MouseButton.Left, RawInputModifiers.None);
        }

        Pump();
        return !overlay.IsOpen && answer is { IsCompleted: true, Result: false } ? null
            : $"{(fits ? "Return" : "a click on the hint")} does not answer no";
    }

    private static string? ConfirmQuestionLayoutProblem(Control view, ConfirmOverlayViewModel overlay, out bool fits)
    {
        Rect In(Control c) => new(c.TranslatePoint(default, view) ?? default, c.Bounds.Size);
        static bool Inside(Rect r, Rect outer) => r.Left >= outer.Left - 0.5 && r.Right <= outer.Right + 0.5
            && r.Top >= outer.Top - 0.5 && r.Bottom <= outer.Bottom + 0.5;
        TextBlock? Text(string text) => view.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(b => b.IsEffectivelyVisible && b.Text == text);
        Button? Labelled(string label) => view.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.IsEffectivelyVisible && b.Content as string == label);

        var pane = new Rect(view.Bounds.Size);
        var hint = Text("Enlarge the window");
        fits = hint is null;
        if (Labelled("CANCEL") is not { } no || Labelled(overlay.AffirmativeLabel) is not { } yes) { return "a button is missing"; }
        if (yes.IsEffectivelyEnabled != fits) { return $"{overlay.AffirmativeLabel} is {(fits ? "off" : "on")}"; }
        if (hint is not null) { return !Inside(In(hint), pane) || ShownText(hint) != hint.Text ? "the hint is cut" : null; }

        foreach (var button in new[] { no, yes })
        {
            // A panel cuts what is wider than itself, also when the pane has the room.
            if (!Inside(In(button), pane) || !Inside(In(button), In((Control)button.Parent!))) { return $"{button.Content} is not whole"; }
        }

        foreach (var text in new[] { overlay.Title, overlay.Message })
        {
            if (Text(text) is not { } block) { return $"'{text}' does not show"; }
            if (block.TextLayout.TextLines.Any(l => l.Width > block.Bounds.Width + 0.5)) { return $"'{text}' is cut at the right"; }
            if (block.FindAncestorOfType<ScrollViewer>() is not { } scroll || !view.IsVisualAncestorOf(scroll))
            {
                if (!Inside(In(block), pane)) { return $"'{text}' is not whole and does not scroll"; }
                continue;
            }

            if (!Inside(In(scroll), pane)) { return "the text is not in the pane"; }
            if (scroll.Extent.Height > scroll.Viewport.Height + 0.5 && scroll.Viewport.Height < 60) { return $"the text has only {scroll.Viewport.Height:0} px"; }
        }

        return null;
    }
}

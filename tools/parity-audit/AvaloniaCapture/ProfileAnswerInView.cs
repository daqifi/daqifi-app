using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: the answer to a tap in the profile editor is on the screen ----
    //
    // The error text and the name are at the top of the editor, and DUPLICATE, DELETE and SAVE are at
    // its end, below 16 channels. A refused delete, a save that failed and a good duplicate then changed
    // nothing where the user looked. EDIT on a second profile of the list changed only the editor below it.
    //
    // This check scrolls the real page to the button and changes the editor as the button does. DELETE is
    // the real command, with an active profile. The error or the new name must then be whole in the pane.
    // It runs in its own window and saves no screen.
    private static void CheckProfileAnswerInView()
    {
        const string name = "profile-answer-in-view";
        const string writeFailed = "Could not save the copy of this profile — the profiles file could not be written. " +
                                   "Check that you have permission to write it and that the disk is not full, then try again.";
        try
        {
            foreach (var scale in new[] { 1.0, FontScale.Max })
            {
                foreach (var (width, height) in new[] { (360, 800), (320, 640), (820, 360) })
                {
                    var vm = new ProfilesPaneViewModel();
                    PoseProfiles(vm, PinNames);
                    var bench = vm.SelectedProfile!;
                    var other = new Profile { Name = "Other test", Devices = bench.Devices };
                    var view = new ProfilesMobileView { DataContext = vm };
                    InPhoneWindow(view, width, height, scale, () =>
                    {
                        var page = view.GetVisualDescendants().OfType<ScrollViewer>().First();
                        var problems = new List<string>();

                        void Check(string tap, Action change, Func<string> answer)
                        {
                            page.Offset = new Vector(0, page.Extent.Height);
                            Pump();
                            change();
                            Pump();
                            var text = answer();
                            if (!view.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == text && IsInside(t, view)))
                            {
                                problems.Add($"after {tap}, '{text}' is not in view");
                            }
                        }

                        bench.IsProfileActive = true;
                        Check("DELETE of an active profile", () => vm.DeleteProfileCommand.Execute(bench), () => vm.DrawerError);
                        Check("a second DELETE", () => vm.DeleteProfileCommand.Execute(bench), () => vm.DrawerError);
                        bench.IsProfileActive = false;
                        vm.DrawerError = "";
                        Check("a DUPLICATE that failed", () => vm.DrawerError = writeFailed, () => writeFailed);
                        vm.DrawerError = "";
                        Check("DUPLICATE", () => vm.SelectedProfile = other, () => other.Name);
                        vm.IsNewProfile = true;
                        Pump();
                        Check("a SAVE that failed", () => vm.DrawerError = writeFailed, () => writeFailed);
                        vm.IsNewProfile = false;

                        if (problems.Count > 0) { _failed = true; }
                        var at = string.Create(CultureInfo.InvariantCulture, $"{name} {width}x{height} font {scale:0.0}");
                        Console.WriteLine(problems.Count == 0
                            ? $"[OK]   {at}: each answer is on the screen"
                            : $"[FAIL] {at}: {string.Join("; ", problems)}");
                    });
                }
            }
        }
        catch (Exception ex)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: {ex}");
        }
    }
}

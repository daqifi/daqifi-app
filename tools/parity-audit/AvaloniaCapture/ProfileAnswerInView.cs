using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: the answer to a tap in the profile editor is on the screen ----
    //
    // The editor is below the list. Its error and its name are at its top, and DUPLICATE, DELETE and SAVE
    // are at its end, below 16 channels. A refused delete and a good duplicate then changed nothing where
    // the user looked, and neither did EDIT on a row while the editor was open.
    //
    // This check stores 15 profiles and connects no device. It puts each button at the top of the screen,
    // or at the end of the page, and runs its real command, two times for a refusal. The error or the
    // name must then be whole on the screen. It runs in its own window and saves no screen.
    private static void CheckProfileAnswerInView()
    {
        const string name = "profile-answer-in-view";
        var stored = LoggingManager.Instance.SubscribedProfiles;
        var before = stored.ToList();
        try
        {
            foreach (var scale in new[] { 1.0, FontScale.Max })
            {
                foreach (var (width, height) in new[] { (360, 800), (320, 640), (820, 360) })
                {
                    var vm = new ProfilesPaneViewModel();
                    PoseProfiles(vm, PinNames);
                    var bench = vm.SelectedProfile!;
                    vm.SelectedProfile = null;
                    vm.IsDrawerOpen = false;
                    LoggingManager.Instance.SubscribeProfile(bench);
                    for (var i = 2; i <= 15; i++)
                    {
                        LoggingManager.Instance.SubscribeProfile(new Profile { Name = $"Profile {i}", ProfileId = Guid.NewGuid(), Devices = bench.Devices });
                    }

                    var view = new ProfilesMobileView { DataContext = vm };
                    InPhoneWindow(view, width, height, scale, () =>
                    {
                        var problems = ProfileAnswerProblems(view, vm, bench);
                        if (problems.Count > 0) { _failed = true; }
                        var at = string.Create(CultureInfo.InvariantCulture, $"{name} {width}x{height} font {scale:0.0}");
                        Console.WriteLine(problems.Count == 0
                            ? $"[OK]   {at}: each answer is on the screen"
                            : $"[FAIL] {at}: {string.Join("; ", problems)}");
                    });
                    vm.SelectedProfile = null;
                    vm.Cleanup();
                    RemoveNew();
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
            RemoveNew();
        }

        void RemoveNew()
        {
            foreach (var profile in stored.Except(before).ToList())
            {
                profile.IsProfileActive = false;
                LoggingManager.Instance.UnsubscribeProfile(profile);
            }
        }
    }

    private static List<string> ProfileAnswerProblems(ProfilesMobileView view, ProfilesPaneViewModel vm, Profile bench)
    {
        var editor = view.FindControl<Border>("Drawer")!;
        var page = editor.FindAncestorOfType<ScrollViewer>()!;
        var problems = new List<string>();

        Tap("EDIT", null, () => vm.OpenEditDrawerCommand.Execute(bench), () => bench.Name);
        Tap("EDIT again", null, () => vm.OpenEditDrawerCommand.Execute(bench), () => bench.Name);
        Twice("ACTIVATE", "ACTIVATE PROFILE", () => vm.ActivateProfileCommand.Execute(bench));
        bench.IsProfileActive = true;
        Twice("DELETE of an active profile", "DELETE PROFILE", () => vm.DeleteProfileCommand.Execute(bench));
        bench.IsProfileActive = false;
        Tap("DUPLICATE", "DUPLICATE PROFILE", () => vm.DuplicateProfileCommand.Execute(bench), () => bench.Name + " (copy)");
        vm.OpenNewDrawerCommand.Execute(null);
        Pump();
        Twice("SAVE CURRENT SETTINGS with no device", "SAVE CURRENT SETTINGS", () => vm.SaveCurrentSettingsCommand.Execute(null));
        return problems;

        void Twice(string tap, string button, Action command)
        {
            vm.DrawerError = "";
            Tap(tap, button, command, () => vm.DrawerError);
            Tap(tap + " again", button, command, () => vm.DrawerError);
        }

        void Tap(string tap, string? button, Action command, Func<string> answer)
        {
            page.Offset = default;
            Pump();
            if (button is not null)
            {
                var place = editor.GetVisualDescendants().OfType<Button>()
                    .First(b => b.IsEffectivelyVisible && b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == button))
                    .TranslatePoint(default, page)!.Value.Y;
                page.Offset = new Vector(0, place);
                Pump();
            }
            command();
            Pump();
            var text = answer();
            if (text.Length == 0
                || !editor.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == text && IsInside(t, page)))
            {
                problems.Add($"after {tap}, '{text}' is not in view");
            }
        }
    }
}

using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: the session viewer closes, and its read stops, on each way out (#1392) ----
    //
    // The viewer reads every sample of a session, which uses one core for about 20 s on a Galaxy A16.
    // The Live Graph tab only hid the page, so the read went on for a result that nobody could see. Each
    // way out of the page must cancel the read. Settings and Notifications cover the page, and the user
    // comes back to the viewer, so they must not. The list is empty here, so the check poses the viewer
    // and the cancellation of its read. It saves no screen.
    private static void CheckSessionViewerClosesOnLeave(MobileMainView mobile, Window host)
    {
        const string name = "session-viewer-closes-on-leave";
        Resize(host, 384, 800);
        var overlays = mobile.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("topCommand")).ToList();
        void Tap(string label) => overlays.Single(b => (b.GetValue(global::Avalonia.Automation.AutomationProperties.NameProperty) ?? "").StartsWith(label, StringComparison.Ordinal))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        void Check(string way, bool closes, Action<StorageMobileView> leave)
        {
            NavClick(mobile, "NavStorage");
            if (mobile.FindControl<ContentControl>("SecondaryHost")?.Content is not StorageMobileView storage
                || storage.FindControl<LoggedSessionsMobileView>("AppLogsHost")?.DataContext is not LoggedSessionsMobileViewModel vm)
            {
                _failed = true;
                Console.WriteLine($"[FAIL] {name} {way}: no Logged Data page");
                return;
            }

            PivotTo(storage, "AppLogsTab");
            PumpUntil(() => !vm.IsBusy);
            var read = new CancellationTokenSource(); // not disposed: the view model keeps it
            typeof(LoggedSessionsMobileViewModel).GetField("_viewCts", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, read);
            vm.IsViewerOpen = true;
            Pump();
            leave(storage);
            Pump();
            var ok = read.IsCancellationRequested == closes && vm.IsViewerOpen == !closes;
            if (!ok) { _failed = true; }
            Console.WriteLine($"[{(ok ? "OK" : "FAIL")}]{(ok ? "  " : "")} {name} {way}: " +
                              $"viewer {(vm.IsViewerOpen ? "open" : "closed")}, read {(read.IsCancellationRequested ? "stopped" : "goes on")}");
            vm.CloseViewerCommand.Execute(null);
        }

        Check("Live Graph", closes: true, _ => NavClick(mobile, "NavStream"));
        Check("Channels", closes: true, _ => NavClick(mobile, "NavChannels"));
        Check("Profiles", closes: true, _ => NavClick(mobile, "NavProfiles"));
        Check("Logged Data again", closes: true, _ => NavClick(mobile, "NavStorage"));
        Check("ON THE SD CARD", closes: true, storage => PivotTo(storage, "DeviceLogsTab"));
        Check("Back", closes: true, _ =>
        {
            // A Back within 0.6 s of a popup that closed is for that popup (OpenPopups), and a check before this one
            // may have closed one.
            Thread.Sleep(700);
            host.RaiseEvent(new RoutedEventArgs(TopLevel.BackRequestedEvent));
        });
        Check("a close of the app that stopped a recording", closes: true,
            _ => mobile.FindControl<MobileShellView>("StreamView")!.RaiseEvent(new RoutedEventArgs(MobileShellView.RecordingStoppedByCloseEvent)));
        Check("the shell leaves the window", closes: true, _ =>
        {
            host.Content = null;
            Pump();
            host.Content = mobile;
        });
        Check("Settings and back", closes: false, _ =>
        {
            Tap("Settings");
            Pump();
            mobile.FindControl<Control>("SettingsOverlay")!.IsVisible = false;
        });
        Check("Notifications and back", closes: false, _ =>
        {
            Tap("Notifications");
            Pump();
            mobile.FindControl<Control>("NotificationsOverlay")!.IsVisible = false;
        });
        NavClick(mobile, "NavStream");
    }

    private static void PivotTo(StorageMobileView storage, string tab)
    {
        var button = storage.FindControl<RadioButton>(tab)!;
        button.IsChecked = true;
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }
}

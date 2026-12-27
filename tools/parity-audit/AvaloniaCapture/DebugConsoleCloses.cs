using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Daqifi.Desktop.View;
using Daqifi.Desktop.ViewModels;

internal static partial class AvaloniaCapture
{
    // ---- Desktop: the app ends when the user closes the main window with the Debug Console open ----
    //
    // The app ends when its last window closes. The console is a window with no owner, so it stayed, and
    // the app with it: a console of an app with no main window. This check opens the console with the real
    // command, closes the main window as its X does, and asks for the exit of the app. It must be the last
    // check, because the app ends. It saves no screen.
    private static void CheckDebugConsoleCloses(ClassicDesktopStyleApplicationLifetime desktop)
    {
        const string name = "debug-console-closes";
        var main = desktop.MainWindow!;
        // The windows of the checks before this one. A firmware dialog in the middle of an upload does not
        // close, so each window gives up its view model first.
        foreach (var window in desktop.Windows.Where(w => w != main).ToList())
        {
            window.DataContext = null;
            window.Close();
        }
        var exited = false;
        desktop.Exit += (_, _) => exited = true;
        desktop.ShutdownMode = ShutdownMode.OnLastWindowClose; // the mode of the app; this harness uses another one
        ((DaqifiViewModel)main.DataContext!).OpenDebugWindowCommand.Execute(null);
        Pump();
        var opened = desktop.Windows.OfType<DebugWindow>().Any();
        main.Close();
        PumpUntilShort(() => exited);

        var left = string.Join(", ", desktop.Windows.Select(w => w.GetType().Name));
        var ok = opened && exited && left.Length == 0;
        if (!ok) { _failed = true; }
        Console.WriteLine($"[{(ok ? "OK" : "FAIL")}]{(ok ? "  " : "")} {name}: console opened={opened}, " +
                          $"app ended={exited}, windows left: {(left.Length == 0 ? "none" : left)}");
    }
}

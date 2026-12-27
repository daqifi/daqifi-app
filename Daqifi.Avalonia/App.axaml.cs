using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace Daqifi.Avalonia;

/// <summary>
/// Avalonia application bootstrap. The ported upstream App logic
/// (Daqifi.Desktop.App: logging, Sentry, migrations, main window wiring)
/// lands here as its apply-plan steps close.
/// </summary>
public partial class App : Application
{
    public override void Initialize()
    {
        Services.StartupTimeline.Mark("App.Initialize");
        // Before any view loads: every window uses these icons, whichever host started it.
        Services.AppIcons.EnsureRegistered();
        Services.ToolTipRules.Apply();
        AvaloniaXamlLoader.Load(this);
        Services.StartupTimeline.Mark("App.axaml loaded");
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // macOS always draws an application menu, and the one Avalonia attaches for us
            // titles its first item "About Avalonia". Naming the app there is the same
            // identity concern as Name in App.axaml and the .app bundle (#108). Ordering
            // against Initialize is not load-bearing — the exporter picks the edit up either
            // way (checked both) — so this sits with the other identity wiring.
            Services.MacApplicationMenu.Install(this);

            // Windows: every title bar gets the small traces glyph instead of the launcher
            // icon's muddy 16px frame; the taskbar keeps the full icon (#492).
            Services.WindowsTitleBarIcon.Install();

            // Linux: a dialog keeps the keyboard after a click on the window behind it (#1430).
            Services.LinuxModalDialogs.Install();

            // Absorption seam: the ported Daqifi.Desktop.App startup host owns DI, database
            // migration, exception hooks, and MainWindow creation (upstream WPF OnStartup);
            // this bootstrap only hands it the desktop lifetime.
            Daqifi.Desktop.App.Initialize(desktop);

            // macOS: File, Edit, Window and Help after the application menu (#804). The main
            // window exists now: Initialize creates and shows it before it returns.
            if (desktop.MainWindow is { } mainWindow)
            {
                Services.MacApplicationMenu.InstallMenuBar(this, mainWindow);
            }
            desktop.Exit += (_, _) => Daqifi.Desktop.App.OnExit();
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
        {
            // Mobile heads (Android/iOS, the five-platform goal) boot the
            // navigation shell — the desktop absorption host is desktop-only
            // (serial/WMI transports, firmware/HID services); mobile is WiFi/TCP
            // per the recorded DIV-UI-003 divergence and its UI ports
            // incrementally. InitializeMobile builds the MINIMAL DI the shared
            // pane ViewModels need (an IDbContextFactory<LoggingContext> at the
            // app-private SQLite path) so the projected Channels/Profiles panes
            // construct instead of throwing; MobileMainView then hosts the live
            // stream view plus the projected panes (Storage/Channels/Profiles).
            Daqifi.Desktop.App.InitializeMobile();
            Services.StartupTimeline.Mark("mobile host started");
            singleView.MainView = new Views.MobileMainView();
            Services.StartupTimeline.Mark("MobileMainView built");
        }

        base.OnFrameworkInitializationCompleted();
    }
}

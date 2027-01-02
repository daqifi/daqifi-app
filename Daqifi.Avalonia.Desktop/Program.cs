using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Assistant;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.UpdateVersion;
using Velopack;

namespace Daqifi.Avalonia;

internal static class Program
{
    // Avalonia configuration, don't remove; also used by the visual designer.
    [STAThread]
    public static void Main(string[] args)
    {
        // An update of this install is under way, and the updater would close this copy with
        // whatever it does (#509), so it stops here, before any work starts. First, and apart from
        // any updater setup below, which can fail: the note is all it needs. Hook runs pass.
        var isAssistant = args.Contains(AssistantEndpoint.Argument, StringComparer.Ordinal);
        if (PendingUpdateCheck(args) is { } pending)
        {
            if (isAssistant) { Console.Error.WriteLine(pending.Message); }
            else { SayUpdateInProgress(pending.Message); }
            return;
        }

        // No window and no update for this one: an AI assistant started it, to reach the app that runs.
        if (isAssistant)
        {
            AssistantProgram.RunAsync().GetAwaiter().GetResult();
            return;
        }

        // Before anything else: Velopack re-invokes the exe with hook arguments during install,
        // update and uninstall, and handles and exits those itself (#343).
        //
        // No auto-apply: by default a downloaded update that was not installed (say, its UAC prompt
        // was declined) is applied at the next launch. For an install for all users that is an
        // unexplained administrator prompt before the window opens, on every launch, for a user
        // who may not be able to approve it. Updates install only when the user clicks Install.
        //
        // Guarded like the service below. Run() builds Velopack's locator, which creates its
        // package folder (%LocalAppData%\<packId> for an install for all users, /var/tmp/velopack
        // on Linux) with no catch of its own, so a folder this user cannot write would otherwise
        // stop the app before its window opens.
        if (!TryRunVelopack(args))
        {
            return;
        }

        LeaveInstallFolder();
        if (OperatingSystem.IsWindows()) { AnswerTheProxyOfWindows(); }
        Daqifi.Desktop.App.ReportCrashes();

        if (OperatingSystem.IsMacOS()) { MacDisplay.WaitUntilOn(); }

        if (OperatingSystem.IsLinux()) { Services.PlatformKeepAwake.Current = new LinuxSleep().Set; }

        // Before the views: the alarms of the signal lab show a switch only for what is here.
        AlarmSignaler.Current = DesktopAlarmSignaler.Create();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // True to carry on starting the app. Updates are never worth failing startup over: on any
    // failure the app runs on with the default unsupported update service, and offers none.
    // Too early for AppLogger, hence Trace.
    private static bool TryRunVelopack(string[] args)
    {
        try
        {
            var velopack = VelopackApp.Build().SetAutoApplyOnStartup(false);
            if (OperatingSystem.IsWindows())
            {
                // Reaches only the profile of the user that runs the uninstall (#747, #948). For the
                // download folder, the start-up removal below is the main fix.
                velopack.OnBeforeUninstallFastCallback(_ => VelopackAppUpdateService.RemoveUninstallLeftovers());
            }

            velopack.Run();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"Velopack startup failed: {ex}");
            // A hook invocation (install, update, uninstall) that failed must still exit rather
            // than open a window in the middle of the installer.
            return !args.Any(a => a.StartsWith("--veloapp-", StringComparison.OrdinalIgnoreCase));
        }

        // Run() has just made %LocalAppData%\<packId> again for an install for all users, with a
        // copy of Update.exe in it, and an earlier update left its download there. Nothing removes
        // it at uninstall, so it goes now, unless a downloaded update waits (#747). In the
        // background, so that a locked Update.exe does not delay the window. Velopack's lock keeps
        // it apart from a download.
        _ = Task.Run(() => VelopackAppUpdateService.RemoveDownloadFolder(keepWaitingUpdate: true));

        try
        {
            AppUpdates.Current = new VelopackAppUpdateService();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"Update service unavailable: {ex}");
        }

        return true;
    }

    // The Start menu shortcut starts DAQiFi in {root}\current. Every program that DAQiFi starts
    // inherits that working directory and keeps the folder open, and Windows then cannot move it,
    // so an update fails while, say, the browser that Help opened is still open (#1165). The app
    // opens its own links through ExternalLaunch; this covers what Avalonia and libraries start.
    // After Velopack's hooks, so that they run as before, and after the update service read its
    // feed override, which Velopack resolves at once. Windows only: no other platform locks a
    // folder that a process uses, and macOS starts an app in "/".
    private static void LeaveInstallFolder()
    {
        if (!OperatingSystem.IsWindows()) { return; }

        try
        {
            ExternalLaunch.LeaveInstallFolder(VelopackAppUpdateService.InstallRoot());
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"Working directory not changed: {ex}");
        }
    }

    /// <summary>
    /// The proxy of a company can ask who the user is. A browser answers with the Windows sign-in, .NET answers
    /// nothing unless told to, and each update check and firmware download failed with "407". Only the proxy in the
    /// Windows settings gets the answer, and only when it asks by NTLM or Negotiate, which never send the password.
    /// </summary>
    private static void AnswerTheProxyOfWindows()
    {
        try
        {
            HttpClient.DefaultProxy.Credentials = System.Net.CredentialCache.DefaultCredentials;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"Proxy sign-in not set: {ex}");
        }
    }

    /// <summary>
    /// Why this copy must not start now, or <c>null</c> when it can start (#509). Reads the note and
    /// the process list only. Velopack sets <c>VELOPACK_RESTART</c> when its updater starts the app
    /// after an install, and its Run() clears it, so it is read here, first.
    /// </summary>
    private static PendingUpdate? PendingUpdateCheck(string[] args)
    {
        try
        {
            if (!OperatingSystem.IsWindows() || VelopackAppUpdateService.PendingUpdateNote() is not { } note) { return null; }

            var restartedByUpdater = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VELOPACK_RESTART"));
            return note.CheckAtStart(args, restartedByUpdater, WindowsProcesses.Sessions);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"Pending update check failed: {ex}");
            return null;
        }
    }

    // Before the app's own windows exist, so a plain Windows message box. Only Windows leaves the
    // note that leads here.
    private static void SayUpdateInProgress(string message)
    {
        if (OperatingSystem.IsWindows())
        {
            _ = MessageBoxW(IntPtr.Zero, message, "DAQiFi", MB_OK | MB_ICONINFORMATION);
        }
        else
        {
            System.Diagnostics.Trace.WriteLine(message);
        }
    }

    private const uint MB_OK = 0x0;
    private const uint MB_ICONINFORMATION = 0x40;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [SupportedOSPlatform("windows")]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);

    // The class half of every window's X11 WM_CLASS (#1233). It must be the pack ID: vpk writes
    // the AppImage's desktop entry as <packId>.desktop with StartupWMClass=<packId>, and GNOME 45
    // and later show the dock and Alt+Tab icon only from a matched entry. Without this, Avalonia
    // uses the exe name, Daqifi.Avalonia.Desktop, and GNOME shows a gear. The instance half stays
    // the process name; gnome-shell matches StartupWMClass to the instance, then to the class, so
    // the class match is enough. Every Linux package (AppImage, AUR, Flathub) must use this class.
    internal const string LinuxWmClass = "Daqifi.App";

    public static AppBuilder BuildAvaloniaApp()
    {
        Daqifi.Avalonia.Services.AppIcons.EnsureRegistered();
        return AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new X11PlatformOptions { WmClass = LinuxWmClass })
            .WithInterFont()
            .WithMonospaceFallback()
            .LogToTrace();
    }
}

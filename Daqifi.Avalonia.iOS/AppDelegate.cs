using Avalonia;
using Avalonia.iOS;
using Daqifi.Avalonia.Services;
using Foundation;

namespace Daqifi.Avalonia.iOS;

// NOTE: see Program.cs — `Avalonia.*`-qualified names must not be written inside
// this namespace; the usings above are the safe path.

/// <summary>
/// Hosts Avalonia's app-builder customization for the iOS head.
/// </summary>
/// <remarks>
/// Unlike Android — where Avalonia 12 moved the builder hooks off the activity onto
/// <c>AvaloniaAndroidApplication&lt;TApp&gt;</c> — iOS keeps them on the delegate:
/// <c>AvaloniaAppDelegate&lt;TApp&gt;</c> is still generic and still declares
/// <c>CustomizeAppBuilder</c> (verified against the Avalonia.iOS 12.1.1 assembly).
/// So this one type is the iOS analogue of BOTH Android files.
/// <para>
/// No <c>NetworkDiscoveryScope.Current</c> registration here, deliberately. That hook
/// exists to hold an OS resource for the duration of a discovery sweep, and its one
/// implementation is Android's <c>MulticastLock</c> — iOS has no equivalent to hold.
/// iOS gates the same traffic through the Local Network *privacy permission* instead
/// (Info.plist <c>NSLocalNetworkUsageDescription</c>), which is granted by the user
/// once rather than acquired per sweep. Leaving it unset gets the interface's no-op.
/// </para>
/// <para>
/// <c>MobileUsbConnector.Current</c> is likewise left unset: iOS has no USB host path,
/// per recorded divergence DIV-UI-003. <c>IsAvailable =&gt; Current is not null</c> makes
/// the mobile shell hide the affordance for free.
/// </para>
/// </remarks>
[Register("AppDelegate")]
public partial class AppDelegate : AvaloniaAppDelegate<App>
{
    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        // Register the Material Design icon pack so `i:Icon` (the mdi-* glyphs the
        // mobile landscape shell reuses from the desktop nav rail) renders on iOS.
        Daqifi.Avalonia.Services.AppIcons.EnsureRegistered();
        // The export writer's way into a picked folder outside the sandbox, so that Export all
        // creates its file without replacing one (review of PR #603). Read only when an export
        // creates its file, so the position here is not load-bearing.
        Daqifi.Avalonia.Services.ScopedFolderAccess.Current = new BookmarkScopedFolderAccess();
        // The share sheet for a logged session (#1019). Here, before any view exists, because the
        // Share buttons' visibility is read when the Logged Data view binds.
        Daqifi.Avalonia.Services.FileSharer.Register(new ActivitySheetFileSharer());
        // The sound and the notification of a signal lab alarm.
        Daqifi.Avalonia.Services.AlarmSignaler.Current = new LocalNotificationAlarmSignaler();
        // Background time for a running stream, so a short switch to another app does not
        // suspend it (#981).
        StreamingBackgroundTime.Attach();
        // No automatic screen lock during a stream, an import or an export: a lock suspends the app.
        AutomaticLock.Attach();
        return base.CustomizeAppBuilder(builder)
            .WithInterFont()
            .WithMonospaceFallback()
            // The iOS text size (#1120). After setup, because it writes into the application's
            // resources, and before the first view, so the first frame already has the size.
            .AfterSetup(_ => DynamicType.Attach());
    }
}

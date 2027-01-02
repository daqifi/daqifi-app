using Daqifi.Desktop.Common.Loggers;
using Android.App;
using Android.Content;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Daqifi.Avalonia.Services;

namespace Daqifi.Avalonia.Android;

// NOTE: never write `Android.*`-qualified names inside this namespace — the enclosing
// `Daqifi.Avalonia.Android` namespace shadows the `Android` root namespace; unqualified
// names resolved via the usings above are safe.

/// <summary>
/// Hosts Avalonia's app-builder customization for the Android head.
/// </summary>
/// <remarks>
/// Avalonia 12 moved the builder hooks off the activity: <c>AvaloniaMainActivity</c> is now
/// non-generic and declares only <c>OnResume</c>/<c>OnDestroy</c>, while
/// <c>CreateAppBuilder</c>/<c>CustomizeAppBuilder</c> live on
/// <see cref="AvaloniaAndroidApplication{TApp}"/> (verified by reflection against
/// Avalonia.Android 12.0.5). The application object also outlives any single activity, which is
/// the correct scope for process-wide registrations like the icon provider — registering it per
/// activity would re-run on every recreation.
/// <para>
/// It is also the only place a registration can be made ahead of the view tree. Avalonia 12
/// builds every view from this object's <c>OnCreate</c> (<c>InitializeAppLifetime</c> →
/// <c>SetupWithLifetime</c> → <c>App.OnFrameworkInitializationCompleted</c>), and Android calls
/// it before any activity's <c>OnCreate</c>. Measured on a Galaxy A16 (Android 15): this
/// object's <c>OnCreate</c> entered at t+0, <c>MobileShellView</c>'s DataContext was assigned at
/// t+3.024 s, <c>base.OnCreate()</c> returned at t+3.067 s, and <c>MainActivity.OnCreate</c> was
/// not entered until t+3.185 s — 161 ms after the view had already read its bindings. Anything a
/// view reads eagerly, such as a one-way binding over a static, must be registered here and
/// before <c>base.OnCreate()</c>; see <c>OnCreate</c> below (#460).
/// </para>
/// <para>
/// The remaining registrations in <see cref="MainActivity"/> stay there because they are read
/// lazily, not because the activity is the correct scope — see the comment at their call site.
/// </para>
/// </remarks>
[Application]
public class MainApplication : AvaloniaAndroidApplication<App>
{
    public MainApplication(IntPtr javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
#if RECORD_STARTUP_PROFILE
        LogMethodsWithoutAotCode();
#endif
        // The first managed code of a cold start. The process clock places this mark against
        // the system's "Start proc" and "Displayed" lines in logcat (#844).
        var sinceProcessStart = global::Android.OS.SystemClock.UptimeMillis() - global::Android.OS.Process.StartUptimeMillis;
        StartupTimeline.Mark($"MainApplication, {sinceProcessStart} ms after the process started");
    }

#if RECORD_STARTUP_PROFILE
    // Makes the runtime write each method that it must compile on the phone to logcat. Only in the
    // build that records startup.aotprofile: tools/android-startup-profile/README.md.
    private static void LogMethodsWithoutAotCode()
    {
        mono_trace_set_mask_string("aot");
        mono_trace_set_level_string("debug");
    }

    [System.Runtime.InteropServices.DllImport("monosgen-2.0")]
    private static extern void mono_trace_set_level_string(string value);

    [System.Runtime.InteropServices.DllImport("monosgen-2.0")]
    private static extern void mono_trace_set_mask_string(string value);
#endif

    public override void OnCreate()
    {
        // BEFORE base.OnCreate(): base is what runs Avalonia's framework initialization, which
        // constructs MobileMainView → MobileShellView and assigns its DataContext. The USB
        // affordance's visibility is a one-way binding over MobileUsbConnector.IsAvailable, so
        // the connector has to exist by then or the binding latches false and the button never
        // renders — #460, which is exactly what happened while this registration sat in
        // MainActivity.OnCreate, 171 ms too late (measured; see the remarks above).
        //
        // Passing `this` does not retain anything short-lived: AndroidUsbConnector promotes its
        // argument to ApplicationContext (which is this object) and keeps only that plus the
        // UsbManager system service. The base context is attached before OnCreate, so
        // GetSystemService is safe here — unlike in the constructor.
        MobileUsbConnector.Current = new Usb.AndroidUsbConnector(this);
        // The export writer's non-replacing create for a picked Storage Access Framework folder
        // (review of PR #603). Read only when an export creates its file, so the position here is
        // not load-bearing; it sits with the other registrations. Keeps only ApplicationContext.
        var contentFiles = new ContentExclusiveFileCreator(this);
        ExclusiveFileCreator.Current = contentFiles;
        // The folder name the Export all message shows (#1234), read through the same document URI.
        FolderDisplayName.Resolver = contentFiles.TryGetFolderName;
        // The share sheet for a logged session (#1019). Before base.OnCreate() for the reason the USB
        // connector is: the Share buttons' visibility is read when the Logged Data view binds.
        // Keeps only ApplicationContext.
        FileSharer.Register(new Share.AndroidFileSharer(this));
        // The sound and the notification of a signal lab alarm. The switches read it when their view model is made.
        AlarmSignaler.Current = new AndroidAlarmSignaler(this);
        // The WiFi settings button of the first-use guide (#1270). Before base.OnCreate() for the same
        // reason. NEW_TASK, because the application context has no task of its own to start it in.
        WifiSettings.Open = () => StartActivity(
            new Intent(global::Android.Provider.Settings.ActionWifiSettings).AddFlags(ActivityFlags.NewTask));
        // The Java part of Sentry catches the crashes of Android itself, and .NET can't stop them from the shared library.
        PlatformReports.Stop = StopJavaReports;
        ScreenReaderNodes.KeepNames();
        StartupTimeline.Mark("MainApplication.OnCreate: Avalonia start");
        base.OnCreate();
        StartupTimeline.Mark("MainApplication.OnCreate: Avalonia started");
    }

    private static void StopJavaReports()
    {
        var sentry = JNIEnv.FindClass("io/sentry/Sentry");
        try { JNIEnv.CallStaticVoidMethod(sentry, JNIEnv.GetStaticMethodID(sentry, "close", "()V")); }
        finally { JNIEnv.DeleteGlobalRef(sentry); }
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        // Register the Material Design icon pack so `i:Icon` (the desktop nav rail's mdi-* glyphs,
        // reused by the mobile landscape shell) renders on Android too.
        Daqifi.Avalonia.Services.AppIcons.EnsureRegistered();
        return base.CustomizeAppBuilder(builder)
            .WithInterFont()
            .WithMonospaceFallback();
    }
}

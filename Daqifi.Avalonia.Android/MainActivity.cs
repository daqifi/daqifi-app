using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.OS;
using Avalonia.Android;
using Daqifi.Avalonia.Android.Save;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;

namespace Daqifi.Avalonia.Android;

// NOTE: never write `Android.*`-qualified names inside this namespace —
// the enclosing `Daqifi.Avalonia.Android` namespace shadows the `Android`
// root namespace; unqualified names resolved via the usings above are safe.
[Activity(
    Label = "DAQiFi",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@mipmap/ic_launcher",
    MainLauncher = true,
    // SingleTask, not the "standard" default: Avalonia's single-view lifetime owns ONE MainView
    // instance for the process, so a second activity instance builds a second
    // EmbeddableControlRoot that tries to adopt the MainView still parented to the first. That
    // throws InvalidOperationException ("already has a visual parent") on the UI thread and takes
    // the app down — reproduced on a Galaxy A16 / Android 16 by launching a second instance.
    //
    // The default allowed exactly that, and this app hands Android two ways to ask for it: the
    // launcher icon and the streaming foreground-service notification, whose content intent
    // targets this activity. SingleTask makes the "one instance" assumption Avalonia already
    // makes structurally true, so no caller can violate it by passing the wrong intent flags.
    LaunchMode = LaunchMode.SingleTask,
    // FontScale: a change of the system font size reaches OnConfigurationChanged below. Without
    // it Android re-creates the activity, which discarded typed text and the next tap (#865).
    //
    // ScreenLayout and SmallestScreenSize: split screen and pop-up windows. Keyboard to Touchscreen:
    // a Bluetooth or USB keyboard or mouse. Locale and LayoutDirection always change together.
    // Without these, Android re-created the activity during a recording (#1282). Avalonia needs
    // nothing from a new activity for them: it lays out again when its surface changes size.
    //
    // Density is NOT here, on purpose. Avalonia 12.2.1 reads the scale only when its surface is
    // created or changes size (InvalidationAwareSurfaceView.CacheSurfaceProperties). A new display
    // size while the app is visible, for example next to Settings in split screen, changes neither,
    // so the app would keep the old scale. Android re-creates the activity for it; see OnDestroy.
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode
                           | ConfigChanges.FontScale
                           | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize
                           | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden
                           | ConfigChanges.Navigation | ConfigChanges.Touchscreen
                           | ConfigChanges.Locale | ConfigChanges.LayoutDirection)]
// Avalonia 12: AvaloniaMainActivity is non-generic and no longer carries the builder hooks —
// the app type and CustomizeAppBuilder moved to AvaloniaAndroidApplication<TApp>. See MainApplication.
public class MainActivity : AvaloniaMainActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        // Register the platform discovery scope so the mobile shell's WiFi scan holds the
        // MulticastLock — without it Android power-save-filters the broadcast replies and
        // discovery silently finds nothing.
        //
        // This is NOT ahead of Avalonia's view load, and nothing in this method can be. Measured
        // on a Galaxy A16 (#460): under Avalonia 12 the framework builds the entire view tree
        // from MainApplication.OnCreate, and MobileShellView's DataContext was assigned 161 ms
        // before this method was even entered. An earlier version of this comment claimed the
        // opposite and was the stated reason the USB connector lived here; that registration has
        // moved to MainApplication, the only place in this process that genuinely does run
        // first.
        //
        // The discovery scope stays because nothing reads it during view construction: its one
        // consumer calls NetworkDiscoveryScope.Enter() at scan time, when the user taps Scan —
        // long after this line. Keep that true. A new consumer that reads it eagerly, through a
        // binding or a field initializer, reintroduces #460 in a different pane.
        //
        // Passing `this` does NOT retain the activity: each constructor promotes its argument to
        // ApplicationContext and keeps only that plus a system service (WifiManager), so leaving
        // this static set across an activity destroy+recreate cannot pin a dead MainActivity.
        NetworkDiscoveryScope.Current = new MulticastDiscoveryScope(this);
        // Once for the process: it follows the list of connected boards.
        BoardNetwork.Current ??= new WifiBoardNetwork(this);
        // Run a foreground service whenever a device is connected, so an acquisition is not
        // torn down when the app leaves the screen. Attached here rather than in
        // MainApplication only for consistency with the registration above; the coordinator
        // promotes to ApplicationContext and is idempotent across activity recreation. Like the
        // discovery scope it is read lazily — off ConnectionManager's change notification — so
        // the ordering above does not reach it.
        ForegroundServiceCoordinator.Attach(this);
        // Before the first frame, so the first frame already has the user's text size (#865).
        FontScale.ApplyToApplication(Resources?.Configuration?.FontScale ?? 1f);
        StartupTimeline.Mark("MainActivity.OnCreate");
        base.OnCreate(savedInstanceState);
        StartupTimeline.Mark("MainActivity.OnCreate: view attached");
        ScreenReaderNodes.Correct(this);

        // Avalonia's TopLevel, built in base.OnCreate, sets the window background to white
        // (Avalonia.Android TopLevelImpl.SetTransparencyLevelHint). That white shows wherever the
        // dark Avalonia surface does not reach: in landscape, a full-height band along the display
        // cutout on Android 14 and earlier (#357). Put the app's own surface colour back.
        Window?.SetBackgroundDrawableResource(Resource.Color.daqifi_surface);

        RequestNotificationPermissionIfNeeded();
    }

    /// <summary>
    /// False while the user cannot see the app: Home, another app, or the screen is off. In split
    /// screen the app is started, and so on screen, also when the other app has the focus.
    /// </summary>
    internal static bool IsOnScreen { get; private set; }

    protected override void OnStart()
    {
        base.OnStart();
        IsOnScreen = true;
        // The app shows the same text on Live Graph and on the Notifications page.
        RecordingAlert.Cancel(this);
    }

    protected override void OnStop()
    {
        IsOnScreen = false;
        base.OnStop();
    }

    /// <summary>Avalonia's pickers start their system pages here. The save page needs a correction (#1341).</summary>
    public override void StartActivityForResult(Intent? intent, int requestCode)
    {
        AndroidSaveRequest.CorrectTypes(intent);
        base.StartActivityForResult(intent, requestCode);
    }

    public override void OnConfigurationChanged(Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        // Rescales the text in place; the views read the sizes through DynamicResource (#865).
        FontScale.ApplyToApplication(newConfig.FontScale);
    }

    protected override void OnDestroy()
    {
        // For a configuration change that the list above does not have, Android makes the next
        // activity at once, and Avalonia attaches the same view to it. The view must then keep its
        // device and its recording (#1282). base.OnDestroy detaches the view before it returns.
        MobileShellView.KeepOnDetach = IsChangingConfigurations;
        try
        {
            base.OnDestroy();
        }
        finally
        {
            MobileShellView.KeepOnDetach = false;
        }
    }

    /// <summary>
    /// Asks for POST_NOTIFICATIONS on API 33+ so the connected-device notification is visible.
    /// </summary>
    /// <remarks>
    /// Nothing depends on the answer: the foreground service runs and streaming keeps its
    /// background exemption either way, and a denial only hides the notification. It is
    /// requested here rather than at connect time because a Service cannot raise a permission
    /// prompt, and routing one back through the active activity would add lifecycle
    /// bookkeeping for a prompt the user can ignore with no functional loss.
    /// </remarks>
    private void RequestNotificationPermissionIfNeeded()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33)) { return; }

        const string permission = global::Android.Manifest.Permission.PostNotifications;
        if (CheckSelfPermission(permission) == Permission.Granted) { return; }

        // Android offers a rationale after an explicit denial, but not after dismissal.
        // Notifications are optional, so respect the refusal on subsequent launches (#1079).
        // The user can still enable them in Android Settings.
        if (ShouldShowRequestPermissionRationale(permission)) { return; }

        RequestPermissions([permission], 0);
    }
}

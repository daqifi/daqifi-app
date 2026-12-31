using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Device.Discovery;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Firmware;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.SerialDevice;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.View;
using Daqifi.Desktop.ViewModels;

// Parity-audit screenshot harness for the Avalonia port. Boots the REAL
// Daqifi.Avalonia app headless (Skia backend, no display) via the app's own DI
// bootstrap, then captures faithful PNGs of every desktop pane/drawer, the
// mobile shell in both orientations, and the modal dialogs. DAQIFI_TEST_MODE=1
// suppresses modal dialogs and skips hardware discovery; DAQIFI_DATA_DIR isolates
// the DB/logs to a throwaway dir.
//
// Usage:  AvaloniaCapture <output-dir>
// The output dir receives desktop-*.png, mobile-*.png and dialog-*.png. See ../README.md.

internal static partial class AvaloniaCapture
{
    private static string _outDir = "";
    private static bool _failed;   // any [FAIL] → non-zero exit so run.sh aborts the pipeline

    // PARITY_SCREENS_ONLY=1: take the screens and leave out the layout checks that save none. The
    // checks are most of a run (about 230 s of 245 s), and their answer does not differ between two
    // runs of one build, so CI repeats only the screens on its Mac. Its Linux job runs everything.
    private static readonly bool _screensOnly =
        Environment.GetEnvironmentVariable("PARITY_SCREENS_ONLY") == "1";

    // Every screen this harness is contracted to produce. Checked at the end of the run, and
    // that check is the point: without it a MISSING screen is the quietest possible failure.
    // Several capture sites can decline to fire without anything going wrong on the surface —
    // SweepDrawer prints [SKIP] when a VM property is gone, NavClick prints [SKIP] when a named
    // button is gone, and the mobile settings overlay was simply skipped in silence when the
    // named control was absent — and none of those set the failure flag. A screen dropped that
    // way then disappears from every downstream comparison too: the run-to-run determinism
    // check compares whatever both runs contain, so a consistently absent screen reads as a
    // clean "17/17 byte-identical" rather than as an incomplete capture. A gate that quietly
    // shrinks its own scope is worse than no gate, because it is believed.
    //
    // Adding a screen means adding its name here. That is deliberate: this list is the
    // contract, and the failure it produces when the two drift apart is the whole feature.
    private static readonly string[] ExpectedScreens =
    [
        "desktop-1-livegraph",
        "desktop-2-loggeddata",
        "desktop-3-channels",
        "desktop-4-devices",
        "desktop-5-profiles",
        "desktop-6-settings-drawer",
        "desktop-7-notifications-flyout",
        "desktop-8-livegraph-settings-flyout",
        "desktop-9-summary-flyout",
        // The same nine desktop screens at the window's own declared minimum size
        // (MainWindow.axaml: MinWidth=720 MinHeight=480), which is the size a user can
        // actually drag the window down to and the size at which clipping and overlap
        // happen. Read off the window rather than restated here — see MinimumWindowSize.
        "desktop-min-1-livegraph",
        "desktop-min-2-loggeddata",
        "desktop-min-3-channels",
        "desktop-min-4-devices",
        "desktop-min-5-profiles",
        "desktop-min-6-settings-drawer",
        "desktop-min-7-notifications-flyout",
        "desktop-min-8-livegraph-settings-flyout",
        "desktop-min-9-summary-flyout",
        "mobile-portrait-1-stream",
        "mobile-portrait-2-channels",
        "mobile-portrait-3-storage",
        "mobile-portrait-4-profiles",
        "mobile-portrait-5-settings",
        "mobile-landscape-1-stream",
        "mobile-landscape-2-channels",
        "mobile-landscape-3-storage",
        "mobile-landscape-4-profiles",
        // The Logged Data pane's DEVICE LOGS tab, in each of the five empty states
        // DeviceLogsView.axaml carries. The desktop sweep above never reaches any of them: the
        // pane opens on APP LOGS and nothing switched the tab, so that whole view was outside the
        // gate while #276 restyled three of its five states (#280). Captured once at DesktopSize
        // rather than twice — see CaptureDeviceLogs.
        "devicelogs-1-no-device",
        "devicelogs-2-no-files",
        "devicelogs-3-no-sd-card",
        "devicelogs-4-device-busy",
        "devicelogs-5-sd-card-error",
        // Dialogs. One name per seeded state, defined in DialogScreens() — keep the two lists
        // in step, which VerifyExpectedScreens enforces in both directions.
        "dialog-connect-wifi-scanning",
        "dialog-connect-usb-idle",
        "dialog-connect-usb-error",
        "dialog-connect-usb-nothing",
        "dialog-connect-manual-usb-error",
        "dialog-export-configure",
        "dialog-export-failed",
        "dialog-firmware-uploading",
        "dialog-firmware-close-refused",
    ];

    // Names actually written, recorded by Capture only after the file is confirmed non-empty.
    private static readonly HashSet<string> _captured = new(StringComparer.Ordinal);

    [STAThread]
    public static void Main(string[] args)
    {
        var requestedOutDir = args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "out");

        var desktop = new ClassicDesktopStyleApplicationLifetime
        {
            Args = args,
            ShutdownMode = ShutdownMode.OnExplicitShutdown,
        };
        try
        {
            // Setup lives inside the try so any path error (a bad output-dir arg, GetFullPath on a
            // malformed value) reports the same "[FAIL]" + exit-1 controlled failure as a boot crash,
            // instead of an uncaught throw that bypasses the harness's diagnostic in a CI/tooling run.
            // That is why the resolution below is HERE and not up beside the argument parse: on a
            // malformed path GetFullPath throws, and outside this block it would take the process
            // down with a raw stack trace instead of the harness's diagnostic.
            //
            // Resolve ONCE and use the resolved path for everything after, including the closing
            // "done ->" line (#74).
            _outDir = Path.GetFullPath(requestedOutDir);
            Console.WriteLine($"[INFO] output directory: {_outDir}");
            if (_screensOnly) { Console.WriteLine("[INFO] PARITY_SCREENS_ONLY=1: no layout checks in this run"); }

            Directory.CreateDirectory(_outDir);

            Environment.SetEnvironmentVariable("DAQIFI_TEST_MODE", "1");
            // Isolate all app data (DB + logs) into a throwaway dir under the run's own output dir, so
            // a capture never reads or migrates the developer's real DAQiFiDatabase.db (#18:
            // DAQIFI_DATA_DIR override). Kept under _outDir (rather than the system temp) because it
            // goes away with the output. Must be set before the app bootstrap first touches
            // AppDataPaths below. Already absolute: _outDir is resolved at the top, and the app
            // requires an absolute override to place the DB unambiguously rather than against
            // whatever cwd it inherits.
            Environment.SetEnvironmentVariable(
                "DAQIFI_DATA_DIR", Path.Combine(_outDir, ".appdata"));
            Daqifi.Avalonia.Services.AppIcons.EnsureRegistered();

            BuildAvaloniaApp().SetupWithLifetime(desktop);
            Console.WriteLine("[OK]   App boot completed");
        }
        catch (Exception ex)
        {
            // Print the FULL exception chain (ToString), not just Message. A bad DAQIFI_DATA_DIR now
            // arrives as a plain InvalidOperationException from App.Initialize's
            // AppDataPaths.ThrowIfDataDirectoryUnusable gate, so the actionable message — the env var
            // name and the offending value — is already on TOP (#127; before that it was a
            // doubly-wrapped TypeInitializationException whose own Message said only "The type
            // initializer for ... threw"). ToString() is still what prints the underlying filesystem
            // error beneath it, and it is what keeps every OTHER boot failure legible here.
            Console.WriteLine($"[FAIL] App boot: {ex}");
            Environment.ExitCode = 1;
            return;
        }

        try
        {
            RequireThemePinnedDark();
            CaptureDesktop(desktop.MainWindow);
            CaptureMobile();
            // After both sweeps, and that ordering is the conservative one rather than a
            // preference. This phase drives the same MainWindow CaptureDesktop does and it POSES
            // the Logged Data pane's view-model — a selected device, an SD card state — so running
            // it earlier would put the desktop and mobile screens downstream of state their
            // baselines were never recorded with. Nothing after it reads that view-model: the
            // mobile Storage pane constructs its own DeviceLogsViewModel
            // (StorageMobileView.axaml.cs), and every dialog below builds its own out of DI.
            CaptureDeviceLogs(desktop.MainWindow);
            // LAST, and deliberately so. Every dialog here builds a real view-model, and those
            // constructors touch process-global state the other two phases read (the connection
            // manager's duplicate-device handler, its firmware-in-progress event). Running the
            // dialogs after both existing phases is what keeps the eighteen committed screens a
            // function of exactly the sequence that produced their baselines — the run order is
            // part of what a byte-identity manifest is measuring.
            CaptureDialogs();
            if (!_screensOnly)
            {
                CheckFirmwareBusyCover(); // BusyCoverBlocksInput.cs (#1404)
                // After the dialogs, so that no screen above is downstream of the posed notice.
                CheckRecordingNoticeFits(desktop.MainWindow);
                CheckRecordingShowsOnEveryPane(desktop.MainWindow);
                CheckDesktopQuestions(desktop.MainWindow); // QuestionsHoldInput.cs (#1425)
                CheckDesktopToolTips(desktop.MainWindow); // ToolTipsClearOfPointer.cs (#1460)
            }
            VerifyExpectedScreens();
            if (!_screensOnly) { CheckDebugConsoleCloses(desktop); } // DebugConsoleCloses.cs; the last one, because the app ends
        }
        finally
        {
            // Deterministic teardown: fire desktop.Exit so the app's Exit-wired
            // cleanup (e.g. AppLogger shutdown) runs, instead of leaving it to
            // process exit. We drive the lifetime on this thread (never Start), so
            // Shutdown can be called directly; pump once to let Exit handlers run.
            try { desktop.Shutdown(); Pump(); }
            catch (Exception ex) { Console.WriteLine($"[WARN] shutdown: {ex.Message}"); }
        }

        Environment.ExitCode = _failed ? 1 : 0;
        Console.WriteLine($"done -> {_outDir}");
    }

    private static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<Daqifi.Avalonia.App>()
            .UseSkia()
            // Avalonia 12 decoupled text shaping from the renderer, so an explicit UseSkia() no
            // longer brings a shaper with it. Without this the capture renders without shaped text —
            // which a build cannot catch, and which would silently corrupt every parity montage this
            // tool exists to produce. The desktop head is unaffected: UsePlatformDetect wires it up.
            .UseHarfBuzz()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .WithInterFont()
            .WithMonospaceFallback();
        // The plot draws its texts with the font of the computer. A Linux computer can have any, and
        // the wide DejaVu Sans of GitHub's machines left no room for the traces next to 16 names on a
        // small phone. So a layout check on Linux uses the app's own font there too.
        return OperatingSystem.IsLinux()
            ? builder.With(new FontManagerOptions
            {
                DefaultFamilyName = "fonts:Inter#Inter",
                FontFamilyMappings = new Dictionary<string, FontFamily> { ["Consolas"] = new("avares://Daqifi.Avalonia/Assets/Fonts#DejaVu Sans Mono") },
            })
            : builder;
    }

    /// <summary>
    /// Fails the run unless the app is still pinned to the Dark theme variant.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every hash in the committed manifest is a DARK rendering, and nothing else in this repo
    /// says so. The pin is one attribute — <c>RequestedThemeVariant="Dark"</c> on
    /// <c>App.axaml</c>'s <c>Application</c> — and deleting it does not break the build, does not
    /// fail a test, and does not change how the app looks on a dark-mode desktop. It changes how
    /// the app looks on a LIGHT-mode one, because the variant then follows the platform.
    /// </para>
    /// <para>
    /// Measured on this harness (#253), which runs on a headless platform that reports
    /// <c>Light</c>: with the pin removed the capture is byte-identical to one taken with
    /// <c>ThemeVariant.Light</c> forced, and <b>10 of the 25 screens the manifest then listed
    /// changed</b> — the two flyouts with stock inputs in them, three dialogs, and five mobile
    /// screens. Those are the surfaces built from Fluent's own control chrome rather than from
    /// the app's <c>DesignTokens.axaml</c> brushes, and Fluent's chrome is the half of the app
    /// that has a light variant. The app's own tokens have none: <c>DesignTokens.axaml</c> ships
    /// <c>Dark</c> and <c>Default</c> carrying identical dark values and no <c>Light</c>
    /// dictionary at all, so the result is a hybrid — light controls on dark panels — that no
    /// user can reach while the pin is in place, and that every user on a light-mode desktop
    /// would get the moment it is not.
    /// </para>
    /// <para>
    /// So this is the whole of what a light-theme check can honestly assert here, and it is
    /// worth more than ten more PNGs would be: baselining that hybrid would freeze an
    /// unreachable rendering as "correct", while this catches the one edit that makes it
    /// reachable, for no screens and no run time. If the app ever grows a real light variant —
    /// a <c>Light</c> dictionary and a way for a user to select it — this is the assert to
    /// replace with light captures, and the ten screens above are the ones that will move.
    /// </para>
    /// </remarks>
    private static void RequireThemePinnedDark()
    {
        var app = Application.Current;
        if (app is null)
        {
            _failed = true;
            Console.WriteLine("[FAIL] theme: Application.Current is null, so the variant every " +
                              "screen below is captured in cannot be established");
            return;
        }

        var requested = app.RequestedThemeVariant;
        var actual = app.ActualThemeVariant;
        // Reported for context rather than asserted: it is a property of the HOST, and the whole
        // point of the pin is that the app ignores it. Headless answers Light, which is why a
        // dropped pin shows up here at all.
        var platform = app.PlatformSettings?.GetColorValues().ThemeVariant.ToString() ?? "(unknown)";
        Console.WriteLine($"[INFO] theme: RequestedThemeVariant={Describe(requested)}, " +
                          $"ActualThemeVariant={Describe(actual)}, platform reports {platform}");

        if (Equals(requested, ThemeVariant.Dark) && Equals(actual, ThemeVariant.Dark))
        {
            Console.WriteLine("[OK]   theme pinned to Dark; every screen below is a Dark rendering");
            return;
        }

        _failed = true;
        Console.WriteLine(
            $"[FAIL] theme: the app is not pinned to Dark (requested {Describe(requested)}, " +
            $"actual {Describe(actual)}). App.axaml sets RequestedThemeVariant=\"Dark\" and the " +
            "committed baselines are all Dark renderings, so either that pin was removed - in " +
            "which case the app now follows the host, and on a light-mode host 10 of these " +
            "screens render Fluent's light control chrome over the app's dark panels - or the " +
            "app grew a real light variant, in which case this check and the baselines both " +
            "need rethinking. Neither is a harness problem.");
    }

    // ThemeVariant.Default renders as an empty string, which reads as a missing value in a log
    // line rather than as the answer it is.
    private static string Describe(ThemeVariant? variant) =>
        variant?.ToString() is { Length: > 0 } text ? text : "Default";

    // The size every desktop screen has been captured at since this harness existed. Not the
    // app's own default (the view-model's Width/Height binding supplies that) - a fixed capture
    // size is what makes the bytes reproducible.
    private static readonly (int Width, int Height) DesktopSize = (1440, 900);

    // ---- Desktop: the one MainWindow, swept across tabs + drawers via VM props ----
    private static void CaptureDesktop(Window? main)
    {
        if (main is null) { _failed = true; Console.WriteLine("[FAIL] MainWindow null"); return; }
        var vm = main.DataContext;
        if (vm is null) { _failed = true; Console.WriteLine("[FAIL] MainWindow.DataContext null"); return; }

        main.SizeToContent = SizeToContent.Manual;
        SweepDesktop(main, vm, "desktop", DesktopSize);

        // The same sweep again at the window's own declared minimum (#253). Until this existed a
        // green visual gate said "the dark theme at 1440x900 did not change", which is a much
        // narrower claim than the gate looks like it is making: clipping and overlap happen at
        // the SMALL end, and nothing here had ever rendered the app there. The minimum is the
        // one other size the app itself names, so it is the one other size worth pinning - any
        // other number would be the harness inventing a viewport and gating its own choice.
        var minimum = MinimumWindowSize(main);
        if (minimum is null) { return; }
        SweepDesktop(main, vm, "desktop-min", minimum.Value);

        // Leave the window as the later phases have always found it. Nothing after this captures
        // MainWindow, but the mobile and dialog phases run against a process this one has been
        // mutating, and "put it back" is cheaper than establishing that they do not care.
        Resize(main, DesktopSize.Width, DesktopSize.Height);
    }

    /// <summary>
    /// The minimum window size, read off the window rather than restated here.
    /// </summary>
    /// <remarks>
    /// <c>MainWindow.axaml</c> declares <c>MinWidth="720" MinHeight="480"</c>, and that
    /// declaration is the definition of "minimum window size" for this app - a real platform
    /// window will not go below it, and every layout in the app has to hold there. Reading it
    /// back off the window keeps the capture and the constraint from drifting apart: change the
    /// AXAML and these screens re-render at the new size, which the baseline check then reports
    /// as a change, which is exactly right. Restating 720x480 in this file would let the two
    /// disagree silently, and a capture at a size the app does not name would gate nothing but
    /// the harness's own opinion.
    /// <para>
    /// Avalonia's default for both is 0, not NaN, so an app that declares no minimum arrives
    /// here as 0x0 and fails loudly instead of being captured at a fabricated size.
    /// </para>
    /// </remarks>
    private static (int Width, int Height)? MinimumWindowSize(Window main)
    {
        var width = main.MinWidth;
        var height = main.MinHeight;
        if (!double.IsFinite(width) || !double.IsFinite(height) || width < 1 || height < 1)
        {
            _failed = true;
            Console.WriteLine(
                $"[FAIL] MainWindow declares no usable minimum size (MinWidth={width}, " +
                $"MinHeight={height}), so there is no minimum-size screen to capture. Either " +
                "MinWidth/MinHeight were removed from MainWindow.axaml - in which case the app " +
                "no longer has a minimum and these baselines should go with it - or they moved " +
                "somewhere this cannot see.");
            return null;
        }
        Console.WriteLine($"[INFO] minimum window size, read from MainWindow: " +
                          $"{(int)width}x{(int)height}");
        return ((int)width, (int)height);
    }

    /// <summary>
    /// Captures the five panes and the four drawers at one window size, named
    /// <c><paramref name="prefix"/>-1-livegraph</c> … <c><paramref name="prefix"/>-9-summary-flyout</c>.
    /// </summary>
    private static void SweepDesktop(Window main, object vm, string prefix, (int Width, int Height) size)
    {
        main.Width = size.Width;
        main.Height = size.Height;
        if (!main.IsVisible) { main.Show(); }

        // The end state every screen in this sweep is taken against. Resolved once here, after
        // the window is up so the SplitView's template exists to be read, and threaded through
        // every Capture and Quiesce below - see DesktopPaneAtRest.
        var paneAtRest = DesktopPaneAtRest(main, prefix);

        // A resize relayouts the whole tree, so the first capture of a sweep starts from motion
        // unless something waits for it - the same reason SweepDrawer quiesces after a close.
        Quiesce(main, paneAtRest);

        // Never capture after a navigation that did not happen. Set() returning false means the
        // property is gone or read-only, and the window is therefore still showing the PREVIOUS
        // screen — capturing anyway would write that frame under this screen's name, which is
        // worse than not capturing it: a missing screen is caught by VerifyExpectedScreens, and
        // a mislabelled one passes every check this tool has while quietly lying about what the
        // UI looks like. Skipping the capture converts it into the case that IS caught.
        var tabs = new[] { "livegraph", "loggeddata", "channels", "devices", "profiles" };
        for (var i = 0; i < tabs.Length; i++)
        {
            var name = $"{prefix}-{i + 1}-{tabs[i]}";
            if (!Set(vm, "SelectedIndex", i))
            {
                _failed = true;
                Console.WriteLine($"[SKIP] {name}: SelectedIndex is not writable on the " +
                                  "view-model; not capturing the previous tab under this name");
                continue;
            }
            Capture(name, main, paneAtRest);
            if (prefix == "desktop" && tabs[i] == "channels")
            {
                RequireOpensConnectionDialog(main, name, "ConnectDeviceButtonChannels");
            }
        }

        if (IsAccessibilityAudited($"{prefix}-1-{tabs[0]}")) { RequireTabsSelectableByInvoke(main, vm); }

        if (!Set(vm, "SelectedIndex", 0))
        {
            _failed = true;
            Console.WriteLine("[FAIL] could not return to tab 0 before the drawer sweep; the " +
                              "drawer captures would show the wrong pane behind them");
            return;
        }
        Quiesce(main, paneAtRest);
        SweepDrawer(main, vm, "IsAppSettingsOpen",
                    $"{prefix}-6-settings-drawer", paneAtRest);
        SweepDrawer(main, vm, "IsNotificationsOpen",
                    $"{prefix}-7-notifications-flyout", paneAtRest);
        SweepDrawer(main, vm, "IsLiveGraphSettingsOpen",
                    $"{prefix}-8-livegraph-settings-flyout", paneAtRest);
        SweepDrawer(main, vm, "IsLogSummaryOpen",
                    $"{prefix}-9-summary-flyout", paneAtRest);
    }

    private static void SweepDrawer(
        Window main, object vm, string prop, string name, EndState? paneAtRest)
    {
        if (!Set(vm, prop, true))
        {
            _failed = true;
            Console.WriteLine($"[SKIP] {name}: no writable prop {prop}");
            return;
        }
        Capture(name, main, paneAtRest);
        Set(vm, prop, false);
        // Let the CLOSE finish before the next drawer opens. Set() pumps a fixed number of
        // times, which is enough to get the new content on screen but nowhere near enough to
        // finish an animation — and the last three drawers here are not three panels, they are
        // ONE SplitView (MainWindow.axaml binds IsPaneOpen to IsAnyDrawerOpen over the VM flags), so
        // whatever state a half-finished close left the pane in is the state the next open
        // starts from, and the error accumulates across the sweep.
        //
        // This line and SettleSampleInterval are two DIFFERENT fixes and both are load-bearing.
        // Ablated on macOS, repeat runs of the same binary at the same commit:
        //
        //   neither         (8 runs)   desktop-9-summary-flyout flipped between two encodings,
        //                              4 each way — 6 pixels differing by 1 down the pane's left
        //                              edge column (x=1059, the 1440-380 boundary)
        //   interval only   (10 runs)  desktop-9 holds, but desktop-7-notifications-flyout — the
        //                              FIRST user of that same SplitView — flips instead
        //   both            (12 runs)  18/18 screens byte-identical
        //
        // (This line alone was not measured separately; the interval is what stops the mid-fade
        // case described on SettleSampleInterval, so it is not optional regardless.)
        //
        // The x=1059 flip in that table has the same signature as #201's, which Encode now
        // removes at its source by rendering the tree instead of reading the framebuffer — so
        // this line may well have been masking it rather than fixing it. It stays regardless:
        // the ablation above was not repeated after that change, and "probably redundant now"
        // is not a measurement.
        //
        // The one-pixel flips are sub-perceptual and still exactly the class of difference a
        // visual gate must not manufacture: indistinguishable from a real one-pixel regression,
        // and enough to fail a byte-identity baseline half the time.
        Quiesce(main, paneAtRest);
    }

    // Drive the window to a still frame and throw the frame away. Same settle loop the capture
    // path uses; the point is only the side effect of pumping until nothing moves — and, when
    // the caller hands over an end state, until that end state holds.
    private static void Quiesce(Window w, EndState? endState = null)
    {
        bool settled;
        string? violation;
        // Report rather than stack-trace. Every other capture site funnels its failures through
        // [FAIL] + a non-zero exit, and this one is on the same render path (Encode asserts the
        // window painted its whole surface); an uncaught throw from BETWEEN screens would be the
        // one failure in this tool that arrives as a raw trace.
        try { (_, settled, _, violation) = SettledFrame(w, endState); }
        catch (Exception ex)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] settling between screens: {ex.GetType().Name}: {ex.Message}");
            return;
        }
        if (violation != null)
        {
            // Not fatal HERE, deliberately: nothing was saved, and the capture that follows
            // carries the same end state, so it will refuse to save a frame taken from this
            // state and will fail by name. Saying it here as well is what turns "screen X
            // failed" into "the pane had already not finished closing before screen X started".
            Console.WriteLine($"[WARN] between screens: {endState?.What} did not reach its end " +
                              $"state within {SettleMaxRounds} settle rounds - {violation}");
        }
        else if (!settled)
        {
            // Not fatal — nothing was saved. But a window that will not stop moving between
            // screens means the NEXT capture starts from a moving state, so say so rather
            // than letting it turn into an unexplained difference in someone's diff.
            Console.WriteLine($"[WARN] window still changing after {SettleMaxRounds} settle " +
                              "rounds between screens; the next capture starts from motion");
        }
    }

    // ---- Mobile: the connect-by-IP row must not move when the status text changes (#783) ----
    //
    // With no device the plot card takes the height that the other rows leave, and the status is
    // under the IP row. When the status went from one line (scanning) to two (idle) to three (scan
    // ended, connect error), the card grew or shrank and the IP row moved by a line, so a tap aimed
    // at the box hit the label or the status (seen on a Galaxy A16). The status now keeps a
    // four-line height with no device. This check measures the box in each state, at the A16 size
    // and at a 360 dp phone, and fails the run when it moves. It saves no screen, and it puts the
    // status and the size back so the captures after it are unchanged.
    private static void CheckIpRowHoldsStill(MobileMainView mobile, Window host)
    {
        var shell = mobile.FindControl<MobileShellView>("StreamView");
        var box = shell?.FindControl<TextBox>("ManualIpBox");
        if (shell?.DataContext is not MobileShellViewModel vm || box is null)
        {
            _failed = true;
            Console.WriteLine("[FAIL] ip-row-holds-still: no StreamView view model or no ManualIpBox");
            return;
        }

        var idle = vm.Status;
        string[] states =
        [
            idle,
            "Looking for DAQiFi devices on this WiFi network\u2026",
            MobileShellViewModel.NoDeviceFoundStatus,
            "Could not connect to 192.168.123.234:9760 \u2014 no reply (timeout). Make sure that " +
            "both devices are on the same WiFi network.",
            // The longest connect error: a board that accepted and did not answer (#1262).
            "Could not connect to 192.168.123.234:9760. The device accepted the connection but did " +
            "not answer. Switch the device off and then on, wait 30 s, and connect again.",
            "Could not connect to 192.168.123.234:9760. Close other apps that use it, wait 1 minute, " +
            "and connect again. If nobody uses it or records with it, connect over USB or switch it off and on.",
            "Could not connect to 192.168.123.234:9760. The board did not answer. Wait 30 s and connect " +
            "again. If nobody uses it or records with it, connect over USB or switch it off and on.",
        ];
        foreach (var (width, height) in new[] { (384, 800), (360, 592) })
        {
            Resize(host, width, height);
            var tops = new List<double>();
            foreach (var status in states)
            {
                vm.Status = status;
                Pump();
                tops.Add(box.TranslatePoint(default, host)?.Y ?? double.NaN);
            }
            var still = tops.All(top => !double.IsNaN(top) && Math.Abs(top - tops[0]) < 0.5);
            var report = string.Join(", ", tops.Select(top => top.ToString("0.#", CultureInfo.InvariantCulture)));
            if (!still) { _failed = true; }
            Console.WriteLine($"[{(still ? "OK" : "FAIL")}]{(still ? "  " : "")} ip-row-holds-still " +
                              $"{width}x{height}: IP box top per status (idle, scanning, no device, " +
                              $"connect error, no answer, closed at once, stays silent) = {report}");
        }
        vm.Status = idle;
        Resize(host, 384, 800);
    }

    // ---- Mobile: the device bar shows the whole device name and the firmware (#1020) ----
    //
    // On a Galaxy A16 (384 dp wide) the bar cut "Nyquist 1 E898" and the firmware at the normal
    // text size, and kept six letters of the name at 1.3x. A unit test cannot measure text, so this
    // check poses a connected device on the real shell at 384 x 800, 360 x 740 and 820 x 360 and
    // reads the two lines at 1.0x and 1.3x text. The name must never be cut (it can take two lines),
    // and the firmware must never be cut. The detail line must be whole at 384 x 800 and 1.0x.
    // Elsewhere it can lose the end of the address, because the firmware is first and the Device
    // sheet, which the bar opens, shows the whole address (device-sheet-fits checks that). It saves
    // no screen, and it puts the view model, the text size and the window size back.
    private static void CheckDeviceBarNamesFit(MobileMainView mobile, Window host)
    {
        const string name = "device-bar-names-fit";
        var shell = mobile.FindControl<MobileShellView>("StreamView");
        if (shell?.DataContext is not MobileShellViewModel vm)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no StreamView view model");
            return;
        }

        static bool Cut(TextBlock? block) => block is null || block.TextLayout.TextLines.Any(l => l.HasCollapsed);
        // #1066: at 360 dp and 1.3x the All button covered the rate dropdown and the record
        // switch title was clipped without an ellipsis. Measure the displayed controls together.
        Rect Bounds(Control control) => new(control.TranslatePoint(default, host) ?? default, control.Bounds.Size);

        const string firmware = "FW 3.9.1";
        vm.ConnectedDeviceName = "Nyquist 1 E898";
        vm.ConnectedDeviceDetail = firmware + "  •  192.168.1.30";
        vm.IsConnected = true;
        var ok = true;
        var seen = new List<string>();
        try
        {
            foreach (var (width, height) in new[] { (384, 800), (360, 740), (820, 360), (744, 1133), (1133, 744) })
            {
                Resize(host, width, height);
                foreach (var scale in new[] { 1.0, 1.3 })
                {
                    Daqifi.Avalonia.Services.FontScale.ApplyToApplication(scale);
                    Pump();
                    var shown = shell.GetVisualDescendants().OfType<TextBlock>().Where(b => b.IsEffectivelyVisible).ToList();
                    var nameCut = Cut(shown.FirstOrDefault(b => b.Text == vm.ConnectedDeviceName));
                    var detail = shown.FirstOrDefault(b => b.Text == vm.ConnectedDeviceDetail);
                    var detailCut = Cut(detail);
                    var firmwareWhole = detail is not null && ShownText(detail).StartsWith(firmware, StringComparison.Ordinal);
                    var title = shown.FirstOrDefault(b => b.Text == "Record in this app");
                    var rate = shell.GetVisualDescendants().OfType<ComboBox>().FirstOrDefault(b => b.IsEffectivelyVisible);
                    var actions = shell.GetVisualDescendants().OfType<Button>()
                        .Where(b => b.IsEffectivelyVisible && b.Content is "All" or "None").ToList();
                    var pickerFits = title is not null && title.TextLayout.TextLines.All(l => l.Width <= title.Bounds.Width + 1)
                        && rate is not null && actions.Count == 2 && actions.All(b => !Bounds(b).Intersects(Bounds(rate)));
                    ok &= !nameCut && firmwareWhole && (scale > 1.0 || width < 384 || !detailCut) && pickerFits;
                    seen.Add(string.Create(CultureInfo.InvariantCulture,
                        $"{width}x{height} {scale:0.0}x name {(nameCut ? "cut" : "whole")}, " +
                        $"detail {(detailCut ? "cut" : "whole")}, firmware {(firmwareWhole ? "whole" : "cut")}, picker {(pickerFits ? "fits" : "clipped or overlaps")}"));
                }
            }
        }
        finally
        {
            Daqifi.Avalonia.Services.FontScale.ApplyToApplication(1.0);
            vm.IsConnected = false;
            vm.ConnectedDeviceName = "";
            vm.ConnectedDeviceDetail = "";
            Resize(host, 384, 800);
        }

        if (!ok) { _failed = true; }
        Console.WriteLine($"[{(ok ? "OK" : "FAIL")}]{(ok ? "  " : "")} {name}: {string.Join("; ", seen)} " +
                          "(the name and the firmware must be whole; the detail must be whole at 384x800 1.0x; " +
                          "elsewhere the address can be cut, because the Device sheet shows it whole, see device-sheet-fits)");
    }

    // The text a TextBlock shows: after an ellipsis, only the part before it.
    private static string ShownText(TextBlock block) =>
        string.Concat(block.TextLayout.TextLines.SelectMany(l => l.TextRuns).Select(r => r.Text.ToString()));

    // ---- Mobile: a 16-channel legend at 1.3x text leaves room for the traces (#1020 review) ----
    //
    // The legend does not cut a short channel name (#1020), so it can use fewer, wider columns.
    // Two cases then took all of the plot's height, and LivePlot drew no trace: a device name on two
    // lines in the device row at 640 x 360, and a six-character name ("PWMOUT") at 360 x 740, which
    // made one column of 16 rows. This check streams 16 seeded channels (AI0 to AI15) on the real
    // shell at 1.3x text at the A16's 384 x 800 and at 640 x 360, then renames AI15 to PWMOUT at
    // 360 x 740, and reads LivePlot.TracesHeight. In that order, because the legend's column width
    // only grows while one series list is shown. Then it streams one digital input with no analog one,
    // which was an empty grey box (#1313), and sets of digital inputs with gaps in their numbers: each
    // must have its name in the legend or at its lane (review of PR #1338, LivePlot.NamedLanes). Each
    // analog input must have its name in the legend too, or be counted as "+N more" in a low window (#1351). It
    // saves no screen, and it puts the view model, the text size and the window size back.
    private static void CheckLegendKeepsTraces(MobileMainView mobile, Window host)
    {
        const string name = "legend-keeps-traces";
        var shell = mobile.FindControl<MobileShellView>("StreamView");
        var plot = shell?.FindControl<LivePlot>("Plot");
        if (shell?.DataContext is not MobileShellViewModel vm || plot is null)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no StreamView view model or no Plot");
            return;
        }

        vm.ConnectedDeviceName = "Nyquist 1 E898";
        vm.ConnectedDeviceDetail = "FW 3.9.1  •  192.168.1.30";
        vm.IsConnected = true;
        static ChannelSeries Seeded(string channel, int i)
        {
            var series = new ChannelSeries(channel, 0xFF1976D2, 100);
            for (var k = 0; k < 100; k++) { series.Append(i + Math.Sin(k * 0.1), k * 0.01); }
            return series;
        }
        for (var i = 0; i < 16; i++) { vm.Series.Add(Seeded($"AI{i}", i)); }
        vm.IsStreaming = true;
        var ok = true;
        var seen = new List<string>();
        try
        {
            Daqifi.Avalonia.Services.FontScale.ApplyToApplication(1.3);
            foreach (var (width, height) in new[] { (384, 800), (640, 360), (360, 740) })
            {
                if (width == 360) { vm.Series[15] = Seeded("PWMOUT", 15); }
                Resize(host, width, height);
                Encode(host);   // renders the plot once at this size, which sets TracesHeight
                ok &= plot.TracesHeight >= 1;
                seen.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{width}x{height}{(width == 360 ? " (PWMOUT)" : "")} {plot.TracesHeight:0} px"));
            }

            var redraw = typeof(MobileShellView).GetMethod("RedrawPlot", BindingFlags.Instance | BindingFlags.NonPublic)!;
            foreach (var (analog, digital) in new[] { (0, 1), (0, 14), (4, 4), (16, 14), (4, 0), (16, 0) })
            {
                vm.Series.Clear();
                for (var i = 0; i < analog; i++) { vm.Series.Add(Seeded($"AI{i}", i)); }
                for (var i = 0; i < digital; i++)
                {
                    // DIO1, DIO2, DIO4, DIO5, DIO7, ...
                    var series = new ChannelSeries($"DIO{1 + i + i / 2}", 0xFF1976D2, 100, isDigital: true);
                    for (var k = 0; k < 100; k++) { series.Append(k / 10 % 2, k * 0.01); }
                    vm.Series.Add(series);
                }
                foreach (var (width, height) in new[] { (384, 800), (820, 360), (640, 360), (360, 740), (326, 235), (240, 220), (221, 220) })
                {
                    Resize(host, width, height);
                    // A redraw can ask for a higher plot, and the next one draws it. The last three
                    // sizes are pop-up windows of a Galaxy phone. The two smallest can be too narrow for
                    // the names and a trace, and the plot must say so then.
                    for (var k = 0; k < 5; k++) { redraw.Invoke(shell, [true]); Pump(); Encode(host); }
                    // In a low window the legend says how many analog names it leaves out (#1351).
                    ok &= plot.NamedAnalogInputs + plot.UnnamedAnalogInputs == analog && (analog == 0 || plot.NamedAnalogInputs > 0)
                        && (height < 300 || plot.UnnamedAnalogInputs == 0) && plot.TracesHeight >= 1 && (plot.TooNarrow
                        ? width <= 240
                        : plot.NamedLanes == digital && plot.TracesWidth >= 39);
                    seen.Add(string.Create(CultureInfo.InvariantCulture,
                        $"{width}x{height} {analog} AI + {digital} DIO {plot.TracesWidth:0}x{plot.TracesHeight:0} px, {plot.NamedAnalogInputs} + {(plot.TooNarrow ? "says too narrow" : $"{plot.NamedLanes} named")}"));
                }
            }
        }
        finally
        {
            Daqifi.Avalonia.Services.FontScale.ApplyToApplication(1.0);
            vm.IsStreaming = false;
            plot.MinHeight = 0;
            vm.Series.Clear();
            vm.IsConnected = false;
            vm.ConnectedDeviceName = "";
            vm.ConnectedDeviceDetail = "";
            Resize(host, 384, 800);
        }

        if (!ok) { _failed = true; }
        Console.WriteLine($"[{(ok ? "OK" : "FAIL")}]{(ok ? "  " : "")} {name} at 1.3x, 16 channels: traces " +
                          $"{string.Join(", ", seen)} (each must be at least 1 px, and have the name of each input, or +N more for the analog ones in a low window)");
    }

    // ---- Mobile: the landscape rate row follows an in-place text-size change (#982 review) ----
    //
    // While streaming in landscape, the rate picker sits in the device row only when the row is
    // wide enough for the text size ("rateInRow"). Android changes the system font size in place
    // (ConfigChanges.FontScale), with no resize, so the view must re-check it when the text size
    // changes, not only on a resize. A unit test can call the width rule, but not see the view
    // react, so this check poses a stream on the real shell at 820 x 360 (the A16 in landscape),
    // applies 1.0x, 1.3x and 1.0x text with no resize, and reads where the picker is. It saves no
    // screen, and it puts the view model and the text size back as it found them.
    private static void CheckRateRowFollowsTextSize(MobileMainView mobile, Window host)
    {
        const string name = "rate-row-follows-text-size";
        var shell = mobile.FindControl<MobileShellView>("StreamView");
        if (shell?.DataContext is not MobileShellViewModel vm)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no StreamView view model");
            return;
        }

        Resize(host, 820, 360);
        vm.IsConnected = true;
        vm.IsStreaming = true;
        Pump();
        var bar = shell.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("deviceBar"));
        var rate = shell.GetVisualDescendants().OfType<Grid>().Single(g => g.Classes.Contains("rateRow"));
        // Below the bar means the picker's top is at or under the bar's bottom; in the row means
        // it starts to the right of the bar.
        string Where()
        {
            var barAt = bar.TranslatePoint(default, shell) ?? default;
            var rateAt = rate.TranslatePoint(default, shell) ?? default;
            return rateAt.Y >= barAt.Y + bar.Bounds.Height ? "below"
                : rateAt.X >= barAt.X + bar.Bounds.Width ? "in-row"
                : "overlapping";
        }

        var seen = new List<string>();
        try
        {
            foreach (var scale in new[] { 1.0, 1.3, 1.0 })
            {
                Daqifi.Avalonia.Services.FontScale.ApplyToApplication(scale);
                Pump();
                seen.Add(Where());
            }
        }
        finally
        {
            Daqifi.Avalonia.Services.FontScale.ApplyToApplication(1.0);
            vm.IsStreaming = false;
            vm.IsConnected = false;
            Pump();
        }

        var ok = seen.SequenceEqual(["in-row", "below", "in-row"]);
        if (!ok) { _failed = true; }
        Console.WriteLine($"[{(ok ? "OK" : "FAIL")}]{(ok ? "  " : "")} {name} 820x360: rate picker at " +
                          $"1.0x, 1.3x, 1.0x text with no resize = {string.Join(", ", seen)} " +
                          "(expected in-row, below, in-row)");
    }

    // ---- Mobile: the landscape rail shows all four tabs at 1.3x text (#1232) ----
    //
    // On the Galaxy A16 in landscape at 1.3x text, "Profiles" was below the bottom of the rail and
    // the rail's scroll bar was on the "Live Graph" label. This check puts the shell at landscape
    // phone sizes under the status bar: 820 x 360 (the A16), 780 x 336 (a 360 dp phone) and
    // 844 x 369 (an iPhone with its home indicator), at 1.0x, 1.3x and 1.0x text with no resize
    // between them. All four rail buttons must be fully in the rail, no label can be cut, and no
    // scroll bar can show. The rail is
    // compact only where its tabs do not fit: at 1.3x, and on the 360 dp phone at 1.0x too. At
    // 1.0x on the A16 and the iPhone the rail must be as before. It saves no screen, and it puts
    // the text size and the window size back.
    private static void CheckRailFits(MobileMainView mobile, Window host)
    {
        const string name = "rail-fits-landscape";
        var scroll = mobile.FindControl<ScrollViewer>("RailScroll");
        var rail = mobile.FindControl<Border>("SideNav");
        var buttons = new[] { "RailStream", "RailStorage", "RailChannels", "RailProfiles" }
            .Select(n => mobile.FindControl<Button>(n)).ToList();
        if (scroll is null || rail is null || buttons.Any(b => b is null))
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no RailScroll, SideNav or rail button");
            return;
        }

        var ok = true;
        var seen = new List<string>();
        try
        {
            foreach (var (width, height, roomy) in new[] { (820, 360, true), (780, 336, false), (844, 369, true) })
            {
                Resize(host, width, height);
                // 1.0x again: Android changes the font size in place, so the rail must follow it back.
                foreach (var scale in new[] { 1.0, FontScale.Max, 1.0 })
                {
                    FontScale.ApplyToApplication(scale);
                    Pump();
                    var bottom = buttons.Max(b => (b!.TranslatePoint(default, scroll)?.Y ?? double.NaN) + b.Bounds.Height);
                    var inRail = bottom <= scroll.Bounds.Height + 0.5;
                    var labelsWhole = buttons.SelectMany(b => b!.GetVisualDescendants().OfType<TextBlock>())
                        .All(t => t.TextLayout.TextLines.All(l => !l.HasCollapsed));
                    var noBar = !scroll.GetVisualDescendants().OfType<ScrollBar>().Any(s => s.IsEffectivelyVisible);
                    var compact = rail.Classes.Contains("compact");
                    var compactAsMeant = compact != (roomy && scale == 1.0);
                    ok &= inRail && labelsWhole && noBar && compactAsMeant;
                    seen.Add(string.Create(CultureInfo.InvariantCulture,
                        $"{width}x{height} {scale:0.0}x {(compact ? "compact" : "roomy")}{(compactAsMeant ? "" : " (not as meant)")}, " +
                        $"tabs end at {bottom:0.#} of {scroll.Bounds.Height:0.#}" +
                        $"{(labelsWhole ? "" : ", a label cut")}{(noBar ? "" : ", scroll bar shown")}"));
                }
            }
        }
        finally
        {
            FontScale.ApplyToApplication(1.0);
            Resize(host, 820, 360);
        }

        if (!ok) { _failed = true; }
        Console.WriteLine($"[{(ok ? "OK" : "FAIL")}]{(ok ? "  " : "")} {name}: {string.Join("; ", seen)} " +
                          "(all four tabs must be in the rail, with whole labels and no scroll bar; " +
                          "roomy only at 1.0x on 820x360 and 844x369)");
    }

    // #1100: both locations must fit in the strip. Its StackPanel lays the buttons out at
    // their desired width, so even a complete text run can fall off a narrow screen.
    private static void CheckStorageSources(Border strip, Window host)
    {
        foreach (var (width, height) in new[] { (320, 640), (360, 740), (384, 800), (820, 360), (744, 1133), (1133, 744) })
        {
            Resize(host, width, height);
            foreach (var scale in new[] { 1.0, 1.3 })
            {
                FontScale.ApplyToApplication(scale);
                Pump();
                var tabs = strip.GetVisualDescendants().OfType<RadioButton>().Where(b => b.IsEffectivelyVisible).ToList();
                var fits = tabs.Select(t => t.Content).SequenceEqual(["IN THIS APP", "DAQiFi SD CARD"]) &&
                           tabs.All(t => t.TranslatePoint(default, strip) is { X: >= 0 } origin &&
                                         t.Bounds.Width > 0 && origin.X + t.Bounds.Width <= strip.Bounds.Width);
                if (!fits) { _failed = true; }
                Console.WriteLine($"[{(fits ? "OK" : "FAIL")}] mobile-storage-sources {width}x{height} font {scale}");
            }
        }
        FontScale.ApplyToApplication(1.0);
        Resize(host, 820, 360);
    }

    // ---- Mobile: the landscape session plot gets most of the width too (#1201) ----
    //
    // With the title and three text buttons (Reset zoom, Share, Close; the lab has a fourth one now) in the side column, the
    // header made that column as wide as its limit, the title wrapped, and the plot got about 40%
    // of the width. With the viewer of the check below open on its 16 channels, at small Android,
    // A16, iPhone Pro, iPhone Pro Max and iPad mini landscape sizes and with a short and a long
    // title, the plot must have at least 60% of the view's width, the title one line, each
    // header button a 44 x 44 target, and every chip in view with no sideways scroll. Share shows
    // as on a phone. Three rows are measured phones, with the safe area the shell gives (review
    // of #1205): 749 x 354 gives the viewer of the Galaxy A16 (627.6 x 307.2 dp inside its
    // margins, where AI15 was cut with 44 dp chip rows); 800 x 360 with an Android status bar
    // (24 dp) and a navigation bar at the right (48 dp); and the iPhone 17 Pro Max (956 x 440)
    // with its landscape insets (62 dp at each side, 20 dp at the bottom). It saves no screen.
    private const double MinimumLandscapeSessionPlotWidthShare = 0.6;

    private static void CheckSessionPlotWidthInLandscape(
        Daqifi.Avalonia.Views.Mobile.LoggedSessionsMobileView list,
        Daqifi.Avalonia.Views.Mobile.LoggedSessionsMobileViewModel vm, MobileMainView mobile, Window host)
    {
        const string name = "session-plot-width-landscape";
        var plot = list.FindControl<OxyPlot.Avalonia.PlotView>("SessionPlot");
        var header = list.FindControl<Grid>("ViewerHeader");
        var title = header?.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Classes.Contains("viewerTitle"));
        // The rate chip beside the title (review of PR #1229).
        var rate = header?.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "ViewerRate");
        var legend = list.FindControl<ScrollViewer>("ViewerLegend");
        var topBar = mobile.FindControl<Border>("TopBar");
        var slot = mobile.FindControl<Panel>("ContentSlot");
        var rail = mobile.FindControl<Border>("SideNav");
        if (plot is null || header is null || title is null || rate is null || legend is null || topBar is null || slot is null || rail is null)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no SessionPlot, ViewerHeader, viewer title, ViewerRate, ViewerLegend, TopBar, ContentSlot or SideNav");
            return;
        }

        // A phone head has a share sheet, so it shows Share; the harness has none. Show it here for
        // the check, above the binding, and take that away after.
        using var shareShown = header.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Share session")
            .SetValue(Visual.IsVisibleProperty, true, global::Avalonia.Data.BindingPriority.Animation);
        var results = new List<string>();
        var ok = true;
        vm.ViewerRate = "500 Hz";
        foreach (var text in new[] { "Session 2", "SD Import - log_20261217_103122.bin" })
        {
            vm.ViewerTitle = text;
            foreach (var (width, height, safe) in new (int, int, Thickness)[]
                     {
                         (800, 360, default), (820, 360, default), (749, 354, default), (874, 402, default),
                         (932, 430, default), (1133, 744, default),
                         (800, 360, new Thickness(0, 24, 48, 0)), (956, 440, new Thickness(62, 0, 62, 20)),
                     })
            {
                Resize(host, width, height);
                // After the resize: the shell gives the safe area again on each size change. The
                // edges each part gets are the ones in SafeAreaLayout.
                var (topPadding, railPadding, slotMargin) = (topBar.Padding, rail.Padding, slot.Margin);
                var bars = safe != default;
                if (bars)
                {
                    topBar.Padding = new Thickness(safe.Left, safe.Top, safe.Right, 0);
                    rail.Padding = new Thickness(safe.Left, 0, 0, safe.Bottom);
                    slot.Margin = new Thickness(0, 0, safe.Right, safe.Bottom);
                }
                Pump();
                var share = plot.Bounds.Width / list.Bounds.Width;
                var lines = title.TextLayout.TextLines.Count;
                var buttons = header.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();
                var targets = buttons.Count == 4 && buttons.All(b => b.Bounds is { Width: >= 44, Height: >= 44 });
                // The 16 channels fit in the column: no chip is cut at its edge.
                var chipsFit = legend.Extent.Width <= legend.Viewport.Width + 0.5;
                // The view rounds the layout to whole pixels, so the plot may be up to 1 dp short of 60%.
                var plotFits = plot.Bounds.Width + 1 >= MinimumLandscapeSessionPlotWidthShare * list.Bounds.Width;
                // The rate is whole and left of the buttons: a long name is cut instead.
                // DesiredSize holds the margin, Bounds does not.
                var rateFits = rate.IsEffectivelyVisible
                               && rate.Bounds.Width + rate.Margin.Left + rate.Margin.Right + 0.5 >= rate.DesiredSize.Width
                               && rate.TranslatePoint(new Point(rate.Bounds.Width, 0), header) is { } rateEnd
                               && buttons.All(b => b.TranslatePoint(default, header) is { } at && rateEnd.X <= at.X + 0.5);
                var fits = plotFits && lines == 1 && targets && chipsFit && rateFits;
                ok &= fits;
                (topBar.Padding, rail.Padding, slot.Margin) = (topPadding, railPadding, slotMargin);
                results.Add($"{width}x{height}{(bars ? $" with insets {safe}" : "")} \"{text}\": plot {share:P0}, title {lines} line(s), " +
                            $"buttons {string.Join("/", buttons.Select(b => $"{b.Bounds.Width:0}x{b.Bounds.Height:0}"))}, " +
                            $"chips {legend.Extent.Width:0} in {legend.Viewport.Width:0}, rate {(rateFits ? "whole" : "CUT")}");
            }
        }

        vm.ViewerTitle = "Session 2";
        vm.ViewerRate = string.Empty;
        if (!ok) { _failed = true; }
        Console.WriteLine($"[{(ok ? "OK" : "FAIL")}]{(ok ? "  " : "")} {name}: {string.Join("; ", results)} " +
                          $"(expected a plot of at least {MinimumLandscapeSessionPlotWidthShare:P0} of the width, " +
                          "a one-line title, 4 buttons of 44 x 44 or more, every chip in view, the whole rate left of the buttons)");
    }

    // ---- Mobile: the Logged Data session plot gets most of a landscape screen (#1021) ----
    //
    // In landscape the storage strip, the session title and two
    // rows of channel chips left the plot about 11% of the screen. The viewer now puts the title
    // and the chips in a column at the right of the plot and hides the strip. Nothing in the
    // sweep opens a session, and a unit test builds no controls, so this check opens the viewer
    // on the real shell with 16 made-up channels (the list is empty here, so no session is read
    // from a database), and reads the height of the plot's data area at the A16 and the
    // iPhone 17 Pro landscape sizes. It saves no screen. It closes the viewer, which brings the
    // strip back, and puts the window back at 820 x 360.
    private const double MinimumLandscapeSessionPlotShare = 0.45;

    private static void CheckSessionPlotHeightInLandscape(MobileMainView mobile, Window host)
    {
        const string name = "session-plot-height-landscape";
        var storage = mobile.FindControl<ContentControl>("SecondaryHost")?.Content
            as Daqifi.Avalonia.Views.Mobile.StorageMobileView;
        var list = storage?.FindControl<Daqifi.Avalonia.Views.Mobile.LoggedSessionsMobileView>("AppLogsHost");
        var strip = storage?.FindControl<Border>("PivotStrip");
        if (list?.DataContext is not Daqifi.Avalonia.Views.Mobile.LoggedSessionsMobileViewModel vm || strip is null)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no Storage pane, no APP LOGS view model or no PivotStrip");
            return;
        }

        CheckStorageSources(strip, host);

        string[] colors = ["#FFD32F2F", "#FF1976D2", "#FF388E3C", "#FFF57C00", "#FF607D8B", "#FF00796B",
                           "#FFE64A19", "#FF2196F3", "#FFE91E63", "#FF689F38", "#FF0097A7", "#FFFF9800",
                           "#FF9E9E9E", "#FF0288D1", "#FFAFB42B", "#FFFBC02D"];
        var factory = new Daqifi.Desktop.Logger.PlotModelFactory();
        var model = factory.CreateMainPlotModel();
        for (var c = 0; c < colors.Length; c++)
        {
            var (series, legendItem) = factory.CreateChannelSeries(
                $"AI{c}", "0", Daqifi.Core.Channel.ChannelType.Analog, colors[c], model, null);
            series.ItemsSource = Enumerable.Range(0, 200)
                .Select(i => new OxyPlot.DataPoint(i, 0.001 * c + 0.0005 * Math.Sin(i / 10.0)))
                .ToList();
            model.Series.Add(series);
            vm.ViewerChannels.Add(legendItem);
        }

        var results = new List<string>();
        var ok = true;
        try
        {
            vm.ViewerTitle = "Session 2";
            vm.SessionPlotModel = model;
            vm.IsViewerOpen = true;
            CheckSessionPlotWidthInLandscape(list, vm, mobile, host);
            foreach (var (width, height) in new[] { (820, 360), (874, 402) })
            {
                Resize(host, width, height);
                Pump();
                // The plot's axes and data area are laid out when the plot is drawn.
                _ = Encode(host);
                var share = model.PlotArea.Height / height;
                var fits = share >= MinimumLandscapeSessionPlotShare && !strip.IsVisible;
                ok &= fits;
                results.Add($"{width}x{height} plot {share:P0}{(strip.IsVisible ? " with the pivot strip shown" : "")}");
            }

            CheckSessionLegendRowsInPortrait(list, host);
        }
        finally
        {
            vm.CloseViewerCommand.Execute(null);
            Resize(host, 820, 360);
            Pump();
        }

        // Close must bring the strip back, or the user cannot reach the SD card.
        ok &= strip.IsVisible;
        if (!ok) { _failed = true; }
        Console.WriteLine($"[{(ok ? "OK" : "FAIL")}]{(ok ? "  " : "")} {name}: {string.Join(", ", results)} " +
                          $"(expected at least {MinimumLandscapeSessionPlotShare:P0}, strip hidden); " +
                          $"pivot strip after Close {(strip.IsVisible ? "shown" : "hidden")}");
    }

    // ---- Mobile: the portrait session legend shows whole chip rows only (#1178) ----
    //
    // The legend's height limit was 35% of the viewer, which cut the AI15 row in half on a Galaxy
    // A16. With the viewer open on the 16 channels of the check above, at two phone sizes and two
    // text sizes, each chip must be wholly in the legend's viewport or wholly below it. Some chip
    // must be below it at one size at least, or the check proves nothing. It saves no screen, and
    // it puts the text size back at 1.0.
    private static void CheckSessionLegendRowsInPortrait(
        Daqifi.Avalonia.Views.Mobile.LoggedSessionsMobileView list, Window host)
    {
        const string name = "session-legend-rows-portrait";
        var legend = list.FindControl<ScrollViewer>("ViewerLegend");
        if (legend is null)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no ViewerLegend");
            return;
        }

        var results = new List<string>();
        var ok = true;
        var anyBelow = false;
        foreach (var (width, height) in new[] { (384, 800), (360, 740) })
        {
            Resize(host, width, height);
            foreach (var scale in new[] { 1.0, 1.3 })
            {
                FontScale.ApplyToApplication(scale);
                Pump();
                legend.Offset = default;
                Pump();
                var chips = legend.GetVisualDescendants().OfType<Border>()
                    .Where(b => b.Classes.Contains("chip") && b.IsEffectivelyVisible).ToList();
                var viewport = legend.Bounds.Height;
                int shown = 0, below = 0, cut = 0;
                foreach (var chip in chips)
                {
                    var top = chip.TranslatePoint(default, legend)?.Y ?? double.NaN;
                    if (top + chip.Bounds.Height <= viewport) { shown++; }
                    else if (top >= viewport) { below++; }
                    else { cut++; }
                }

                // The all-channels chip and the 16 channel chips.
                ok &= chips.Count == 17 && cut == 0 && shown > 0;
                anyBelow |= below > 0;
                results.Add($"{width}x{height} font {scale}: legend {viewport:0.#}, {shown} shown, {below} below, {cut} cut");
            }
        }

        FontScale.ApplyToApplication(1.0);
        ok &= anyBelow;
        if (!ok) { _failed = true; }
        Console.WriteLine($"[{(ok ? "OK" : "FAIL")}]{(ok ? "  " : "")} {name}: {string.Join("; ", results)} " +
                          "(expected 17 chips, none cut, some below at one size)");
    }

    // ---- Mobile: the Logged Data result banner fits with the list still in view (#1123) ----
    //
    // The result of an export is pinned below the session list, outside its ScrollViewer, so it
    // shows without a scroll. The banner cannot scroll, so its longest message must fit: a failed
    // export that also lost the earlier file content, to a 240-character file name (review of
    // PR #1133, where that name took the whole pane at 640 x 330 with 1.3x text). The view model
    // cuts a long name, and this check fails the run unless the whole banner is on screen and the
    // list keeps a usable part of the pane, at landscape phone sizes and a small portrait one, at
    // 1.0 and 1.3x text. The message comes from the view model itself (SingleExportStatus is
    // internal, so by reflection). It saves no screen, and it puts the text scale, the status and
    // the window size back as it found them.
    private const double MinimumListShareWithBanner = 0.35;

    private static void CheckStatusBannerFits(MobileMainView mobile, Window host)
    {
        const string name = "logged-data-status-banner";
        var storage = mobile.FindControl<ContentControl>("SecondaryHost")?.Content
            as Daqifi.Avalonia.Views.Mobile.StorageMobileView;
        var view = storage?.FindControl<Daqifi.Avalonia.Views.Mobile.LoggedSessionsMobileView>("AppLogsHost");
        var banner = view?.FindControl<Border>("StatusBanner");
        var list = view?.FindControl<ScrollViewer>("SessionList");
        var status = typeof(Daqifi.Avalonia.Views.Mobile.LoggedSessionsMobileViewModel)
            .GetMethod("SingleExportStatus", BindingFlags.NonPublic | BindingFlags.Static);
        if (view?.DataContext is not Daqifi.Avalonia.Views.Mobile.LoggedSessionsMobileViewModel vm
            || banner is null || list is null || status is null)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no APP LOGS view model, StatusBanner, SessionList or SingleExportStatus");
            return;
        }

        var outcome = Enum.Parse(status.GetParameters()[0].ParameterType, "EarlierContentLost");
        var message = (string)status.Invoke(null, [outcome, new string('W', 240) + ".csv"])!;
        var results = new List<string>();
        var ok = true;
        try
        {
            vm.StatusMessage = message;
            foreach (var (width, height) in new[] { (640, 330), (820, 360), (874, 402), (320, 640) })
            {
                Resize(host, width, height);
                foreach (var scale in new[] { 1.0, 1.3 })
                {
                    FontScale.ApplyToApplication(scale);
                    Pump();
                    var top = banner.TranslatePoint(default, view)?.Y ?? double.NaN;
                    var whole = banner.IsEffectivelyVisible
                                && banner.Bounds.Height >= banner.DesiredSize.Height - banner.Margin.Top - banner.Margin.Bottom - 0.5
                                && top + banner.Bounds.Height <= view.Bounds.Height + 0.5;
                    var share = list.Bounds.Height / view.Bounds.Height;
                    var fits = whole && share >= MinimumListShareWithBanner;
                    ok &= fits;
                    results.Add($"{width}x{height}@{scale}: list {share:P0} of {view.Bounds.Height:0} px{(whole ? "" : ", banner cut")}");
                }
            }
        }
        finally
        {
            vm.StatusMessage = string.Empty;
            FontScale.ApplyToApplication(1.0);
            Resize(host, 820, 360);
            Pump();
        }

        if (!ok) { _failed = true; }
        Console.WriteLine($"[{(ok ? "OK" : "FAIL")}]{(ok ? "  " : "")} {name}: {string.Join(", ", results)} " +
                          $"(expected the whole banner, list at least {MinimumListShareWithBanner:P0})");
    }

    // ---- Mobile: the lowered-rate notice shows while streaming, in landscape too (#980) ----
    //
    // A start can lower the rate the user picked to what the enabled channels can sustain. The
    // phone says so in the rate row, in the place of the "Stop recording" hint. The status line
    // would not do: a landscape stream hides it (the wide streaming style hides
    // StackPanel.belowPlot, review of PR #1010). This check puts the shell in a recording stream
    // with the notice set, at landscape phone sizes and the A16 portrait size, at 1.0 and 1.3x text
    // (the largest FontScale), and fails the run unless the notice, Stop and DISCONNECT are all on
    // screen. It also fails the run when the plot has no height left for the traces: before the
    // side legend (#982), a notice that added a line took it all at 640x330 and 642x334, and a
    // notice that wrapped took it at 640x368 with 1.3x text (reviews of PR #1010). So in landscape
    // the notice must be one line, and it must still show the rate the device runs at. The plot is
    // fed 16 series of 200 points, as a 16-input recording. Since REC can end a recording while
    // the stream continues (#1144), each size is also checked with the recording result shown
    // (saving, saved, and a failed REC): REC must stay on screen, and in landscape the result pill
    // too, with traces left, and the sample count (with the no-data warning cleared) must end before
    // the REC row (reviews of PR #1156). In portrait the saved result must be whole in the banner's
    // two lines (#1194). It saves no screen, and it puts the shell and the text scale back as it
    // found them.
    private const double MinimumTraceHeight = 1;

    private static void CheckRateNoticeShowsWhileStreaming(MobileMainView mobile, Window host)
    {
        var shell = mobile.FindControl<MobileShellView>("StreamView");
        var notice = shell?.FindControl<TextBlock>("RateNoticeText");
        var plot = shell?.FindControl<LivePlot>("Plot");
        var recRow = shell?.FindControl<Control>("RecRow");
        var status = shell?.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Classes.Contains("status"));
        var redrawPlot = typeof(MobileShellView).GetMethod("RedrawPlot", BindingFlags.Instance | BindingFlags.NonPublic);
        if (shell?.DataContext is not MobileShellViewModel vm || notice is null || plot is null || recRow is null
            || status is null || redrawPlot is null)
        {
            _failed = true;
            Console.WriteLine("[FAIL] rate-notice-while-streaming: no StreamView view model, RateNoticeText, Plot, " +
                              "RecRow, status line or MobileShellView.RedrawPlot");
            return;
        }

        var showRateOnPicker = typeof(MobileShellViewModel).GetMethod(
            "ShowRateOnPicker", BindingFlags.Instance | BindingFlags.NonPublic);
        if (showRateOnPicker is null)
        {
            _failed = true;
            Console.WriteLine("[FAIL] rate-notice-while-streaming: MobileShellViewModel.ShowRateOnPicker not found");
            return;
        }

        vm.IsConnected = true;
        vm.IsStreaming = true;
        vm.IsRecording = true;
        // The text StartDeviceAsync writes for a 16-input recording lowered from 10000 Hz, with
        // 10000 on the picker: a wider picker leaves the notice less room. Shown as the shell shows
        // a rate (ShowRateOnPicker), not picked, so nothing restarts and no rate is remembered.
        const string ratePart = "Limited to 3518 Hz";
        var pickedRate = vm.SampleRate;
        showRateOnPicker.Invoke(vm, [10000]);
        vm.RateNotice = $"{ratePart} by these channels.";
        // And a silent stream (#1152): the plot draws the no-data warning in its bottom strip in
        // place of the sample count, ending before REC (reviews of PR #1162 and #1191). In portrait
        // the status line says it too, in amber (#1183); in landscape the status line is hidden
        // while streaming. The phone's form, without the device name (review of PR #1191).
        const string stallWarning = "No data for 21 s. Check the WiFi connection.";
        var savedStatus = vm.Status;
        vm.StallWarning = stallWarning;
        vm.Status = stallWarning;
        // A long sample count: a notice drawn beside it would cover it.
        var totalSamples = typeof(MobileShellViewModel).GetField("_totalSamples", BindingFlags.Instance | BindingFlags.NonPublic)!;
        totalSamples.SetValue(vm, 9_625_280L);
        for (var channel = 0; channel < 16; channel++)
        {
            var series = new Daqifi.Avalonia.Services.ChannelSeries($"AI{channel}", 0xFF3B82F6u, 600);
            for (var i = 0; i < 200; i++)
            {
                series.Append(Math.Sin(i / 10.0 + channel), i / 3518.0);
            }
            vm.Series.Add(series);
        }
        // FontScale writes its tokens over the application's resources. Keep what was there, so
        // the screens captured after this check see the text scale they would have seen without it.
        var resources = Application.Current!.Resources;
        var savedTokens = FontScale.DesignedSizes.Keys.Concat(["LineHeightLabel", "MinHeightStatus", "MinHeightStatusShort"])
            .ToDictionary(key => key, key => resources.TryGetValue(key, out var value) ? value : null);
        // The system bars, as MobileMainView.ApplySafeArea pads for them (review of PR #1202).
        var topBar = mobile.FindControl<Border>("TopBar");
        var bottomNav = mobile.FindControl<Border>("BottomNav");
        var savedBars = (topBar?.Padding ?? default, bottomNav?.Padding ?? default);
        try
        {
            var buttons = shell.GetVisualDescendants().OfType<Button>().ToList();
            var stop = buttons.FirstOrDefault(b => b.Classes.Contains("streamToggle"));
            var disconnect = buttons.FirstOrDefault(b => AutomationProperties.GetName(b) == "Disconnect");
            var rec = buttons.FirstOrDefault(b => b.Classes.Contains("recToggle"));
            var outcomePill = buttons.FirstOrDefault(b => b.Classes.Contains("outcomePill"));
            foreach (var (width, height, textScale, scrolls, barTop, barBottom, withNotice) in new PhoneSizes
                     {
                         (640, 330, 1.0, false), (642, 334, 1.0, false), (820, 360, 1.0, false),
                         (874, 402, 1.0, false), (384, 800, 1.0, false),
                         (640, 368, 1.3, false), (820, 360, 1.3, false), (874, 402, 1.3, false),
                         (384, 800, 1.3, false),
                         // Narrow phones at 1.3x text, where REC with its elapsed time covered the
                         // sample count (review of PR #1156). At 320x640 the portrait shell is
                         // taller than the screen with or without a recording, and its ScrollViewer
                         // scrolls to REC and the status line: there they must be in the shell, not
                         // above its fold.
                         (320, 640, 1.3, true), (360, 800, 1.3, false),
                         // The size that #1183 asks for, where the status line is below the
                         // visible part of the page at 1.3x text (review of PR #1191). At 1.3x
                         // with a recording result the plot keeps its least height and the page
                         // scrolls, as at 320x640.
                         (360, 740, 1.0, false), (360, 740, 1.3, true),
                     })
            foreach (var state in StreamingRecordStates)
            {
                FontScale.Apply(resources, textScale);
                vm.RateNotice = withNotice ? $"{ratePart} by these channels." : "";
                Resize(host, width, height);
                // After the resize: MobileMainView.ApplySafeArea sets these on a new size.
                if (topBar is not null) { topBar.Padding = new Thickness(0, barTop, 0, 0); }
                if (bottomNav is not null) { bottomNav.Padding = new Thickness(0, 0, 0, barBottom); }
                Pump();
                state.Apply(vm);
                Pump();
                redrawPlot.Invoke(shell, [true]);
                // Rendering the plot is what measures its trace area (LivePlot.TracesHeight).
                if (plot.Bounds.Width >= 1 && plot.Bounds.Height >= 1)
                {
                    using var frame = new RenderTargetBitmap(
                        new PixelSize((int)plot.Bounds.Width, (int)plot.Bounds.Height));
                    frame.Render(plot);
                }
                var report = new List<string>();
                if (scrolls) { report.Add("shell scrolls"); }
                var bottom = scrolls ? double.PositiveInfinity : height;
                // The controls must end above the bottom of the shell's own scroll viewport, above
                // the tab bar. The window's height let REC count as on screen under the tab bar
                // (review of PR #1202).
                var viewport = shell.GetVisualDescendants().OfType<ScrollViewer>().First();
                var viewportBottom = (viewport.TranslatePoint(default, host)?.Y ?? double.NaN) + viewport.Bounds.Height;
                var controlsBottom = scrolls ? bottom : Math.Min(bottom, viewportBottom);
                var allOnScreen = true;
                var controls = new List<(string, Control?)> { ("Stop", stop), ("DISCONNECT", disconnect), ("REC", rec) };
                if (withNotice) { controls.Insert(0, ("notice", notice)); }
                // During a landscape stream the recording result is the pill beside REC (#1144 review).
                var asPill = width > height;
                if (state.HasOutcome && asPill) { controls.Add(("result pill", outcomePill)); }
                foreach (var (name, control) in controls)
                {
                    var top = control?.TranslatePoint(default, host)?.Y ?? double.NaN;
                    var onScreen = control is { IsEffectivelyVisible: true } && control.Bounds.Height > 0
                                   && top >= 0 && top + control.Bounds.Height <= controlsBottom;
                    allOnScreen &= onScreen;
                    report.Add($"{name} {(onScreen ? "on screen" : "NOT on screen")} " +
                               $"(visible={control?.IsEffectivelyVisible}, top={top.ToString("0.#", CultureInfo.InvariantCulture)}, " +
                               $"bottom={(top + (control?.Bounds.Height ?? 0)).ToString("0.#", CultureInfo.InvariantCulture)} of {controlsBottom.ToString("0.#", CultureInfo.InvariantCulture)})");
                }
                // The banner: the whole saved result in its two lines. The end of the long text, which
                // says where the session is, was cut (#1194). The pill: one line, which the
                // instruction does not fit at large text. It must still say what was saved, and a tap
                // opens Logged Data (see CheckSavedResultOpensLoggedData).
                if ((state.Saved || state.Name.StartsWith(StorageStop, StringComparison.Ordinal)) && !asPill)
                {
                    // Looked up here: the text is in the button's template, which a hidden banner
                    // has not applied yet.
                    var outcomeText = shell.GetVisualDescendants().OfType<TextBlock>()
                        .FirstOrDefault(t => t.Classes.Contains("recordOutcomeText"));
                    var lines = outcomeText is { IsEffectivelyVisible: true } ? LineCount(outcomeText) : 0;
                    var whole = lines is > 0 and <= 2;
                    allOnScreen &= whole;
                    report.Add($"result in the banner {(whole ? "whole" : "NOT WHOLE")} ({lines} line(s), at most 2)");
                }
                else if (state.Saved)
                {
                    var pillText = outcomePill?.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault();
                    var savedPart = $"{SavedSessionName} saved.";
                    var named = pillText is not null && pillText.Bounds.Width >= Measure(pillText, savedPart).Width;
                    allOnScreen &= named;
                    report.Add($"result pill \"{savedPart}\" {(named ? "shown" : "TRIMMED")}");
                }
                // LivePlot draws no trace below 1 px; MinimumTraceHeight asks for a visible band.
                var traces = plot.Bounds.Height >= 1 && plot.TracesHeight >= MinimumTraceHeight;
                allOnScreen &= traces;
                report.Add($"trace area {plot.TracesHeight.ToString("0.#", CultureInfo.InvariantCulture)} px " +
                           $"({(traces ? "OK" : $"under {MinimumTraceHeight} px")})");
                // In landscape: one line, which still shows the rate. Measured with a probe in the
                // notice's font, as the ellipsis trims from the end.
                if (width > height)
                {
                    var line = Measure(notice, "X").Height;
                    var oneLine = notice.Bounds.Height <= line + 0.5;
                    var rateShown = notice.Bounds.Width >= Measure(notice, ratePart).Width;
                    allOnScreen &= oneLine && rateShown;
                    report.Add($"notice {(oneLine ? "one line" : "MORE THAN ONE LINE")} " +
                               $"({notice.Bounds.Height.ToString("0.#", CultureInfo.InvariantCulture)} px), " +
                               $"\"{ratePart}\" {(rateShown ? "shown" : "TRIMMED")}");
                }
                // The no-data warning: in the plot's strip, clear of the whole REC row (REC with its
                // elapsed time, and the recording result in landscape, review of PR #1156), in both
                // orientations. All of it, or its first sentence ("No data for 21 s.") where all of
                // it does not fit, and never cut with an ellipsis (review of PR #1191).
                {
                    var recLeft = recRow.TranslatePoint(default, plot)?.X ?? double.NaN;
                    var firstSentence = stallWarning[..(stallWarning.IndexOf(". ", StringComparison.Ordinal) + 1)];
                    var warningShown = plot.DrawnNotice is { } drawn && (drawn == stallWarning || drawn == firstSentence)
                                       && !plot.DrawnNoticeCut && 6 + plot.DrawnCaptionWidth <= recLeft;
                    allOnScreen &= warningShown;
                    // Where the strip is in the page's visible part. Where it is not, REC is not
                    // either, which is PR #1202's fix; reported, not judged, here.
                    var stripViewer = plot.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault();
                    var stripViewportBottom = stripViewer?.TranslatePoint(new Point(0, stripViewer.Bounds.Height), host)?.Y ?? height;
                    var stripBottom = plot.TranslatePoint(new Point(0, plot.Bounds.Height), host)?.Y ?? double.NaN;
                    report.Add($"no-data warning {(warningShown ? "in the plot strip, whole, clear of the REC row" : "NOT whole in the plot strip clear of the REC row")} " +
                               $"(drawn=\"{plot.DrawnNotice}\", cut={plot.DrawnNoticeCut}, ends {(6 + plot.DrawnCaptionWidth).ToString("0.#", CultureInfo.InvariantCulture)}, " +
                               $"REC row at {recLeft.ToString("0.#", CultureInfo.InvariantCulture)}, strip bottom {stripBottom.ToString("0.#", CultureInfo.InvariantCulture)} " +
                               $"of viewport {stripViewportBottom.ToString("0.#", CultureInfo.InvariantCulture)})");
                    if (width > height)
                    {
                        allOnScreen &= !status.IsEffectivelyVisible;
                    }
                    else
                    {
                        // The status line says it too, in amber, as in landscape and on the desktop,
                        // and in the two lines it keeps while streaming, so the plot does not move
                        // when it shows (#1183). It can be below the visible part of the page.
                        var top = status.TranslatePoint(default, host)?.Y ?? double.NaN;
                        var amber = status.Foreground is Avalonia.Media.ISolidColorBrush { Color: var color } && color == Avalonia.Media.Color.FromRgb(0xF5, 0x9E, 0x0B);
                        var inReserve = status.Bounds.Height <= status.MinHeight + 0.5;
                        var statusOk = status.IsEffectivelyVisible && amber && inReserve;
                        allOnScreen &= statusOk;
                        report.Add($"status line {(statusOk ? "amber, in its reserved height" : "NOT amber in its reserved height")} " +
                                   $"(amber={amber}, top {top.ToString("0.#", CultureInfo.InvariantCulture)}, " +
                                   $"height {status.Bounds.Height.ToString("0.#", CultureInfo.InvariantCulture)} of {status.MinHeight.ToString("0.#", CultureInfo.InvariantCulture)} px, " +
                                   $"{(top + status.Bounds.Height <= stripViewportBottom ? "in" : "BELOW")} the visible part)");
                    }
                }
                // With no warning, the sample count is in the strip, and it must end before the REC
                // row too: REC with its elapsed time covered it at 1.3x text (review of PR #1156).
                // The status line has the run status back, and the plot keeps its height (#1183).
                // Measured with the rate notice cleared too: the notice can hold the plot at its
                // least height, where no change shows (review of PR #1191).
                var rateNotice = vm.RateNotice;
                var heights = new List<string>();
                var sameHeight = true;
                foreach (var withRateNotice in new[] { true, false })
                {
                    vm.RateNotice = withRateNotice ? rateNotice : "";
                    vm.StallWarning = stallWarning;
                    vm.Status = stallWarning;
                    Pump();
                    var withWarning = plot.Bounds.Height;
                    vm.StallWarning = "";
                    vm.Status = "Recording 16 channels @ 3518 Hz";
                    Pump();
                    sameHeight &= Math.Abs(plot.Bounds.Height - withWarning) < 0.5;
                    heights.Add($"{withWarning.ToString("0.#", CultureInfo.InvariantCulture)} / " +
                                $"{plot.Bounds.Height.ToString("0.#", CultureInfo.InvariantCulture)} px " +
                                (withRateNotice ? "with" : "without") + " the rate notice");
                }
                vm.RateNotice = rateNotice;
                Pump();
                allOnScreen &= sameHeight;
                report.Add($"plot height {(sameHeight ? "the same" : "CHANGED")} with and without the warning " +
                           $"({string.Join(", ", heights)})");
                // The portrait banner has two lines while streaming: the unconfirmed save must fit
                // with its next step, with no ellipsis (review of PR #1191).
                if (width < height && state.Name == "unconfirmed")
                {
                    var bannerText = shell.GetVisualDescendants().OfType<TextBlock>()
                        .FirstOrDefault(t => t.Classes.Contains("recordOutcomeText"));
                    var whole = bannerText is { IsEffectivelyVisible: true }
                                && bannerText.TextLayout.TextLines.All(line => !line.HasCollapsed);
                    allOnScreen &= whole;
                    report.Add($"unconfirmed banner {(whole ? "whole" : "CUT or not shown")} " +
                               $"({bannerText?.TextLayout.TextLines.Count ?? 0} lines)");
                }
                redrawPlot.Invoke(shell, [true]);
                if (plot.Bounds.Width >= 1 && plot.Bounds.Height >= 1)
                {
                    using var frame = new RenderTargetBitmap(
                        new PixelSize((int)plot.Bounds.Width, (int)plot.Bounds.Height));
                    frame.Render(plot);
                }
                var rowLeft = recRow.TranslatePoint(default, plot)?.X ?? double.NaN;
                var countClear = plot.DrawnNotice is null && 6 + plot.DrawnCaptionWidth <= rowLeft;
                allOnScreen &= countClear;
                report.Add($"sample count {(countClear ? "clear of the REC row" : "NOT clear of the REC row")} " +
                           $"(ends {(6 + plot.DrawnCaptionWidth).ToString("0.#", CultureInfo.InvariantCulture)}, " +
                           $"REC row at {rowLeft.ToString("0.#", CultureInfo.InvariantCulture)})");
                vm.StallWarning = stallWarning;
                vm.Status = stallWarning;
                if (!allOnScreen) { _failed = true; }
                Console.WriteLine($"[{(allOnScreen ? "OK" : "FAIL")}]{(allOnScreen ? "  " : "")} rate-notice-while-streaming " +
                                  $"{width}x{height} @{textScale.ToString("0.0", CultureInfo.InvariantCulture)}x" +
                                  (barTop + barBottom > 0 ? $" bars {barTop}/{barBottom}" : "") + (withNotice ? "" : " no notice") + $" {state.Name}: " +
                                  string.Join(", ", report));
            }
        }
        finally
        {
            foreach (var (key, value) in savedTokens)
            {
                if (value is null) { resources.Remove(key); } else { resources[key] = value; }
            }
            if (topBar is not null) { topBar.Padding = savedBars.Item1; }
            if (bottomNav is not null) { bottomNav.Padding = savedBars.Item2; }
            // Recording off first, so the stream's end does not close a recording that never opened.
            StreamingRecordStates[^1].Apply(vm);
            vm.Series.Clear();
            vm.RateNotice = "";
            vm.StallWarning = "";
            vm.Status = savedStatus;
            totalSamples.SetValue(vm, 0L);
            showRateOnPicker.Invoke(vm, [pickedRate]);
            vm.IsRecording = false;
            vm.IsStreaming = false;
            vm.IsConnected = false;
            Resize(host, 820, 360);
            Pump();
        }
    }

    /// <summary>
    /// The recording states that a stream can show (#1144): a recording, and after REC ends one
    /// while the stream continues, the result banner while it saves, once saved, and a failed REC.
    /// The last one puts the shell back to no recording and no result.
    /// </summary>
    private sealed record StreamingRecordState(string Name, bool Recording, bool Saving, bool Saved, string Outcome)
    {
        public bool HasOutcome => Outcome.Length > 0;

        public void Apply(MobileShellViewModel vm)
        {
            vm.IsRecording = Recording;
            vm.IsSavingRecording = Saving;
            vm.RecordingSaved = Saved;
            vm.RecordingOutcome = Outcome;
        }
    }

    private const string SavedSessionName = "Session 123";
    private const string StorageStop = "storage almost full";

    private static readonly StreamingRecordState[] StreamingRecordStates =
    [
        new("recording", Recording: true, Saving: false, Saved: false, ""),
        new("saving", Recording: false, Saving: true, Saved: false, "Saving the recording…"),
        // The text ShowRecordingResult writes while the stream continues (#1194), with a long name.
        new("saved", Recording: false, Saving: false, Saved: true, $"{SavedSessionName} saved. Open Logged Data."),
        new("REC failed", Recording: false, Saving: false, Saved: false,
            "Recording could not start: the app could not write to its logged-data database. Free some storage space and try again. The stream continues."),
        // A save that is not confirmed while the stream runs gets the short text, which must hold
        // in the portrait banner's two lines (review of PR #1191).
        new("unconfirmed", Recording: false, Saving: false, Saved: false, MobileShellViewModel.UnconfirmedSaveWhileStreaming),
        new(StorageStop, Recording: false, Saving: false, Saved: false, MobileShellViewModel.StoppedForStorageWhileStreaming),
        new(StorageStop + ", unconfirmed", Recording: false, Saving: false, Saved: false,
            MobileShellViewModel.StorageStopNotConfirmedWhileStreaming),
        new(StorageStop + ", no samples", Recording: false, Saving: false, Saved: false,
            MobileShellViewModel.StorageStopWithoutSamplesWhileStreaming),
        new("no recording", Recording: false, Saving: false, Saved: false, ""),
    ];

    // The unconstrained size of text in the font of the given TextBlock.
    private static Size Measure(TextBlock like, string text)
    {
        var probe = new TextBlock
        {
            Text = text,
            FontFamily = like.FontFamily,
            FontSize = like.FontSize,
            FontWeight = like.FontWeight,
            FontStyle = like.FontStyle,
        };
        probe.Measure(Size.Infinity);
        return probe.DesiredSize;
    }

    // ---- Mobile: a tap on a saved recording result opens Logged Data, IN THIS APP (#1194) ----
    //
    // During a stream the result has two lines in portrait and a one-line pill in landscape, so its
    // text says "Open Logged Data." and a tap on it must do that. The tap crosses the shell and
    // MobileMainView, which the test project does not build. This check shows a saved result in a
    // stream at the A16 portrait and landscape sizes, with the Storage pane on DAQiFi SD CARD, taps
    // the result, and checks that Logged Data shows IN THIS APP and that the result is closed. A
    // result that is not saved (a failed REC) must not open Logged Data: the landscape pill closes
    // it, and the portrait text is not a button. It saves no screen, and it puts the shell, the
    // window size and the tab back as it found them.
    private static void CheckSavedResultOpensLoggedData(MobileMainView mobile, Window host)
    {
        const string name = "saved-result-opens-logged-data";
        var shell = mobile.FindControl<MobileShellView>("StreamView");
        var secondary = mobile.FindControl<ContentControl>("SecondaryHost");
        if (shell?.DataContext is not MobileShellViewModel vm || secondary is null)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no StreamView view model or no SecondaryHost");
            return;
        }

        var (savedWidth, savedHeight) = ((int)host.Width, (int)host.Height);
        vm.IsConnected = true;
        vm.IsStreaming = true;
        try
        {
            foreach (var (width, height) in new[] { (384, 800), (874, 402) })
            foreach (var state in StreamingRecordStates.Where(s => s.Name is "saved" or "REC failed"))
            {
                // From DAQiFi SD CARD, so the tap must also change the Storage pane's half.
                if (!NavClick(mobile, "NavStorage")) { return; }
                if ((secondary.Content as Daqifi.Avalonia.Views.Mobile.StorageMobileView)
                    ?.FindControl<RadioButton>("DeviceLogsTab") is not { } sdTab)
                {
                    _failed = true;
                    Console.WriteLine($"[FAIL] {name}: no Storage pane or no DEVICE LOGS tab");
                    return;
                }
                sdTab.IsChecked = true;
                sdTab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (!NavClick(mobile, "NavStream")) { return; }
                Resize(host, width, height);
                state.Apply(vm);
                Pump();

                var landscape = width > height;
                var target = shell.GetVisualDescendants().OfType<Button>().FirstOrDefault(
                    b => b.IsEffectivelyVisible && b.Classes.Contains(landscape ? "outcomePill" : "outcomeOpen"));
                bool ok;
                string result;
                if (target is null)
                {
                    ok = false;
                    result = "no visible result to tap";
                }
                else if (!landscape && !state.Saved)
                {
                    ok = !target.IsEffectivelyEnabled;
                    result = $"text is {(ok ? "not a button" : "A BUTTON")}";
                }
                else
                {
                    target.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Pump();
                    var storage = secondary.IsVisible ? secondary.Content as Daqifi.Avalonia.Views.Mobile.StorageMobileView : null;
                    var appLogs = storage?.FindControl<Control>("AppLogsHost") is { IsVisible: true }
                                  && storage.FindControl<RadioButton>("AppLogsTab") is { IsChecked: true };
                    ok = !vm.HasRecordingOutcome && (state.Saved ? appLogs : !secondary.IsVisible);
                    result = $"tap {(state.Saved ? "opens" : "does not open")} Logged Data: " +
                             $"Logged Data shown={storage is not null}, IN THIS APP={appLogs}, " +
                             $"result closed={!vm.HasRecordingOutcome}";
                }
                if (!ok) { _failed = true; }
                Console.WriteLine($"[{(ok ? "OK" : "FAIL")}]{(ok ? "  " : "")} {name} {width}x{height} {state.Name}: {result}");
            }
        }
        finally
        {
            StreamingRecordStates[^1].Apply(vm);
            vm.IsStreaming = false;
            vm.IsConnected = false;
            NavClick(mobile, "NavStream");
            Resize(host, savedWidth, savedHeight);
        }
    }

    /// <summary>
    /// The phone sizes of the REC layout check: each size as the list gives it, with no system
    /// bars and with a rate notice, then the same check with the status bar and the gesture or
    /// button bar of a phone. There the tab bar and the top bar take them and the shell has less
    /// height: REC went under the tab bar with the saved result, at a rate with no notice
    /// (review of PR #1202).
    /// </summary>
    private sealed class PhoneSizes : IEnumerable<(int Width, int Height, double TextScale, bool Scrolls, double BarTop, double BarBottom, bool WithNotice)>
    {
        private readonly List<(int, int, double, bool, double, double, bool)> _rows = [];

        public void Add((int Width, int Height, double TextScale, bool Scrolls) size) =>
            _rows.Add((size.Width, size.Height, size.TextScale, size.Scrolls, 0, 0, true));

        public IEnumerator<(int Width, int Height, double TextScale, bool Scrolls, double BarTop, double BarBottom, bool WithNotice)> GetEnumerator() =>
            _rows.Concat(
            [
                (384, 800, 1.0, false, 24, 48, false), (384, 800, 1.3, false, 24, 48, false),
                (360, 800, 1.3, false, 24, 48, false), (360, 820, 1.3, false, 24, 24, false),
                (360, 820, 1.3, false, 24, 24, true),
            ]).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // How many lines the text of the given TextBlock takes at its width with no line limit.
    private static int LineCount(TextBlock like)
    {
        var probe = new TextBlock
        {
            Text = like.Text,
            FontFamily = like.FontFamily,
            FontSize = like.FontSize,
            FontWeight = like.FontWeight,
            FontStyle = like.FontStyle,
            LineHeight = like.LineHeight,
            TextWrapping = like.TextWrapping,
        };
        probe.Measure(new Size(like.Bounds.Width, double.PositiveInfinity));
        return probe.TextLayout.TextLines.Count;
    }

    // ---- Mobile: MobileMainView hosted at phone portrait + landscape sizes ----
    private static void CaptureMobile()
    {
        Daqifi.Desktop.App.InitializeMobile();   // idempotent; DI already up from desktop boot

        MobileMainView mobile;
        // Log the full exception (type + message + stack): a MobileMainView ctor
        // failure aborts the entire mobile capture, so the stack is the diagnostic.
        try { mobile = new MobileMainView(); }
        catch (Exception ex) { _failed = true; Console.WriteLine($"[FAIL] MobileMainView ctor: {ex}"); return; }

        var host = new Window { SizeToContent = SizeToContent.Manual, WindowDecorations = WindowDecorations.None };
        host.Content = mobile;

        // Sizes are the Samsung Galaxy A16's real *logical* content area (physical
        // 1080x2340 @ density 450 -> 2.8125x -> 384x832 logical, minus the status bar
        // and gesture/nav bar). Rendering at the true device size is what makes
        // "below the fold / clipped" issues (e.g. #15) reproduce headless instead of
        // silently fitting in an oversized viewport.
        // Portrait phone
        // Every capture below is gated on the navigation that selects it. NavClick returning
        // false means the named button is gone and the view is still on the PREVIOUS pane, so
        // capturing anyway would save that pane under this one's name — a duplicate, mislabelled
        // screenshot that satisfies the completeness check and every byte comparison downstream,
        // while being a picture of the wrong screen. That is the one failure a visual gate must
        // never produce. Skipping the capture turns it into a missing screen, which
        // VerifyExpectedScreens does catch.
        //
        // The bare NavClicks that return to Stream are gated too, for the same reason one step
        // removed: they set up the state the NEXT capture is taken from.
        Resize(host, 384, 800);
        Capture("mobile-portrait-1-stream", host);
        if (!_screensOnly)
        {
            CheckIpRowHoldsStill(mobile, host);
            CheckConnectionLayout(mobile, host);
            CheckDeviceBarNamesFit(mobile, host);
            CheckPhoneStatusInView(mobile, host);
            CheckLegendKeepsTraces(mobile, host);
            // Split screen and pop-up windows: see SmallWindowControls.cs (#1302).
            CheckSmallWindowControls(mobile, host);
            CheckSmallWindowLegend(mobile, host);
        }
        if (NavClick(mobile, "NavChannels")) { Capture("mobile-portrait-2-channels", host); }
        if (NavClick(mobile, "NavStorage"))  { Capture("mobile-portrait-3-storage", host, StorageLoaded(mobile)); }
        if (NavClick(mobile, "NavProfiles")) { Capture("mobile-portrait-4-profiles", host); }

        // Back to Stream. This one is not followed by a capture of its own, but the two that
        // come after it — the settings overlay and the landscape Stream pane — are both taken
        // with it as their backdrop, so a failure here mislabels them rather than itself.
        var onStream = NavClick(mobile, "NavStream");

        // Settings overlay (#11): toggle the named overlay visible + give it its VM.
        var overlay = mobile.FindControl<Control>("SettingsOverlay");
        if (overlay is null)
        {
            _failed = true;
            Console.WriteLine("[SKIP] mobile-portrait-5-settings: no SettingsOverlay control");
        }
        else if (!onStream)
        {
            Console.WriteLine("[SKIP] mobile-portrait-5-settings: the view is not on Stream, so " +
                              "the overlay would be captured over the wrong pane");
        }
        else
        {
            overlay.DataContext ??= new Daqifi.Desktop.ViewModels.SettingsViewModel();
            overlay.IsVisible = true;
            Capture("mobile-portrait-5-settings", host);
            overlay.IsVisible = false;
        }

        // Landscape phone (desktop-style left rail per design intent)
        Resize(host, 820, 360);
        if (onStream)
        {
            Capture("mobile-landscape-1-stream", host);
        }
        else
        {
            Console.WriteLine("[SKIP] mobile-landscape-1-stream: the view is not on Stream");
        }
        if (NavClick(mobile, "RailChannels")) { Capture("mobile-landscape-2-channels", host); }
        if (NavClick(mobile, "RailStorage"))
        {
            Capture("mobile-landscape-3-storage", host, StorageLoaded(mobile));
            if (!_screensOnly)
            {
                CheckSessionPlotHeightInLandscape(mobile, host);
                CheckStatusBannerFits(mobile, host);
                CheckLoggedDataResultInView(mobile, host); // LoggedDataResultInView.cs (#1123)
                CheckLoggedDataListRows(); // LoggedDataListRows.cs (#1409)
                CheckBusyOverlayInView(mobile, host); // BusyOverlayInView.cs (#1327)
                CheckSessionQuestionsFit(mobile, host); // ConfirmQuestionFits.cs
            }
        }
        if (NavClick(mobile, "RailProfiles"))
        {
            Capture("mobile-landscape-4-profiles", host);
            if (!_screensOnly) { CheckProfileQuestionsFit(mobile, host); } // ConfirmQuestionFits.cs
        }
        // The last mobile screen is above.
        if (_screensOnly) { return; }

        CheckRailFits(mobile, host);
        if (NavClick(mobile, "RailStream"))
        {
            CheckRateRowFollowsTextSize(mobile, host);
            CheckRateNoticeShowsWhileStreaming(mobile, host);
            CheckSavedResultOpensLoggedData(mobile, host);
            CheckRecordingNoticeFits(mobile, host);
            CheckAlarmBoxesAboveKeyboard(mobile, host); // AlarmBoxesAboveKeyboard.cs
        }

        // Last in the mobile phase: it leaves the Storage pane on DEVICE LOGS, and no mobile
        // screen is captured after it.
        // In its own windows, with its own view-models: see PhoneControlsAligned.cs (#1289).
        CheckPhoneControlsAligned();
        CheckPhoneHeadersFit();
        CheckProfileAnswerInView(); // ProfileAnswerInView.cs
        CheckDesktopProfileAnswerInView(); // ProfileAnswerInView.cs
        CheckOffscreenPlot(mobile);
        CheckDeviceLogsConnectGoesToLiveGraph(mobile);
        CheckSdCardBusyCardInView(mobile, host); // SdCardBusyCardInView.cs (#1347)
        CheckChannelsScanGoesToLiveGraph(mobile);
        CheckDeviceLogsFolderShows(mobile, host);
        CheckPhoneQuestions(mobile, host); // QuestionsHoldInput.cs (#1425)
        CheckSdCardOutcomeShows(mobile, host);
        CheckImportNoticeTitleShows(mobile, host); // ImportNoticeTitleShows.cs (#1346)
        CheckWebLinkAnswerInView(mobile, host); // WebLinkAnswerInView.cs (#1417)
        CheckPhoneBusyCovers(mobile, host); // BusyCoverBlocksInput.cs (#1404)
        CheckSessionViewerClosesOnLeave(mobile, host); // SessionViewerClosesOnLeave.cs (#1392)
        CheckImportedSessionShows(mobile, host); // ImportedSessionShows.cs
        // After the last mobile capture: see NotificationBadgeClear.cs (#1305).
        CheckNotificationBadgeClear(mobile, host);
        CheckToolTips("mobile", host); // ToolTipsClearOfPointer.cs (#1460)
        CheckRecordingStoppedByCloseShowsOnReopen(mobile, host);
        // In its own windows, with its own view-models: see ChannelNameBox.cs (#1297).
        CheckChannelNameBox();
        // In its own window, with its own view-model: see ChannelSettingsInView.cs (#1022).
        CheckChannelSettingsInView();
        // In its own windows, with its own view-models: see ScaleErrorInView.cs (#1276).
        CheckScaleErrorInView();
        // In its own window, with its own sheet view-model: see DeviceSheetFits.cs.
        CheckDeviceSheetFits(mobile);
        CheckDeviceSpokenNames(mobile, host); // DeviceSpokenNames.cs
        CheckListsSpokenNames(mobile); // ListsSpokenNames.cs
        CheckDeviceAnswerInView(mobile); // DeviceAnswerInView.cs
        // In its own window, with its own view-model: see ChannelTilesStayPut.cs (#1287).
        CheckChannelTilesStayPut();
        // In its own windows, with its own view-models: see LongDeviceNames.cs (#1429).
        CheckLongDeviceNames();
        // In its own window, with its own shell: see FirstUseGuide.cs.
        CheckFirstUseGuide();
    }

    // #1106: exercise the actual tab commands and app lifecycle callbacks. Use a sentinel count
    // and dot opacity so the check can observe a redraw request even when no frame is presented.
    private static void CheckOffscreenPlot(MobileMainView mobile)
    {
        var shell = mobile.FindControl<MobileShellView>("StreamView")!;
        var vm = (MobileShellViewModel)shell.DataContext!;
        var plot = shell.FindControl<LivePlot>("Plot")!;
        var dot = shell.FindControl<Control>("RecDot")!;
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        void Background() => typeof(MobileMainView).GetMethod("OnAppDeactivated", flags)!.Invoke(mobile, [null, null]);
        void Resume() => typeof(MobileMainView).GetMethod("OnAppActivated", flags)!.Invoke(mobile, [null, null]);
        bool Skipped()
        {
            plot.SampleCount = -1;
            dot.Opacity = 0;
            // Make the render budget due. A skip must be due to visibility alone.
            typeof(MobileShellView).GetField("_lastRedrawMs", flags)!.SetValue(shell, Environment.TickCount64 - 500);
            typeof(MobileShellView).GetMethod("PollAndRedraw", flags)!.Invoke(shell, null);
            return plot.SampleCount == -1 && dot.Opacity == 0;
        }
        bool CaughtUp() => plot.SampleCount == vm.TotalSamples && dot.Opacity > 0;

        vm.IsConnected = true;
        vm.IsStreaming = true;
        vm.IsRecording = true;
        try
        {
            var ok = NavClick(mobile, "NavProfiles") && Skipped();
            Background();
            Resume();
            ok &= Skipped() && NavClick(mobile, "NavStream") && CaughtUp();
            Background();
            ok &= Skipped();
            Resume();
            ok &= CaughtUp();
            if (!ok) { _failed = true; }
            Console.WriteLine($"[{(ok ? "OK" : "FAIL")}] offscreen-plot: count and REC pause offscreen and catch up on return");
        }
        finally
        {
            vm.IsRecording = false;
            vm.IsStreaming = false;
            vm.IsConnected = false;
        }
    }

    // ---- Mobile: DEVICE LOGS with no device shows one way to connect, and it works (#819) ----
    //
    // With no device the pane showed an empty device picker, two buttons that did nothing, and an
    // amber box with no way to connect. It now shows the shared phone empty state (#1217), whose
    // Scan for devices button raises MobileEmptyState.ScanRequestedEvent, which MobileMainView
    // handles by showing Live Graph, where the connect controls are, and starting a scan. No unit
    // test can see that: the event crosses two views and the shell, and the test project builds no
    // controls. This check opens DEVICE LOGS in the real shell, checks what shows, presses the
    // button, and checks that Live Graph is on screen and scans. It saves no screen. Nothing is
    // connected in this phase, so ConnectedDevices is empty; the scan it starts is stopped at once.
    private static void CheckDeviceLogsConnectGoesToLiveGraph(MobileMainView mobile)
    {
        const string name = "devicelogs-no-device-connect";
        if (!NavClick(mobile, "NavStorage")) { return; }

        var storage = mobile.FindControl<ContentControl>("SecondaryHost")?.Content
            as Daqifi.Avalonia.Views.Mobile.StorageMobileView;
        var tab = storage?.FindControl<RadioButton>("DeviceLogsTab");
        if (storage is null || tab is null)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no Storage pane or no DEVICE LOGS tab");
            return;
        }
        // A raised Click runs the pivot's handler but does not check the tab; a tap does both.
        tab.IsChecked = true;
        tab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();

        var logs = storage.FindControl<ContentControl>("DeviceLogsHost")?.Content
            as Daqifi.Avalonia.Views.Mobile.DeviceLogsMobileView;
        var picker = logs?.GetVisualDescendants().OfType<ComboBox>().FirstOrDefault();
        if (logs is null || picker is null)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: DEVICE LOGS has no view or no device picker");
            return;
        }
        if (picker.IsEffectivelyVisible)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: with no device, the device picker is visible");
            return;
        }
        RequireEmptyStateScanGoesToLiveGraph(mobile, logs, name);
    }

    // ---- Mobile: Channels with no device has the same Scan for devices button (#1217) ----
    //
    // It had a dim "Scan for a device on the Live Graph tab" line and no button. The same check as
    // DEVICE LOGS above, on the Channels tab. It saves no screen.
    private static void CheckChannelsScanGoesToLiveGraph(MobileMainView mobile)
    {
        const string name = "channels-no-device-scan";
        if (!NavClick(mobile, "NavChannels")) { return; }
        if (mobile.FindControl<ContentControl>("SecondaryHost")?.Content is not Daqifi.Avalonia.Views.Mobile.ChannelsMobileView channels)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no Channels pane");
            return;
        }
        RequireEmptyStateScanGoesToLiveGraph(mobile, channels, name);
    }

    // The visible empty state in a pane must show its Scan for devices button, and a press of it must
    // show Live Graph and start a scan. The scan is stopped again, so no later check sees it. The
    // check stays offline (review of PR #1236): before the press it puts an OfflineWifiFinder in the
    // shell's WiFi finder seam and no mDNS finder, so the scan opens no socket and sends nothing to
    // the network, and it checks that the fake pass started and that the stop cancelled it.
    private static void RequireEmptyStateScanGoesToLiveGraph(MobileMainView mobile, Control pane, string name)
    {
        var state = pane.GetVisualDescendants().OfType<Daqifi.Avalonia.Views.Mobile.MobileEmptyState>()
            .FirstOrDefault(s => s.IsEffectivelyVisible);
        var button = state?.FindControl<Button>("ScanButton");
        if (button is not { IsEffectivelyVisible: true })
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: with no device, no visible empty state with a Scan for devices button");
            return;
        }

        var shell = mobile.FindControl<MobileShellView>("StreamView");
        var vm = shell?.DataContext as MobileShellViewModel;
        if (vm is null || vm.IsScanning)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no Live Graph view model, or it scans already");
            return;
        }

        // Internal seams of the shell's DiscoverySweep (fields, as the unit tests set them).
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var sweep = typeof(MobileShellViewModel).GetProperty("Discovery", flags)!.GetValue(vm)!;
        var wifiSeam = sweep.GetType().GetField("CreateWifiFinder", flags)!;
        var mdnsSeam = sweep.GetType().GetField("CreateMdnsFinder", flags)!;
        var (wifi, mdns) = (wifiSeam.GetValue(sweep), mdnsSeam.GetValue(sweep));
        var finder = new OfflineWifiFinder();
        wifiSeam.SetValue(sweep, (Func<WifiDeviceFinder>)(() => finder));
        mdnsSeam.SetValue(sweep, (Func<IDeviceFinder?>)(() => null));
        try
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
            var onStream = shell is { IsVisible: true } && mobile.FindControl<Control>("SecondaryHost") is { IsVisible: false };
            var scanning = vm.IsScanning;
            var started = finder.Started.Wait(TimeSpan.FromSeconds(5));
            if (vm.IsScanning) { vm.ScanCommand.Execute(null); Pump(); }
            var stopped = finder.Stopped.Wait(TimeSpan.FromSeconds(5));
            var ok = onStream && scanning && started && stopped && !vm.IsScanning;
            if (!ok) { _failed = true; }
            Console.WriteLine($"[{(ok ? "OK" : "FAIL")}]{(ok ? "  " : "")} {name}: Scan for devices " +
                              $"{(onStream ? "shows" : "did not show")} Live Graph and {(scanning ? "starts" : "did not start")} " +
                              $"a scan (offline pass started={started}, stopped={stopped})");
        }
        finally
        {
            wifiSeam.SetValue(sweep, wifi);
            mdnsSeam.SetValue(sweep, mdns);
        }
    }

    /// <summary>
    /// A WiFi finder that binds no socket and hears nothing: each pass waits until it is cancelled.
    /// The unicast queries to recent devices also run in the pass, so none is sent.
    /// </summary>
    private sealed class OfflineWifiFinder : WifiDeviceFinder
    {
        public ManualResetEventSlim Started { get; } = new();
        public ManualResetEventSlim Stopped { get; } = new();

        protected override async Task<IReadOnlyList<IDeviceInfo>> RunPassAsync(CancellationToken cancellationToken)
        {
            Started.Set();
            try { await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { Stopped.Set(); }
            return [];
        }
    }

    // ---- Mobile: the bucket folder of a log stays readable on a narrow phone (#1085) ----
    //
    // Two bucket folders can hold a log of one name. The folder is the only text that tells the
    // two rows apart, and at 360 dp the end of the name was trimmed, so "(P001)" and "(P002)" were
    // lost (review of PR #1189). The folder is now the first chip of the row, and the chips wrap.
    // A unit test cannot measure text, so this check poses a connected device with the two logs on
    // the real shell, at 384 x 800 and 360 x 740 and at 1.0x and 1.3x text. Each folder chip must
    // show its whole text, and every chip of its row must end on the screen and above the row's
    // Import, CSV and Delete buttons (#1286), which must be whole and on the screen too. The delete
    // question must fit, in landscape and in split screen too, and Return and Escape must answer no. In
    // a window with no room for the question, DELETE must be off. It also shows the busy text of an
    // import, an Import all and a CSV export of a bucket log, with a six-digit count: all of it must
    // show, inside the window. It saves no screen, and it puts the view model, the text size and the
    // window size back.
    private static void CheckDeviceLogsFolderShows(MobileMainView mobile, Window host)
    {
        const string name = "devicelogs-folder-shows";
        if (!NavClick(mobile, "NavStorage")) { return; }
        var storage = mobile.FindControl<ContentControl>("SecondaryHost")?.Content
            as Daqifi.Avalonia.Views.Mobile.StorageMobileView;
        var tab = storage?.FindControl<RadioButton>("DeviceLogsTab");
        if (tab is not null)
        {
            tab.IsChecked = true;
            tab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
        }
        var view = storage?.FindControl<ContentControl>("DeviceLogsHost")?.Content
            as Daqifi.Avalonia.Views.Mobile.DeviceLogsMobileView;
        if (view?.DataContext is not DeviceLogsViewModel logs)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no DEVICE LOGS view or no DeviceLogsViewModel");
            return;
        }

        // As CaptureDeviceLogs does: select first, then report connected, so no SD refresh starts.
        var device = new PosedSerialDevice();
        logs.ConnectedDevices.Add(device);
        logs.SelectedDevice = device;
        device.SetConnected(true);
        logs.SdCardState = SdCardState.Ok;
        const string file = "log_20261212_102426.bin";
        logs.DeviceFiles =
        [
            new Daqifi.Desktop.Models.SdCardFile { FileName = file, RelativePath = "P001/" + file, SizeInBytes = 10_752, CreatedDate = new DateTime(2026, 12, 12, 10, 24, 26) },
            new Daqifi.Desktop.Models.SdCardFile { FileName = file, RelativePath = "P002/" + file, SizeInBytes = 10_752, CreatedDate = new DateTime(2026, 12, 12, 10, 24, 26), IsImported = true },
        ];
        Rect Bounds(Control control) => new(control.TranslatePoint(default, host) ?? default, control.Bounds.Size);
        string? PhoneQuestionProblem() => QuestionProblem(
            view, host, logs, "DeleteSdCardFileQuestion", "CancelDeleteSdCardFileButton", "ConfirmDeleteSdCardFileButton");

        var ok = true;
        var seen = new List<string>();
        try
        {
            foreach (var (width, height) in new[] { (384, 800), (360, 740) })
            {
                Resize(host, width, height);
                foreach (var scale in new[] { 1.0, 1.3 })
                {
                    Daqifi.Avalonia.Services.FontScale.ApplyToApplication(scale);
                    Pump();
                    var parts = new List<string>();
                    foreach (var folder in new[] { "P001", "P002" })
                    {
                        var chip = view.GetVisualDescendants().OfType<TextBlock>()
                            .FirstOrDefault(b => b.IsEffectivelyVisible && b.Text == folder);
                        var whole = chip is not null && ShownText(chip) == folder
                            && chip.TextLayout.TextLines.All(l => !l.HasCollapsed && l.Width <= chip.Bounds.Width + 1);
                        // Every chip of the row (folder, date, format, size, IMPORTED on P002) and every button must be
                        // on the screen, and the buttons start below the chips: chips ran under the
                        // Import button and off the right edge before (review of PR #1189).
                        var row = (chip?.Parent as Control)?.Parent as Panel; // TextBlock, its chip, the row
                        var chips = row?.Children.OfType<Border>().Where(b => b.IsEffectivelyVisible).ToList() ?? [];
                        var buttons = row?.FindAncestorOfType<Grid>()?.GetVisualDescendants().OfType<Button>()
                            .Where(b => b.IsEffectivelyVisible).ToList() ?? [];
                        var clear = chips.Count == (folder == "P002" ? 5 : 4) && buttons.Count == 3
                                    && chips.All(c => Bounds(c).Right <= width)
                                    && buttons.All(b => Bounds(b).Left >= 0 && Bounds(b).Right <= width
                                                        && b.Bounds.Width >= 44 && b.Bounds.Height >= 36
                                                        && chips.All(c => Bounds(c).Bottom <= Bounds(b).Top));
                        ok &= whole && clear;
                        parts.Add($"{folder} {(chip is null ? "missing" : whole ? "whole" : "cut")}" +
                                  $"{(clear ? $", {chips.Count} chips and {buttons.Count} buttons clear" : $", {chips.Count} chips and {buttons.Count} buttons, one under another or off screen")}");
                    }

                    var question = PhoneQuestionProblem();
                    ok &= question is null;
                    parts.Add($"delete question {question ?? "fits, Return and Escape say no"}");
                    seen.Add(string.Create(CultureInfo.InvariantCulture, $"{width}x{height} {scale:0.0}x {string.Join(", ", parts)}"));

                    // The busy text of a bucket log (review of PR #1189): one line of it was wider
                    // than the phone, and the sample count, the only sign of progress, was cut. It
                    // must wrap and show all of its text inside the window. The three messages of
                    // import, Import all and CSV export, with a six-digit count.
                    string[] messages =
                    [
                        $"Importing {file} (P001)...\n145,360 samples",
                        $"Importing file 12 of 78: {file} (P002)...\n145,360 samples",
                        $"Exporting {file} (P001)...\n145,360 samples",
                    ];
                    var busyParts = new List<string>();
                    foreach (var message in messages)
                    {
                        logs.IsBusy = true;
                        logs.BusyMessage = message;
                        Pump();
                        var busy = view.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(b =>
                            b.IsEffectivelyVisible && AutomationProperties.GetAutomationId(b) == "DeviceLogsBusyMessage");
                        var lines = busy?.TextLayout.TextLines ?? [];
                        var allShown = busy is not null
                            && lines.All(l => !l.HasCollapsed && l.Width <= busy.Bounds.Width + 1)
                            && string.Concat(ShownText(busy).Where(c => !char.IsWhiteSpace(c)))
                               == string.Concat(message.Where(c => !char.IsWhiteSpace(c)))
                            && Bounds(busy) is var r && r.Left >= 0 && r.Right <= width && r.Bottom <= height;
                        ok &= allShown;
                        busyParts.Add($"{(allShown ? "whole" : "CUT")} in {lines.Count} line(s)");
                    }
                    logs.IsBusy = false;
                    logs.BusyMessage = string.Empty;
                    seen.Add(string.Create(CultureInfo.InvariantCulture, $"{width}x{height} {scale:0.0}x busy text {string.Join(", ", busyParts)}"));
                }
            }

            // The question in landscape and in a small split-screen part, where the pane is much
            // lower than the card (review of PR #1304).
            foreach (var (width, height) in new[] { (820, 360), (740, 320), (384, 250) })
            {
                Resize(host, width, height);
                foreach (var scale in new[] { 1.0, 1.3 })
                {
                    Daqifi.Avalonia.Services.FontScale.ApplyToApplication(scale);
                    Pump();
                    var question = PhoneQuestionProblem();
                    ok &= question is null;
                    seen.Add(string.Create(CultureInfo.InvariantCulture, $"{width}x{height} {scale:0.0}x delete question {question ?? "fits"}"));
                }
            }

            // The small pop-up windows of a Galaxy A16, down to the smallest one (review of PR #1304).
            // The question opens in the small window, and also before the window becomes small.
            foreach (var (width, height) in new[] { (326, 235), (220, 356), (221, 220), (220, 220) })
            {
                foreach (var scale in new[] { 1.0, 1.3 })
                {
                    Daqifi.Avalonia.Services.FontScale.ApplyToApplication(scale);
                    foreach (var openFirst in new[] { false, true })
                    {
                        var problem = SmallWindowQuestionProblem(view, host, logs, width, height, openFirst, out var answer);
                        ok &= problem is null;
                        seen.Add(string.Create(CultureInfo.InvariantCulture, $"{width}x{height} {scale:0.0}x delete question {(openFirst ? "open before the resize" : "opened there")} {problem ?? answer}"));
                    }
                }
            }
        }
        finally
        {
            Daqifi.Avalonia.Services.FontScale.ApplyToApplication(1.0);
            logs.IsBusy = false;
            logs.BusyMessage = string.Empty;
            logs.DeviceFiles = [];
            device.SetConnected(false);
            logs.SelectedDevice = null!;
            logs.ConnectedDevices.Remove(device);
            Resize(host, 384, 800);
            Pump();
        }

        if (!ok) { _failed = true; }
        Console.WriteLine($"[{(ok ? "OK" : "FAIL")}]{(ok ? "  " : "")} {name}: {string.Join("; ", seen)} " +
                          "(each folder chip must be whole, every chip and button of its row must be on the screen with the buttons below the chips, " +
                          "and the busy text must show all its text inside the window)");
    }

    /// <summary>
    /// Shows the delete question in a small window. DELETE must be on only while the text has room and
    /// both buttons are whole. If not, the hint must be whole. A larger window must bring the question
    /// back, and a click in the middle of the small one, where the hint is, must answer no.
    /// </summary>
    private static string? SmallWindowQuestionProblem(
        Control view, Window window, DeviceLogsViewModel logs, int width, int height, bool openFirst, out string answer)
    {
        T Part<T>(string id) where T : Control => view.GetVisualDescendants().OfType<T>()
            .First(c => c.Name == id || AutomationProperties.GetAutomationId(c) == id);
        static bool Whole(Control part, Control outer) => part.TranslatePoint(default, outer) is { } p && p.X >= 0 && p.Y >= 0
            && p.X + part.Bounds.Width <= outer.Bounds.Width + 0.5 && p.Y + part.Bounds.Height <= outer.Bounds.Height + 0.5;

        answer = "";
        using var close = new Closer(logs);
        Resize(window, openFirst ? 384 : width, openFirst ? 800 : height);
        _ = logs.DeleteFileCommand.ExecuteAsync(logs.DeviceFiles[0]);
        Pump();
        Resize(window, width, height);
        Pump();

        var delete = Part<Button>("ConfirmDeleteSdCardFileButton");
        var hint = Part<TextBlock>("DeleteQuestionNoRoomText");
        var room = Part<ScrollViewer>("DeleteQuestionScroll").Bounds.Height;
        var buttons = Part<StackPanel>("DeleteQuestionButtons");
        var readable = room >= 60 && Whole(buttons, view) && Whole(delete, buttons) && Whole(Part<Button>("CancelDeleteSdCardFileButton"), buttons);
        if (delete.IsEffectivelyEnabled != readable) { return $"has DELETE {(readable ? "off" : "on")} with {room:0} px for its text"; }
        if (hint.IsEffectivelyVisible == readable) { return $"{(readable ? "shows" : "does not show")} the hint"; }
        if (!readable && (!Whole(hint, view) || ShownText(hint) != hint.Text)) { return $"cuts the hint to '{ShownText(hint)}'"; }
        answer = readable ? "fits" : "asks for a larger window";

        Resize(window, 384, 800);
        Pump();
        if (!delete.IsEffectivelyEnabled || hint.IsEffectivelyVisible) { return "does not come back in a larger window"; }
        Resize(window, width, height);
        Pump();
        if (readable) { return null; }

        var middle = view.TranslatePoint(new Point(view.Bounds.Width / 2, view.Bounds.Height / 2), window) ?? default;
        window.MouseMove(middle, RawInputModifiers.None);
        window.MouseDown(middle, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(middle, MouseButton.Left, RawInputModifiers.None);
        Pump();
        return logs.ConfirmOverlay.IsOpen || logs.HasImportOutcome ? "does not take a tap as no" : null;
    }

    /// <summary>
    /// Presses the delete button of the first SD card row two times (#1286), and answers the question
    /// with Return and then with Escape. Returns what is wrong, or null: the buttons must be whole
    /// inside the view, the end of the message must be reachable by a scroll where the text scrolls,
    /// and each key must close the question and delete nothing.
    /// </summary>
    private static string? QuestionProblem(
        Control view, Window window, DeviceLogsViewModel logs, string? scrolledMessageId, params string[] buttonIds)
    {
        Control? Find(Visual root, string id) => root.GetVisualDescendants().OfType<Control>()
            .FirstOrDefault(c => c.IsEffectivelyVisible && (c.Name == id || AutomationProperties.GetAutomationId(c) == id));

        foreach (var (key, physical) in new[] { (Key.Enter, PhysicalKey.Enter), (Key.Escape, PhysicalKey.Escape) })
        {
            if (Find(view, "DeleteSdCardFileButton") is not Button { IsEffectivelyEnabled: true } delete) { return "has no enabled button"; }
            delete.Focus();
            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
            window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
            Pump();
            if (!logs.ConfirmOverlay.IsOpen) { return "did not open"; }
            // An early return must not leave the question open for the next size.
            using var close = new Closer(logs);

            static bool Inside(Control? part, Control outer) =>
                part?.TranslatePoint(default, outer) is { } p && p.X >= 0 && p.Y >= 0
                && p.X + part.Bounds.Width <= outer.Bounds.Width + 0.5 && p.Y + part.Bounds.Height <= outer.Bounds.Height + 0.5;

            if (buttonIds.FirstOrDefault(id => !Inside(Find(view, id), view)) is { } cut) { return $"does not show {cut} whole"; }

            if (scrolledMessageId is not null)
            {
                // Some lines of text at least, or the user cannot read while scrolling.
                var message = Find(view, scrolledMessageId) as TextBlock;
                var scroller = message?.FindAncestorOfType<ScrollViewer>();
                if (message is null || scroller is null || !Inside(scroller, view)
                    || scroller.Bounds.Height < 60)
                {
                    return $"has no room for its text ({scroller?.Bounds.Height ?? 0:0} px)";
                }

                // The first question was left at its end, so the second one shows if it starts there.
                if (scroller.Offset.Y > 0) { return "does not start at its first line"; }
                // The first line of the message is the file name.
                if ((message.TranslatePoint(default, scroller)?.Y ?? double.MaxValue)
                    + message.TextLayout.TextLines[0].Height > scroller.Bounds.Height)
                {
                    return "does not show the file name without a scroll";
                }

                scroller.ScrollToEnd();
                Pump();
                if ((message.TranslatePoint(default, scroller)?.Y ?? double.MaxValue) + message.Bounds.Height > scroller.Bounds.Height + 0.5)
                {
                    return "cannot scroll to the end of its text";
                }
            }

            window.KeyPress(key, RawInputModifiers.None, physical, null);
            window.KeyRelease(key, RawInputModifiers.None, physical, null);
            Pump();
            // A yes would send the delete to the posed device, which refuses it with a notice.
            if (logs.ConfirmOverlay.IsOpen || logs.HasImportOutcome || logs.IsBusy) { return $"did not take {key} as no"; }
        }

        return null;
    }

    private sealed class Closer(DeviceLogsViewModel logs) : IDisposable
    {
        public void Dispose()
        {
            logs.ConfirmOverlay.Cancel();
            Pump();
        }
    }

    // ---- Desktop: the buttons of an SD card row fit at the minimum window size (#1286) ----
    //
    // The DataGrid scrolls sideways when its columns are wider than the pane, so a button that does
    // not fit is off the screen and no test sees it. This check shows two logs, one in a bucket
    // folder, and fails unless Import, CSV and Delete of each row are whole inside the list, at
    // 1440x900 and at the minimum size. It also asks and declines the delete. It saves no screen.
    private static void CheckSdRowButtonsFit(Window main, DeviceLogsViewModel logs)
    {
        const string name = "devicelogs-row-buttons-fit";
        if (MinimumWindowSize(main) is not { } minimum) { return; }

        logs.SdCardState = SdCardState.Ok;
        logs.DeviceFiles =
        [
            new() { FileName = "log_20261221_134625.bin", SizeInBytes = 1_072_693_248, CreatedDate = new DateTime(2026, 12, 21, 10, 46, 25) },
            new() { FileName = "log_20261221_101500.bin", RelativePath = "P001/log_20261221_101500.bin", SizeInBytes = 10_752, CreatedDate = new DateTime(2026, 12, 21, 10, 15, 0), IsImported = true },
        ];
        var problems = new List<string>();
        foreach (var (width, height) in new[] { DesktopSize, minimum })
        {
            Resize(main, width, height);
            var list = main.GetVisualDescendants().OfType<DataGrid>()
                .First(g => AutomationProperties.GetAutomationId(g) == "SdCardFileList");
            foreach (var id in new[] { "ImportSdCardFileButton", "ExportSdCardFileToCsvButton", "DeleteSdCardFileButton" })
            {
                var buttons = list.GetVisualDescendants().OfType<Button>()
                    .Where(b => b.IsEffectivelyVisible && AutomationProperties.GetAutomationId(b) == id).ToList();
                if (buttons.Count != 2) { problems.Add($"{buttons.Count} of 2 {id} at {width}x{height}"); }
                foreach (var button in buttons)
                {
                    var right = (button.TranslatePoint(default, list)?.X ?? double.MaxValue) + button.Bounds.Width;
                    if (right > list.Bounds.Width) { problems.Add($"{id} ends at {right:0} of {list.Bounds.Width:0} at {width}x{height}"); }
                }
            }

            if (QuestionProblem(main, main, logs, null, "ConfirmCancelButton", "ConfirmAffirmativeButton") is { } question)
            {
                problems.Add($"the delete question {question} at {width}x{height}");
            }
        }

        logs.DeviceFiles = [];
        Resize(main, DesktopSize.Width, DesktopSize.Height);
        if (problems.Count > 0) { _failed = true; }
        Console.WriteLine($"[{(problems.Count == 0 ? "OK" : "FAIL")}]{(problems.Count == 0 ? "  " : "")} {name}: " +
                          (problems.Count == 0 ? "Import, CSV and Delete are whole; Return and Escape say no" : string.Join("; ", problems)));
    }

    // ---- Desktop: the scroll bar of a long list covers no row button (review of PR #1304) ----
    //
    // The scroll bar draws over the rows. It is thin until the pointer is on it, then it grows and
    // takes the clicks at the right edge of the list. This check fills the SD card list and the
    // session list, moves the pointer onto the bar until it is expanded, and then asks what a click
    // on each button of a row lands on. It also clicks the centre of the SD card Delete button and
    // fails unless the question opens. At 1440x900 and at the minimum size. It saves no screen.
    private static void CheckRowButtonsClearOfScrollBar(Window main, DaqifiViewModel vm, DeviceLogsViewModel logs)
    {
        const string name = "row-buttons-clear-of-scroll-bar";
        if (MinimumWindowSize(main) is not { } minimum) { return; }

        logs.SdCardState = SdCardState.Ok;
        logs.DeviceFiles = [.. Enumerable.Range(0, 60).Select(i => new Daqifi.Desktop.Models.SdCardFile
        {
            FileName = $"log_20261221_10{i:00}25.bin",
            SizeInBytes = 1_072_693_248,
            CreatedDate = new DateTime(2026, 12, 21, 10, i, 25),
        })];
        var sessions = Enumerable.Range(1, 60).Select(i => new LoggingSession { ID = -i, Name = $"Session {i}" }).ToList();
        // The names and rates of two devices are longer than a row at the minimum size (#662).
        sessions[0].SampleCount = 123_456_789;
        sessions[0].Duration = TimeSpan.FromSeconds(37_230);
        sessions[0].Status = SessionStatus.ImportFailed;
        sessions[0].GapCount = 3;
        sessions[0].DeviceMetadata = [.. new[] { 3500, 7000 }.Select((hz, i) => new SessionDeviceMetadata
        {
            DeviceSerialNo = $"SERIAL-{i}", DeviceName = "Nq1", DeviceLabel = $"Temperature rig {i + 1}", SamplingFrequencyHz = hz,
        })];
        foreach (var session in sessions) { vm.LoggedData.LoggingSessions.Add(session); }

        var problems = new List<string>();
        foreach (var (width, height) in new[] { DesktopSize, minimum })
        {
            Resize(main, width, height);
            foreach (var (deviceLogs, listId, deleteId) in new[]
                     { (true, "SdCardFileList", "DeleteSdCardFileButton"), (false, "LoggedSessionList", "DeleteSessionButton") })
            {
                vm.IsDeviceLogsTabSelected = deviceLogs;
                main.GetVisualDescendants().OfType<RadioButton>()
                    .First(r => AutomationProperties.GetAutomationId(r) == (deviceLogs ? DeviceLogsTabId : "AppLogsTab")).IsChecked = true;
                Pump();
                if (ScrollBarProblem(main, listId, deleteId, out var centre) is { } problem)
                {
                    problems.Add($"{listId} {problem} at {width}x{height}");
                }

                if (!deviceLogs)
                {
                    problems.AddRange(new[] { "INCOMPLETE IMPORT", "GAPS" }.Where(chip => !ChipShowsInTheFirstRow(main, chip))
                        .Select(chip => $"the chip {chip} is cut or hidden at {width}x{height}"));
                    continue;
                }

                main.MouseMove(centre, RawInputModifiers.None);
                main.MouseDown(centre, MouseButton.Left, RawInputModifiers.None);
                main.MouseUp(centre, MouseButton.Left, RawInputModifiers.None);
                Pump();
                if (!logs.ConfirmOverlay.IsOpen) { problems.Add($"a click on the centre of {deleteId} does nothing at {width}x{height}"); }
                logs.ConfirmOverlay.Cancel();
                Pump();
            }
        }

        main.MouseMove(new Point(1, 1), RawInputModifiers.None);
        foreach (var session in sessions) { vm.LoggedData.LoggingSessions.Remove(session); }
        logs.DeviceFiles = [];
        vm.IsDeviceLogsTabSelected = true;
        Resize(main, DesktopSize.Width, DesktopSize.Height);
        if (problems.Count > 0) { _failed = true; }
        Console.WriteLine($"[{(problems.Count == 0 ? "OK" : "FAIL")}]{(problems.Count == 0 ? "  " : "")} {name}: " +
                          (problems.Count == 0 ? "the expanded bar is beside the buttons of both lists, and the warnings of a session show" : string.Join("; ", problems)));
    }

    /// <summary>Whether the first session has this chip, and all of it is to the left of the buttons of the row.</summary>
    private static bool ChipShowsInTheFirstRow(Window main, string chip)
    {
        var list = main.GetVisualDescendants().OfType<Control>().First(c => AutomationProperties.GetAutomationId(c) == "LoggedSessionList");
        var text = list.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.IsEffectivelyVisible && t.Text == chip);
        var buttons = list.GetVisualDescendants().OfType<Button>().First(b => AutomationProperties.GetName(b) == "Session settings");
        return text?.FindAncestorOfType<Border>() is { } border
            && border.TranslatePoint(new Point(border.Bounds.Width, 0), main) is { } right
            && buttons.TranslatePoint(default, main) is { } left
            && right.X <= left.X;
    }

    /// <summary>Expands the vertical scroll bar of a list and says which button of the second row it
    /// covers, or null.</summary>
    private static string? ScrollBarProblem(Window main, string listId, string deleteId, out Point deleteCentre)
    {
        deleteCentre = default;
        var list = main.GetVisualDescendants().OfType<Control>()
            .First(c => AutomationProperties.GetAutomationId(c) == listId);
        var bar = list.GetVisualDescendants().OfType<ScrollBar>()
            .FirstOrDefault(b => b.Orientation == Avalonia.Layout.Orientation.Vertical && b.IsEffectivelyVisible);
        if (bar is null) { return "has no scroll bar"; }

        Point At(Visual control, double x) => control.TranslatePoint(new Point(x, control.Bounds.Height / 2), main) ?? default;
        main.MouseMove(At(bar, bar.Bounds.Width - 2), RawInputModifiers.None);
        // A dispatcher timer expands the bar after a delay. Pump() does not run timers, so this lets
        // the dispatcher run.
        for (var i = 0; i < 10 && !bar.IsExpanded; i++)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            Dispatcher.UIThread.MainLoop(stop.Token);
        }
        Pump();
        if (!bar.IsExpanded) { return "has a scroll bar that did not expand"; }

        var delete = list.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible && AutomationProperties.GetAutomationId(b) == deleteId)
            .OrderBy(b => At(b, 0).Y).ElementAt(1);
        deleteCentre = At(delete, delete.Bounds.Width / 2);
        var barLeft = At(bar, 0).X;
        foreach (var button in ((Panel)delete.Parent!).Children.OfType<Button>().Where(b => b.IsVisible))
        {
            var right = At(button, button.Bounds.Width);
            if (right.X > barLeft) { return $"has {right.X - barLeft:0} px of a button under the expanded bar of {bar.Bounds.Width:0} px"; }
            foreach (var x in new[] { button.Bounds.Width / 2, button.Bounds.Width - 2 })
            {
                if (main.InputHitTest(At(button, x)) is not Visual hit || !hit.GetSelfAndVisualAncestors().Contains(button))
                {
                    return "has a button that does not get a click";
                }
            }
        }

        return null;
    }

    // ---- Mobile: closing the app while it records says so on the next open, on any tab (#1015) ----
    //
    // A swipe in Recents destroys the activity: the stream view detaches, its view model is
    // disposed, and that stops the recording. The next open attaches the same views with a new
    // view model, which shows the old recording's result on Live Graph. The app can reopen on
    // another tab, where Live Graph is hidden (review of PR #1040), so the shell then shows Live
    // Graph. No unit test can see that: it needs the real views, a detach and an attach. This check
    // selects Channels, marks the stream view model as recording, takes the shell out of the window
    // and puts it back, and reads the banner on screen. No device and no recorder session are open,
    // so the result is "no samples". It saves no screen, and it closes the banner after.
    private static void CheckRecordingStoppedByCloseShowsOnReopen(MobileMainView mobile, Window host)
    {
        const string name = "recording-stopped-by-close-shows-on-reopen";
        Resize(host, 384, 800);
        if (!NavClick(mobile, "NavChannels")) { return; }
        var shell = mobile.FindControl<MobileShellView>("StreamView");
        if (shell?.DataContext is not MobileShellViewModel before)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no StreamView view model");
            return;
        }

        before.IsRecording = true;
        host.Content = null;
        Pump();
        host.Content = mobile;
        MobileShellViewModel? after = null;
        for (var i = 0; i < 50; i++)
        {
            Pump();
            after = shell.DataContext as MobileShellViewModel;
            if (after is { IsSavingRecording: false, HasRecordingOutcome: true }) { break; }
        }

        var banner = shell.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("recordOutcome"));
        var text = after?.RecordingOutcome ?? "";
        var ok = after is not null && !ReferenceEquals(after, before)
                 && banner is { IsEffectivelyVisible: true }
                 && text.StartsWith("The app was closed, so the recording stopped. ", StringComparison.Ordinal)
                 && mobile.FindControl<Control>("SecondaryHost") is { IsVisible: false };
        if (!ok) { _failed = true; }
        Console.WriteLine($"[{(ok ? "OK" : "FAIL")}]{(ok ? "  " : "")} {name} 384x800 from Channels: " +
                          $"new view model={(after is not null && !ReferenceEquals(after, before))}, " +
                          $"banner on screen={banner?.IsEffectivelyVisible ?? false}, text=\"{text}\"");
        after?.DismissRecordingOutcomeCommand.Execute(null);
        Pump();
    }

    // ---- Device Logs: the LOGGED DATA pane's second tab, in each of its five empty states ----
    //
    // WHY THIS PHASE EXISTS (#280). DeviceLogsView.axaml carries FIVE empty states — NO FILES, NO
    // DEVICE, NO SD CARD, DEVICE BUSY, SD CARD ERROR — and until this ran, not one of them was in
    // the manifest. The desktop sweep photographs the Logged Data pane on its default tab (APP
    // LOGS) and nothing ever switched to DEVICE LOGS, so `grep DeviceLogs` over this file returned
    // nothing. The mobile Storage screens are not cover for it either: those render
    // Views/Mobile/DeviceLogsMobileView.axaml, a different file with its own markup.
    //
    // That was not theoretical. #276 moved three of the five onto the shared emptyTitle/emptyBody
    // classes — for these three the sentence went 13px/MaxWidth=320 to 15px/MaxWidth=420, a reflow
    // rather than a recolour — and its own body discloses that this is the one conversion the gate
    // did not cover. It was verified by hand through a throwaway capture site that was then
    // reverted, so nothing in the repo retained the evidence and the next change here would have
    // got no gate either.
    //
    // WHY ONE SIZE AND NOT TWO. The desktop sweep runs at 1440x900 and again at MainWindow's own
    // declared minimum, so putting these five INTO it would have added ten screens, a 29% larger
    // manifest for one pane. This is a separate phase at DesktopSize, the way the dialogs are a
    // separate phase at each dialog's own declared size. What that does not cover is these five
    // states at 720x480; the pane is the same centred-content layout the desktop-min sweep already
    // exercises on four sibling panes, and adding the second size later is five more names here.
    //
    // WHAT IT MUST NOT DO. The same rule the dialog phase runs under: nothing may start device
    // discovery or talk to hardware. Four of the five states need CanAccessSdCard true, which
    // needs a device reporting IsConnected — see PosedSerialDevice for how that is reached without
    // a transport, and note that selecting the device while it still reads disconnected is what
    // keeps DeviceLogsViewModel.OnSelectedDeviceChanged from firing a real SD refresh at it.
    private static void CaptureDeviceLogs(Window? main)
    {
        if (main is null)
        {
            _failed = true;
            Console.WriteLine("[FAIL] device logs: MainWindow null");
            return;
        }
        if (main.DataContext is not DaqifiViewModel vm)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] device logs: MainWindow.DataContext is " +
                              $"{main.DataContext?.GetType().Name ?? "null"}, not DaqifiViewModel, " +
                              "so the Logged Data pane's DeviceLogsViewModel cannot be reached");
            return;
        }

        // Tab index 1 is Logged Data, the same index the sweep captures as <prefix>-2-loggeddata.
        // Gated for the reason every navigation here is gated: without it the five screens below
        // would be five pictures of whatever pane was showing instead.
        if (!Set(vm, "SelectedIndex", 1))
        {
            _failed = true;
            Console.WriteLine("[SKIP] device logs: SelectedIndex is not writable on the " +
                              "view-model, so the Logged Data pane cannot be selected");
            return;
        }

        // The pivot inside the pane. By AutomationId rather than by position among the two
        // RadioButtons, for the reason SelectTab matches dialog tabs on their header: an index or
        // an ordinal is silently wrong the moment a tab is inserted before it, and the wrong tab
        // saved under the right filename passes every check this tool has.
        var tabs = main.GetVisualDescendants()
                       .OfType<RadioButton>()
                       .Where(r => AutomationProperties.GetAutomationId(r) == DeviceLogsTabId)
                       .ToArray();
        if (tabs.Length != 1)
        {
            _failed = true;
            Console.WriteLine(
                $"[SKIP] device logs: the Logged Data pane holds {tabs.Length} controls with " +
                $"AutomationId '{DeviceLogsTabId}' (LoggedDataPanePrototype.axaml declares one). " +
                "With none the DEVICE LOGS tab is unreachable; with several this would be " +
                "checking an arbitrary one of them. Not capturing the APP LOGS tab under these " +
                "five names.");
            return;
        }
        tabs[0].IsChecked = true;
        Pump();

        var logs = vm.DeviceLogsViewModel;
        // Same end state the desktop sweep waits on: all three flyouts are one SplitView and this
        // phase captures with the pane CLOSED, so "closed means 0 wide" is the fact to wait for
        // rather than inferring rest from stillness (#278).
        var paneAtRest = DesktopPaneAtRest(main, "devicelogs");

        // 1. No device. The state a capture run is already in — nothing is connected, and nothing
        //    here connects anything — so this one needs no posing at all.
        CaptureDeviceLogsState(main, "devicelogs-1-no-device", "DeviceLogsNoDeviceTitle",
                               "NO DEVICE CONNECTED", paneAtRest);
        RequireOpensConnectionDialog(main, "devicelogs-1-no-device", "ConnectDeviceButtonDeviceLogs");

        // The remaining four all need CanAccessSdCard true, i.e. a selected device that reports
        // itself connected over USB or WiFi. Add it to the bound collection BEFORE selecting it:
        // the ComboBox's SelectedItem is two-way, and a SelectedItem that is not among its items
        // is written straight back as null.
        var device = new PosedSerialDevice();
        logs.ConnectedDevices.Add(device);
        logs.SelectedDevice = device;
        // Only now does the device report connected. Selecting an already-connected device runs
        // OnSelectedDeviceChanged's CanAccessSdCard branch, which fires a real SD refresh at it;
        // flipping IsConnected afterwards instead reaches the same gate through the view-model's
        // own connectivity subscription (RaiseSdGateChanged) and starts nothing.
        device.SetConnected(true);
        Pump();

        // 2. Connected, card OK, nothing on it. DeviceFiles is empty, so HasNoFiles falls out of
        //    SdCardState alone.
        logs.SdCardState = SdCardState.Ok;
        Pump();
        CaptureDeviceLogsState(main, "devicelogs-2-no-files", "DeviceLogsNoFilesTitle",
                               "NO FILES", paneAtRest);

        // 3/4/5 are posed through the app's OWN classifier rather than by assigning three strings
        // here. SdCardFailureClassifier.Classify is what decides the state, the terse message and
        // the guidance sentence in production, so routing through it means these screens photograph
        // the app's copy and not the harness's opinion of it — and a change to that copy moves the
        // baseline, which is the point of photographing them at all.
        PoseSdCardFailure(logs, new SdCardNotPresentException(rawDeviceResponse: []));
        CaptureDeviceLogsState(main, "devicelogs-3-no-sd-card", "DeviceLogsNoSdCardTitle",
                               "NO SD CARD", paneAtRest);

        // Streaming rather than SD logging: the two differ only in which guidance sentence the
        // classifier picks, and one of them has to be the one in the picture.
        PoseSdCardFailure(logs, new SdOperationBlockedException(SdOperationBlockedReason.Streaming));
        CaptureDeviceLogsState(main, "devicelogs-4-device-busy", "DeviceLogsBusyTitle",
                               "DEVICE BUSY", paneAtRest);

        // The classifier's default arm — an unattributed failure — is the one that produces the red
        // panel. Its StatusMessage ends with the exception's own text, so the panel shows this literal
        // after "Details:"; fixed and invented, like every other seeded string here,
        // because anything a real device produced would vary per host.
        PoseSdCardFailure(logs, new IOException(SdCardErrorText));
        CaptureDeviceLogsState(main, "devicelogs-5-sd-card-error", "DeviceLogsErrorTitle",
                               "SD CARD ERROR", paneAtRest);

        if (!_screensOnly)
        {
            CheckSdRowButtonsFit(main, logs);
            CheckRowButtonsClearOfScrollBar(main, vm, logs);
            CheckDesktopBusyCovers(main, vm, logs); // BusyCoverBlocksInput.cs (#1404)
            CheckSdListKeepsItsPlace(main, logs);
        }

        // Put the window back the way the desktop sweep left it, for the reason CaptureDesktop
        // gives: nothing after this reads the posed view-model, and "put it back" is cheaper than
        // establishing that.
        logs.SelectedDevice = null!;
        logs.ConnectedDevices.Remove(device);
        tabs[0].IsChecked = false;
        Set(vm, "SelectedIndex", 0);
    }

    // ---- Desktop: the Live Graph notice after REC off fits (#1224) ----
    //
    // Posed through the view model's own ShowRecordingOutcome (internal, so by reflection) with a
    // save that is already done, so the text is the app's own. The run fails unless the notice
    // reads that text and the whole notice is on screen, with its OPEN and close buttons, at
    // 1440x900 and at the window's minimum size. (The desktop has no text scale: FontScale is the
    // phone's.) Then OPEN, pressed after the user left Logged Data on its SD card tab, must show
    // the ON THIS COMPUTER tab, and both tabs must still select by a click after it. The notice of a
    // recording to the SD card (#1318) must fit too, and its OPEN must show the SD card tab. It saves no
    // screen: a new screen also needs the count in the workflow. It puts
    // the notice, the tab and the window size back as it found them.
    private static void CheckRecordingNoticeFits(Window? main)
    {
        const string name = "livegraph-recording-notice";
        var show = typeof(DaqifiViewModel).GetMethod("ShowRecordingOutcome", BindingFlags.Instance | BindingFlags.NonPublic);
        var showText = typeof(DaqifiViewModel).GetMethod("SetRecordingOutcome", BindingFlags.Instance | BindingFlags.NonPublic);
        if (main?.DataContext is not DaqifiViewModel vm || show is null || showText is null || MinimumWindowSize(main) is not { } minimum)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no MainWindow DaqifiViewModel, notice method or minimum size");
            return;
        }

        var cut = new List<string>();
        // Every part of the notice is on screen, at both window sizes.
        void RequireWhole(string what)
        {
            foreach (var (width, height) in new[] { DesktopSize, minimum })
            {
                Resize(main, width, height);
                foreach (var id in new[] { "RecordingOutcomeNotice", "RecordingOutcomeText", "OpenRecordingOutcomeButton", "DismissRecordingOutcomeButton" })
                {
                    var part = main.GetVisualDescendants().OfType<Control>()
                        .FirstOrDefault(c => c.Name == id || AutomationProperties.GetAutomationId(c) == id);
                    var at = part?.TranslatePoint(default, main);
                    var whole = part is not null && at is { } p && part.IsEffectivelyVisible
                                && part.Bounds.Width > 0 && p.X >= -0.5 && p.Y >= -0.5
                                && p.X + part.Bounds.Width <= main.Bounds.Width + 0.5
                                && p.Y + part.Bounds.Height <= main.Bounds.Height + 0.5
                                && part.Bounds.Height >= part.DesiredSize.Height - part.Margin.Top - part.Margin.Bottom - 0.5;
                    if (!whole) { cut.Add($"{what}: {id} at {width}x{height}"); }
                }
            }
        }

        try
        {
            Set(vm, "SelectedIndex", 0);
            show.Invoke(vm, [new Daqifi.Desktop.Logger.LoggingSession(1, "Session 1"), Task.FromResult<long?>(3824)]);
            Pump();
            RequireRenderedText(main, name, "RecordingOutcomeText", "Session 1 saved: 3,824 samples.");

            RequireWhole("a recording to the computer");

            // OPEN from the SD card tab comes back to ON THIS COMPUTER, where the recording is
            // (review of PR #1244), and the user can still switch tabs after it.
            // The Logged Data pane is in the visual tree only while its tab is selected, so the
            // radio buttons are found again after each tab change.
            RadioButton? Tab(string id) => main.GetVisualDescendants().OfType<RadioButton>()
                .FirstOrDefault(r => AutomationProperties.GetAutomationId(r) == id);
            Set(vm, "SelectedIndex", 1);
            Pump();
            if (Tab(DeviceLogsTabId) is not { } sdBefore)
            {
                cut.Add("DeviceLogsTab not found");
            }
            else
            {
                sdBefore.IsChecked = true;
                Pump();
                Set(vm, "SelectedIndex", 0);
                Pump();
                vm.OpenRecordingOutcomeCommand.Execute(null);
                Pump();
                if (Tab("AppLogsTab") is not { } computer || Tab(DeviceLogsTabId) is not { } sd)
                {
                    cut.Add($"after OPEN, tab {vm.SelectedIndex} shows no AppLogsTab or DeviceLogsTab");
                }
                else
                {
                    if (vm.SelectedIndex != 1 || computer.IsChecked != true || sd.IsChecked == true)
                    {
                        cut.Add($"OPEN from the SD card tab: tab {vm.SelectedIndex}, computer {computer.IsChecked}, SD card {sd.IsChecked}");
                    }

                    sd.IsChecked = true;
                    Pump();
                    if (vm.IsComputerLogsTabSelected || computer.IsChecked == true)
                    {
                        cut.Add("the SD card tab does not select after OPEN");
                    }

                    computer.IsChecked = true;
                    Pump();
                    if (!vm.IsComputerLogsTabSelected || sd.IsChecked == true)
                    {
                        cut.Add("the computer tab does not select after OPEN");
                    }
                }
            }

            // After a recording to the SD card (#1318): the same notice, with its own button, which
            // shows the DAQiFi SD CARD tab. The first text is the one for a device that did not
            // confirm its log.
            var recorder = SeedSerialDevice();
            foreach (var (text, warning) in new[]
                     {
                         ("The device did not confirm that the log on the SD card is closed. To check it, open Logged Data, DAQiFi SD CARD.", true),
                         ("Logging to the SD card stopped (0:08). To get the log, open Logged Data, DAQiFi SD CARD.", false),
                     })
            {
                Set(vm, "SelectedIndex", 0);
                showText.Invoke(vm, [text, warning, null]);
                Set(vm, nameof(DaqifiViewModel.RecordingOutcomeDevice), recorder);
                Pump();
                RequireRenderedText(main, name, "RecordingOutcomeText", text);
                RequireWhole(text);
                var open = main.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "OpenRecordingOutcomeButton");
                if (open?.Content as string != "OPEN SD CARD LOGS") { cut.Add($"the SD card button reads '{open?.Content}'"); }
            }

            // OPEN needs the device that recorded in the pane's list.
            vm.DeviceLogsViewModel.ConnectedDevices.Add(recorder);
            vm.OpenRecordingOutcomeCommand.Execute(null);
            Pump();
            vm.DeviceLogsViewModel.ConnectedDevices.Remove(recorder);
            vm.DeviceLogsViewModel.SelectedDevice = null!;
            if (vm.SelectedIndex != 1 || Tab(DeviceLogsTabId)?.IsChecked != true || Tab("AppLogsTab")?.IsChecked == true)
            {
                cut.Add("OPEN SD CARD LOGS does not show the SD card tab");
            }

            vm.IsComputerLogsTabSelected = true;
            Pump();
        }
        finally
        {
            vm.DismissRecordingOutcomeCommand.Execute(null);
            Set(vm, "SelectedIndex", 0);
            Resize(main, DesktopSize.Width, DesktopSize.Height);
            Pump();
        }

        if (cut.Count > 0) { _failed = true; }
        Console.WriteLine(cut.Count == 0
            ? $"[OK]   {name}: the whole notice, OPEN and close at {DesktopSize.Width}x{DesktopSize.Height} and {minimum.Width}x{minimum.Height}; OPEN from the SD card tab shows ON THIS COMPUTER"
            : $"[FAIL] {name}: {string.Join(", ", cut)}");
    }

    // ---- Desktop: a recording shows on every pane (#1265) ----
    //
    // Turns REC on with no device, as a user does. Until the first sample, the header and the tab must
    // say that the recording waits, and no red dot, REC ON or clock may show (#1108). Then puts a
    // sample on the plot, and looks at each tab at 1440x900 and at the
    // window's minimum size: the red dot and the clock under the Live Graph label must be whole,
    // must not cover the label, and must move no tab. A screen reader must find "Recording" in the
    // tab. Logged Data has no session, so it must say that a recording runs. After REC off the dot
    // goes. It saves no screen, for the clock runs.
    private static void CheckRecordingShowsOnEveryPane(Window? main)
    {
        const string name = "recording-shows-on-every-pane";
        if (main?.DataContext is not DaqifiViewModel vm || MinimumWindowSize(main) is not { } minimum
            || main.FindControl<TabControl>("MainTabs") is not { } tabs)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no MainWindow DaqifiViewModel, MainTabs or minimum size");
            return;
        }

        var wrong = new List<string>();
        Control? Rail() => main.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => c.Name == "RailRecording");
        double[] TabTops() => tabs.GetVisualDescendants().OfType<TabItem>()
            .Select(t => t.TranslatePoint(default, main)?.Y ?? -1).ToArray();
        bool Shows(string text) => main.GetVisualDescendants().OfType<TextBlock>()
            .Any(t => t.IsEffectivelyVisible && t.Text == text);
        static IEnumerable<AutomationPeer> Peers(AutomationPeer peer) =>
            peer.GetChildren().SelectMany(child => Peers(child).Prepend(child));

        try
        {
            var topsWithout = TabTops();
            if (Rail() is not { IsEffectivelyVisible: false }) { wrong.Add("the dot shows with no recording"); }

            // An earlier check can leave the logger in Log to Device mode, in which nothing waits.
            Daqifi.Desktop.Logger.LoggingManager.Instance.CurrentMode = Daqifi.Desktop.Models.LoggingMode.Stream;
            vm.IsRecording = true;
            // The app saves the session row and starts the devices on another thread, and a REC off
            // in that time waits for the start to end. On a busy machine that takes seconds (#1329).
            if (!PumpUntil(() => !vm.IsStartingRun)) { wrong.Add("the start of the recording did not end"); }
            if (!vm.IsRecording) { wrong.Add("the recording did not start"); }

            bool Recorded() => Shows("REC ON") || Shows("REC") || Shows("ELAPSED") || Shows(vm.LoggingElapsed);
            if (!Shows("WAITING FOR THE FIRST SAMPLE") || !Shows("REC WAITING") || !Shows("WAITING") || Recorded())
            {
                wrong.Add("before the first sample, the window does not say that the recording waits");
            }

            vm.Plotter.Log(new Daqifi.Desktop.Channel.DataSample
            {
                ChannelName = "AI0", DeviceName = "Nyquist", DeviceSerialNo = SeedSerialNumber,
                Type = Daqifi.Core.Channel.ChannelType.Analog, Color = "#FFD32F2F", Value = 1,
                TimestampTicks = 638000000000000000
            });
            // The plot takes its samples on a dispatcher timer, and Pump() does not run timers.
            for (var i = 0; i < 100 && vm.IsWaitingForFirstSample; i++)
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
                Dispatcher.UIThread.MainLoop(stop.Token);
            }
            Pump();
            if (!Shows("REC ON") || !Shows("ELAPSED") || Shows("REC WAITING") || Shows("WAITING"))
            {
                wrong.Add("after the first sample, the window does not say REC ON");
            }

            foreach (var (width, height) in new[] { DesktopSize, minimum })
            {
                Resize(main, width, height);
                for (var tab = 0; tab < 5; tab++)
                {
                    Set(vm, "SelectedIndex", tab);
                    Pump();
                    var at = $"tab {tab} at {width}x{height}";
                    var rail = Rail();
                    var label = main.GetVisualDescendants().OfType<TextBlock>()
                        .First(t => t.Text == "Live Graph" && t.Classes.Contains("navTabHeaderLabel"));
                    if (rail is not { IsEffectivelyVisible: true, Bounds.Width: > 0 }
                        || rail.TranslatePoint(default, main) is not { } top
                        || label.TranslatePoint(new Point(0, label.Bounds.Height), main) is not { } labelBottom
                        || rail.GetVisualAncestors().OfType<TabItem>().First() is not { } item
                        || item.TranslatePoint(new Point(item.Bounds.Width, item.Bounds.Height), main) is not { } end)
                    {
                        wrong.Add($"{at}: no dot");
                        continue;
                    }

                    if (top.Y < labelBottom.Y - 0.5 || top.X < 0 || top.X + rail.Bounds.Width > end.X + 0.5
                        || top.Y + rail.Bounds.Height > end.Y + 0.5)
                    {
                        wrong.Add($"{at}: the dot and clock ({top.X:0.#},{top.Y:0.#} {rail.Bounds.Size}) are cut or cover the label, which ends at {labelBottom.Y:0.#}");
                    }

                    if (!Peers(ControlAutomationPeer.CreatePeerForElement(item)).Any(p => p.IsControlElement() && p.GetName() == "Recording"))
                    {
                        wrong.Add($"{at}: the tab has no part named Recording");
                    }

                    if (tab == 1 && !(Shows("RECORDING IN PROGRESS") && !Shows("NO SESSIONS")))
                    {
                        wrong.Add($"{at}: Logged Data does not say that a recording runs");
                    }
                }
            }

            Resize(main, DesktopSize.Width, DesktopSize.Height);
            Pump();
            if (!TabTops().SequenceEqual(topsWithout)) { wrong.Add("the tabs moved"); }

            Set(vm, "SelectedIndex", 1);
            vm.IsRecording = false;
            if (!PumpUntil(() => Rail() is { IsEffectivelyVisible: false })) { wrong.Add("the dot stays after REC off"); }
            if (!PumpUntil(() => Shows("NO SESSIONS"))) { wrong.Add("Logged Data does not go back to NO SESSIONS"); }
        }
        finally
        {
            vm.IsRecording = false;
            vm.DismissRecordingOutcomeCommand.Execute(null);
            Set(vm, "SelectedIndex", 0);
            Resize(main, DesktopSize.Width, DesktopSize.Height);
            Pump();
        }

        if (wrong.Count > 0) { _failed = true; }
        Console.WriteLine(wrong.Count == 0
            ? $"[OK]   {name}: the dot and clock on all 5 tabs at {DesktopSize.Width}x{DesktopSize.Height} and {minimum.Width}x{minimum.Height}; Logged Data says that a recording runs"
            : $"[FAIL] {name}: {string.Join("; ", wrong)}");
    }

    // LoggedDataPanePrototype.axaml's DEVICE LOGS pivot.
    private const string DeviceLogsTabId = "DeviceLogsTab";

    // The device-reported detail line on the SD CARD ERROR panel. Fixed literal, for the reason
    // SeedPortName and friends are: it is rendered into a PNG whose bytes are the gate.
    private const string SdCardErrorText = "SD card read failed (0x0B)";

    /// <summary>
    /// Applies a classified SD card failure the way the view-model's own <c>ApplyFailureState</c>
    /// does — state, terse message, guidance — from the app's classifier rather than from three
    /// literals here.
    /// </summary>
    private static void PoseSdCardFailure(DeviceLogsViewModel logs, Exception cause)
    {
        var failure = SdCardFailureClassifier.Classify(cause);
        logs.SdCardState = failure.State;
        logs.SdCardErrorMessage = failure.StatusMessage;
        logs.SdCardErrorGuidance = failure.Guidance;
        Pump();
    }

    /// <summary>
    /// Reads the posed empty state back out of the visual tree by its title, then captures.
    /// </summary>
    /// <remarks>
    /// The assert is not decoration, and it matters more on a FIRST recording than anywhere else in
    /// this harness. These five panels sit in one Grid cell and differ only in which of them is
    /// visible, so a state that failed to pose renders as an empty pane — and with no
    /// <c>x:DataType</c> in this view, a renamed view-model member produces exactly that silently.
    /// A picture of an empty pane recorded as the baseline would then be the gate's idea of
    /// correct. <see cref="RequireRenderedText"/> reads the title element by
    /// <c>AutomationProperties.AutomationId</c> and fails by name if it is absent, invisible, or
    /// reads something else.
    /// </remarks>
    private static void CaptureDeviceLogsState(
        Window main, string name, string titleAutomationId, string title, EndState? paneAtRest)
    {
        RequireRenderedText(main, name, titleAutomationId, title);
        Capture(name, main, paneAtRest);
    }

    /// <summary>
    /// A real <see cref="SerialStreamingDevice"/> that answers <c>IsConnected</c> from a field.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Four of the five Device Logs states are behind <c>DeviceLogsViewModel.CanAccessSdCard</c>,
    /// which wants a selected device that <em>is connected</em> over USB or WiFi. In production
    /// <c>AbstractStreamingDevice.IsConnected</c> reads through to a live Core device, and there is
    /// no way to produce one of those without a transport — which this harness may never open. That
    /// property is <c>virtual</c>, so overriding it is the whole of the divergence: everything else
    /// the view and the view-model touch — <c>ConnectionType</c>, <c>DeviceDisplayName</c>,
    /// <c>DisplayIdentifier</c>, the notification plumbing — is the app's own type behaving
    /// normally, which is what keeps these screens a picture of the app rather than of a stub.
    /// </para>
    /// <para>
    /// Constructed with the same fixed literals the dialog scenarios seed, so the device name and
    /// port that land in the PNG cannot vary by host or by run.
    /// </para>
    /// </remarks>
    private class PosedSerialDevice()
        : SerialStreamingDevice(SeedPortName, SeedDeviceName, SeedSerialNumber, SeedFirmwareVersion)
    {
        private bool _connected;

        public override bool IsConnected => _connected;

        /// <summary>
        /// Sets the connected state and notifies, which is what the view-model's own connectivity
        /// subscription listens for — the same signal a real device raises off Core's
        /// <c>StatusChanged</c>.
        /// </summary>
        public void SetConnected(bool connected)
        {
            if (_connected == connected) { return; }
            _connected = connected;
            OnPropertyChanged(nameof(IsConnected));
        }
    }

    // ---- Dialogs: the Windows IDialogService shows, built by hand and seeded ----
    //
    // WHY THIS PHASE EXISTS (#213). XAML in this repo is not compile-checked: the views carry no
    // x:DataType, so every binding resolves by reflection at run time. A green build therefore
    // cannot tell you whether a TextBlock renders, whether its binding resolves, or whether a
    // StaticResource brush exists — and dialogs were the one family of surfaces this harness
    // never constructed, so nothing else could tell you either. Three changes in a row shipped
    // with an explicit "I did not render this dialog" disclosure before this existed.
    //
    // WHAT A SCENARIO MUST NOT DO. Nothing here may start device discovery. The dialog view-models
    // expose it as a separate call (ConnectionDialogViewModel.StartConnectionFinders), never from a
    // constructor, so building one is inert — and it must stay that way: a real SerialDeviceFinder
    // opens every DAQiFi VID/PID COM port on the machine, which would both render a real device's
    // serial number into a screen that is supposed to be byte-reproducible and interfere with a
    // board another process is using. Seed the bound collections directly instead, as these do.
    // (Constructing a SerialStreamingDevice is safe: its SerialPort is constructed, never opened.)
    private static void CaptureDialogs()
    {
        foreach (var screen in DialogScreens())
        {
            Window dialog;
            try
            {
                dialog = screen.Build();
            }
            catch (Exception ex)
            {
                // Log the whole exception: a view-model constructor that throws here is usually a
                // missing DI registration or a renamed member, and the stack is the diagnostic.
                _failed = true;
                Console.WriteLine($"[FAIL] {screen.Name}: building the dialog threw: {ex}");
                continue;
            }

            try
            {
                ShowForCapture(dialog, screen.Size);

                // Both gated, and neither followed by a capture when it fails, for the reason
                // NavClick is gated: a dialog left on the wrong tab, or one still animating, would
                // be saved under this screen's name. A missing screen is caught by
                // VerifyExpectedScreens; a mislabelled one passes every check this tool has.
                if (screen.Prepare != null && !screen.Prepare(dialog)) { continue; }
                if (!SettleIndeterminateProgress(dialog, screen)) { continue; }

                Quiesce(dialog);
                screen.Inspect?.Invoke(dialog);
                Capture(screen.Name, dialog);
            }
            catch (Exception ex)
            {
                _failed = true;
                Console.WriteLine($"[FAIL] {screen.Name}: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                // Close through the window's own Closing handler rather than dropping the
                // reference, so each dialog's real teardown runs — ConnectionDialog's, for one,
                // calls the view-model's Close(). Exercising it is free coverage; skipping it
                // would leave this harness the only caller in the app that does not.
                try { dialog.Close(); Pump(); }
                catch (Exception ex) { Console.WriteLine($"[WARN] closing {screen.Name}: {ex.Message}"); }
            }
        }
    }

    /// <summary>One dialog state worth gating.</summary>
    private sealed class DialogScreen
    {
        /// <summary>Screen name, also the PNG filename. Must appear in <c>ExpectedScreens</c>.</summary>
        public required string Name { get; init; }

        /// <summary>
        /// Builds the window and seeds its view-model. Runs AFTER the app bootstrap, because the
        /// real dialog view-models resolve services out of the DI container.
        /// </summary>
        public required Func<Window> Build { get; init; }

        /// <summary>
        /// Capture size. Required, and it should be the size the window's own AXAML declares.
        /// </summary>
        /// <remarks>
        /// Not optional, because the obvious alternative — let a <c>SizeToContent</c> dialog size
        /// itself and shoot whatever layout produced — is measurably NOT what the app shows.
        /// <c>DuplicateDeviceDialog</c> declares <c>MinWidth="480" MinHeight="280"</c>; headless,
        /// its <c>Bounds</c>, <c>ClientSize</c>, <c>DesiredSize</c> and <c>Width</c>/<c>Height</c>
        /// all come back 460x248, i.e. under its own stated minimum, because nothing in the
        /// headless windowing stack applies a window's min/max the way a real platform window does.
        /// A capture at that size would be a picture of a dialog no user has. So the autosizing
        /// alert family (<c>ErrorDialog</c>, <c>SuccessDialog</c>, <c>DuplicateDeviceDialog</c>,
        /// <c>MessageDialog</c>) is deliberately NOT covered here yet — see README, "Dialogs".
        /// </remarks>
        public required (int Width, int Height) Size { get; init; }

        /// <summary>
        /// State that needs a realized visual tree — selecting a tab, reaching a templated part.
        /// Runs after <c>Show()</c>. Returns false to skip the capture rather than save the wrong
        /// screen under this name.
        /// </summary>
        public Func<Window, bool>? Prepare { get; init; }

        /// <summary>
        /// Opt in to freezing indeterminate progress animations instead of failing on them. See
        /// <see cref="SettleIndeterminateProgress"/>: prefer seeding the state that hides the
        /// animation, and reach for this only when the animation IS the state under test.
        /// </summary>
        public bool FreezeIndeterminateProgress { get; init; }

        /// <summary>
        /// Reads the state under test back out of the visual tree, separately from the pixels.
        /// </summary>
        public Action<Window>? Inspect { get; init; }
    }

    // Fixed, invented device identity, shared by every scenario that needs one. Literals rather
    // than anything discovered or generated: these strings are rendered into the PNG, so a value
    // that varied by host or by run would put the difference straight into the baseline.
    private const string SeedPortName = "COM7";
    private const string SeedDeviceName = "DAQiFi Nq1";
    private const string SeedSerialNumber = "1024";
    private const string SeedFirmwareVersion = "1.0.1.24";

    private static SerialStreamingDevice SeedSerialDevice() =>
        new(SeedPortName, SeedDeviceName, SeedSerialNumber, SeedFirmwareVersion);

    /// <summary>
    /// The connect dialog with one discovered USB device seeded into the list. Shared by the two
    /// USB scenarios so the only difference between their pixels is the error message.
    /// </summary>
    private static ConnectionDialog ConnectDialogWithOneSerialDevice(string? serialConnectError)
    {
        // The parameterless constructor is the one the app uses; it resolves IDialogService out of
        // the container, which is up because this phase runs after SetupWithLifetime.
        var vm = new ConnectionDialogViewModel();
        // A listed device also hides the "Scanning for USB devices…" overlay — see
        // SettleIndeterminateProgress. This is the state a user is in whenever a device has been
        // found, so it is the honest way to get a still frame here rather than a workaround.
        var device = SeedSerialDevice();
        vm.AvailableSerialDevices.Add(device);
        // Selected, as discovery leaves a list of one device (issue #772; the view model's unit tests
        // pin that). Seeded here because this Add bypasses the discovery path that selects it.
        vm.SelectedSerialDevices.Add(device);
        vm.SerialConnectError = serialConnectError;
        return new ConnectionDialog { DataContext = vm };
    }

    // The connect dialog's own declared size (ConnectionDialog.axaml: Width 560, Height 500).
    private static readonly (int Width, int Height) ConnectDialogSize = (560, 500);

    private const string SerialConnectErrorText =
        "Could not connect to 'DAQiFi Nq1'. The device may be in use by another application " +
        "or not responding.";

    private const string ManualPortErrorText =
        "COM99 is not a serial port on this system.";

    // The literal in ConnectionDialog.axaml, so the capture fails if the text and this copy part.
    private const string UsbScanHelpText =
        "No device found yet. Make sure that the device is on and that the USB cable carries data. " +
        "Some cables only charge. If the device still does not show, try another USB port.";

    private static IEnumerable<DialogScreen> DialogScreens()
    {
        // The empty state, which is what the dialog looks like every time it opens. The indeterminate
        // "Scanning…" bar IS this screen, so it is the one scenario that freezes rather than seeds.
        yield return new DialogScreen
        {
            Name = "dialog-connect-wifi-scanning",
            Size = ConnectDialogSize,
            Build = () => new ConnectionDialog { DataContext = new ConnectionDialogViewModel() },
            Prepare = w => SelectTab(w, "dialog-connect-wifi-scanning", "WiFi"),
            FreezeIndeterminateProgress = true,
        };

        yield return new DialogScreen
        {
            Name = "dialog-connect-usb-idle",
            Size = ConnectDialogSize,
            Build = () => ConnectDialogWithOneSerialDevice(serialConnectError: null),
            Prepare = w => SelectTab(w, "dialog-connect-usb-idle", "USB"),
        };

        // The pair that earns its place: with SerialConnectError null the error row collapses to
        // zero height, so comparing these two shows whether the message costs layout when absent.
        yield return new DialogScreen
        {
            Name = "dialog-connect-usb-error",
            Size = ConnectDialogSize,
            Build = () => ConnectDialogWithOneSerialDevice(SerialConnectErrorText),
            Prepare = w => SelectTab(w, "dialog-connect-usb-error", "USB"),
            Inspect = w => RequireRenderedText(
                w, "dialog-connect-usb-error", "SerialConnectError", SerialConnectErrorText),
        };

        // The USB tab after a full pass found nothing (#1118): still scanning, so the bar is frozen
        // as on the WiFi screen, now with the help text under it.
        yield return new DialogScreen
        {
            Name = "dialog-connect-usb-nothing",
            Size = ConnectDialogSize,
            Build = () => new ConnectionDialog
            {
                DataContext = new ConnectionDialogViewModel { SerialScanFoundNothing = true },
            },
            Prepare = w => SelectTab(w, "dialog-connect-usb-nothing", "USB"),
            FreezeIndeterminateProgress = true,
            Inspect = w => RequireRenderedText(
                w, "dialog-connect-usb-nothing", "UsbScanHelp", UsbScanHelpText),
        };

        yield return new DialogScreen
        {
            Name = "dialog-connect-manual-usb-error",
            Size = ConnectDialogSize,
            Build = () =>
            {
                var vm = new ConnectionDialogViewModel();
                // Order matters: OnManualPortNameChanged clears a stale error when the port name is
                // edited, so setting the name second would wipe the message this screen is about.
                vm.ManualPortName = "COM99";
                vm.ManualPortError = ManualPortErrorText;
                return new ConnectionDialog { DataContext = vm };
            },
            Prepare = w => SelectTab(w, "dialog-connect-manual-usb-error", "Manual USB"),
            Inspect = w => RequireRenderedText(
                w, "dialog-connect-manual-usb-error", "ManualPortError", ManualPortErrorText),
        };

        // A second dialog, and a second Window class, so this phase is a mechanism rather than one
        // dialog's special case. Its two states are picked by IsConfiguring / IsExportComplete, so
        // between them they show that a scenario can drive a view-model state machine and not just
        // set a string.
        yield return new DialogScreen
        {
            Name = "dialog-export-configure",
            Size = ExportDialogSize,
            Build = () => new ExportDialog { DataContext = SeedExportViewModel() },
        };

        // The result state, and specifically the FAILED one: it swaps the icon, the message and two
        // of the three buttons off a single bool, which is a lot of rendering to take on trust.
        yield return new DialogScreen
        {
            Name = "dialog-export-failed",
            Size = ExportDialogSize,
            Build = () =>
            {
                var vm = SeedExportViewModel();
                vm.ExportSucceeded = false;
                vm.ExportResultMessage = "Export failed: the destination folder is not writable.";
                vm.IsExportComplete = true;
                return new ExportDialog { DataContext = vm };
            },
        };

        // The bootloader dialog mid-flash. This is the one state in the app that a user could get
        // stuck in: the scrim covers every control the dialog has, including its own Cancel button,
        // and until issue #241 nothing under it offered a way out — a stalled flash meant killing
        // the app. The screen exists to gate the control that fixes that. Its binding is compiled
        // now (issue #327), so a renamed command fails the build — but a deleted or re-gated button
        // still compiles, and only a rendered screen shows the scrim is escapable.
        yield return new DialogScreen
        {
            Name = "dialog-firmware-uploading",
            Size = FirmwareDialogSize,
            Build = () =>
            {
                // The download service is stubbed because the real one is the only collaborator a
                // bare construction reaches: the constructor kicks off LoadFirmwareOptionsAsync,
                // which queries the firmware release feed. A capture must not depend on the
                // network, and a version string fetched at capture time would land in the baseline.
                // The update service comes from the container and is never called — no scenario
                // starts a flash, and starting one is on the destructive denylist besides.
                var vm = new FirmwareDialogViewModel(
                    hidDeviceName: "DAQiFi Bootloader",
                    firmwareDownloadService: new OfflineFirmwareDownloadService())
                {
                    UploadFirmwareProgress = 42,
                    IsFirmwareUploading = true,
                };
                return new FirmwareDialog { DataContext = vm };
            },
            Inspect = w => RequireRenderedText(
                w, "dialog-firmware-uploading", "FirmwareCancelUpload", "Cancel upload"),
        };

        // The same dialog after the user tried to close it mid-upload (issue #539). A close used to
        // remove the window and leave the upload running with nothing on screen; the window must now
        // refuse the close and say why. Prepare does the close, so this screen is also the only gate on
        // FirmwareDialog.OnClosing itself: if the window goes away, there is nothing to capture and the
        // run fails. The refused window stays open until the harness shuts the app down, which forces
        // every window closed.
        yield return new DialogScreen
        {
            Name = "dialog-firmware-close-refused",
            Size = FirmwareDialogSize,
            Build = () =>
            {
                // Seeded exactly like dialog-firmware-uploading, for the same reasons.
                var vm = new FirmwareDialogViewModel(
                    hidDeviceName: "DAQiFi Bootloader",
                    firmwareDownloadService: new OfflineFirmwareDownloadService())
                {
                    UploadFirmwareProgress = 42,
                    IsFirmwareUploading = true,
                };
                return new FirmwareDialog { DataContext = vm };
            },
            Prepare = w =>
            {
                w.Close();
                Pump();
                if (w.IsVisible) { return true; }

                _failed = true;
                Console.WriteLine("[FAIL] dialog-firmware-close-refused: Close() during an upload " +
                                  "removed the window; it must refuse the close (issue #539)");
                return false;
            },
            Inspect = w => RequireRenderedText(
                w, "dialog-firmware-close-refused", "FirmwareCloseRefusedNotice",
                "An upload is in progress. Cancel the upload or wait until it completes."),
        };
    }

    // The firmware dialog's own declared size (FirmwareDialog.axaml: Width 500, Height 380).
    private static readonly (int Width, int Height) FirmwareDialogSize = (500, 380);

    /// <summary>
    /// A firmware download service that reports nothing to download. Every member returns the
    /// "no release" answer rather than throwing, so the dialog's best-effort option load finishes
    /// quietly and the harness never opens a socket.
    /// </summary>
    private sealed class OfflineFirmwareDownloadService : IFirmwareDownloadService
    {
        public Task<WifiFirmwareDownloadResult?> DownloadWifiFirmwareAsync(
            string destinationDirectory,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult<WifiFirmwareDownloadResult?>(null);

        public Task<string?> DownloadLatestFirmwareAsync(
            string destinationDirectory,
            bool includePreRelease = false,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

        public Task<string?> DownloadFirmwareByTagAsync(
            string tagName,
            string destinationDirectory,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

        public Task<FirmwareReleaseInfo?> GetLatestReleaseAsync(
            bool includePreRelease = false,
            CancellationToken cancellationToken = default) => Task.FromResult<FirmwareReleaseInfo?>(null);

        public Task<FirmwareReleaseInfo?> GetLatestWifiReleaseAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<FirmwareReleaseInfo?>(null);

        public Task<FirmwareUpdateCheckResult> CheckForUpdateAsync(
            string deviceVersionString,
            bool includePreRelease = false,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public void InvalidateCache() { }
    }

    // The size the export dialog opens with for one session (ExportDialog.axaml: Width 560, and a form of 448 in a margin of 16).
    private static readonly (int Width, int Height) ExportDialogSize = (560, 480);

    /// <summary>
    /// The export dialog's real view-model over a fixed session id, with a fixed destination path.
    /// </summary>
    /// <remarks>
    /// The path is a literal rather than anything resolved from the environment because it is
    /// RENDERED: a real user directory would put the capturing machine's home directory into the
    /// PNG and the baseline would then be per-developer. Nothing here reads the session out of the
    /// database — the id is only carried until an export is started, which no scenario does.
    /// </remarks>
    private static ExportDialogViewModel SeedExportViewModel() =>
        new(sessionId: 1) { ExportFilePath = "/Users/daqifi/Documents/session-1.csv" };

    // ---- dialog helpers ----

    // SizeToContent.Manual first, mirroring CaptureDesktop: several of these dialogs autosize by
    // default, and an autosizing window ignores an assigned Width/Height.
    private static void ShowForCapture(Window w, (int Width, int Height) size)
    {
        w.SizeToContent = SizeToContent.Manual;
        w.Width = size.Width;
        w.Height = size.Height;
        w.Show();
        Pump();
    }

    /// <summary>
    /// Selects the tab whose header is <paramref name="header"/>, or fails the run.
    /// </summary>
    /// <remarks>
    /// By header rather than by index. An index is silently wrong the moment a tab is inserted
    /// before it — and the wrong tab saved under the right filename is the one failure a visual
    /// gate must never produce, because it passes every downstream check while being a picture of
    /// something else. Matching on the header makes selecting and asserting the same act.
    /// The connect dialog's TabControl has no <c>x:Name</c>, hence the visual-tree search.
    /// </remarks>
    private static bool SelectTab(Window w, string screenName, string header)
    {
        var tabs = w.GetVisualDescendants().OfType<TabControl>().FirstOrDefault();
        if (tabs is null)
        {
            _failed = true;
            Console.WriteLine($"[SKIP] {screenName}: no TabControl in the dialog's visual tree");
            return false;
        }

        var items = tabs.Items.OfType<TabItem>().ToArray();
        var match = items.FirstOrDefault(t => string.Equals(t.Header as string, header, StringComparison.Ordinal));
        if (match is null)
        {
            _failed = true;
            var found = items.Length == 0
                ? "none"
                : string.Join(", ", items.Select(t => $"'{t.Header}'"));
            Console.WriteLine($"[SKIP] {screenName}: no tab with header '{header}' (found: {found}); " +
                              "not capturing the previously selected tab under this name");
            return false;
        }

        tabs.SelectedItem = match;
        Pump();
        return true;
    }

    /// <summary>
    /// Deals with indeterminate <c>ProgressBar</c>s before the settle loop meets them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the trap that makes a naive dialog capture fail, and the failure does not point at
    /// its cause. An indeterminate progress bar never stops animating, so <c>SettledFrame</c> burns
    /// all 40 rounds and <c>Capture</c> correctly refuses to save a moving frame — the run reports
    /// "still changing after 40 settle rounds" and says nothing about a progress bar. The connect
    /// dialog puts one behind a "Scanning…" overlay on three of its five tabs, so it is the
    /// DEFAULT state of the dialog most likely to be captured next.
    /// </para>
    /// <para>
    /// Two remedies, and the choice is per scenario rather than global on purpose. The settle rule
    /// is load-bearing — CI has caught a real six-pixel race with it (#201) — so it is never
    /// loosened for everything.
    /// </para>
    /// <list type="number">
    /// <item>PREFERRED: seed the state that hides the animation, the way
    /// <see cref="ConnectDialogWithOneSerialDevice"/> puts a device in the list. Nothing is faked — that is a state the app really has.</item>
    /// <item><c>FreezeIndeterminateProgress</c>, for a screen whose whole subject is the scanning
    /// state. A frozen bar renders as its empty track rather than as a moving pill, so the PNG is
    /// not what a user sees at any given instant; the [INFO] line below records that, so the empty
    /// track is never read as a rendering bug.</item>
    /// </list>
    /// <para>
    /// Anything else fails LOUDLY and by name, which is the point: the next person to add a dialog
    /// gets told what is moving instead of spending an hour on a settle-loop timeout.
    /// </para>
    /// </remarks>
    private static bool SettleIndeterminateProgress(Window w, DialogScreen screen)
    {
        // Only the bars actually on screen. IsEffectivelyVisible, not IsVisible: a TabControl
        // realizes one tab's content at a time, and a collapsed overlay's bar animates nothing.
        var live = w.GetVisualDescendants()
                    .OfType<ProgressBar>()
                    .Where(p => p.IsIndeterminate && p.IsEffectivelyVisible)
                    .ToArray();
        if (live.Length == 0) { return true; }

        if (!screen.FreezeIndeterminateProgress)
        {
            _failed = true;
            Console.WriteLine(
                $"[SKIP] {screen.Name}: {live.Length} indeterminate ProgressBar(s) are visible " +
                $"({DescribeBars(live)}). An indeterminate bar never stops animating, so the " +
                "settle loop would burn all its rounds and the capture would be refused as a " +
                "moving frame. Either seed the state that hides it (preferred - e.g. add a device " +
                "to its list), or set FreezeIndeterminateProgress on this " +
                "scenario if the scanning state is what you are photographing.");
            return false;
        }

        foreach (var bar in live)
        {
            bar.IsIndeterminate = false;
        }
        Pump();
        Console.WriteLine(
            $"[INFO] {screen.Name}: froze {live.Length} indeterminate ProgressBar(s) " +
            $"({DescribeBars(live)}); each renders as its empty track, not as the moving " +
            "indicator a user sees.");
        return true;
    }

    private static string DescribeBars(IEnumerable<ProgressBar> bars) =>
        string.Join("; ", bars.Select(b => $"{b.Bounds.Width}x{b.Bounds.Height} at {b.Bounds.Position}"));

    /// <summary>
    /// Asserts that the element carrying <paramref name="automationId"/> is on screen, has non-zero
    /// bounds, and holds exactly <paramref name="expected"/> — and prints what it found either way.
    /// </summary>
    /// <remarks>
    /// The picture alone is not proof. A TextBlock whose binding silently failed to resolve and one
    /// that rendered an empty string are indistinguishable in a screenshot, and with no
    /// <c>x:DataType</c> anywhere in these views the first case is exactly what a renamed view-model
    /// member produces. So read the element back out of the tree and say so in the log, separately
    /// from the pixels. <c>AutomationProperties.AutomationId</c> rather than <c>x:Name</c> because
    /// these views already carry ids on the interesting elements, for the UI automation to use.
    /// </remarks>
    /// <summary>
    /// #988: the Channels and DEVICE LOGS empty states get the shell's ShowConnectionDialogCommand
    /// through the window's DataContext, because their own DataContext is a pane view model. The
    /// compiler checks the member name; only a real window shows that the binding finds the shell.
    /// A null Command renders the same button, so a capture alone cannot see it.
    /// </summary>
    private static void RequireOpensConnectionDialog(Window main, string screenName, string automationId)
    {
        var expected = (main.DataContext as DaqifiViewModel)?.ShowConnectionDialogCommand;
        var buttons = main.GetVisualDescendants().OfType<Button>()
                          .Where(b => AutomationProperties.GetAutomationId(b) == automationId)
                          .ToArray();
        if (buttons.Length != 1 || !buttons[0].IsEffectivelyVisible || expected is null
            || !ReferenceEquals(buttons[0].Command, expected))
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {screenName}: expected one visible '{automationId}' whose Command " +
                              $"is the shell's ShowConnectionDialogCommand; found {buttons.Length}, " +
                              $"Command={buttons.FirstOrDefault()?.Command?.GetType().Name ?? "(null)"}");
            return;
        }
        Console.WriteLine($"[OK]   {screenName}: {automationId} runs ShowConnectionDialogCommand");
    }

    private static void RequireRenderedText(Window w, string screenName, string automationId, string expected)
    {
        var matches = w.GetVisualDescendants()
                       .OfType<Control>()
                       .Where(c => AutomationProperties.GetAutomationId(c) == automationId)
                       .ToArray();
        if (matches.Length == 0)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {screenName}: no element with AutomationId '{automationId}' " +
                              "in the visual tree");
            return;
        }
        // Ambiguity is a failure, not a first-match. An id that appears twice means this assert is
        // silently checking whichever one the tree walk reached first, which is exactly the kind of
        // "passes while measuring the wrong thing" the rest of this harness refuses to do.
        if (matches.Length > 1)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {screenName}: AutomationId '{automationId}' is on " +
                              $"{matches.Length} elements ({string.Join(", ", matches.Select(m => m.GetType().Name))}); " +
                              "an assert on it would be checking an arbitrary one of them");
            return;
        }
        var control = matches[0];

        var text = control switch
        {
            TextBlock block => block.Text,
            TextBox box => box.Text,
            ContentControl content => content.Content?.ToString(),
            _ => null,
        };
        var foreground = (control as TextBlock)?.Foreground
                         ?? (control as TemplatedControl)?.Foreground;

        Console.WriteLine($"[INFO] {screenName}: {automationId} is a {control.GetType().Name}, " +
                          $"IsVisible={control.IsEffectivelyVisible} Bounds={control.Bounds} " +
                          $"Foreground={foreground?.ToString() ?? "(none)"} Text=\"{text}\"");

        if (!control.IsEffectivelyVisible || control.Bounds.Width <= 0 || control.Bounds.Height <= 0)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {screenName}: {automationId} occupies no space on screen, so " +
                              "the capture does not show it");
            return;
        }
        if (!string.Equals(text, expected, StringComparison.Ordinal))
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {screenName}: {automationId} reads \"{text}\" but the scenario " +
                              $"seeded \"{expected}\" - the binding did not resolve to it");
        }
    }


    // ---- helpers ----
    private static void Resize(Window w, int width, int height)
    {
        w.Width = width;
        w.Height = height;
        if (!w.IsVisible) { w.Show(); }
        Pump();
    }

    // Returns whether the navigation actually happened, and fails the run when it did not.
    // Callers MUST gate their capture on this: the view is still on the previous pane, so a
    // capture taken anyway is a picture of the wrong screen filed under the right name.
    private static bool NavClick(Control root, string name)
    {
        var btn = root.FindControl<Button>(name);
        if (btn is null)
        {
            _failed = true;
            Console.WriteLine($"[SKIP] nav {name}: button not found; the pane it selects is not " +
                              "reachable, so nothing is captured for it");
            return false;
        }
        btn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
        return true;
    }

    private static bool Set(object target, string prop, object? value)
    {
        var p = target.GetType().GetProperty(prop, BindingFlags.Public | BindingFlags.Instance);
        if (p is null || !p.CanWrite) { return false; }
        p.SetValue(target, value);
        Pump();
        return true;
    }

    private static void Pump()
    {
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    /// <summary>
    /// Pumps until <paramref name="condition"/> is true, for 30 s at most. For a state that work on
    /// another thread sets: a number of pumps is not a time, so it ends too early on a busy machine.
    /// Returns false when the time ends first.
    /// </summary>
    private static bool PumpUntil(Func<bool> condition)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            Pump();
            if (condition()) { return true; }
            if (elapsed.Elapsed > TimeSpan.FromSeconds(30)) { return false; }
            Thread.Sleep(10);
        }
    }

    // A fixed number of pumps does NOT guarantee a settled frame: Avalonia transitions are
    // time-based, so whether a fade-in has finished when the shutter opens is a race. That race
    // silently corrupts the whole point of this tool. Measured on the Storage pane: two runs of
    // the SAME binary at the SAME commit differed on 65.6% of pixels (mean channel delta 10.3),
    // because one run caught the pane at ~50% opacity mid-fade and the other caught it settled.
    // Diffed against another Avalonia version that reads as a catastrophic visual regression.
    //
    // So instead of pumping a fixed number of times and hoping, pump until two consecutive frames
    // are byte-identical. Comparing encoded PNGs is exact and needs no pixel-buffer access.
    private const int SettleMaxRounds = 40;

    // ...and let REAL TIME pass between the two frames being compared, which is the half that
    // was missing. "Two consecutive samples are identical" only means nothing changed BETWEEN
    // THOSE SAMPLES. Avalonia's animation clock advances with wall time, not with pump count,
    // so two samples taken microseconds apart are identical for a transition sitting at 20%
    // opacity just as surely as for one that finished — and the loop stops on the first pair,
    // saving a half-drawn frame while reporting "settled in 1 round".
    //
    // Found on macOS by running the harness eight times and hashing: one run's
    // mobile-portrait-3-storage differed from the other seven on 81% of its pixels (249,600 of
    // 307,200). That is not a subtle artifact, it is the whole pane at the wrong opacity, and it
    // is the same shape as the 65.6% false positive above — which was diagnosed as a race and
    // then fixed with a settle loop that could still lose that race. Spacing the samples is what
    // makes them evidence: every Avalonia transition in this app is far longer than this
    // interval, so an unfinished one is guaranteed to move between two samples.
    //
    // 50 ms because it must exceed a frame and stay well under the shortest transition. The cost
    // is bounded and small: a settling screen takes 2-4 rounds (~100-200 ms), and only a screen
    // that never settles — which fails the capture rather than saving it — pays the full 2 s.
    private static readonly TimeSpan SettleSampleInterval = TimeSpan.FromMilliseconds(50);

    // ...and require the agreement to HOLD, which is the half that was missing after that.
    //
    // Spacing the samples makes "nothing changed" evidence only while the thing that could be
    // moving moves faster than a pixel per interval. An EASED transition does not, at its end:
    // the last 1% of a cubic ease-out crawls, so one 50 ms gap can pass with every pixel
    // rounding to the same value, and the loop declares victory on a tree that is still moving.
    //
    // Measured on this harness (#253), and it is not subtle. The three right-hand drawers are
    // one SplitView whose pane opens by animating PART_PaneRoot's width to OpenPaneLength=380.
    // Instrumented immediately after Capture returned, the pane's Bounds came back
    // `340, 0, 380, 447` on most runs and `344, 0, 376, 447` on others — settled, saved, and
    // four pixels short of open. That is ~1% of the animation, invisible as motion between two
    // samples and glaring in a byte comparison: 7,063 pixels differ, because a pane four pixels
    // narrower re-lays out every glyph inside it. It flipped roughly one run in three.
    //
    // Three samples rather than two, because the failure needs the crawl to look still TWICE in
    // a row across 100 ms rather than once across 50 ms. Cheap — one extra interval per screen
    // that settles first time — and it is the same argument the interval itself rests on, taken
    // one step further: two samples agreeing is not evidence unless something could have changed
    // between them, and at the tail of an ease, something could not.
    //
    // ...and that is where raising the constant stops working, which is why EndState below
    // exists and why this stayed at 3. Measured over 51 --determinism runs (#278): with three
    // samples the SplitView pane still saved 1-2 px short of OpenPaneLength in 5 runs, 9.8%,
    // and the rate went UP under CPU load — 2 of 39 idle, 3 of 12 loaded. That is the argument
    // against a fourth sample and against any fifth after it: under load what gets delayed is
    // the animation's own tick, so consecutive encodes match BECAUSE NOTHING WAS SCHEDULED
    // between them. Stillness gets cheaper to fake exactly when the host is busiest, and no
    // finite number of 50 ms samples bounds a scheduler stall. This constant is a good rule for
    // motion the harness cannot predict; it was never going to be one for motion it can.
    private const int SettleStableSamples = 3;

    /// <summary>
    /// A fact the app itself declares, that a capture must be able to READ BACK before its frame
    /// is kept.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Everything above this point infers "the transition finished" from "the pixels stopped
    /// changing". That inference has no right answer to check against, so it can only ever be
    /// made rarer, never sound — see the note on <see cref="SettleStableSamples"/>. Where a
    /// transition's end state is DECLARED, the harness does not have to infer anything: it can
    /// read the number the app committed to and compare.
    /// </para>
    /// <para>
    /// This is deliberately not a fallback and not a tolerance. Acceptance in
    /// <see cref="SettledFrame"/> is stillness AND this, so it is strictly stronger than the
    /// rule it joins; the wait is bounded by the <see cref="SettleMaxRounds"/> budget that was
    /// already there, so no new constant is introduced and there is nothing to tune. A frame
    /// that is still but not at the end state is not saved with a warning — it costs more
    /// rounds, and if the budget runs out the run FAILS by name with both numbers in it.
    /// </para>
    /// </remarks>
    private sealed class EndState
    {
        /// <summary>What is being waited for. Appears in the log line and the failure.</summary>
        public required string What { get; init; }

        /// <summary>
        /// Null once the end state holds; otherwise what the tree says instead, phrased so the
        /// failure names the observed value and the declared one.
        /// </summary>
        public required Func<string?> Violation { get; init; }
    }

    /// <summary>
    /// The mobile Storage pane's APP LOGS list has finished loading: its view model is not
    /// <c>IsBusy</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The pane re-reads the session database on EVERY visit, behind a scrim with a progress bar
    /// (<c>LoggedSessionsMobileView</c>'s busy overlay). The read runs off the UI thread, so how
    /// long the overlay stays up depends on the host's load, not on anything the harness pumps.
    /// Found by running --determinism with five captures side by side under extra CPU load
    /// (2026-12-07): 2 sets of 30 saved mobile-landscape-3-storage with the overlay still up,
    /// "settled in 2 round(s)", because a scrim over an empty list is perfectly still. That is
    /// the same lesson as <see cref="SettleStableSamples"/>: stillness under load is cheap to fake,
    /// and only a state the app declares can be checked.
    /// </para>
    /// <para>
    /// Resolved on every round rather than once, because the pane's content is created by the
    /// navigation that precedes the capture. A missing pane or view model is a violation, not a
    /// pass, for the reason <see cref="DesktopPaneAtRest"/> gives about ambiguity.
    /// </para>
    /// </remarks>
    private static EndState StorageLoaded(MobileMainView mobile) => new()
    {
        What = "the Storage pane's APP LOGS list (LoggedSessionsMobileViewModel.IsBusy)",
        Violation = () =>
        {
            var storage = mobile.FindControl<ContentControl>("SecondaryHost")?.Content
                as Daqifi.Avalonia.Views.Mobile.StorageMobileView;
            var list = storage?.FindControl<Daqifi.Avalonia.Views.Mobile.LoggedSessionsMobileView>("AppLogsHost");
            if (list?.DataContext is not Daqifi.Avalonia.Views.Mobile.LoggedSessionsMobileViewModel vm)
            {
                return "no Storage pane, no AppLogsHost, or no LoggedSessionsMobileViewModel behind it";
            }
            return vm.IsBusy ? "IsBusy is true: the session list is still loading" : null;
        },
    };

    // Avalonia's SplitView template part that carries the pane, and the thing the theme
    // animates: Fluent's SplitView ControlTheme gives it a DoubleTransition on Width (200 ms to
    // open, 100 ms to close), and the harness takes that transition away - see
    // RemovePaneTransitions.
    private const string PaneRootPart = "PART_PaneRoot";

    /// <summary>
    /// MainWindow's drawer pane is at the width the app declares for its current state — open at
    /// <c>OpenPaneLength</c>, or closed — rather than somewhere on the way there. Also removes the
    /// pane's width transition for the rest of the capture; see <see cref="RemovePaneTransitions"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the one end state in the capture set that is knowable, and it is the one that has
    /// actually been recorded wrong. <c>MainWindow.axaml</c> hosts all three right-hand flyouts in
    /// ONE <c>SplitView</c> with <c>OpenPaneLength="380"</c>, so at 720 wide the open pane's left
    /// edge is 720-380 = 340 exactly. Instrumented across 51 runs (#278), the flaky captures sat
    /// at 341-342: settled, saved, and 1-2 px short — which re-lays out every centred glyph in the
    /// pane and moves 1.1-2.0% of the image, worst channel delta 222. #277 found the same defect at
    /// 4 px and made it smaller by requiring a third stable sample. It did not close it, and no
    /// count of samples can.
    /// </para>
    /// <para>
    /// Resolved once per sweep and closed over, so the per-round check is two property reads
    /// rather than a visual-tree walk. Ambiguity is a failure rather than a first-match, for the
    /// reason <see cref="RequireRenderedText"/> gives: a guard quietly checking an arbitrary one
    /// of two candidates is worse than no guard, because it is believed.
    /// </para>
    /// </remarks>
    private static EndState? DesktopPaneAtRest(Window main, string prefix)
    {
        var views = main.GetVisualDescendants().OfType<SplitView>().ToArray();
        if (views.Length != 1)
        {
            _failed = true;
            Console.WriteLine(
                $"[FAIL] {prefix} drawer end state: MainWindow's visual tree holds {views.Length} " +
                "SplitView(s), and this check is written for the one MainWindow.axaml declares. " +
                "With none, the three right-hand flyout screens are captured with nothing " +
                "watching their open animation; with several, the check would be reading an " +
                "arbitrary one of them.");
            return null;
        }

        var view = views[0];
        var panes = view.GetVisualDescendants()
                        .OfType<Control>()
                        .Where(c => string.Equals(c.Name, PaneRootPart, StringComparison.Ordinal))
                        .ToArray();
        if (panes.Length != 1)
        {
            _failed = true;
            Console.WriteLine(
                $"[FAIL] {prefix} drawer end state: the SplitView template holds " +
                $"{panes.Length} controls named '{PaneRootPart}'. That part is what animates " +
                "open, so without exactly one of it there is nothing to check the drawer " +
                "captures against.");
            return null;
        }

        var pane = panes[0];
        RemovePaneTransitions(pane, prefix);
        Console.WriteLine(
            $"[INFO] {prefix} drawer end state: {PaneRootPart} must be {view.OpenPaneLength} " +
            $"wide when the pane is open and {ClosedPaneLength(view)} when it is closed " +
            $"(OpenPaneLength={view.OpenPaneLength}, DisplayMode={view.DisplayMode}), read off " +
            "the SplitView rather than restated here");

        return new EndState
        {
            What = $"the SplitView drawer pane ({PaneRootPart})",
            Violation = () =>
            {
                var expected = view.IsPaneOpen ? view.OpenPaneLength : ClosedPaneLength(view);
                var actual = pane.Bounds.Width;
                // Bounds, not Width: Bounds is what layout gave the pane and therefore what the
                // pixels show, which is the thing a baseline records.
                //
                // Exact equality, with no epsilon, on purpose. A tolerance here would be the
                // same kind of dial as a sample count, and the whole point of reading a
                // DECLARED number back is that the comparison has a right answer — the pane is
                // laid out to OpenPaneLength exactly once the transition has run, which is what
                // every good frame in 51 measured runs shows (340 = 720 - 380, to the pixel).
                // NaN on either side falls through to a violation, which is correct: NaN is not
                // a width the app declares, and an unmeasured pane must not read as at rest.
                if (actual == expected) { return null; }
                // Width (the property) next to Bounds (the layout result): the property at the
                // declared value with Bounds short means a layout pass did not run; both short
                // means something animated the property again (#657).
                return $"it is {actual} wide (Bounds={pane.Bounds}, Width={pane.Width}) but the pane is " +
                       (view.IsPaneOpen
                            ? $"OPEN, and MainWindow.axaml declares OpenPaneLength={expected}"
                            : $"CLOSED, which for DisplayMode={view.DisplayMode} is {expected}");
            },
        };
    }

    /// <summary>
    /// Takes the theme's width transition off the drawer pane, so that layout, not an animation,
    /// puts the pane at its declared width (#657).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The animation is not the app's. Fluent's <c>SplitView</c> ControlTheme sets
    /// <c>Transitions</c> on <c>PART_PaneRoot</c> in its <c>:right:open</c> and
    /// <c>:right:closed</c> styles: a <c>DoubleTransition</c> on <c>Width</c>, 200 ms to open and
    /// 100 ms to close, eased <c>0.1,0.9,0.2,1.0</c> (Avalonia 12.1.6,
    /// <c>src/Avalonia.Themes.Fluent/Controls/SplitView.xaml</c>). The app's own markup adds
    /// nothing to it.
    /// </para>
    /// <para>
    /// The end-state guard above made a stalled transition fail by name instead of saving a
    /// wrong frame (#278). It did not stop the stall: that transition still sometimes stops 1-4
    /// px short of its end and does not move again, and a cheaper scene behind the drawer makes
    /// it much more frequent on a loaded host (#657 measured 4 refused screens in 8 loaded runs
    /// after #616, against 0 in 10 before it). Its progress comes from the animation clock,
    /// which MediaContext pulses only on a render pass that is not waiting for a composition
    /// batch, and passes are scheduled by timers and batch completions that this harness drives
    /// by hand. That clock is the one input to the pane's width that depends on wall time and
    /// host load.
    /// </para>
    /// <para>
    /// A local value outranks a style setter, so an empty collection here removes both
    /// transitions for the rest of the process, while the theme's <c>Width</c> setters still
    /// apply: open is <c>OpenPaneLength</c>, closed is the closed width. The pane then gets its
    /// width from one layout pass, which MediaContext schedules as a plain dispatcher operation
    /// that <c>Pump</c> runs. That needs no clock and no timer, so host load can make it slower
    /// but cannot make it stop short. The end state is the same as before: the committed
    /// baselines record the pane after the transition had finished, and they do not move.
    /// </para>
    /// <para>
    /// The same kind of edit as <see cref="SettleIndeterminateProgress"/>: the harness changes the
    /// live tree in its own process to remove motion it is not trying to photograph. No product
    /// code and no setting changes, so a user still sees the slide. The end-state guard stays as
    /// a backstop: if something animates the pane again, the run fails by name, as before.
    /// </para>
    /// </remarks>
    private static void RemovePaneTransitions(Control pane, string prefix)
    {
        // Once per process is enough while the template part lives, and later sweeps find the
        // local value already in place. Report only the sweep that actually removed something.
        if (pane.Transitions is not { Count: > 0 } theme) { return; }

        var active = string.Join(", ", theme.Select(t => t is TransitionBase { Property: { } p } b
            ? $"{p.Name} over {b.Duration.TotalMilliseconds:0} ms"
            : t.GetType().Name));
        pane.Transitions = new Transitions();
        Console.WriteLine(
            $"[INFO] {prefix} drawer pane: transitions are off on {PaneRootPart} for this " +
            $"capture (the theme's active one was {active}; the local value outranks the open " +
            "one too), so layout puts the pane at its declared width without an animation " +
            "(#657). A user still sees the slide.");
    }

    // What "closed" means for the pane's width, taken from Avalonia's own rule rather than
    // assumed: the two compact modes leave CompactPaneLength of the pane on screen, Inline and
    // Overlay collapse it to nothing. MainWindow uses Overlay, so this is 0 there today - but
    // reading it off DisplayMode is what stops this check quietly asserting the wrong number if
    // that attribute ever changes.
    private static double ClosedPaneLength(SplitView view) => view.DisplayMode switch
    {
        SplitViewDisplayMode.CompactInline or SplitViewDisplayMode.CompactOverlay
            => view.CompactPaneLength,
        _ => 0,
    };

    // 96 DPI, matching the headless framebuffer this capture path replaced, so the PNG's pHYs
    // chunk — and therefore its bytes — are unchanged for every screen whose pixels are.
    private static readonly Vector Dpi = new(96, 96);

    // A capture must be a function of the VISUAL TREE. It used to be a function of the tree AND
    // of how the surface happened to get that way, which is a different thing and is the hole
    // the settle loop above cannot see through.
    //
    // CaptureRenderedFrame() reads the headless FRAMEBUFFER: one persistent surface that the
    // compositor updates in place, a dirty region at a time. What is in it therefore depends on
    // the whole sequence of partial redraws that built it. The settle loop can only prove the
    // surface has STOPPED CHANGING — and a mosaic assembled by one sequence of redraws is every
    // bit as still as the same picture assembled by another. Both are settled. They are not the
    // same bytes.
    //
    // That distinction is the third defect this settle loop has been asked to absorb, and the
    // first one that is not about the tree still moving (#179's two were: a pane saved mid-fade,
    // and the shared SplitView reopened mid-close). Measured, on the capture set this harness
    // produces (#201):
    //
    //   With the SplitView pane open, the column immediately to its left — x=1059, the
    //   1440-minus-380 edge — is covered by more than one partial redraw, and 8-bit quantisation
    //   between passes leaves +/-1 wherever a content divider crosses that column. Exactly six
    //   pixels on each of the three flyout screens, always the same six, mixed sign, sub-
    //   perceptual, and enough to fail byte identity. On GitHub's macos-latest it flipped ~1
    //   capture run in 5 (7 of 30 across four jobs); on an M-series Mac it never flipped in 40.
    //   Waiting LONGER made it worse and produced a third encoding, because more time means more
    //   redraws, not fewer — which is why no settle rule and no timeout could have fixed it.
    //
    // So stop photographing the framebuffer and render the tree instead. RenderTargetBitmap
    // starts blank and is drawn exactly once, so the bytes returned here are a pure function of
    // what the window currently looks like. Measured against the previous path on the baseline
    // Mac: 15 of the 18 screens come out BYTE-IDENTICAL, and the only pixels that move are those
    // 18 — each one onto the value the rest of its own line already had.
    //
    // (Quiesce and SettleSampleInterval stay. They fix a different failure — a tree that is
    // genuinely still in motion — which this does nothing about.)
    private static byte[] Encode(Window w)
    {
        var size = RenderSize(w);

        using var rendered = new RenderTargetBitmap(size, Dpi);
        rendered.Render(w);

        // RenderTargetBitmap is premultiplied and starts fully transparent; the framebuffer it
        // replaced was opaque. Copying into an Opaque bitmap is what keeps the PNG three-channel,
        // and that is not cosmetic — it is what leaves 15 of the 18 committed baseline hashes
        // untouched, so the baseline diff for this change shows only the pixels the change is
        // about. It is sound only while the tree paints every pixel, because premultiplied colour
        // with its alpha dropped is DARKENED: an unpainted region would arrive as a plausible
        // dark patch rather than as an error. Checked below rather than assumed.
        using var opaque = new WriteableBitmap(size, Dpi, PixelFormat.Rgba8888, AlphaFormat.Opaque);
        using (var locked = opaque.Lock())
        {
            rendered.CopyPixels(new PixelRect(size), locked.Address,
                                locked.RowBytes * locked.Size.Height, locked.RowBytes);
            RequireFullyOpaque(locked, size);
        }

        using var buffer = new MemoryStream();
        opaque.Save(buffer);
        return buffer.ToArray();
    }

    // The size to render at. These are the values this harness itself set (1440x900 for the
    // desktop window; the phone sizes for the mobile host; each dialog's own declared size), and
    // they are what the framebuffer capture produced, so every screen keeps the dimensions already
    // recorded in the baselines. Guarded rather than assumed: an unsized window would otherwise
    // reach RenderTargetBitmap as an ArgumentException from inside Avalonia, with nothing in it
    // naming the capture site.
    //
    // Every capture site here sizes its window explicitly, and that is a rule rather than an
    // accident — see the note on DialogScreen.Size about the SizeToContent dialogs.
    private static PixelSize RenderSize(Window w)
    {
        if (!double.IsFinite(w.Width) || !double.IsFinite(w.Height) || w.Width < 1 || w.Height < 1)
        {
            throw new InvalidOperationException(
                $"window has no usable size to capture ({w.Width} x {w.Height}); every capture " +
                "site must size the window before the shutter opens");
        }
        return new PixelSize((int)w.Width, (int)w.Height);
    }

    // Reads only the alpha byte of every pixel. Four bytes per pixel and alpha last are
    // Rgba8888's layout, which is the format Encode just constructed the target with; RowBytes
    // rather than Width*4 as the row stride, because the platform is free to pad.
    private static unsafe void RequireFullyOpaque(ILockedFramebuffer locked, PixelSize size)
    {
        for (var y = 0; y < size.Height; y++)
        {
            // (nint) on the row offset, not int: at these sizes it cannot overflow, but a
            // silently wrapped offset here would read someone else's memory rather than fail.
            var row = new ReadOnlySpan<byte>(
                (byte*)locked.Address + ((nint)y * locked.RowBytes), size.Width * 4);
            for (var i = 3; i < row.Length; i += 4)
            {
                if (row[i] != byte.MaxValue)
                {
                    throw new InvalidOperationException(
                        $"pixel ({i / 4},{y}) rendered with alpha {row[i]}: the window left part of " +
                        "its surface unpainted, and saving premultiplied colour as opaque would " +
                        "darken it into something that looks like a real screenshot");
                }
            }
        }
    }

    private static (byte[] Frame, bool Settled, int Rounds, string? Violation) SettledFrame(
        Window w, EndState? endState = null)
    {
        Pump();
        var previous = Encode(w);
        // Consecutive samples that matched the one before them. The frame is accepted once
        // SettleStableSamples frames in a row are identical, i.e. after the agreement has
        // survived more than one sample interval — see the note on SettleStableSamples.
        var agreed = 1;
        for (var round = 1; round <= SettleMaxRounds; round++)
        {
            Thread.Sleep(SettleSampleInterval);
            Pump();
            var current = Encode(w);
            if (current.Length == previous.Length && current.AsSpan().SequenceEqual(previous))
            {
                if (++agreed >= SettleStableSamples)
                {
                    // Stillness is necessary and NOT sufficient — see the note on EndState. The
                    // end state is read here rather than one statement later, because nothing
                    // pumps between Encode and this line, so what it reports is a property of
                    // the very frame in `current` and not of some later state of the tree.
                    if (endState?.Violation() is null) { return (current, true, round, null); }

                    // Still enough, wrong state: keep going on the SAME budget. This is the
                    // whole change — the loop now has something to wait FOR, so a stalled
                    // animation costs rounds instead of silently producing a baseline.
                }
            }
            else
            {
                // Any change restarts the count, including one that undoes an earlier change:
                // the question is whether the tree moved at all since the frame being kept.
                agreed = 1;
            }
            previous = current;
        }
        // Out of rounds. Report the end state as it stands, so the caller can say which of the
        // two failures this was: a tree that never stopped moving, or one that stopped in a
        // state the app does not declare.
        return (previous, false, SettleMaxRounds, endState?.Violation());
    }

    private static void Capture(string name, Window w, EndState? endState = null)
    {
        try
        {
            var (encoded, settled, rounds, violation) = SettledFrame(w, endState);
            if (encoded.Length == 0) { _failed = true; Console.WriteLine($"[FAIL] {name}: null frame"); return; }
            if (violation != null)
            {
                // The frame is still, and wrong. Before this check it was saved — and a saved
                // wrong frame is a candidate baseline, which is strictly worse than a failed run.
                _failed = true;
                Console.WriteLine($"[FAIL] {name}: {endState?.What} never reached its end state " +
                                  $"within {SettleMaxRounds} settle rounds - {violation}. Not " +
                                  "saving: this frame is a picture of a transition that had not " +
                                  "finished, and it is indistinguishable from a layout regression.");
                return;
            }
            if (!settled)
            {
                // Never save a frame we know is still moving — that is the silent-corruption case.
                _failed = true;
                Console.WriteLine($"[FAIL] {name}: still changing after {SettleMaxRounds} settle " +
                                  "rounds; capture would be non-deterministic");
                return;
            }
            var path = Path.Combine(_outDir, name + ".png");
            File.WriteAllBytes(path, encoded);

            // Confirm the write instead of inferring it from "the call did not throw". The harness
            // reporting [OK] for captures that wrote zero bytes is precisely the failure this tool
            // must never have — it exists to be trusted about what the UI looked like.
            var written = new FileInfo(path);
            if (!written.Exists || written.Length == 0)
            {
                _failed = true;
                Console.WriteLine($"[FAIL] {name}: wrote {path} but it is " +
                                  (written.Exists ? "empty" : "missing"));
                return;
            }
            // InvariantCulture, not the ambient one: "N0" under a French locale emits a
            // NON-BREAKING SPACE (U+00A0) as the group separator, which is exactly the
            // non-ASCII the WSL/Windows console mangles — and it would also make this
            // line's grouping vary by machine, which run-to-run log comparison relies on
            // not doing.
            var size = written.Length.ToString("N0", CultureInfo.InvariantCulture);
            _captured.Add(name);
            Console.WriteLine($"[OK]   {name}: {size} bytes, settled in {rounds} round(s)");
            if (IsAccessibilityAudited(name)) { AuditAccessibleNames(name, w); }
        }
        catch (Exception ex)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // ---- Accessible names (#630) ----

    /// <summary>
    /// The screens whose controls must all have an accessible name: the five desktop panes and the
    /// four drawers, at the full window size, and the connect dialog, which is the first window a
    /// new user opens (#1253). The minimum-size sweep shows the same controls, so auditing it again
    /// would only repeat every finding.
    /// </summary>
    private static bool IsAccessibilityAudited(string screenName) =>
        (screenName.StartsWith("desktop-", StringComparison.Ordinal)
         && !screenName.StartsWith("desktop-min-", StringComparison.Ordinal))
        || screenName.StartsWith("dialog-connect-", StringComparison.Ordinal);

    /// <summary>
    /// Walks the visual tree of the screen that was just captured and fails the run on any
    /// interactive control that a screen reader cannot name.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This reads the RUNTIME name, the one the macOS accessibility API and VoiceOver get: the
    /// control's own automation peer, through <c>AutomationPeer.GetName()</c>. A markup test cannot
    /// see that value. A name that Avalonia derives from the content is accepted, so a button with
    /// the text "Export" needs no attribute. What fails is no name at all (an icon-only button, a
    /// tab whose label is in its Header, a switch with no content) and a name with no letter in it:
    /// the notifications button was named "0", the text of its unread badge (#630). Two wrong names
    /// also fail (#1253): a CLR type name, which a list row gets from its item's <c>ToString()</c>
    /// ("Daqifi.Desktop.Device.SerialDevice.SerialStreamingDevice"), and a tab whose name is not its
    /// text header, which a tab gets from the first text in its page ("IP ADDRESS").
    /// </para>
    /// <para>
    /// Only controls that a user can act on are examined, and only when they are effectively
    /// visible. Template parts (a scroll bar's arrows, a combo box's drop-down toggle) are left out:
    /// their owner carries the name. A control taken out of the accessibility tree
    /// (<c>AccessibilityView="Raw"</c>) is also left out.
    /// </para>
    /// <para>
    /// It runs after the frame is saved, so it cannot change a byte of any capture.
    /// </para>
    /// </remarks>
    private static void AuditAccessibleNames(string screenName, Window w)
    {
        var findings = new List<string>();
        var examined = 0;
        foreach (var control in w.GetVisualDescendants().OfType<Control>())
        {
            if (!IsActionable(control) || control.TemplatedParent is not null || !control.IsEffectivelyVisible)
            {
                continue;
            }

            var peer = ControlAutomationPeer.CreatePeerForElement(control);
            if (!peer.IsControlElement())
            {
                continue;
            }

            examined++;
            var name = peer.GetName();
            if (string.IsNullOrWhiteSpace(name) || !name.Any(char.IsLetter))
            {
                findings.Add($"{DescribeForAudit(control)} is named {(string.IsNullOrEmpty(name) ? "nothing" : $"'{name}'")}");
            }
            else if (LooksLikeATypeName(name))
            {
                findings.Add($"{DescribeForAudit(control)} is named '{name}', a type name");
            }
            else if (control is TabItem { Header: string header } && name != header)
            {
                findings.Add($"{DescribeForAudit(control)} is named '{name}', not its header '{header}'");
            }
        }

        if (findings.Count > 0)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {screenName}: {findings.Count} of {examined} interactive " +
                              "control(s) have no accessible name or a wrong one, so VoiceOver reads " +
                              "only their role or a wrong label (#630, #1253). Set " +
                              "AutomationProperties.Name to the label or tooltip a sighted user reads:");
            foreach (var finding in findings)
            {
                Console.WriteLine($"[FAIL]   {finding}");
            }
        }
        else
        {
            Console.WriteLine($"[OK]   {screenName}: all {examined} interactive controls have an accessible name");
        }
    }

    /// <summary>
    /// Selects each main tab through its automation peer's invoke, the path VoiceOver's press action
    /// (VO-Space) takes on macOS, and fails the run when the tab does not open (#630).
    /// </summary>
    /// <remarks>
    /// Avalonia's macOS node maps the press action to an invoke, expand/collapse or toggle provider
    /// only. A plain <c>TabItem</c> peer is none of these, so the press did nothing. The check goes
    /// from the last tab to the first, so every step is a real change of tab, and it leaves the
    /// first tab selected, as the drawer sweep after it expects. It runs after the five tab captures,
    /// which have already realized every pane, so it changes no frame that is saved.
    /// </remarks>
    private static void RequireTabsSelectableByInvoke(Window main, object vm)
    {
        var tabControl = main.GetVisualDescendants().OfType<TabControl>().FirstOrDefault();
        var items = tabControl?.Items.OfType<TabItem>().ToArray() ?? [];
        if (items.Length == 0)
        {
            _failed = true;
            Console.WriteLine("[FAIL] tab invoke: no TabControl with tabs in MainWindow");
            return;
        }

        var failures = new List<string>();
        for (var i = items.Length - 1; i >= 0; i--)
        {
            var peer = ControlAutomationPeer.CreatePeerForElement(items[i]);
            var label = peer.GetName() ?? $"tab {i}";
            if (peer.GetProvider<IInvokeProvider>() is not { } invoke)
            {
                failures.Add($"'{label}' has no invoke provider, so a press does nothing");
                continue;
            }

            invoke.Invoke();
            Pump();
            var selected = vm.GetType().GetProperty("SelectedIndex")?.GetValue(vm);
            if (tabControl!.SelectedIndex != i || selected is not int index || index != i)
            {
                failures.Add($"'{label}': invoke left SelectedIndex at {tabControl.SelectedIndex} (view-model {selected}), not {i}");
            }
        }

        if (failures.Count > 0)
        {
            _failed = true;
            Console.WriteLine("[FAIL] tab invoke: a VoiceOver press cannot open every main tab (#630):");
            foreach (var failure in failures) { Console.WriteLine($"[FAIL]   {failure}"); }
        }
        else
        {
            Console.WriteLine($"[OK]   tab invoke: all {items.Length} main tabs open through their automation peer's invoke");
        }
    }

    /// <summary>
    /// A dotted name with no space, such as "Daqifi.Desktop.Device.SerialDevice.SerialStreamingDevice"
    /// or "Avalonia.Controls.Grid": what <c>ToString()</c> gives on a type that does not override it.
    /// </summary>
    private static bool LooksLikeATypeName(string name) =>
        System.Text.RegularExpressions.Regex.IsMatch(name, @"^[A-Za-z_]\w*(\.[A-Za-z_]\w*)+(`\d+)?$");

    /// <summary>
    /// The controls a user acts on. <c>Button</c> covers <c>ToggleButton</c>, <c>RadioButton</c>,
    /// <c>CheckBox</c>, <c>ToggleSwitch</c> and <c>RepeatButton</c>, which all derive from it;
    /// <c>ListBoxItem</c> covers <c>ComboBoxItem</c>.
    /// </summary>
    private static bool IsActionable(Control control) =>
        control is Button or TabItem or ListBoxItem or MenuItem or ComboBox or Slider or TextBox or NumericUpDown;

    /// <summary>The control's type, its AutomationId or x:Name when it has one, and its tooltip.</summary>
    private static string DescribeForAudit(Control control)
    {
        var id = AutomationProperties.GetAutomationId(control);
        var label = !string.IsNullOrEmpty(id) ? $" #{id}" : !string.IsNullOrEmpty(control.Name) ? $" x:Name={control.Name}" : "";
        var tip = ToolTip.GetTip(control) is string text ? $" (tooltip '{text}')" : "";
        var host = control.FindAncestorOfType<UserControl>()?.GetType().Name ?? control.FindAncestorOfType<Window>()?.GetType().Name;
        return $"{control.GetType().Name}{label}{tip} in {host}";
    }

    // Turn "a screen is missing" from a silent shrink into a failed run. Reports BOTH
    // directions: a missing screen is the dangerous case, and an unexpected one means the
    // capture set and ExpectedScreens have drifted, which is the same bug seen from the other
    // side — a downstream comparison would treat the new name as an extra rather than as
    // coverage nobody approved.
    private static void VerifyExpectedScreens()
    {
        var missing = ExpectedScreens.Where(name => !_captured.Contains(name)).ToArray();
        var unexpected = _captured.Except(ExpectedScreens, StringComparer.Ordinal)
                                  .OrderBy(name => name, StringComparer.Ordinal).ToArray();

        if (missing.Length > 0)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {missing.Length} expected screen(s) were not captured: " +
                              string.Join(", ", missing) +
                              ". A [SKIP] or [FAIL] above says why; the run is incomplete, and an " +
                              "incomplete set must not be compared as if it were whole.");
        }
        if (unexpected.Length > 0)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {unexpected.Length} screen(s) were captured that " +
                              "ExpectedScreens does not list: " + string.Join(", ", unexpected) +
                              ". Add them there so the completeness check covers them.");
        }
        if (missing.Length == 0 && unexpected.Length == 0)
        {
            Console.WriteLine($"[OK]   all {ExpectedScreens.Length} expected screens captured");
        }
    }
}

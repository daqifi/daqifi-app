using System;
using System.Collections.Generic;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Services;
using Daqifi.Desktop.ViewModels;

namespace Daqifi.Avalonia.Services;

/// <summary>
/// The macOS menu bar: the application menu names DAQiFi instead of the UI framework, and the
/// main window adds the standard File, Edit, Window and Help menus (#804).
/// </summary>
/// <remarks>
/// <para>
/// Avalonia's macOS backend builds a DEFAULT application menu and attaches it to the
/// <see cref="Application"/>, and that default's first item is the literal string
/// "About Avalonia" wired to Avalonia's own <c>AboutAvaloniaDialog</c> — both strings live in
/// the shipped Avalonia.Native / Avalonia.Dialogs assemblies. Everything else in that menu is
/// already correct, "Hide DAQiFi" included, because those are composed from
/// <see cref="Application.Name"/>. Only the About item names the framework.
/// </para>
/// <para>
/// So this REPLACES one item rather than supplying a menu. Supplying one does not work: by the
/// time an application can run code against its own lifetime the default menu is already
/// attached, fully populated (About, Services, Hide, Hide Others, Show All, Quit) — measured
/// on Avalonia 12.1.1, printed from the live menu, not inferred — so anything that only fills
/// in a MISSING menu is a no-op here. Replacing the item also leaves the other five to the
/// platform, which localises and keyboard-binds them correctly and should keep doing so.
/// </para>
/// <para>
/// This is the third layer of the same macOS identity story as the .app bundle (#108): the
/// bundle's Info.plist names the app in Finder, <see cref="Application.Name"/> names the
/// process in the Dock and the menu bar, and this names it in the application menu. The name
/// is read from <see cref="Application.Name"/> rather than repeated as a literal so the three
/// cannot drift — <c>MacAppBundle.targets</c> already fails the publish if that value
/// disagrees with the bundle name.
/// </para>
/// </remarks>
internal static class MacApplicationMenu
{
    /// <summary>
    /// Replaces the framework's About item with one naming this application. A no-op off macOS,
    /// where no backend synthesises the menu this repairs.
    /// </summary>
    /// <remarks>
    /// Safe to call either side of the first window being shown: the macOS exporter re-reads
    /// the menu model when it changes, so an edit made after the window is up still lands.
    /// Verified both ways rather than assumed.
    /// </remarks>
    public static void Install(Application application)
    {
        if (!OperatingSystem.IsMacOS()) { return; }

        // No identity to advertise, so there is nothing to put in the item. Avalonia would be
        // calling the process "Avalonia Application" too at that point, which is a bigger
        // problem than this menu and one MacAppBundle.targets fails the publish over.
        var appName = application.Name;
        if (string.IsNullOrWhiteSpace(appName)) { return; }

        var menu = NativeMenu.GetMenu(application);
        if (menu is null)
        {
            menu = new NativeMenu();
            NativeMenu.SetMenu(application, menu);
        }

        var about = new NativeMenuItem($"About {appName}");

        // Fire-and-forget is forced: Click is a void-returning event and there is no result to
        // consume. It is safe because ShowAboutAsync cannot fault — its whole body is inside a
        // catch — so this discards a task that is always completed-or-logged, never an
        // unobserved exception.
        about.Click += (_, _) => _ = ShowAboutAsync(appName);

        // macOS puts About first, and so does the default menu being repaired. Matched on the
        // "About" prefix rather than the exact "About Avalonia": the point is to own whatever
        // About item is there, and a version that renames or localises its default should not
        // leave the app with two of them. Anything else in slot 0 (a separator, or a version
        // that stopped adding an About item at all) means ours is simply inserted.
        if (menu.Items.Count > 0 &&
            menu.Items[0] is NativeMenuItem { Header: { } header } &&
            header.StartsWith("About", StringComparison.Ordinal))
        {
            menu.Items[0] = about;
        }
        else
        {
            menu.Items.Insert(0, about);
        }
    }

    /// <summary>
    /// Gives the main window the standard macOS menus after the application menu: File, Edit,
    /// Window and Help. A no-op off macOS, so Windows and Linux keep a window with no menu bar.
    /// </summary>
    /// <remarks>
    /// macOS shows a window's <see cref="NativeMenu"/> only while that window is the key window.
    /// A dialog window shows the application menu alone, so its key presses go to its own
    /// controls, and the Edit items here never act on a dialog.
    /// </remarks>
    public static void InstallMenuBar(Application application, Window window)
    {
        if (!OperatingSystem.IsMacOS()) { return; }

        var appName = string.IsNullOrWhiteSpace(application.Name) ? "DAQiFi" : application.Name;
        var bar = new NativeMenu();
        foreach (var (header, entries) in MenuBarLayout(appName, window, window.DataContext as DaqifiViewModel))
        {
            var menu = new NativeMenu();
            foreach (var entry in entries) { menu.Items.Add(ToNativeItem(entry)); }
            bar.Items.Add(new NativeMenuItem(header) { Menu = menu });
        }

        NativeMenu.SetMenu(window, bar);
    }

    /// <summary>One item of a menu-bar menu. A null entry in a menu is a separator.</summary>
    internal sealed record MenuEntry(string Header, KeyGesture? Gesture = null, Action? Click = null, ICommand? Command = null);

    /// <summary>
    /// The menus <see cref="InstallMenuBar"/> attaches, in order. Plain data, so a test can read it:
    /// a test that made the <see cref="NativeMenu"/> objects would create an Avalonia dispatcher on
    /// its own thread, and the first dispatcher becomes the UI thread for the whole test run.
    /// <paramref name="window"/> and <paramref name="viewModel"/> are only used when an item is
    /// chosen, and an item does nothing when they are null.
    /// </summary>
    internal static IReadOnlyList<(string Header, MenuEntry?[] Entries)> MenuBarLayout(
        string appName, Window? window, DaqifiViewModel? viewModel) =>
    [
        ("File",
        [
            new("Import SD Log\u2026", Command: viewModel?.ImportSdCardLogFileCommand),
            new("Export All Sessions\u2026", Command: viewModel?.ExportAllLoggingSessionCommand),
        ]),

        // The macOS menu takes a Command-key press before the window sees it (Avalonia's view
        // does not handle key equivalents), so these items must hand the press on. Each one
        // raises its own key press on the focused control, as if the menu were not there: a text
        // box cuts, copies, pastes, selects and undoes with its own handling, and a list or data
        // grid keeps its own Select All and Copy. The gestures are the ones Avalonia's macOS text
        // box matches (Cmd, and Cmd+Shift+Z for Redo).
        ("Edit",
        [
            ReplayEntry("Undo", new KeyGesture(Key.Z, KeyModifiers.Meta), window),
            ReplayEntry("Redo", new KeyGesture(Key.Z, KeyModifiers.Meta | KeyModifiers.Shift), window),
            null,
            ReplayEntry("Cut", new KeyGesture(Key.X, KeyModifiers.Meta), window),
            ReplayEntry("Copy", new KeyGesture(Key.C, KeyModifiers.Meta), window),
            ReplayEntry("Paste", new KeyGesture(Key.V, KeyModifiers.Meta), window),
            ReplayEntry("Select All", new KeyGesture(Key.A, KeyModifiers.Meta), window),
        ]),

        ("Window",
        [
            new("Minimize", new KeyGesture(Key.M, KeyModifiers.Meta),
                () => window?.SetCurrentValue(Window.WindowStateProperty, WindowState.Minimized)),
            new("Zoom", Click: () => Zoom(window)),
            null,
            new("Bring All to Front", Click: () => BringAllToFront(window)),
        ]),

        // The same action as the HELP button and F1.
        ("Help", [new($"{appName} Help", Command: viewModel?.OpenHelpCommand)]),
    ];

    private static NativeMenuItemBase ToNativeItem(MenuEntry? entry)
    {
        if (entry is null) { return new NativeMenuItemSeparator(); }

        var item = new NativeMenuItem(entry.Header) { Gesture = entry.Gesture, Command = entry.Command };
        if (entry.Click is { } click)
        {
            item.Click += (_, _) =>
            {
                // A throwing menu handler takes the process down on this backend.
                try { click(); }
                catch (Exception ex) { AppLogger.Instance.Error(ex, $"Error in the {entry.Header} menu item"); }
            };
        }

        return item;
    }

    private static MenuEntry ReplayEntry(string header, KeyGesture gesture, Window? window) =>
        new(header, gesture, () => Replay(window, gesture));

    /// <summary>
    /// Raises <paramref name="gesture"/> as a key press on the window's focused control (the
    /// window itself when nothing has focus). It bubbles like a real press, so the window's own
    /// key bindings still see it.
    /// </summary>
    private static void Replay(Window? window, KeyGesture gesture)
    {
        if (window is null) { return; }

        var target = window.FocusManager?.GetFocusedElement() as Interactive ?? window;
        target.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = gesture.Key,
            KeyModifiers = gesture.KeyModifiers,
        });
    }

    /// <summary>macOS Zoom: fill the screen, or go back to the normal size.</summary>
    private static void Zoom(Window? window)
    {
        if (window is null || window.WindowState == WindowState.FullScreen) { return; }

        // SetCurrentValue keeps the WindowState binding to the view model, as MainWindow does.
        window.SetCurrentValue(Window.WindowStateProperty,
            window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);
    }

    /// <summary>Brings every open, not minimized window forward, with this one on top.</summary>
    private static void BringAllToFront(Window? window)
    {
        if (window is null) { return; }

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            foreach (var other in desktop.Windows)
            {
                if (other != window && other.IsVisible && other.WindowState != WindowState.Minimized)
                {
                    other.Activate();
                }
            }
        }

        window.Activate();
    }

    private static async Task ShowAboutAsync(string appName)
    {
        try
        {
            // Same resolution as the mobile shell's version text (#126), so the version read out
            // of this dialog, the one on the mobile shell and the Sentry release are one value. A
            // build with no version information says "dev" rather than a plausible "0.0.0".
            var version = AppVersion.Semantic ?? "dev";
#if DEBUG
            // Debug only, matching the mobile shell: #13 recorded that a git SHA is dev noise
            // rather than user-facing content, and it stays useful for build verification here.
            var build = AppVersion.ShortBuildMetadata is { } metadata ? $" ({metadata})" : string.Empty;
#else
            var build = string.Empty;
#endif

            // Awaited inside the try so a fault raised while the dialog is open — an owner
            // window closing under it, say — is logged like any other. Discarding the task at
            // the call site instead would leave that as an unobserved exception. The service
            // finds its own owner window and returns MessageBoxResult.None, rather than
            // throwing, when there is none.
            await new AvaloniaMessageBoxService().ShowAsync(
                $"{appName}\nVersion {version}{build}",
                $"About {appName}",
                MessageBoxButton.OK,
                MessageBoxImage.None);
        }
        catch (Exception ex)
        {
            // A throwing menu handler takes the process down on this backend, and nothing about
            // an About box is worth that.
            AppLogger.Instance.Error(ex, "Error showing the About dialog");
        }
    }
}

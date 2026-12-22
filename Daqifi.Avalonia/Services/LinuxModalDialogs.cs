using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Interactivity;

namespace Daqifi.Avalonia.Services;

/// <summary>
/// Tells the window manager of an X11 desktop that a dialog blocks its owner (#1430). A click on the
/// owner then gives the keyboard to the dialog, so Return and Escape still answer it.
/// </summary>
/// <remarks>
/// <para>
/// Avalonia 12.2.1 sets <c>WM_TRANSIENT_FOR</c> on a dialog, but not <c>_NET_WM_STATE_MODAL</c>, and it gives
/// each window the type <c>NORMAL</c>. GNOME ignores the modal state of a window that does not have the type
/// <c>DIALOG</c>, so this sets the two. When the user clicks the blocked owner, it asks for the dialog to be active, with the time of an older click.
/// GNOME refuses such a request, because it looks like an app that steals the focus. The owner gets no
/// <c>Activated</c> event in this state, so the app cannot correct it there.
/// </para>
/// <para>
/// Not for macOS and Windows: those systems do not let a blocked window become active.
/// </para>
/// </remarks>
internal static partial class LinuxModalDialogs
{
    private const nint XA_ATOM = 4;
    private const int PropModeAppend = 2;

    /// <summary>Marks every dialog that the app opens from now on. A no-op off Linux.</summary>
    public static void Install()
    {
        if (OperatingSystem.IsLinux()) { Window.WindowOpenedEvent.AddClassHandler<Window>(OnWindowShowing); }
    }

    // Before the window shows: the window manager reads the state at that moment.
    private static void OnWindowShowing(Window window, RoutedEventArgs e)
    {
        if (!window.IsDialog || window.TryGetPlatformHandle() is not { HandleDescriptor: "XID" } handle) { return; }

        X11Properties.SetNetWmWindowType(window, X11NetWmWindowType.Dialog);
        SetModal(handle.Handle);
    }

    private static void SetModal(nint window)
    {
        var display = XOpenDisplay(null);
        if (display == 0) { return; }

        try
        {
            var modal = XInternAtom(display, "_NET_WM_STATE_MODAL", false);
            _ = XChangeProperty(display, window, XInternAtom(display, "_NET_WM_STATE", false), XA_ATOM, 32, PropModeAppend, in modal, 1);
        }
        finally
        {
            _ = XCloseDisplay(display); // sends the change, and waits until the server has it
        }
    }

    [LibraryImport("libX11.so.6", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint XOpenDisplay(string? name);

    [LibraryImport("libX11.so.6", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint XInternAtom(nint display, string name, [MarshalAs(UnmanagedType.Bool)] bool onlyIfExists);

    [LibraryImport("libX11.so.6")]
    private static partial int XChangeProperty(
        nint display, nint window, nint property, nint type, int format, int mode, in nint data, int count);

    [LibraryImport("libX11.so.6")]
    private static partial int XCloseDisplay(nint display);
}

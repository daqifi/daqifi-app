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
/// <c>DIALOG</c>, so this sets the two. When the user clicks the blocked owner, Avalonia asks for the dialog
/// to be active, but GNOME leaves the owner active. The owner gets no <c>Activated</c> event in this state,
/// so the app cannot correct it there.
/// </para>
/// <para>
/// The type must be there before the window shows. For the state, the app asks the window manager when the
/// dialog becomes active for the first time. A state that this class writes before the window shows gets
/// lost: Avalonia clears the property through its own connection to the X server, and that can arrive later.
/// </para>
/// <para>
/// Not for macOS and Windows: those systems do not let a blocked window become active.
/// </para>
/// </remarks>
internal static partial class LinuxModalDialogs
{
    private const int ClientMessage = 33;
    private const nint SubstructureNotifyAndRedirect = (1 << 19) | (1 << 20);
    private const nint Add = 1;
    private const nint FromAnApplication = 1;

    /// <summary>Marks every dialog that the app opens from now on. A no-op off Linux.</summary>
    public static void Install()
    {
        if (OperatingSystem.IsLinux()) { Window.WindowOpenedEvent.AddClassHandler<Window>(OnWindowShowing); }
    }

    /// <remarks>Despite its name, <see cref="Window.WindowOpenedEvent"/> comes before the window shows.</remarks>
    private static void OnWindowShowing(Window window, RoutedEventArgs e)
    {
        if (!window.IsDialog || window.TryGetPlatformHandle() is not { HandleDescriptor: "XID" }) { return; }

        X11Properties.SetNetWmWindowType(window, X11NetWmWindowType.Dialog);
        window.Activated += OnFirstActivated;
    }

    // The window manager drops a request for a window that it does not have yet. It has an active one.
    private static void OnFirstActivated(object? sender, EventArgs e)
    {
        var window = (Window)sender!;
        window.Activated -= OnFirstActivated;
        if (window.TryGetPlatformHandle() is { } handle) { AskForModal(handle.Handle); }
    }

    private static void AskForModal(nint window)
    {
        var display = XOpenDisplay(null);
        if (display == 0) { return; }

        try
        {
            // An XClientMessageEvent in the 24 longs of an XEvent. The compiler of C puts each of its fields
            // at the start of a long: type, serial, send_event, display, window, message_type, format, data.
            var message = new nint[24];
            message[0] = ClientMessage;
            message[4] = window;
            message[5] = XInternAtom(display, "_NET_WM_STATE", false);
            message[6] = 32;
            message[7] = Add;
            message[8] = XInternAtom(display, "_NET_WM_STATE_MODAL", false);
            message[10] = FromAnApplication;
            _ = XSendEvent(display, XDefaultRootWindow(display), false, SubstructureNotifyAndRedirect, message);
        }
        finally
        {
            _ = XCloseDisplay(display); // sends the request, and waits until the server has it
        }
    }

    [LibraryImport("libX11.so.6", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint XOpenDisplay(string? name);

    [LibraryImport("libX11.so.6", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint XInternAtom(nint display, string name, [MarshalAs(UnmanagedType.Bool)] bool onlyIfExists);

    [LibraryImport("libX11.so.6")]
    private static partial nint XDefaultRootWindow(nint display);

    [LibraryImport("libX11.so.6")]
    private static partial int XSendEvent(
        nint display, nint window, [MarshalAs(UnmanagedType.Bool)] bool propagate, nint eventMask, nint[] message);

    [LibraryImport("libX11.so.6")]
    private static partial int XCloseDisplay(nint display);
}

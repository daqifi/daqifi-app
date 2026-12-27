using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;

namespace Daqifi.Avalonia.Services;

/// <summary>
/// The warning sound of Windows, and a notification from an icon beside the clock. Windows 10 and 11 show that
/// as a normal notification with the name of the app, and it needs no package and no registration. The icon stays
/// until the user closes the alarm. A click on the notification or on the icon brings the app to the front.
/// </summary>
internal sealed class WindowsAlarmSignaler : DesktopAlarmSignaler
{
    // WM_APP and some more, so no other message of the window has it.
    private const uint IconMessage = 0x8000 + 0x3A1;

    private Window? _window;
    private nint _handle;
    private int _shown;

    public override bool CanPlaySound => true;

    public override bool CanNotify => true;

    public override void PlaySound() => Queue(() => NativeMethods.MessageBeep(NativeMethods.MB_ICONWARNING));

    public override void Notify(int id, string title, string text, bool withSound)
    {
        if (withSound) { PlaySound(); }
        if (!Watch(MainWindow)) { return; }

        // One icon for all the alarms. It shows the newest one.
        _shown = id;
        Queue(() =>
        {
            var data = NewData();
            data.uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP;
            data.uCallbackMessage = IconMessage;
            data.hIcon = AppIcon();
            data.szTip = Cut(title, 128);
            // It is there already, unless this is the first alarm or the Explorer started again.
            if (!NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_MODIFY, ref data)) { NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_ADD, ref data); }

            data.uFlags = NativeMethods.NIF_INFO;
            data.szInfoTitle = Cut(title, 64);
            data.szInfo = Cut(text, 256);
            data.dwInfoFlags = NativeMethods.NIIF_WARNING | NativeMethods.NIIF_NOSOUND | NativeMethods.NIIF_RESPECT_QUIET_TIME;
            NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_MODIFY, ref data);
        });
    }

    public override void Withdraw(int id)
    {
        if (id != _shown) { return; }

        Queue(() =>
        {
            var data = NewData();
            // The empty text takes the notification away. If only the icon goes, it stays on the screen and in the
            // notification center, and a click on it does nothing.
            data.uFlags = NativeMethods.NIF_INFO;
            NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_MODIFY, ref data);
            NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_DELETE, ref data);
        });
    }

    private static Window? MainWindow => (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    /// <summary>The icon sends its clicks to the main window.</summary>
    private bool Watch(Window? window)
    {
        if (window?.TryGetPlatformHandle() is not { HandleDescriptor: "HWND" } handle) { return false; }
        if (window == _window) { return true; }

        _window = window;
        _handle = handle.Handle;
        Win32Properties.AddWndProcHookCallback(window, OnMessage);
        return true;
    }

    private nint OnMessage(nint window, uint message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != IconMessage) { return 0; }

        handled = true;
        if ((uint)lParam is NativeMethods.NIN_BALLOONUSERCLICK or NativeMethods.WM_LBUTTONUP && _window is { } main)
        {
            // Not WindowState.Normal: a maximized window must come back maximized.
            if (main.WindowState == WindowState.Minimized) { NativeMethods.ShowWindow(_handle, NativeMethods.SW_RESTORE); }
            main.Activate();
        }

        return 0;
    }

    private nint AppIcon() =>
        NativeMethods.SendMessage(_handle, NativeMethods.WM_GETICON, 0, 0) is var icon and not 0 ? icon
            : NativeMethods.LoadIcon(0, NativeMethods.IDI_WARNING);

    private NotifyIconData NewData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NotifyIconData>(), hWnd = _handle, uID = 1, szTip = "", szInfo = "", szInfoTitle = "",
    };

    /// <summary>
    /// The fields have a fixed size, with a zero at the end. Never cuts between the two halves of an emoji: Windows
    /// shows no notification at all for a title with one half.
    /// </summary>
    internal static string Cut(string text, int size)
    {
        if (text.Length < size) { return text; }

        var length = size - 2;
        if (char.IsHighSurrogate(text[length - 1])) { length--; }
        return string.Concat(text.AsSpan(0, length), "…");
    }

    /// <summary>NOTIFYICONDATAW of shellapi.h.</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct NotifyIconData
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    private static class NativeMethods
    {
        public const uint MB_ICONWARNING = 0x30;
        public const uint NIM_ADD = 0;
        public const uint NIM_MODIFY = 1;
        public const uint NIM_DELETE = 2;
        public const uint NIF_MESSAGE = 0x1;
        public const uint NIF_ICON = 0x2;
        public const uint NIF_TIP = 0x4;
        public const uint NIF_INFO = 0x10;
        public const uint NIIF_WARNING = 0x2;
        public const uint NIIF_NOSOUND = 0x10;
        public const uint NIIF_RESPECT_QUIET_TIME = 0x80;
        public const uint NIN_BALLOONUSERCLICK = 0x405;
        public const uint WM_LBUTTONUP = 0x202;
        public const uint WM_GETICON = 0x7F;
        public const nint IDI_WARNING = 32515;
        public const int SW_RESTORE = 9;

        [DllImport("user32.dll")]
        public static extern bool MessageBeep(uint type);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "Shell_NotifyIconW")]
        public static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(nint hWnd, int command);

        [DllImport("user32.dll", EntryPoint = "SendMessageW")]
        public static extern nint SendMessage(nint hWnd, uint msg, nint wParam, nint lParam);

        [DllImport("user32.dll", EntryPoint = "LoadIconW")]
        public static extern nint LoadIcon(nint instance, nint name);
    }
}

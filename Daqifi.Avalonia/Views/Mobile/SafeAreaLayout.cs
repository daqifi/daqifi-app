using Avalonia;

namespace Daqifi.Avalonia.Views.Mobile;

/// <summary>
/// How the phone shell divides the safe-area insets between the parts at each screen edge (#1124).
/// </summary>
/// <remarks>
/// The shell draws edge to edge: the top level does not pad it, so the top bar, the tab bar and
/// the rail reach under the status bar, the Dynamic Island and the home indicator. Each part gets
/// only the insets of the edges it touches, as padding inside its own background. Before, the top
/// level padded the whole shell and the native window showed pure black bands outside it.
/// </remarks>
// Downstream-only: upstream has no phone shell.
internal static class SafeAreaLayout
{
    /// <summary>The width of the Settings and Notifications drawers inside the safe area.</summary>
    internal const double DrawerWidth = 320;

    /// <summary>The top bar touches the top edge and, across the full width, both sides.</summary>
    internal static Thickness TopBar(Thickness safe) => new(safe.Left, safe.Top, safe.Right, 0);

    /// <summary>The landscape rail touches the left edge and the bottom edge.</summary>
    internal static Thickness SideNav(Thickness safe) => new(safe.Left, 0, 0, safe.Bottom);

    /// <summary>The portrait tab bar touches the bottom edge and both sides.</summary>
    internal static Thickness BottomNav(Thickness safe) => new(safe.Left, 0, safe.Right, safe.Bottom);

    /// <summary>
    /// The content area touches the right edge. In landscape the rail is at its left and nothing is
    /// below it; in portrait nothing is at its left and the tab bar is below it.
    /// </summary>
    internal static Thickness Content(Thickness safe, bool landscape) => landscape
        ? new Thickness(0, 0, safe.Right, safe.Bottom)
        : new Thickness(safe.Left, 0, safe.Right, 0);

    /// <summary>A right-hand drawer touches the top, right and bottom edges.</summary>
    internal static Thickness Drawer(Thickness safe) => new(0, safe.Top, safe.Right, safe.Bottom);
}

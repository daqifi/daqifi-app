using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;

namespace Daqifi.Desktop.Helpers;

/// <summary>
/// Where the desktop main window was when it closed: its normal (not maximized) bounds, whether it
/// was maximized, and the selected tab. The window saves it and opens with it the next time.
/// </summary>
/// <param name="X">Left edge of the normal bounds, in physical pixels (as <c>Window.Position</c>).</param>
/// <param name="Y">Top edge of the normal bounds, in physical pixels.</param>
/// <param name="Width">Client width of the normal bounds, in device-independent units (as <c>Window.Width</c>).</param>
/// <param name="Height">Client height of the normal bounds, in device-independent units.</param>
/// <param name="IsMaximized">The window was maximized; it opens at the normal bounds and then maximizes.</param>
/// <param name="SelectedTab">The index of the selected main tab.</param>
// Downstream-only: upstream always opened at its XAML size on the first tab.
internal sealed record WindowPlacement(int X, int Y, double Width, double Height, bool IsMaximized, int SelectedTab)
{
    /// <summary>The file in the app data directory that holds the placement.</summary>
    internal static string DefaultPath => Path.Combine(Common.AppDataPaths.DataDirectory, "window-placement.json");

    /// <summary>The height, in device-independent units, of the top strip a person drags the window by.</summary>
    internal const double TitleBarHeight = 32;

    /// <summary>How much of the title bar, in device-independent units, must be on a screen to leave the window where it is.</summary>
    internal const double MinimumVisibleTitleBarWidth = 100;

    /// <summary>
    /// The placement saved at <paramref name="path"/>, or <c>null</c> when there is none or it cannot
    /// be read. A damaged file is ignored, not kept: the next save writes over it, and the window
    /// only opens at its default size once.
    /// </summary>
    internal static WindowPlacement? Load(string path)
    {
        try
        {
            if (!File.Exists(path)) { return null; }
            var placement = JsonSerializer.Deserialize(File.ReadAllText(path), WindowPlacementJson.Default.WindowPlacement);
            return placement is { Width: > 0 and < double.PositiveInfinity, Height: > 0 and < double.PositiveInfinity, SelectedTab: >= 0 }
                ? placement
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Writes this placement to <paramref name="path"/>. Best effort: a failure only loses the placement.</summary>
    internal void Save(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            AppDataFile.WriteAtomically(path, temporaryPath =>
                File.WriteAllText(temporaryPath, JsonSerializer.Serialize(this, WindowPlacementJson.Default.WindowPlacement)));
        }
        catch (Exception)
        {
            // See the summary.
        }
    }

    /// <summary>
    /// Fits the saved normal bounds to the screens that are connected now, because monitors can be
    /// removed, moved or changed between runs. Returns the position (physical pixels) and client
    /// size (device-independent units) to open at, or <c>null</c> when no screen is known.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>The window belongs to the screen it overlaps most. When it overlaps none (that screen
    /// was disconnected), it goes to the centre of the primary screen.</item>
    /// <item>It is never larger than that screen's working area, with room left for a title bar of
    /// <see cref="TitleBarHeight"/>. The position is the top-left of the whole window, title bar
    /// included, so centring and moving inside also count the title bar.</item>
    /// <item>It stays where it was while a person can still grab it: the whole height of its title
    /// bar, and <see cref="MinimumVisibleTitleBarWidth"/> of its width, are inside the working area.
    /// Otherwise, and also when it had to shrink, it moves the shortest distance that puts all of it
    /// inside.</item>
    /// </list>
    /// Each screen converts the size to its own pixels with its own scaling, so a window saved on a
    /// 200% screen is not measured as half its size on a 100% one.
    /// </remarks>
    internal (PixelPoint Position, Size Size)? FitTo(IReadOnlyList<ScreenArea> screens)
    {
        if (screens.Count == 0) { return null; }

        var position = new PixelPoint(X, Y);
        ScreenArea? best = null;
        long bestOverlap = 0;
        foreach (var screen in screens)
        {
            var overlap = screen.WorkingArea.Intersect(new PixelRect(position, PixelSize.FromSize(new Size(Width, Height), screen.Scaling)));
            var area = (long)overlap.Width * overlap.Height;
            if (area > bestOverlap)
            {
                best = screen;
                bestOverlap = area;
            }
        }

        var target = best ?? Primary(screens);
        var work = target.WorkingArea;
        // The height cap leaves room for a title bar drawn outside the client area.
        var size = new Size(
            Math.Min(Width, work.Width / target.Scaling),
            Math.Min(Height, Math.Max(work.Height / target.Scaling - TitleBarHeight, 0)));
        var pixels = PixelSize.FromSize(size, target.Scaling);
        // The position is the top-left of the whole window, so the title bar is above the client
        // area: the window's outer height is what has to fit (#718 review).
        var titleBarHeight = (int)Math.Ceiling(TitleBarHeight * target.Scaling);
        var outerHeight = pixels.Height + titleBarHeight;

        if (best is null) { return (CentreOn(target, size), size); }

        var visibleTitleBarWidth = Math.Min(X + pixels.Width, work.Right) - Math.Max(X, work.X);
        var shrunk = size.Width < Width || size.Height < Height;
        var canGrab = !shrunk
            && Y >= work.Y
            && Y + titleBarHeight <= work.Bottom
            && visibleTitleBarWidth >= Math.Min(pixels.Width, (int)Math.Ceiling(MinimumVisibleTitleBarWidth * target.Scaling));
        if (canGrab) { return (position, size); }

        // Max of Min, not Math.Clamp: rounding can make the window a pixel wider than the area,
        // and Math.Clamp throws when its minimum is above its maximum.
        return (new PixelPoint(
            Math.Max(work.X, Math.Min(X, work.Right - pixels.Width)),
            Math.Max(work.Y, Math.Min(Y, work.Bottom - outerHeight))), size);
    }

    /// <summary>The client size the window opens at when no placement is saved: this, or less on a small screen.</summary>
    internal static readonly Size PreferredFirstSize = new(1280, 800);

    /// <summary>The part of the working area the window can take at most when no placement is saved.</summary>
    internal const double FirstSizeWorkAreaFraction = 0.8;

    /// <summary>
    /// Where the window opens when no placement is saved (#771): centred on the primary screen, at
    /// <see cref="PreferredFirstSize"/> or <see cref="FirstSizeWorkAreaFraction"/> of the working
    /// area, whichever is smaller, but never smaller than <paramref name="minimum"/>. Returns
    /// <c>null</c> when no screen is known.
    /// </summary>
    /// <remarks>The old fixed 800x600 was too small for the Logged Data, Device Logs and Live
    /// Graph panes, and a person who never resized the window saw them break.</remarks>
    internal static (PixelPoint Position, Size Size)? FirstStart(IReadOnlyList<ScreenArea> screens, Size minimum)
    {
        if (screens.Count == 0) { return null; }

        var target = Primary(screens);
        var work = target.WorkingArea;
        var size = new Size(
            Math.Max(minimum.Width, Math.Min(PreferredFirstSize.Width, work.Width / target.Scaling * FirstSizeWorkAreaFraction)),
            Math.Max(minimum.Height, Math.Min(PreferredFirstSize.Height, work.Height / target.Scaling * FirstSizeWorkAreaFraction)));
        return (CentreOn(target, size), size);
    }

    /// <summary>The top-left, title bar included, that centres a window of client <paramref name="size"/> on the screen's working area.</summary>
    private static PixelPoint CentreOn(ScreenArea screen, Size size)
    {
        var work = screen.WorkingArea;
        var pixels = PixelSize.FromSize(size, screen.Scaling);
        var outerHeight = pixels.Height + (int)Math.Ceiling(TitleBarHeight * screen.Scaling);
        return new PixelPoint(work.X + Math.Max(work.Width - pixels.Width, 0) / 2, work.Y + Math.Max(work.Height - outerHeight, 0) / 2);
    }

    private static ScreenArea Primary(IReadOnlyList<ScreenArea> screens)
    {
        foreach (var screen in screens)
        {
            if (screen.IsPrimary) { return screen; }
        }

        return screens[0];
    }
}

/// <summary>One connected screen, as <see cref="WindowPlacement.FitTo"/> needs it.</summary>
/// <param name="WorkingArea">The screen less its taskbar, dock or menu bar, in physical pixels.</param>
/// <param name="Scaling">Physical pixels per device-independent unit (1 = 100%, 2 = 200%).</param>
/// <param name="IsPrimary">The operating system's primary screen.</param>
internal readonly record struct ScreenArea(PixelRect WorkingArea, double Scaling, bool IsPrimary);

/// <summary>Source-generated JSON for <see cref="WindowPlacement"/>, so the iOS head's trimmer has nothing to warn about.</summary>
[JsonSerializable(typeof(WindowPlacement))]
internal sealed partial class WindowPlacementJson : JsonSerializerContext;

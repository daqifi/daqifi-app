using Avalonia;
using Avalonia.Controls;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Helpers;
using Xunit;

namespace Daqifi.Avalonia.Tests.Helpers;

/// <summary>
/// The desktop window opens where it last closed (<see cref="WindowPlacement"/>). Three parts: the
/// store reads back what it wrote and ignores a damaged file, <see cref="WindowPlacement.FitTo"/>
/// keeps the window on a screen that is connected now, and <see cref="WindowPlacementTracker"/>
/// decides what an open window records.
/// </summary>
public sealed class WindowPlacementTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "windowplacement-" + Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(_directory, "window-placement.json");

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    // A 1920x1080 primary screen with a 40 px taskbar at the bottom.
    private static readonly ScreenArea Primary = new(new PixelRect(0, 0, 1920, 1040), 1, IsPrimary: true);

    // The title bar above the client area, in pixels at 100%: the position is the outer top-left.
    private const int TitleBar = (int)WindowPlacement.TitleBarHeight;

    private static WindowPlacement At(int x, int y, double width = 800, double height = 600) =>
        new(x, y, width, height, IsMaximized: false, SelectedTab: 0);

    #region Store

    [Fact]
    public void Save_ThenLoad_ReturnsTheSamePlacement()
    {
        var placement = new WindowPlacement(-1500, 120, 1024.5, 700, IsMaximized: true, SelectedTab: 3);

        placement.Save(FilePath);

        Assert.Equal(placement, WindowPlacement.Load(FilePath));
    }

    [Fact]
    public void Load_NoFile_ReturnsNull()
    {
        Assert.Null(WindowPlacement.Load(FilePath));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("""{"X":0,"Y":0,"Width":0,"Height":600,"IsMaximized":false,"SelectedTab":0}""")]
    [InlineData("""{"X":0,"Y":0,"Width":800,"Height":-1,"IsMaximized":false,"SelectedTab":0}""")]
    [InlineData("""{"X":0,"Y":0,"Width":800,"Height":600,"IsMaximized":false,"SelectedTab":-1}""")]
    [InlineData("""{"X":"left","Y":0,"Width":800,"Height":600,"IsMaximized":false,"SelectedTab":0}""")]
    public void Load_DamagedOrInvalidFile_ReturnsNull(string content)
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(FilePath, content);

        Assert.Null(WindowPlacement.Load(FilePath));
    }

    [Fact]
    public void Save_OverADamagedFile_ReplacesIt()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(FilePath, "{ not json");
        var placement = At(10, 20);

        placement.Save(FilePath);

        Assert.Equal(placement, WindowPlacement.Load(FilePath));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public void DefaultPath_IsInTheRedirectedDataDirectory()
    {
        // The suite redirects the data directory (TestDataDirectory); the store must follow it.
        Assert.Equal(AppDataPaths.DataDirectory, Path.GetDirectoryName(WindowPlacement.DefaultPath));
        Assert.NotEqual(AppDataPaths.DefaultDataDirectory(), AppDataPaths.DataDirectory);
    }

    #endregion

    #region FitTo

    [Fact]
    public void FitTo_NoScreens_ReturnsNull()
    {
        Assert.Null(At(100, 100).FitTo([]));
    }

    [Fact]
    public void FitTo_WindowOnAScreen_IsUnchanged()
    {
        var fitted = At(300, 200).FitTo([Primary]);

        Assert.Equal((new PixelPoint(300, 200), new Size(800, 600)), fitted);
    }

    [Fact]
    public void FitTo_ScreenThatDisappeared_CentresOnThePrimaryScreen()
    {
        // Saved on a second monitor to the right, which is no longer connected.
        var fitted = At(2500, 200).FitTo([Primary]);

        Assert.Equal((new PixelPoint((1920 - 800) / 2, (1040 - 600 - TitleBar) / 2), new Size(800, 600)), fitted);
    }

    [Fact]
    public void FitTo_ScreenThatDisappeared_UsesThePrimaryScreenEvenWhenItIsNotListedFirst()
    {
        var secondary = new ScreenArea(new PixelRect(-1280, 0, 1280, 1024), 1, IsPrimary: false);

        var fitted = At(5000, 5000).FitTo([secondary, Primary]);

        Assert.Equal(new PixelPoint(560, (1040 - 600 - TitleBar) / 2), fitted?.Position);
    }

    [Fact]
    public void FitTo_NegativeCoordinatesOnAScreenLeftOfThePrimary_AreKept()
    {
        var left = new ScreenArea(new PixelRect(-1920, 0, 1920, 1080), 1, IsPrimary: false);

        var fitted = At(-1500, 100).FitTo([Primary, left]);

        Assert.Equal((new PixelPoint(-1500, 100), new Size(800, 600)), fitted);
    }

    [Fact]
    public void FitTo_NegativeCoordinatesWhenTheLeftScreenIsGone_CentresOnThePrimary()
    {
        var fitted = At(-1500, 100).FitTo([Primary]);

        Assert.Equal(new PixelPoint(560, (1040 - 600 - TitleBar) / 2), fitted?.Position);
    }

    [Fact]
    public void FitTo_TitleBarAboveTheScreen_MovesDownOntoIt()
    {
        var fitted = At(300, -200).FitTo([Primary]);

        Assert.Equal(new PixelPoint(300, 0), fitted?.Position);
    }

    [Fact]
    public void FitTo_TitleBarBelowTheWorkingArea_MovesUpUntilAllOfItIsInside()
    {
        // Only the top 20 px are above the taskbar: less than the title bar. All of the window,
        // title bar included, ends up above the taskbar.
        var fitted = At(300, 1020).FitTo([Primary]);

        Assert.Equal(new PixelPoint(300, 1040 - 600 - TitleBar), fitted?.Position);
    }

    [Fact]
    public void FitTo_AlmostOffTheRightEdge_MovesBackUntilAllOfItIsInside()
    {
        // 20 px of an 800 px window are on the screen: too little to grab.
        var fitted = At(1900, 200).FitTo([Primary]);

        Assert.Equal(new PixelPoint(1920 - 800, 200), fitted?.Position);
    }

    [Fact]
    public void FitTo_PartlyOffTheRightEdgeWithEnoughTitleBarShowing_IsKept()
    {
        // 300 px of the title bar are on the screen; the window may hang off the edge.
        var fitted = At(1620, 200).FitTo([Primary]);

        Assert.Equal(new PixelPoint(1620, 200), fitted?.Position);
    }

    [Fact]
    public void FitTo_LargerThanTheScreen_ShrinksToTheWorkingAreaAndMovesInside()
    {
        // Saved on a big monitor, opened on a smaller one at the same place. The title bar would
        // still be grabbable where it is, but a window that had to shrink moves fully inside.
        var fitted = At(100, 100, width: 2500, height: 1400).FitTo([Primary]);

        Assert.Equal((new PixelPoint(0, 0), new Size(1920, 1040 - WindowPlacement.TitleBarHeight)), fitted);
        // The outer bottom (position + title bar + client) is not under the taskbar (#718 review).
        Assert.True(fitted!.Value.Position.Y + TitleBar + fitted.Value.Size.Height <= 1040);
    }

    [Fact]
    public void FitTo_StraddlingTwoScreens_BelongsToTheOneItOverlapsMost()
    {
        var right = new ScreenArea(new PixelRect(1920, 0, 1920, 1040), 1, IsPrimary: false);

        // 100 px across on the primary, 700 px on the right screen, and too low to grab on either:
        // it moves inside the right screen, not the primary.
        var fitted = At(1820, 1020).FitTo([Primary, right]);

        Assert.Equal(new PixelPoint(1920, 1040 - 600 - TitleBar), fitted?.Position);
    }

    [Fact]
    public void FitTo_HighDpiScreen_MeasuresTheWindowInThatScreensPixels()
    {
        // A 4K monitor at 200% to the right of a 100% primary. 1800 DIP is 3600 px there: it fits.
        var fourK = new ScreenArea(new PixelRect(1920, 0, 3840, 2120), 2, IsPrimary: false);

        var fitted = At(1920, 0, width: 1800, height: 1000).FitTo([Primary, fourK]);

        Assert.Equal((new PixelPoint(1920, 0), new Size(1800, 1000)), fitted);
    }

    [Fact]
    public void FitTo_HighDpiScreen_CapsTheSizeInThatScreensUnits()
    {
        // 2120 px at 200% is 1060 DIP, less the title bar: a 1100 DIP window is too tall there,
        // though 1100 is far less than 2120.
        var fourK = new ScreenArea(new PixelRect(1920, 0, 3840, 2120), 2, IsPrimary: false);

        var fitted = At(1920, 0, width: 1800, height: 1100).FitTo([Primary, fourK]);

        Assert.Equal((new PixelPoint(1920, 0), new Size(1800, 1060 - WindowPlacement.TitleBarHeight)), fitted);
    }

    [Fact]
    public void FitTo_HighDpiScreenGone_ShrinksToTheScalingOfTheScreenLeft()
    {
        // The same window, after the 4K monitor is unplugged from a 150% laptop (2880x1800 px,
        // so 1920x1200 DIP less a 40 DIP dock).
        var laptop = new ScreenArea(new PixelRect(0, 0, 2880, 1740), 1.5, IsPrimary: true);

        var fitted = At(3000, 0, width: 2000, height: 1300).FitTo([laptop]);

        Assert.Equal(new Size(1920, 1160 - WindowPlacement.TitleBarHeight), fitted?.Size);
        // 2880 x 1692 px of client and a 48 px title bar fill the 1740 px working area exactly.
        Assert.Equal(new PixelPoint(0, 0), fitted?.Position);
    }

    [Fact]
    public void FitTo_ResultIsAlwaysGrabbable()
    {
        // A sweep over awkward places on a two-screen desk with mixed scaling, the left screen
        // above the primary's top edge. Wherever the window was saved, the title bar ends up inside
        // a working area.
        ScreenArea[] screens =
        [
            Primary,
            new(new PixelRect(-2560, -400, 2560, 1400), 1.25, IsPrimary: false),
        ];

        for (var x = -6000; x <= 6000; x += 250)
        {
            for (var y = -3000; y <= 3000; y += 250)
            {
                var (position, size) = At(x, y, width: 1400, height: 900).FitTo(screens)!.Value;

                Assert.Contains(screens, screen =>
                {
                    var work = screen.WorkingArea;
                    var titleBar = new PixelRect(position, PixelSize.FromSize(new Size(size.Width, WindowPlacement.TitleBarHeight), screen.Scaling));
                    var visible = work.Intersect(titleBar);
                    return titleBar.Y >= work.Y && titleBar.Bottom <= work.Bottom
                        && visible.Width >= Math.Min(titleBar.Width, (int)Math.Ceiling(100 * screen.Scaling));
                });

                // A window that was moved is moved fully inside, title bar included.
                if (position != new PixelPoint(x, y))
                {
                    Assert.Contains(screens, screen =>
                    {
                        var client = PixelSize.FromSize(size, screen.Scaling);
                        var outer = new PixelRect(position, new PixelSize(client.Width, client.Height + (int)Math.Ceiling(WindowPlacement.TitleBarHeight * screen.Scaling)));
                        return screen.WorkingArea.Intersect(outer) == outer;
                    });
                }
            }
        }
    }

    #endregion

    #region FirstStart

    // The window's declared minimum (MainWindow.axaml MinWidth/MinHeight).
    private static readonly Size Minimum = new(720, 480);

    [Fact]
    public void FirstStart_NoScreens_ReturnsNull()
    {
        Assert.Null(WindowPlacement.FirstStart([], Minimum));
    }

    [Fact]
    public void FirstStart_LargeScreen_Opens1280x800CentredOnIt()
    {
        // 80% of 1920x1040 is 1536x832, which is more than 1280x800: the preferred size wins.
        var first = WindowPlacement.FirstStart([Primary], Minimum);

        Assert.Equal((new PixelPoint((1920 - 1280) / 2, (1040 - 800 - TitleBar) / 2), new Size(1280, 800)), first);
    }

    [Fact]
    public void FirstStart_LaptopScreen_TakesEightyPercentOfTheWorkingArea()
    {
        // A 1366x768 laptop with a 40 px taskbar: 1280x800 does not fit, so 80% of 1366x728.
        var laptop = new ScreenArea(new PixelRect(0, 0, 1366, 728), 1, IsPrimary: true);

        var first = WindowPlacement.FirstStart([laptop], Minimum);

        Assert.Equal(new Size(1366 * 0.8, 728 * 0.8), first?.Size);
    }

    [Fact]
    public void FirstStart_HighDpiScreen_MeasuresTheWorkingAreaInDeviceIndependentUnits()
    {
        // A 13-inch laptop at 200%: 2560x1600 px less the menu bar and dock is 1280x750 DIP.
        // The height is capped at 80% of 750; the width is 80% of 1280.
        var retina = new ScreenArea(new PixelRect(0, 50, 2560, 1500), 2, IsPrimary: true);

        var first = WindowPlacement.FirstStart([retina], Minimum);

        Assert.Equal(new Size(1024, 600), first?.Size);
        Assert.Equal(new PixelPoint((2560 - 2048) / 2, 50 + (1500 - 1200 - 2 * TitleBar) / 2), first?.Position);
    }

    [Fact]
    public void FirstStart_TinyScreen_NeverGoesBelowTheMinimum()
    {
        var tiny = new ScreenArea(new PixelRect(0, 0, 800, 560), 1, IsPrimary: true);

        var first = WindowPlacement.FirstStart([tiny], Minimum);

        Assert.Equal(Minimum, first?.Size);
    }

    [Fact]
    public void FirstStart_UsesThePrimaryScreen()
    {
        var secondary = new ScreenArea(new PixelRect(-1366, 0, 1366, 728), 1, IsPrimary: false);

        var first = WindowPlacement.FirstStart([secondary, Primary], Minimum);

        Assert.Equal(new Size(1280, 800), first?.Size);
        Assert.Equal(320, first?.Position.X);
    }

    #endregion

    #region Tracker

    private static readonly PixelPoint SavedPosition = new(300, 200);
    private static readonly Size SavedSize = new(1000, 600);

    /// <summary>A window that closed maximized, at the moment it opens.</summary>
    private static WindowPlacementTracker OpenedMaximized(bool isPending)
    {
        var tracker = new WindowPlacementTracker();
        tracker.SetNormalBounds(SavedPosition, SavedSize);
        tracker.RestoreMaximized(isPending);
        return tracker;
    }

    private static void AssertRecorded(WindowPlacementTracker tracker, PixelPoint position, Size size, bool isMaximized)
    {
        Assert.Equal(position, tracker.NormalPosition);
        Assert.Equal(size, tracker.NormalSize);
        Assert.Equal(isMaximized, tracker.IsMaximized);
    }

    [Fact]
    public void Tracker_NormalWindow_RecordsItsBounds()
    {
        var tracker = new WindowPlacementTracker();
        tracker.SetNormalBounds(SavedPosition, SavedSize);

        tracker.Capture(WindowState.Normal, new PixelPoint(10, 20), new Size(900, 700));

        AssertRecorded(tracker, new PixelPoint(10, 20), new Size(900, 700), isMaximized: false);
    }

    [Fact]
    public void Tracker_MaximizedWindow_KeepsTheNormalBounds()
    {
        var tracker = new WindowPlacementTracker();
        tracker.SetNormalBounds(SavedPosition, SavedSize);

        tracker.OnWindowStateChanged(WindowState.Maximized);
        tracker.Capture(WindowState.Maximized, new PixelPoint(0, 0), new Size(1920, 1040));

        AssertRecorded(tracker, SavedPosition, SavedSize, isMaximized: true);
    }

    [Theory]
    [InlineData(WindowState.Minimized)]
    [InlineData(WindowState.FullScreen)]
    public void Tracker_MinimizedOrFullScreen_KeepsTheLastRecord(WindowState state)
    {
        var normal = new WindowPlacementTracker();
        normal.SetNormalBounds(SavedPosition, SavedSize);
        var maximized = OpenedMaximized(isPending: false);

        foreach (var tracker in new[] { normal, maximized })
        {
            tracker.OnWindowStateChanged(state);
            tracker.Capture(state, new PixelPoint(0, 0), new Size(1920, 1080));
        }

        AssertRecorded(normal, SavedPosition, SavedSize, isMaximized: false);
        AssertRecorded(maximized, SavedPosition, SavedSize, isMaximized: true);
    }

    [Theory]
    [InlineData(WindowState.Normal)]
    [InlineData(WindowState.Minimized)]
    public void Tracker_CloseBeforeThePendingMaximize_StaysMaximizedAtTheSavedBounds(WindowState state)
    {
        // On Linux the window shows at its normal size first (#1311). A close at that moment, also
        // with bounds that the window manager changed a little, must not lose the state.
        var tracker = OpenedMaximized(isPending: true);

        tracker.OnWindowStateChanged(state);
        tracker.Capture(state, new PixelPoint(300, 237), new Size(1000, 598));

        Assert.True(tracker.IsMaximizePending);
        AssertRecorded(tracker, SavedPosition, SavedSize, isMaximized: true);
    }

    [Fact]
    public void Tracker_RestoreAfterThePendingMaximize_IsRecordedAsNormal()
    {
        // No capture runs between the two changes: the restore button, pressed at once.
        var tracker = OpenedMaximized(isPending: true);

        tracker.OnWindowStateChanged(WindowState.Maximized);
        tracker.OnWindowStateChanged(WindowState.Normal);
        tracker.Capture(WindowState.Normal, new PixelPoint(310, 210), SavedSize);

        Assert.False(tracker.IsMaximizePending);
        AssertRecorded(tracker, new PixelPoint(310, 210), SavedSize, isMaximized: false);
    }

    [Fact]
    public void Tracker_FullScreenBeforeThePendingMaximize_EndsTheWait()
    {
        // The user chose full screen: no request must come later and maximize the window.
        var tracker = OpenedMaximized(isPending: true);

        tracker.OnWindowStateChanged(WindowState.FullScreen);

        Assert.False(tracker.IsMaximizePending);
        AssertRecorded(tracker, SavedPosition, SavedSize, isMaximized: true);
    }

    [Fact]
    public void Tracker_WindowManagerNeverMaximizes_RecordsTheWindowAgain()
    {
        var tracker = OpenedMaximized(isPending: true);

        tracker.StopWaitingForMaximize();
        tracker.Capture(WindowState.Normal, new PixelPoint(10, 20), new Size(900, 700));

        AssertRecorded(tracker, new PixelPoint(10, 20), new Size(900, 700), isMaximized: false);
    }

    [Fact]
    public void Tracker_MaximizedBeforeTheShow_HasNothingPending()
    {
        // Windows and macOS: the state is set before the window shows, and a restore is recorded.
        var tracker = OpenedMaximized(isPending: false);
        Assert.False(tracker.IsMaximizePending);

        tracker.Capture(WindowState.Normal, new PixelPoint(10, 20), new Size(900, 700));

        AssertRecorded(tracker, new PixelPoint(10, 20), new Size(900, 700), isMaximized: false);
    }

    #endregion
}

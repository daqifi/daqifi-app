using System;
using System.Diagnostics;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Daqifi.Avalonia.Services;

namespace Daqifi.Desktop.View;

/// <summary>
/// The startup splash: the Avalonia counterpart of the WPF <c>SplashScreen</c> upstream shows from
/// <c>App.ShowSplashScreen</c> (#501).
/// </summary>
/// <remarks>
/// WPF's splash is a native layered window that paints without a message loop. An Avalonia window
/// paints only when the dispatcher runs, and startup runs synchronously on the UI thread before the
/// main loop starts, so <see cref="ShowAndWaitForPaint"/> pumps the dispatcher until the window has
/// been drawn.
/// </remarks>
public partial class SplashWindow : Window
{
    /// <summary>How long the fade-out lasts, matching WPF's auto-close fade.</summary>
    internal const double FADE_MS = 300;

    /// <summary>The longest startup waits for the first paint: a cosmetic must not stall the app.</summary>
    private const double PAINT_TIMEOUT_MS = 500;

    private const double FADE_TICK_MS = 16;

    /// <summary>Animation frames to wait: the first lays the window out, the next has drawn it.</summary>
    private const int FRAMES_UNTIL_PAINTED = 2;

    internal const string LIGHT_LETTERED_LOGO = "avares://Daqifi.Avalonia/Daqifi.Desktop/Images/DAQiFi-light.png";

    /// <summary>The rim under the light-lettered logo: the dark mirror of the markup's light rim.</summary>
    internal static readonly Color DarkRim = Color.Parse("#1B1E23");

    public SplashWindow()
    {
        InitializeComponent();
    }

    /// <summary>The window's opacity at a point in the fade-out.</summary>
    internal static double FadeOpacity(double elapsedMs) => Math.Clamp(1 - elapsedMs / FADE_MS, 0, 1);

    /// <summary>
    /// Measures the desktop where the window will open and, on a dark one, swaps in the
    /// light-lettered logo with a dark rim. Call it before the window is shown, or it measures itself.
    /// </summary>
    /// <returns>The desktop's mean luminance, or null when it could not be measured; then the
    /// markup's logo stays.</returns>
    [SupportedOSPlatform("windows")]
    public double? MatchBackdrop()
    {
        if (PlannedArea() is not { } area || ScreenBackdrop.MeasureLuminance(area) is not { } luminance)
        {
            return null;
        }

        if (ScreenBackdrop.IsDark(luminance))
        {
            UseLightLetteredLogo();
        }
        return luminance;
    }

    /// <summary>
    /// Where <see cref="WindowStartupLocation.CenterScreen"/> will put the window, in physical pixels.
    /// As Avalonia 12's <c>Window.SetWindowStartupLocation</c>: centred in the working area of the
    /// screen under the window's default position, else of the primary screen.
    /// </summary>
    private PixelRect? PlannedArea()
    {
        var screen = Screens.ScreenFromPoint(Position) ?? Screens.Primary;
        if (screen is null)
        {
            return null;
        }

        var size = new Size(
            Logo.Width + Logo.Margin.Left + Logo.Margin.Right,
            Logo.Height + Logo.Margin.Top + Logo.Margin.Bottom);
        return screen.WorkingArea.CenterRect(new PixelRect(PixelSize.FromSize(size, screen.Scaling)));
    }

    private void UseLightLetteredLogo()
    {
        using var stream = AssetLoader.Open(new Uri(LIGHT_LETTERED_LOGO));
        Logo.Source = new Bitmap(stream);
        if (Logo.Effect is DropShadowEffect rim)
        {
            Logo.Effect = new DropShadowEffect
            {
                OffsetX = rim.OffsetX,
                OffsetY = rim.OffsetY,
                BlurRadius = rim.BlurRadius,
                Opacity = rim.Opacity,
                Color = DarkRim,
            };
        }
    }

    /// <summary>
    /// Shows the window and returns once it has been drawn, or after a short timeout.
    /// </summary>
    public void ShowAndWaitForPaint()
    {
        Show();

        var frame = new DispatcherFrame();
        var framesLeft = FRAMES_UNTIL_PAINTED;

        void OnAnimationFrame(TimeSpan _)
        {
            if (--framesLeft > 0 && frame.Continue)
            {
                RequestAnimationFrame(OnAnimationFrame);
                return;
            }
            frame.Continue = false;
        }

        void OnClosed(object? sender, EventArgs e) => frame.Continue = false;

        Closed += OnClosed;
        try
        {
            RequestAnimationFrame(OnAnimationFrame);
            using var timeout = DispatcherTimer.RunOnce(
                () => frame.Continue = false, TimeSpan.FromMilliseconds(PAINT_TIMEOUT_MS));
            Dispatcher.UIThread.PushFrame(frame);
        }
        finally
        {
            Closed -= OnClosed;
        }
    }

    /// <summary>Fades the window out, then closes it.</summary>
    public void FadeOutAndClose()
    {
        var elapsed = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(FADE_TICK_MS) };
        timer.Tick += (_, _) =>
        {
            var opacity = FadeOpacity(elapsed.Elapsed.TotalMilliseconds);
            Opacity = opacity;
            if (opacity <= 0)
            {
                timer.Stop();
                Close();
            }
        };
        timer.Start();
    }
}

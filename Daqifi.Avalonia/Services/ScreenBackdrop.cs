using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;

namespace Daqifi.Avalonia.Services;

/// <summary>
/// How light the desktop is under a screen area, so the splash can pick the logo that reads on it.
/// </summary>
/// <remarks>
/// The area is shrunk by GDI to <see cref="SAMPLE_WIDTH"/> x <see cref="SAMPLE_HEIGHT"/> pixels and
/// only their mean luminance leaves this class: no screen pixels are kept, logged or sent. Windows
/// asks no permission for this. Layered windows are not in a plain <c>StretchBlt</c> of the screen,
/// so one of those is read as whatever is under it; the mean is only a hint.
/// </remarks>
internal static class ScreenBackdrop
{
    /// <summary>
    /// Below this mean relative luminance the near-black lettering cannot be read: about mid grey
    /// to the eye (L* 50).
    /// </summary>
    internal const double DARK_LUMINANCE = 0.18;

    private const int SAMPLE_WIDTH = 32;
    private const int SAMPLE_HEIGHT = 20;

    /// <summary>Whether a mean luminance is dark enough for the light-lettered logo.</summary>
    internal static bool IsDark(double luminance) => luminance < DARK_LUMINANCE;

    /// <summary>
    /// The mean relative luminance (0 black, 1 white) of the screen under <paramref name="area"/>,
    /// in physical pixels, or null when the screen cannot be read (a locked or secure desktop).
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static double? MeasureLuminance(PixelRect area)
    {
        if (area.Width <= 0 || area.Height <= 0)
        {
            return null;
        }

        var screenDc = NativeMethods.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            return null;
        }

        var memoryDc = IntPtr.Zero;
        var bitmap = IntPtr.Zero;
        var previous = IntPtr.Zero;
        try
        {
            memoryDc = NativeMethods.CreateCompatibleDC(screenDc);
            var header = new NativeMethods.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                biWidth = SAMPLE_WIDTH,
                biHeight = -SAMPLE_HEIGHT, // top-down rows
                biPlanes = 1,
                biBitCount = 32,
            };
            bitmap = NativeMethods.CreateDIBSection(screenDc, ref header, 0, out var bits, IntPtr.Zero, 0);
            if (memoryDc == IntPtr.Zero || bitmap == IntPtr.Zero || bits == IntPtr.Zero)
            {
                return null;
            }

            previous = NativeMethods.SelectObject(memoryDc, bitmap);
            // HALFTONE averages each block of source pixels instead of picking one of them.
            NativeMethods.SetStretchBltMode(memoryDc, NativeMethods.HALFTONE);
            NativeMethods.SetBrushOrgEx(memoryDc, 0, 0, IntPtr.Zero);
            if (!NativeMethods.StretchBlt(memoryDc, 0, 0, SAMPLE_WIDTH, SAMPLE_HEIGHT,
                    screenDc, area.X, area.Y, area.Width, area.Height, NativeMethods.SRCCOPY))
            {
                return null;
            }

            NativeMethods.GdiFlush();
            var pixels = new byte[SAMPLE_WIDTH * SAMPLE_HEIGHT * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            return MeanLuminance(pixels);
        }
        finally
        {
            if (previous != IntPtr.Zero)
            {
                NativeMethods.SelectObject(memoryDc, previous);
            }
            if (bitmap != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(bitmap);
            }
            if (memoryDc != IntPtr.Zero)
            {
                NativeMethods.DeleteDC(memoryDc);
            }
            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>
    /// The mean relative luminance (Rec. 709, on linear sRGB) of 32-bit BGRA pixels. The alpha byte
    /// is ignored: GDI leaves it undefined in a screen copy.
    /// </summary>
    internal static double MeanLuminance(ReadOnlySpan<byte> bgra)
    {
        var count = bgra.Length / 4;
        if (count == 0)
        {
            throw new ArgumentException("At least one BGRA pixel is needed.", nameof(bgra));
        }

        var sum = 0.0;
        for (var i = 0; i < count * 4; i += 4)
        {
            sum += 0.2126 * Linear(bgra[i + 2]) + 0.7152 * Linear(bgra[i + 1]) + 0.0722 * Linear(bgra[i]);
        }
        return sum / count;
    }

    /// <summary>An 8-bit sRGB channel as linear light, 0 to 1.</summary>
    private static double Linear(byte channel)
    {
        var c = channel / 255.0;
        return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }

    [SupportedOSPlatform("windows")]
    private static class NativeMethods
    {
        public const int HALFTONE = 4;
        public const uint SRCCOPY = 0x00CC0020;

        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [DllImport("user32.dll")]
        public static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateDIBSection(
            IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

        [DllImport("gdi32.dll")]
        public static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

        [DllImport("gdi32.dll")]
        public static extern int SetStretchBltMode(IntPtr hdc, int mode);

        [DllImport("gdi32.dll")]
        public static extern bool SetBrushOrgEx(IntPtr hdc, int x, int y, IntPtr lppt);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool StretchBlt(
            IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest,
            IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, uint rop);

        [DllImport("gdi32.dll")]
        public static extern bool GdiFlush();

        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr ho);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteDC(IntPtr hdc);
    }
}

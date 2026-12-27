using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

// What a run leaves behind: results.jsonl, the lines on the console and the pictures.

internal static partial class HeadlessBench
{
    private static bool _failed;
    private static readonly Vector Dpi = new(96, 96);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private static void Step(int tier, string row, string check, bool pass, string evidence, string? artifact, double? seconds = null)
    {
        Emit(tier, row, check, pass ? "pass" : "fail", evidence, artifact, seconds);
        if (!pass) { _failed = true; }
        Console.WriteLine($"[{(pass ? "OK]  " : "FAIL]")} {row}/{check}: {evidence}");
    }

    private static void Emit(int tier, string row, string check, string status, string evidence, string? artifact = null, double? seconds = null)
    {
        var rec = new Dictionary<string, object?>
        {
            ["tier"] = tier, ["row"] = row, ["check"] = check, ["status"] = status, ["evidence"] = evidence,
        };
        if (artifact is not null) { rec["artifact"] = artifact; }
        if (seconds is not null) { rec["seconds"] = Math.Round(seconds.Value, 2); }
        File.AppendAllText(Path.Combine(_out, "results.jsonl"), JsonSerializer.Serialize(rec, Json) + "\n");
    }

    /// <summary>Render the window to an opaque PNG, as AvaloniaCapture.Encode does. Returns the
    /// run-relative path for results.jsonl, or null (and a [WARN]) if rendering failed — a missing
    /// screenshot is worth knowing about but is not itself the test.</summary>
    private static string? Capture(Window w, string name) => CaptureVisual(w, name);

    private static string? CaptureVisual(Visual w, string name)
    {
        try
        {
            Pump();
            var size = new PixelSize((int)Math.Max(1, w.Bounds.Width), (int)Math.Max(1, w.Bounds.Height));
            using var rendered = new RenderTargetBitmap(size, Dpi);
            rendered.Render(w);
            using var opaque = new WriteableBitmap(size, Dpi, PixelFormat.Rgba8888, AlphaFormat.Opaque);
            using (var locked = opaque.Lock())
            {
                rendered.CopyPixels(new PixelRect(size), locked.Address, locked.RowBytes * locked.Size.Height, locked.RowBytes);
            }
            var rel = Path.Combine("shots", name + ".png");
            using var fs = File.Create(Path.Combine(_out, rel));
            opaque.Save(fs);
            return rel;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[WARN] capture {name}: {ex.Message}");
            return null;
        }
    }
}

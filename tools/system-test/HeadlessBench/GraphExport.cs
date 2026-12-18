using System.Reflection;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Logger;
using OxyPlot;
using SkiaSharp;

internal static partial class HeadlessBench
{
    // Use the real PNG renderer, bypassing only the native save dialog. Keep the captured files
    // for inspecting the series key alongside the on-screen graph.
    private static void CheckGraphExport(PlotModel model, string? sessionName, string check)
    {
        var before = (model.Title, model.IsLegendVisible);
        var saver = typeof(DatabaseLogger).Assembly.GetType("Daqifi.Desktop.Logger.GraphImageSaver")!;
        using var png = new MemoryStream();
        saver.GetMethod("Render", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [model, png, sessionName]);
        var path = Path.Combine(_out, "shots", $"t1-export-{check}.png");
        File.WriteAllBytes(path, png.ToArray());
        using var image = SKBitmap.Decode(path);
        var surface = OxyPlotDarkTheme.Surface;
        var dark = image.GetPixel(0, 0) == new SKColor(surface.R, surface.G, surface.B);
        var title = false;
        var key = false;
        for (var y = 16; y < 74; y++)
        {
            for (var x = 24; x < 300; x++)
            {
                var pixel = image.GetPixel(x, y);
                if (pixel.Red < 200 || pixel.Green < 200 || pixel.Blue < 200) { continue; }
                if (y < 43) { title = true; }
                if (y > 50) { key = true; }
            }
        }
        var unchanged = before == (model.Title, model.IsLegendVisible);
        Step(1, "GRAPH-IMAGE", check, dark && title && key && unchanged,
             $"dark margin={dark}, title={title}, channel key={key}, screen title and legend unchanged={unchanged}", path);
    }
}

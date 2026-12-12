using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CoreGraphics;
using Daqifi.Avalonia.Services;
using Foundation;
using UIKit;
using AvaloniaRect = Avalonia.Rect;

namespace Daqifi.Avalonia.iOS;

// NOTE: see Program.cs — `Avalonia.*`-qualified names must not be written inside this namespace;
// the alias above is the safe path.

/// <summary>
/// Opens the iOS share sheet (<see cref="UIActivityViewController"/>) for a file in the app's
/// temporary folder (#1019): AirDrop, Mail, Messages, Files and the other apps the user has.
/// </summary>
/// <remarks>
/// An iPad shows the sheet as a popover, and UIKit stops the app if the popover has no source. It
/// points at the tap that asked for the share. Avalonia's top-level view fills the root view
/// controller's view, and its coordinates are UIKit points, so the tap needs no conversion.
/// Without a tap the popover shows in the centre with no arrow.
/// </remarks>
internal sealed class ActivitySheetFileSharer : IFileSharer
{
    /// <summary><c>tmp/share</c> in the app sandbox. iOS can clear <c>tmp</c> when the app is not running.</summary>
    public string ShareDirectory => Path.Combine(Path.GetTempPath(), "share");

    public Task ShareAsync(string path, string mimeType, AvaloniaRect? anchor)
    {
        var root = UIApplication.SharedApplication.ConnectedScenes
                       .OfType<UIWindowScene>()
                       .SelectMany(scene => scene.Windows)
                       .OrderByDescending(window => window.IsKeyWindow)
                       .Select(window => window.RootViewController)
                       .FirstOrDefault(controller => controller?.View is not null)
                   ?? throw new InvalidOperationException("no window to show the share sheet in");

        // Present from the top of the stack: a controller that already presents one cannot present another.
        var presenter = root;
        while (presenter.PresentedViewController is { } presented) { presenter = presented; }

        var sheet = new UIActivityViewController([NSUrl.CreateFileUrl(path, isDir: false, relativeToUrl: null)], null);
        if (sheet.PopoverPresentationController is { } popover)
        {
            var view = root.View!;
            popover.SourceView = view;
            if (anchor is { } tap)
            {
                popover.SourceRect = new CGRect(tap.X, tap.Y, tap.Width, tap.Height);
            }
            else
            {
                popover.SourceRect = new CGRect(view.Bounds.GetMidX(), view.Bounds.GetMidY(), 0, 0);
                popover.PermittedArrowDirections = 0;
            }
        }

        presenter.PresentViewController(sheet, animated: true, completionHandler: null);
        return Task.CompletedTask;
    }
}

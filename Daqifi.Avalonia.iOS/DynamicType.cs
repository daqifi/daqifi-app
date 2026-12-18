using Daqifi.Avalonia.Services;
using UIKit;

namespace Daqifi.Avalonia.iOS;

// NOTE: see Program.cs — `Avalonia.*`-qualified names must not be written inside
// this namespace; the usings above are the safe path.

/// <summary>
/// Makes the app text follow the iOS text size, Dynamic Type (#1120).
/// </summary>
/// <remarks>
/// The Android head does the same from the system font scale (#865). The views read the sizes
/// through <c>DynamicResource</c>, so a change in Settings resizes the text in place, with no
/// view rebuilt and no typed text lost.
/// </remarks>
internal static class DynamicType
{
    /// <summary>
    /// Applies the current text size and follows its changes. Call once, on the main thread,
    /// after the application exists and before the first frame.
    /// </summary>
    public static void Attach()
    {
        Apply();
        // UIKit posts this on the main thread, which is Avalonia's UI thread on iOS.
        UIApplication.Notifications.ObserveContentSizeCategoryChanged((_, _) => Apply());
    }

    private static void Apply()
    {
        // UIKit's body text size for the app's current text size, instead of a table of
        // categories: UIKit's own type ramp is the reference.
        var body = UIFont.GetPreferredFontForTextStyle(UIFontTextStyle.Body);
        FontScale.ApplyToApplication(FontScale.FromIosBodySize(body?.PointSize ?? FontScale.IosDefaultBodySize));
    }
}

namespace Daqifi.Avalonia.Android.Share;

// Plain C# with no Android types, so that Daqifi.Avalonia.Tests (net10.0) can compile this file
// by link and pin the intent shape; AndroidFileSharer turns it into the real Intent.

/// <summary>
/// What the <c>ACTION_SEND</c> intent for a shared file carries (#1019).
/// </summary>
/// <remarks>
/// The ClipData MIME type is the file's own type, as Android's own
/// <c>Intent.migrateExtraStreamToClipData</c> and AndroidX <c>ShareCompat</c> make it, not the
/// <c>text/uri-list</c> of <c>ClipData.newRawUri</c>: a receiver that reads the ClipData then sees
/// the same type as the intent. The grant flag goes on the intent; <c>Intent.createChooser</c>
/// copies the ClipData and the flag to the chooser, which passes them to the app the user picks.
/// </remarks>
internal sealed record AndroidShareIntentSpec(
    string Action,
    string MimeType,
    string Subject,
    string ClipLabel,
    IReadOnlyList<string> ClipMimeTypes,
    int Flags)
{
    /// <summary><c>Intent.ACTION_SEND</c>.</summary>
    internal const string ActionSend = "android.intent.action.SEND";

    /// <summary><c>Intent.FLAG_GRANT_READ_URI_PERMISSION</c>.</summary>
    internal const int FlagGrantReadUriPermission = 0x00000001;

    /// <summary>The intent for the file at <paramref name="path"/> with the type <paramref name="mimeType"/>.</summary>
    internal static AndroidShareIntentSpec For(string path, string mimeType) => new(
        ActionSend,
        mimeType,
        Path.GetFileNameWithoutExtension(path),
        Path.GetFileName(path),
        [mimeType],
        FlagGrantReadUriPermission);
}

using Android.Content;
using Android.Webkit;
using AndroidX.Core.Content;

namespace Daqifi.Avalonia.Android.Save;

// NOTE: never write `Android.*`-qualified names inside this namespace; see MainApplication.cs.

/// <summary>Corrects the types in Avalonia's request for the Android save page (#1341).</summary>
/// <remarks>
/// It changes Avalonia's own request, and does not send a separate one, so that each save picker in
/// the app gets the correction and Avalonia still returns the picked file as an <c>IStorageFile</c>.
/// </remarks>
internal static class AndroidSaveRequest
{
    /// <summary>
    /// Corrects <paramref name="intent"/> when it is a request for the save page, by itself or in the
    /// chooser that Avalonia puts around it. Does nothing to any other intent.
    /// </summary>
    internal static void CorrectTypes(Intent? intent)
    {
        if (intent is null) { return; }

        var request = intent.Action == Intent.ActionChooser
            ? IntentCompat.GetParcelableExtra(intent, Intent.ExtraIntent, Java.Lang.Class.FromType(typeof(Intent))) as Intent
            : intent;
        if (request is null || MimeTypeMap.Singleton is not { } types) { return; }

        var spec = AndroidSaveRequestSpec.For(request.Action, request.Type,
            request.GetStringExtra(Intent.ExtraTitle), request.GetStringArrayExtra(Intent.ExtraMimeTypes),
            types.GetMimeTypeFromExtension, types.GetExtensionFromMimeType);
        if (spec is null) { return; }

        request.SetType(spec.Type);
        request.PutExtra(Intent.ExtraMimeTypes, spec.AcceptedTypes.ToArray());
        if (!ReferenceEquals(request, intent)) { intent.PutExtra(Intent.ExtraIntent, request); }
    }
}

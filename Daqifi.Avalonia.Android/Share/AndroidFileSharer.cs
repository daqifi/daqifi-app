using Android.App;
using Android.Content;
using AndroidX.Core.Content;
using Avalonia;
using Daqifi.Avalonia.Services;

namespace Daqifi.Avalonia.Android.Share;

// NOTE: never write `Android.*`-qualified names inside this namespace; see MainApplication.cs.

/// <summary>
/// Gives other apps read access to the files in <c>&lt;cache&gt;/share</c> through
/// <c>content://</c> URIs (#1019).
/// </summary>
/// <remarks>
/// A subclass, not <c>androidx.core.content.FileProvider</c> itself, so that it cannot collide with
/// a FileProvider that a library declares. Declared by attribute, not in AndroidManifest.xml, for
/// the reason the manifest gives for the services: the Java name is generated and can change.
/// </remarks>
[ContentProvider(new[] { AndroidFileSharer.Authority },Exported = false, GrantUriPermissions = true)]
[MetaData("android.support.FILE_PROVIDER_PATHS", Resource = "@xml/share_paths")]
public sealed class ShareFileProvider : FileProvider
{
}

/// <summary>
/// Opens the Android share sheet (<c>ACTION_SEND</c> in a chooser) for a file in
/// <see cref="ShareDirectory"/>, with a <see cref="ShareFileProvider"/> URI and a read grant (#1019).
/// </summary>
/// <remarks>
/// Started from the application context with <c>NEW_TASK</c>, as Xamarin.Essentials' Share does, so
/// it needs no activity reference. The grant goes with the URI in the intent's ClipData, which is
/// how Android passes a grant on through the chooser to the app the user picks.
/// </remarks>
internal sealed class AndroidFileSharer(Context context) : IFileSharer
{
    /// <summary>The provider's authority: the package name and a suffix, so it is unique on the phone.</summary>
    internal const string Authority = "com.daqifi.app.fileprovider";

    private readonly Context _context = context.ApplicationContext ?? context;

    /// <summary><c>&lt;cache&gt;/share</c>, the folder <c>Resources/xml/share_paths.xml</c> names.</summary>
    public string ShareDirectory =>
        Path.Combine(_context.CacheDir?.AbsolutePath ?? Path.GetTempPath(), "share");

    public Task ShareAsync(string path, string mimeType, Rect? anchor)
    {
        var uri = FileProvider.GetUriForFile(_context, Authority, new Java.IO.File(path))
                  ?? throw new IOException($"no content URI for {path}");

        var send = new Intent(Intent.ActionSend);
        send.SetType(mimeType);
        send.PutExtra(Intent.ExtraStream, uri);
        send.PutExtra(Intent.ExtraSubject, Path.GetFileNameWithoutExtension(path));
        send.ClipData = ClipData.NewRawUri(Path.GetFileName(path), uri);
        send.AddFlags(ActivityFlags.GrantReadUriPermission);

        var chooser = Intent.CreateChooser(send, (string?)null)
                      ?? throw new InvalidOperationException("Android made no share chooser");
        chooser.AddFlags(ActivityFlags.NewTask);
        _context.StartActivity(chooser);
        return Task.CompletedTask;
    }
}

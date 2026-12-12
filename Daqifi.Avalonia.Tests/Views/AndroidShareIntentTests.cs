using Daqifi.Avalonia.Android.Share;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// The shape of the Android share intent (#1019): the stream URI with a read grant, and a ClipData
/// with the file's own MIME type, as Android's own <c>migrateExtraStreamToClipData</c> makes it.
/// </summary>
public class AndroidShareIntentTests
{
    [Fact]
    public void TheIntentSendsTheFileWithAReadGrantAndItsOwnType()
    {
        var spec = AndroidShareIntentSpec.For("/data/cache/share/0f3a/Session 18.csv", "text/csv");

        Assert.Equal("android.intent.action.SEND", spec.Action);
        Assert.Equal("text/csv", spec.MimeType);
        Assert.Equal("Session 18", spec.Subject);
        Assert.Equal("Session 18.csv", spec.ClipLabel);
        Assert.Equal(["text/csv"], spec.ClipMimeTypes);
        Assert.Equal(0x1, spec.Flags);
    }

    /// <summary>
    /// The spec is only a pin if the sharer builds its intent from it, and does not go back to a
    /// raw-URI ClipData.
    /// </summary>
    [Fact]
    public void TheAndroidSharerBuildsItsIntentFromTheSpec()
    {
        var source = File.ReadAllText(Path.Combine(
            BindingFacts.RepoRoot(), "Daqifi.Avalonia.Android", "Share", "AndroidFileSharer.cs"));
        var code = string.Join('\n', source.Split('\n').Where(line => !line.TrimStart().StartsWith("//")));

        Assert.Contains("AndroidShareIntentSpec.For(path, mimeType)", code);
        Assert.Contains("new ClipDescription(spec.ClipLabel, spec.ClipMimeTypes.ToArray())", code);
        Assert.Contains("send.AddFlags((ActivityFlags)spec.Flags)", code);
        Assert.Contains("send.SetType(spec.MimeType)", code);
        Assert.Contains("Intent.ExtraStream, uri", code);
        Assert.DoesNotContain("NewRawUri", code);
    }
}

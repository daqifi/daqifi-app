using Daqifi.Desktop.UpdateVersion;
using Velopack.Sources;

namespace Daqifi.Avalonia;

/// <summary>
/// Velopack's downloader, which waits half an hour for a check and forever for a download whose
/// connection has died. This one gives up, so the notification can offer "Try again". Velopack tries
/// each address a second time, so the user waits for twice the limit.
/// </summary>
internal sealed class UpdateDownloader : HttpClientFileDownloader
{
    private const double CHECK_LIMIT_MINUTES = 1;
    private static readonly TimeSpan DownloadStallLimit = TimeSpan.FromSeconds(30);

    public override Task<string> DownloadString(string url, IDictionary<string, string>? headers, double timeout) =>
        base.DownloadString(url, headers, Math.Min(timeout, CHECK_LIMIT_MINUTES));

    public override Task<byte[]> DownloadBytes(string url, IDictionary<string, string>? headers, double timeout) =>
        base.DownloadBytes(url, headers, Math.Min(timeout, CHECK_LIMIT_MINUTES));

    protected override Task DownloadToStreamInternal(HttpClient client, string requestUri, Stream destination,
        Action<int>? progress = null, CancellationToken cancelToken = default) =>
        StallLimit.RunAsync(destination, DownloadStallLimit,
            (stream, token) => base.DownloadToStreamInternal(client, requestUri, stream, progress, token), cancelToken);
}

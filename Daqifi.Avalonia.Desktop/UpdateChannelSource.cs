using Daqifi.Desktop.UpdateVersion;
using Velopack;
using Velopack.Logging;
using Velopack.Sources;

namespace Daqifi.Avalonia;

/// <summary>
/// This repository's GitHub Releases, with or without the prereleases (#349). Asks
/// <paramref name="receivesBetas"/> at each check, so the "Receive beta updates" setting applies to
/// the next check without a restart. The rule itself is <see cref="UpdateChannel"/>, in the shared
/// library, where the tests reach it. The platform channel that Velopack passes in is not changed.
/// </summary>
internal sealed class UpdateChannelSource(string repository, Func<bool> receivesBetas) : IUpdateSource
{
    private readonly GithubSource _stable = new(repository, accessToken: null, prerelease: false, new UpdateDownloader());
    private readonly GithubSource _betas = new(repository, accessToken: null, prerelease: true, new UpdateDownloader());

    // The source of the last check. A download goes through it, so the setting changing between
    // the check and the download does not matter.
    private volatile GithubSource? _checked;

    public Task<VelopackAssetFeed> GetReleaseFeed(IVelopackLogger logger, string? appId, string channel,
        Guid? stagingId = null, VelopackAsset? latestLocalRelease = null)
    {
        var source = _checked = receivesBetas() ? _betas : _stable;
        return source.GetReleaseFeed(logger, appId, channel, stagingId, latestLocalRelease);
    }

    public Task DownloadReleaseEntry(IVelopackLogger logger, VelopackAsset releaseEntry, string localFile,
        Action<int> progress, CancellationToken cancelToken = default) =>
        (_checked ?? _stable).DownloadReleaseEntry(logger, releaseEntry, localFile, progress, cancelToken);
}

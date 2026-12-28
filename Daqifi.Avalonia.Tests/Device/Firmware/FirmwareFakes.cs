using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Daqifi.Core.Firmware;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Models;
using CoreStreamingDevice = Daqifi.Core.Device.IStreamingDevice;
using DesktopStreamingDevice = Daqifi.Desktop.Device.IStreamingDevice;

namespace Daqifi.Avalonia.Tests.Device.Firmware;

/// <summary>
/// The suite's one <see cref="IFirmwareDownloadService"/> double. It reaches no network. As created it
/// answers that nothing is published: no release and no package. A test sets the answers it needs, or
/// derives from it when an answer has to wait or to change.
/// </summary>
internal class FakeFirmwareDownloadService : IFirmwareDownloadService
{
    /// <summary>What the release lookup finds; null is "no published release".</summary>
    public FirmwareReleaseInfo? LatestRelease { get; set; }

    /// <summary>What both PIC32 package downloads return; null is "no package".</summary>
    public string? LatestFirmwarePath { get; set; }

    /// <summary>What the WiFi package download returns; null is "no package", the cheapest clean exit from a flash that started.</summary>
    public WifiFirmwareDownloadResult? WifiPackage { get; set; }

    /// <summary>
    /// Runs while the release lookup is pending: after its answer is decided, before it is returned.
    /// Throw from it to make the lookup fail.
    /// </summary>
    public Func<Task>? WhileLookingUp { get; set; }

    /// <summary>Runs in both PIC32 package downloads. Throw from it to make the download fail.</summary>
    public Action? OnFirmwareDownload { get; set; }

    /// <summary>Runs in the WiFi package download, when the coordinator's cancellation source is live.</summary>
    public Action? OnWifiDownload { get; set; }

    /// <summary>For a test in which the app must not look for a release: a lookup throws.</summary>
    public bool RefuseLookups { get; init; }

    /// <summary>For a test in which the app must not download a package: a download throws.</summary>
    public bool RefuseDownloads { get; init; }

    /// <summary>
    /// The release that Core's own <c>CheckForUpdateAsync</c> would compare with. Core looks the
    /// release up again inside that method, so it can differ from what the lookup returned (review of
    /// PR #576). Null means the same release as <see cref="LatestRelease"/>.
    /// </summary>
    public FirmwareReleaseInfo? ReleaseSeenByCheck { get; set; }

    public int LookupCount { get; private set; }

    public int LatestFirmwareDownloadCount { get; private set; }

    /// <summary>The tags downloaded, in order. The auto-update downloads the release it named, by tag (issue #564).</summary>
    public List<string> DownloadedTags { get; } = [];

    public int WifiDownloads { get; private set; }

    /// <summary>A prerelease that is newer than <see cref="LatestRelease"/>. Only a caller that asks for prereleases gets it.</summary>
    public FirmwareReleaseInfo? NewerPreRelease { get; set; }

    /// <summary>Whether a lookup asked for prereleases.</summary>
    public bool AskedForPreReleases { get; private set; }

    /// <summary>The file of <see cref="NewerPreRelease"/>.</summary>
    public string? NewerPreReleasePath { get; set; }

    public bool WifiDownloadWasRequested => WifiDownloads > 0;

    /// <summary>A published release of <paramref name="version"/>, tagged as the firmware repo tags it.</summary>
    public static FirmwareReleaseInfo Release(string version) => new()
    {
        Version = FirmwareVersion.TryParse(version, out var parsed)
            ? parsed
            : throw new ArgumentException($"Not a firmware version: {version}", nameof(version)),
        TagName = $"v{version}",
        IsPreRelease = false
    };

    public virtual async Task<FirmwareReleaseInfo?> GetLatestReleaseAsync(
        bool includePreRelease = false,
        CancellationToken cancellationToken = default)
    {
        ThrowIf(RefuseLookups);
        LookupCount++;
        AskedForPreReleases |= includePreRelease;
        var found = includePreRelease ? NewerPreRelease ?? LatestRelease : LatestRelease;
        if (WhileLookingUp != null)
        {
            await WhileLookingUp();
        }

        return found;
    }

    public virtual Task<string?> DownloadLatestFirmwareAsync(
        string destinationDirectory,
        bool includePreRelease = false,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIf(RefuseDownloads);
        LatestFirmwareDownloadCount++;
        OnFirmwareDownload?.Invoke();
        return Task.FromResult(includePreRelease && NewerPreRelease != null ? NewerPreReleasePath : LatestFirmwarePath);
    }

    public virtual Task<string?> DownloadFirmwareByTagAsync(
        string tagName,
        string destinationDirectory,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIf(RefuseDownloads);
        DownloadedTags.Add(tagName);
        OnFirmwareDownload?.Invoke();
        return Task.FromResult(LatestFirmwarePath);
    }

    public virtual Task<WifiFirmwareDownloadResult?> DownloadWifiFirmwareAsync(
        string destinationDirectory,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIf(RefuseDownloads);
        WifiDownloads++;
        OnWifiDownload?.Invoke();
        return Task.FromResult(WifiPackage);
    }

    public Task<FirmwareUpdateCheckResult> CheckForUpdateAsync(
        string deviceVersionString,
        bool includePreRelease = false,
        CancellationToken cancellationToken = default)
    {
        var latest = ReleaseSeenByCheck ?? LatestRelease ?? throw new NotSupportedException();
        return Task.FromResult(new FirmwareUpdateCheckResult
        {
            UpdateAvailable = !FirmwareVersion.TryParse(deviceVersionString, out var installed)
                              || latest.Version > installed,
            LatestRelease = latest
        });
    }

    /// <summary>The app never asks for the WiFi release on its own.</summary>
    public Task<FirmwareReleaseInfo?> GetLatestWifiReleaseAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public void InvalidateCache() { }

    private static void ThrowIf(bool refused)
    {
        if (refused)
        {
            throw new NotSupportedException("This test does not expect the app to make this call.");
        }
    }
}

/// <summary>
/// The suite's one <see cref="IFirmwareUpdateService"/> double. It writes to no device: as created,
/// each flash succeeds at once.
/// </summary>
internal class FakeFirmwareUpdateService : IFirmwareUpdateService
{
    /// <summary>For a test in which the app must not flash anything: both flashes throw.</summary>
    public bool RefuseFlashes { get; init; }

    /// <summary>For a test in which the app must not flash the WiFi module: that flash throws.</summary>
    public bool RefuseWifiFlash { get; init; }

    /// <summary>
    /// Makes a PIC32 flash with no <see cref="FirmwareUpdateTarget"/> throw. The coordinator always
    /// names a target; the bootloader dialog flashes without one when it has no device path.
    /// </summary>
    public bool RequireTarget { get; init; }

    /// <summary>What the PIC32 flash sends to the progress reporter, before <see cref="OnPic32Flash"/>.</summary>
    public List<FirmwareUpdateProgress> Reports { get; } = [];

    /// <summary>Runs inside the PIC32 flash, while the write is in progress.</summary>
    public Action? OnPic32Flash { get; set; }

    /// <summary>The exception the PIC32 flash ends with, as Core would throw it (issue #672); null for a success.</summary>
    public Exception? Pic32Failure { get; set; }

    /// <summary>The PIC32 flash runs until it is cancelled.</summary>
    public bool ParkUntilCancelled { get; set; }

    /// <summary>Completes when a PIC32 flash starts.</summary>
    public TaskCompletionSource Started { get; private set; } = NewSignal();

    /// <summary>The PIC32 image of each flash that started, in order.</summary>
    public List<string> FlashedPaths { get; } = [];

    public int Pic32FlashCount => FlashedPaths.Count;

    public int WifiFlashes { get; private set; }

    public FirmwareUpdateState CurrentState { get; set; } = FirmwareUpdateState.Idle;

    public event EventHandler<FirmwareUpdateStateChangedEventArgs>? StateChanged;

    /// <summary>
    /// Makes the PIC32 flash end as Core ends a canceled one: it reports what the flash holds in the
    /// last state event, and only then throws, with nothing about the flash in the exception.
    /// </summary>
    /// <param name="condition">What the flash holds.</param>
    /// <param name="cancel">The user's Cancel.</param>
    public void CancelPic32FlashWith(Pic32FlashCondition condition, Action cancel)
    {
        OnPic32Flash = () =>
        {
            cancel();
            StateChanged?.Invoke(this, new FirmwareUpdateStateChangedEventArgs(
                FirmwareUpdateState.PreparingDevice,
                condition == Pic32FlashCondition.CleanBootloader ? FirmwareUpdateState.Recovered : FirmwareUpdateState.Failed,
                "PIC32 firmware update canceled.") { FlashCondition = condition });
        };
        Pic32Failure = new OperationCanceledException();
    }

    /// <summary>Arms <see cref="Started"/> again, for a test that starts a second flash.</summary>
    public void ResetStarted() => Started = NewSignal();

    public Task UpdateFirmwareAsync(
        CoreStreamingDevice device,
        string hexFilePath,
        FirmwareUpdateTarget? target = null,
        IProgress<FirmwareUpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (RefuseFlashes || (RequireTarget && target is null))
        {
            throw new NotSupportedException("This test does not expect the app to make this PIC32 flash.");
        }

        FlashedPaths.Add(hexFilePath);
        Started.TrySetResult();
        foreach (var report in Reports)
        {
            progress?.Report(report);
        }

        OnPic32Flash?.Invoke();
        if (Pic32Failure is not null)
        {
            return Task.FromException(Pic32Failure);
        }

        return ParkUntilCancelled ? Task.Delay(Timeout.Infinite, cancellationToken) : Task.CompletedTask;
    }

    public Task UpdateWifiModuleAsync(
        CoreStreamingDevice device,
        string firmwarePath,
        WifiUpdateOptions? options = null,
        IProgress<FirmwareUpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (RefuseFlashes || RefuseWifiFlash)
        {
            throw new NotSupportedException("This test does not expect the app to flash the WiFi module.");
        }

        WifiFlashes++;
        return Task.CompletedTask;
    }

    public Task<WifiFirmwareStatus> CheckWifiFirmwareStatusAsync(
        CoreStreamingDevice device,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>
/// The suite's one <see cref="IFirmwareUpdateHost"/> double. It confirms each update at once and
/// records what the coordinator does to it. A test derives from it when the prompt or the WiFi probe
/// has to wait.
/// </summary>
internal class FakeFirmwareUpdateHost : IFirmwareUpdateHost
{
    // Progress<T> reports on the thread pool, and tests read while a run writes.
    private readonly ConcurrentQueue<(string Text, bool WasUploading)> _writes = new();

    public DesktopStreamingDevice? SelectedDevice { get; set; }

    public IReadOnlyList<DesktopStreamingDevice> ConnectedDevices { get; private set; } = [];

    public string FirmwareFilePath { get; set; } = string.Empty;

    public bool SelectedDeviceSupportsFirmwareUpdate { get; set; }

    public virtual bool IsFirmwareUploading { get; set; }

    public bool IsUploadComplete { get; set; }

    public bool HasErrorOccured { get; set; }

    public int UploadFirmwareProgress { get; set; }

    public int UploadWiFiProgress { get; set; }

    /// <summary>Set-only on the interface; reads back the last write.</summary>
    public string FirmwareUpdateStatusText
    {
        get => _writes.LastOrDefault().Text ?? string.Empty;
        set
        {
            _writes.Enqueue((value, IsFirmwareUploading));
            OnStatusWrite?.Invoke();
        }
    }

    /// <summary>
    /// Each status write, with whether the run was open at the time: the views show the status line
    /// only then (issue #241).
    /// </summary>
    public IReadOnlyList<(string Text, bool WasUploading)> Writes => [.. _writes];

    public IReadOnlyList<string> StatusWrites => [.. _writes.Select(write => write.Text)];

    /// <summary>Runs in the status setter. Throw from it to stand in for a binding handler that faults.</summary>
    public Action? OnStatusWrite { get; set; }

    public ObservableCollection<Notifications> Notifications { get; } = [];

    public DesktopStreamingDevice? DeviceBeingUpdated { get; set; }

    /// <summary>The answer to the confirmation in front of a write (issue #564).</summary>
    public bool Answer { get; set; } = true;

    public int PromptCount { get; private set; }

    public string LastTitle { get; private set; } = string.Empty;

    public string LastMessage { get; private set; } = string.Empty;

    public List<string> ErrorMessages { get; } = [];

    public List<string> SuccessMessages { get; } = [];

    public int QuiesceCount { get; private set; }

    /// <summary>The devices whose FIRMWARE section a notification button asked for (issue #569).</summary>
    public List<DesktopStreamingDevice> FirmwareSectionRequests { get; } = [];

    /// <summary>The devices whose NETWORK section a notification button asked for (issue #644).</summary>
    public List<DesktopStreamingDevice> NetworkSectionRequests { get; } = [];

    /// <summary>Each comparison result recorded for the drawer (issue #569), in order.</summary>
    public List<(DesktopStreamingDevice Device, string Installed, string Latest, bool IsOutdated)> Comparisons { get; } = [];

    /// <summary>How many times a check announced its release to the drawer (issue #569).</summary>
    public int Announcements { get; private set; }

    /// <summary>Replaces the list, so a check that is still running keeps the one it read.</summary>
    public void SetConnectedDevices(params DesktopStreamingDevice[] devices) => ConnectedDevices = [.. devices];

    public bool RefusedDuringSdCardTransfer() => false;

    public void ShowFirmwareError(string message) => ErrorMessages.Add(message);

    public virtual void ShowFirmwareUpdateSucceeded(string message) => SuccessMessages.Add(message);

    public virtual Task<bool> ConfirmFirmwareUpdateAsync(string title, string message, CancellationToken cancellationToken)
    {
        PromptCount++;
        LastTitle = title;
        LastMessage = message;
        return Task.FromResult(Answer);
    }

    public virtual Task QuiesceWifiFirmwareProbeAsync(CancellationToken cancellationToken = default)
    {
        QuiesceCount++;
        return Task.CompletedTask;
    }

    public void ShowFirmwareSection(DesktopStreamingDevice device) => FirmwareSectionRequests.Add(device);

    public void ShowNetworkSection(DesktopStreamingDevice device) => NetworkSectionRequests.Add(device);

    public virtual void RecordFirmwareComparison(
        DesktopStreamingDevice device, string installedVersion, string latestVersion, bool isOutdated) =>
        Comparisons.Add((device, installedVersion, latestVersion, isOutdated));

    public virtual void SetLatestFirmwareRelease(string version, string tag) => Announcements++;
}

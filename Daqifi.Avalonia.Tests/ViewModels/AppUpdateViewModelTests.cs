using CommunityToolkit.Mvvm.Input;
using Daqifi.Avalonia.Tests.UpdateVersion;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.UpdateVersion;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// The UPDATES section of the settings drawer (#346), driven through each state against a fake
/// <see cref="IAppUpdateService"/>, with the real <see cref="AppUpdateNotifier"/> behind it. No test
/// touches the network or waits on the clock: every wait goes through <see cref="Waits"/>, which a
/// test ends by hand.
/// </summary>
public class AppUpdateViewModelTests
{
    private static readonly DateTime CheckTime = new(2026, 11, 20, 14, 2, 0);

    private sealed class FakeUpdateService : IAppUpdateService
    {
        public AppUpdateSupport Support { get; set; } = AppUpdateSupport.Supported;
        public bool ApplyNeedsElevation { get; set; }

        /// <summary>The update a check finds, or <c>null</c> when this copy is current.</summary>
        public AppUpdateOffer? Offer { get; set; }

        public Exception? CheckFailure { get; set; }

        /// <summary>When set, a check does not end until the test completes it.</summary>
        public TaskCompletionSource? CheckGate { get; set; }

        /// <summary>Runs inside the download; the test reports progress or holds it there.</summary>
        public Func<IProgress<int>?, CancellationToken, Task>? DownloadBody { get; set; }

        public int Checks { get; private set; }
        public int Downloads { get; private set; }
        public int Applies { get; private set; }

        /// <summary>
        /// When set, the update a check finds, read when the check starts, as the Velopack source
        /// reads "Receive beta updates" when it fetches the feed (#349). Wins over <see cref="Offer"/>.
        /// </summary>
        public Func<AppUpdateOffer?>? OfferAtStart { get; set; }

        public async Task<AppUpdateOffer?> CheckAsync(CancellationToken cancellationToken = default)
        {
            Checks++;
            var offer = OfferAtStart is { } atStart ? atStart() : null;
            if (CheckGate is { } gate) { await gate.Task; }
            if (CheckFailure is not null) { throw CheckFailure; }
            offer = OfferAtStart is null ? Offer : offer;
            PendingVersion = offer?.Version;
            return offer;
        }

        public async Task DownloadAsync(AppUpdateOffer offer, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
        {
            Downloads++;
            if (DownloadBody is not null) { await DownloadBody(progress, cancellationToken); }
        }

        /// <summary>The version the last check that worked found, as the Velopack service keeps it.</summary>
        public string? PendingVersion { get; private set; }

        /// <summary>The version the last restart installed, or <c>null</c>.</summary>
        public string? AppliedVersion { get; private set; }

        /// <summary>
        /// Like the Velopack service, installs only the version the last check found: a newer check
        /// in between makes the restart throw.
        /// </summary>
        public void ApplyAndRestart(AppUpdateOffer offer, Action beforeExit)
        {
            Applies++;
            if (offer.Version != PendingVersion)
            {
                throw new InvalidOperationException($"No checked update matches version {offer.Version}.");
            }

            AppliedVersion = offer.Version;
        }

        /// <summary>True while another copy runs from this installation.</summary>
        public bool InUseElsewhere { get; set; }

        public bool IsInstallInUseElsewhere() => InUseElsewhere;
    }

    /// <summary>
    /// Every wait the view model and the notifier ask for. A wait ends only when the test calls
    /// <see cref="Release"/>, or when it is cancelled.
    /// </summary>
    private sealed class Waits
    {
        private readonly Lock _gate = new();
        private readonly List<(TimeSpan Interval, TaskCompletionSource Done)> _pending = [];
        private readonly List<(TimeSpan Interval, TaskCompletionSource Seen)> _watchers = [];
        private readonly List<TimeSpan> _requested = [];

        public IReadOnlyList<TimeSpan> Requested { get { lock (_gate) { return [.. _requested]; } } }

        public Task Delay(TimeSpan interval, CancellationToken token)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            token.Register(() => done.TrySetCanceled(token));
            List<TaskCompletionSource> seen;
            lock (_gate)
            {
                _requested.Add(interval);
                _pending.Add((interval, done));
                seen = _watchers.Where(w => w.Interval == interval).Select(w => w.Seen).ToList();
                _watchers.RemoveAll(w => w.Interval == interval);
            }

            seen.ForEach(s => s.TrySetResult());
            return done.Task;
        }

        /// <summary>Completes when a wait of this length is under way. Fails after 30 s, which only a hang reaches.</summary>
        public Task Pending(TimeSpan interval)
        {
            lock (_gate)
            {
                if (_pending.Any(p => p.Interval == interval)) { return Task.CompletedTask; }
                var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _watchers.Add((interval, seen));
                return seen.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
        }

        /// <summary>Ends the oldest wait of this length.</summary>
        public void Release(TimeSpan interval)
        {
            TaskCompletionSource done;
            lock (_gate)
            {
                var index = _pending.FindIndex(p => p.Interval == interval);
                Assert.True(index >= 0, $"no wait of {interval} is under way");
                done = _pending[index].Done;
                _pending.RemoveAt(index);
            }

            done.TrySetResult();
        }
    }

    private sealed class Harness : IDisposable
    {
        public FakeUpdateService Service { get; } = new();
        public Waits Waits { get; } = new();
        public UpdateBlocker Blocker { get; set; }
        public List<Notifications?> Bell { get; } = [];
        public RecordingAppLogger Logger { get; } = new();
        public List<string> Confirms { get; } = [];
        public int SectionOpened { get; private set; }

        /// <summary>When set, the administrator question stays open until the test answers it.</summary>
        public TaskCompletionSource<bool>? ConfirmGate { get; set; }

        /// <summary>
        /// The releases API in place of the network (#347), as one page with no next page. Null, and
        /// <see cref="FetchPage"/> null: the section fetches no notes.
        /// </summary>
        public Func<CancellationToken, Task<string>>? FetchNotes { get; set; }

        /// <summary>The releases API page by page, for a test that needs more than one page. Wins over <see cref="FetchNotes"/>.</summary>
        public Func<Uri, CancellationToken, Task<ReleasesPage>>? FetchPage { get; set; }

        /// <summary>How many pages the section asked for.</summary>
        public int NotesFetches { get; private set; }

        private Func<Uri, CancellationToken, Task<ReleasesPage>>? CountedFetch()
        {
            var fetch = FetchPage
                        ?? (FetchNotes is { } single
                            ? async (Uri _, CancellationToken token) => new ReleasesPage(await single(token), null)
                            : null);
            return fetch is null ? null : (uri, token) => { NotesFetches++; return fetch(uri, token); };
        }

        /// <summary>The version of this copy, the start of the release-notes range.</summary>
        public string InstalledVersion { get; set; } = "3.3.0";

        /// <summary>A throwaway settings file in place of the real one (#349).</summary>
        public string SettingsDirectory { get; } =
            Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "update-channel-" + Guid.NewGuid().ToString("N"));

        private DaqifiSettings? _settings;

        /// <summary>Where the section saves "Receive beta updates". Made on first use, as the section does.</summary>
        public DaqifiSettings Settings => _settings ??= new DaqifiSettings(Path.Combine(SettingsDirectory, "DAQifiConfiguration.xml"));

        /// <summary>
        /// When true, what the section posts to the UI thread waits in a queue until <see cref="Drain"/>,
        /// as the desktop's dispatcher queues it. Otherwise it runs at once.
        /// </summary>
        public bool QueuePosts { get; init; }

        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _posted = new();

        /// <summary>Runs what was posted, in order, including what that posts in turn.</summary>
        public void Drain()
        {
            while (_posted.TryDequeue(out var action)) { action(); }
        }

        private AppUpdateViewModel? _viewModel;

        public AppUpdateViewModel ViewModel => _viewModel ??= new(
            Service,
            () => Blocker,
            (message, _) => { Confirms.Add(message); return ConfirmGate?.Task ?? Task.FromResult(true); },
            notice => Bell.Add(notice),
            () => SectionOpened++,
            Logger,
            now: () => CheckTime,
            delay: Waits.Delay,
            fetchReleasePage: CountedFetch(),
            installedVersion: InstalledVersion,
            settings: () => Settings,
            post: QueuePosts ? _posted.Enqueue : null);

        public Task CheckNowAsync() => ViewModel.CheckNowCommand.ExecuteAsync(null);

        /// <summary>Clicks the button the section shows for the update, without waiting for what it starts.</summary>
        public Task ClickAction() => ((IAsyncRelayCommand)ViewModel.ActionCommand!).ExecuteAsync(null);

        public void Dispose()
        {
            _viewModel?.Dispose();
            try { Directory.Delete(SettingsDirectory, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    [Theory]
    [InlineData("3.3.0", null, "3.3.0")]
    [InlineData("3.3.0", "9f1c2ab", "3.3.0 (9f1c2ab)")]
    [InlineData("3.4.0-beta.1", null, "3.4.0-beta.1")]
    [InlineData(null, null, "dev")]
    public void Version_IsTheSemanticVersion_WithTheCommitWhenGiven(string? semantic, string? commit, string expected) =>
        Assert.Equal(expected, AppUpdateViewModel.FormatVersion(semantic, commit));

    /// <summary>Android and iOS update through their stores: the section has the version and no update state.</summary>
    [Fact]
    public async Task PlatformThatDoesNotUpdateItself_ShowsNoUpdateState_AndNeverChecks()
    {
        using var h = new Harness();
        h.Service.Support = AppUpdateSupport.PlatformUnsupported;

        await h.ViewModel.RunAsync();
        await h.CheckNowAsync();

        Assert.False(h.ViewModel.HasStatus);
        Assert.False(h.ViewModel.CanCheckNow);
        Assert.Equal(0, h.Service.Checks);
        Assert.Empty(h.Waits.Requested);
    }

    [Theory]
    [InlineData(AppUpdateSupport.NotInstalled, "not installed with the DAQiFi installer")]
    [InlineData(AppUpdateSupport.OwnedExternally, "from the store it came from")]
    [InlineData(AppUpdateSupport.DisabledByPolicy, "An administrator turned off updates")]
    public async Task CopyThatCannotUpdate_SaysWhy_AndNeverChecks(AppUpdateSupport support, string reason)
    {
        using var h = new Harness();
        h.Service.Support = support;

        await h.ViewModel.RunAsync();
        await h.CheckNowAsync();

        Assert.True(h.ViewModel.HasStatus);
        Assert.Contains(reason, h.ViewModel.Status);
        Assert.False(h.ViewModel.CanCheckNow);
        Assert.Equal(0, h.Service.Checks);
        Assert.Empty(h.Waits.Requested);
    }

    /// <summary>
    /// Until the user chooses, "Receive beta updates" keeps what #503 shipped: on for a beta copy,
    /// off for a stable one (#349). Reading it saves nothing.
    /// </summary>
    [Theory]
    [InlineData("3.4.0-beta.2", true, "Beta")]
    [InlineData("3.4.0", false, "Stable")]
    public void BetaUpdates_BeforeTheUserChooses_FollowTheInstalledVersion(string installed, bool expected, string channel)
    {
        using var h = new Harness { InstalledVersion = installed };

        Assert.True(h.ViewModel.HasChannel);
        Assert.Equal(expected, h.ViewModel.ReceiveBetaUpdates);
        Assert.Equal(channel, h.ViewModel.Channel);
        Assert.Null(h.Settings.ReceiveBetaUpdates);
    }

    /// <summary>
    /// The channel and its setting show only on a copy that updates itself: elsewhere the setting
    /// would change nothing.
    /// </summary>
    [Theory]
    [InlineData(AppUpdateSupport.PlatformUnsupported)]
    [InlineData(AppUpdateSupport.NotInstalled)]
    [InlineData(AppUpdateSupport.OwnedExternally)]
    [InlineData(AppUpdateSupport.DisabledByPolicy)]
    public void Channel_IsHidden_OnACopyThatCannotUpdate(AppUpdateSupport support)
    {
        using var h = new Harness();
        h.Service.Support = support;

        Assert.False(h.ViewModel.HasChannel);
    }

    /// <summary>
    /// The opt-out rule (#349): a beta copy that turns betas off is not downgraded. The updater does
    /// not install an older version, so the copy stays on its beta until a stable release is newer,
    /// and the section says so.
    /// </summary>
    [Fact]
    public void BetaUpdatesOff_OnABeta_IsSaved_AndSaysTheBetaStaysUntilStableIsNewer()
    {
        using var h = new Harness { InstalledVersion = "3.4.0-beta.2" };
        Assert.True(h.ViewModel.ReceiveBetaUpdates);
        Assert.Equal("Offers beta and stable releases, whichever is newer.", h.ViewModel.ChannelHelp);
        var changed = new List<string?>();
        h.ViewModel.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        h.ViewModel.ReceiveBetaUpdates = false;

        Assert.False(h.ViewModel.ReceiveBetaUpdates);
        Assert.Equal("Stable", h.ViewModel.Channel);
        Assert.Equal(
            "Offers stable releases only. DAQiFi does not install an older version, so this beta (3.4.0-beta.2) " +
            "stays installed until a stable release is newer.",
            h.ViewModel.ChannelHelp);
        Assert.Contains(nameof(AppUpdateViewModel.Channel), changed);
        Assert.Contains(nameof(AppUpdateViewModel.ChannelHelp), changed);
        Assert.False(h.Settings.ReceiveBetaUpdates);
        Assert.False(new DaqifiSettings(Path.Combine(h.SettingsDirectory, "DAQifiConfiguration.xml")).ReceiveBetaUpdates);
    }

    /// <summary>A stable copy that turns betas off, or never had them, gets no beta note.</summary>
    [Fact]
    public void BetaUpdatesOff_OnAStableCopy_SaysStableOnly()
    {
        using var h = new Harness { InstalledVersion = "3.4.0" };

        Assert.Equal("Offers stable releases only.", h.ViewModel.ChannelHelp);
    }

    /// <summary>
    /// A stable copy that turns betas on keeps them after it updates: the choice is saved, so the
    /// installed version no longer decides.
    /// </summary>
    [Fact]
    public void BetaUpdatesOn_OnAStableCopy_IsSaved()
    {
        using var h = new Harness { InstalledVersion = "3.4.0" };

        h.ViewModel.ReceiveBetaUpdates = true;

        Assert.True(h.Settings.ReceiveBetaUpdates);
        Assert.Equal("Beta", h.ViewModel.Channel);
        Assert.Equal("Offers beta and stable releases, whichever is newer.", h.ViewModel.ChannelHelp);
    }

    /// <summary>
    /// Changing the setting checks at once with the new choice, so a beta offer that the user no
    /// longer wants goes, and a beta that the user now wants shows, without a wait of hours.
    /// </summary>
    [Fact]
    public async Task ChangingBetaUpdates_ChecksAtOnce()
    {
        using var h = new Harness { InstalledVersion = "3.4.0" };
        // Continuations run inline, so the check has ended when SetResult returns.
        h.Service.CheckGate = new TaskCompletionSource();

        h.ViewModel.ReceiveBetaUpdates = true;

        Assert.True(h.ViewModel.IsChecking);
        Assert.Equal(1, h.Service.Checks);

        // A second change while that check runs does not start another one at once. The running
        // check asks again with the new choice when it ends.
        h.ViewModel.ReceiveBetaUpdates = false;
        Assert.Equal(1, h.Service.Checks);

        h.Service.CheckGate.SetResult();
        Assert.False(h.ViewModel.IsChecking);
        Assert.Equal(2, h.Service.Checks);
        await h.CheckNowAsync();
        Assert.Equal(3, h.Service.Checks);
    }

    /// <summary>
    /// A check that started with betas on, and ends after the user turned betas off, found a beta
    /// that the user no longer wants. The section checks again with the new choice before the check
    /// ends, with no click on "Check now", so the beta is never offered for download (#349 review).
    /// </summary>
    [Fact]
    public async Task BetasTurnedOffDuringABetaCheck_TheBetaIsNotOffered_AndTheNewChoiceIsChecked()
    {
        using var h = new Harness { InstalledVersion = "3.4.0" };
        var beta = new AppUpdateOffer("3.5.0-beta.1", null);
        h.Service.OfferAtStart = () => h.Settings.ReceiveBetaUpdates == true ? beta : null;
        h.Service.CheckGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppUpdateViewModel.IsChecking) && !h.ViewModel.IsChecking) { ended.TrySetResult(); }
        };

        h.ViewModel.ReceiveBetaUpdates = true;
        h.ViewModel.ReceiveBetaUpdates = false;
        h.Service.CheckGate.SetResult();
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(2, h.Service.Checks);
        Assert.Equal("Stable", h.ViewModel.Channel);
        Assert.Null(h.ViewModel.Notice);
        Assert.False(h.ViewModel.HasAction);
        Assert.Equal($"Up to date. Checked at {CheckTime:t}.", h.ViewModel.Status);
    }

    /// <summary>
    /// A beta on offer, then betas off, and the check on the stable feed fails (#349 review). The
    /// beta and its button go at once: the old button downloads nothing, the failure shows, and
    /// "Check now" can try again.
    /// </summary>
    [Fact]
    public async Task BetasOff_WithABetaOnOffer_AndTheStableCheckFails_TheBetaCannotBeDownloaded()
    {
        using var h = new Harness { InstalledVersion = "3.4.0" };
        h.Service.Offer = new AppUpdateOffer("3.5.0-beta.1", null);
        h.ViewModel.ReceiveBetaUpdates = true;
        Assert.Equal("DAQiFi 3.5.0-beta.1 is available.", h.ViewModel.Status);
        var oldDownload = h.ViewModel.ActionCommand!;

        h.Service.CheckFailure = new HttpRequestException("503");
        h.ViewModel.ReceiveBetaUpdates = false;

        Assert.Equal(2, h.Service.Checks);
        Assert.Null(h.ViewModel.Notice);
        Assert.Null(h.ViewModel.ActionCommand);
        Assert.False(h.ViewModel.HasAction);
        Assert.Equal("Couldn't check for updates.", h.ViewModel.Status);
        Assert.True(h.ViewModel.CanCheckNow);
        Assert.Null(h.Bell[^1]);

        await ((IAsyncRelayCommand)oldDownload).ExecuteAsync(null);
        Assert.Equal(0, h.Service.Downloads);

        h.Service.CheckFailure = null;
        h.Service.Offer = null;
        await h.CheckNowAsync();
        Assert.Equal($"Up to date. Checked at {CheckTime:t}.", h.ViewModel.Status);
    }

    /// <summary>A beta already downloaded goes too when betas are turned off: its restart button cannot install it.</summary>
    [Fact]
    public async Task BetasOff_WithABetaReady_AndTheStableCheckFails_TheBetaCannotBeInstalled()
    {
        using var h = new Harness { InstalledVersion = "3.4.0" };
        h.Service.Offer = new AppUpdateOffer("3.5.0-beta.1", null);
        h.ViewModel.ReceiveBetaUpdates = true;
        await h.ClickAction();
        Assert.Equal("DAQiFi 3.5.0-beta.1 is ready.", h.ViewModel.Status);
        var oldRestart = h.ViewModel.ActionCommand!;

        h.Service.CheckFailure = new HttpRequestException("503");
        h.ViewModel.ReceiveBetaUpdates = false;

        Assert.Null(h.ViewModel.Notice);
        await ((IAsyncRelayCommand)oldRestart).ExecuteAsync(null);
        Assert.Equal(0, h.Service.Applies);
    }

    /// <summary>
    /// A beta download under way when betas are turned off finishes, but the beta is not offered to
    /// install: it goes when the download ends, and the stable feed is asked instead (#349 review).
    /// </summary>
    [Fact]
    public async Task BetasOffDuringABetaDownload_TheFinishedBetaIsNotOfferedToInstall()
    {
        using var h = new Harness { InstalledVersion = "3.4.0" };
        h.Service.Offer = new AppUpdateOffer("3.5.0-beta.1", null);
        h.ViewModel.ReceiveBetaUpdates = true;
        var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Service.DownloadBody = (_, _) => downloading.Task;
        var download = h.ClickAction();
        Assert.Equal("Cancel", h.ViewModel.ActionText);

        h.ViewModel.ReceiveBetaUpdates = false;
        Assert.Equal(1, h.Service.Checks);
        h.Service.Offer = null;
        downloading.SetResult();
        await download;

        Assert.Equal(1, h.Service.Downloads);
        Assert.Null(h.ViewModel.Notice);
        Assert.False(h.ViewModel.HasAction);
        Assert.Equal(2, h.Service.Checks);
        Assert.Equal($"Up to date. Checked at {CheckTime:t}.", h.ViewModel.Status);
        Assert.Equal(0, h.Service.Applies);
    }

    /// <summary>
    /// The same with the desktop's queued UI callbacks, and a newer stable version on the feed: the
    /// stable check runs after the beta is taken down, and the section offers the stable version
    /// (#349 review).
    /// </summary>
    [Fact]
    public async Task BetasOffDuringABetaDownload_WithQueuedUiCallbacks_OffersTheNewerStableVersion()
    {
        using var h = new Harness { InstalledVersion = "3.4.0", QueuePosts = true };
        h.Service.Offer = new AppUpdateOffer("3.5.0-beta.1", null);
        h.ViewModel.ReceiveBetaUpdates = true;
        h.Drain();
        Assert.Equal("DAQiFi 3.5.0-beta.1 is available.", h.ViewModel.Status);
        var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Service.DownloadBody = (_, _) => downloading.Task;
        var download = h.ClickAction();
        h.Drain();
        Assert.Equal("Cancel", h.ViewModel.ActionText);

        h.ViewModel.ReceiveBetaUpdates = false;
        h.Drain();
        h.Service.Offer = new AppUpdateOffer("3.4.1", null);
        downloading.SetResult();
        await download;
        h.Drain();

        Assert.Equal(2, h.Service.Checks);
        Assert.Equal("DAQiFi 3.4.1 is available.", h.ViewModel.Status);
        Assert.Equal("Download update", h.ViewModel.ActionText);
        Assert.Equal(0, h.Service.Applies);
    }

    /// <summary>The notes of a withdrawn beta go with it, also when the stable check fails (#349 review).</summary>
    [Fact]
    public void BetasOff_WithABetaOnOffer_AndTheStableCheckFails_ItsNotesGo()
    {
        using var h = new Harness { InstalledVersion = "3.4.0" };
        h.Service.Offer = new AppUpdateOffer("3.5.0-beta.1", null);
        h.FetchNotes = _ => Task.FromResult(GitHubReleaseNotesTests.Answer(("v3.5.0-beta.1", true, "Beta notes.")));
        h.ViewModel.ReceiveBetaUpdates = true;
        Assert.True(h.ViewModel.HasReleaseNotes);

        h.Service.CheckFailure = new HttpRequestException("503");
        h.ViewModel.ReceiveBetaUpdates = false;

        Assert.False(h.ViewModel.HasReleaseNotes);
        Assert.Empty(h.ViewModel.ReleaseNotes);
    }

    /// <summary>A stable version on offer stays when betas are turned off: the stable feed has it too.</summary>
    [Fact]
    public void BetasOff_WithAStableVersionOnOffer_AndTheStableCheckFails_KeepsTheOffer()
    {
        using var h = new Harness { InstalledVersion = "3.4.0" };
        h.Service.Offer = new AppUpdateOffer("3.5.0", null);
        h.ViewModel.ReceiveBetaUpdates = true;

        h.Service.CheckFailure = new HttpRequestException("503");
        h.ViewModel.ReceiveBetaUpdates = false;

        Assert.True(h.ViewModel.HasAction);
        Assert.Equal("Couldn't check for updates. DAQiFi 3.5.0 is available.", h.ViewModel.Status);
    }

    /// <summary>Setting the value the section shows already saves nothing and checks nothing.</summary>
    [Fact]
    public void SettingTheSameBetaUpdatesValue_DoesNothing()
    {
        using var h = new Harness { InstalledVersion = "3.4.0" };

        h.ViewModel.ReceiveBetaUpdates = false;

        Assert.Null(h.Settings.ReceiveBetaUpdates);
        Assert.Equal(0, h.Service.Checks);
    }

    [Fact]
    public void BeforeTheFirstCheck_SaysSo_AndOffersCheckNow()
    {
        using var h = new Harness();

        Assert.True(h.ViewModel.HasStatus);
        Assert.Equal("Not checked yet.", h.ViewModel.Status);
        Assert.True(h.ViewModel.CanCheckNow);
        Assert.True(h.ViewModel.CheckNowCommand.CanExecute(null));
        Assert.False(h.ViewModel.HasAction);
    }

    /// <summary>The first check waits, so that it does not run at the same time as device discovery.</summary>
    [Fact]
    public async Task FirstCheck_WaitsForTheStartupDelay()
    {
        using var h = new Harness();

        var run = h.ViewModel.RunAsync();

        Assert.Equal([AppUpdateViewModel.StartupDelay], h.Waits.Requested);
        Assert.Equal(0, h.Service.Checks);

        h.Waits.Release(AppUpdateViewModel.StartupDelay);
        await h.Waits.Pending(AppUpdateViewModel.CheckInterval);

        Assert.Equal(1, h.Service.Checks);
        Assert.False(run.IsCompleted);
    }

    [Fact]
    public async Task WhileChecking_SaysSo_AndCheckNowCannotRunASecondCheck()
    {
        using var h = new Harness();
        h.Service.CheckGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var check = h.CheckNowAsync();

        Assert.True(h.ViewModel.IsChecking);
        Assert.Equal("Checking for updates...", h.ViewModel.Status);
        Assert.False(h.ViewModel.CheckNowCommand.CanExecute(null));

        h.Service.CheckGate.SetResult();
        await check;

        Assert.False(h.ViewModel.IsChecking);
        Assert.True(h.ViewModel.CheckNowCommand.CanExecute(null));
        Assert.Equal(1, h.Service.Checks);
    }

    [Fact]
    public async Task CurrentCopy_SaysUpToDate_WithTheTimeOfTheCheck()
    {
        using var h = new Harness();

        await h.CheckNowAsync();

        Assert.Equal($"Up to date. Checked at {CheckTime:t}.", h.ViewModel.Status);
        Assert.True(h.ViewModel.CanCheckNow);
        Assert.Empty(h.Bell);
    }

    /// <summary>No network is normal for a bench PC: one quiet line and a warning in the log, never an error or a notification.</summary>
    [Fact]
    public async Task FailedCheck_IsAQuietLine_UntilACheckWorks()
    {
        using var h = new Harness();
        h.Service.CheckFailure = new HttpRequestException("offline");

        await h.CheckNowAsync();

        Assert.Equal("Couldn't check for updates.", h.ViewModel.Status);
        Assert.True(h.ViewModel.CanCheckNow);
        Assert.Single(h.Logger.Warnings);
        Assert.Empty(h.Logger.Errors);
        Assert.Empty(h.Bell);

        h.Service.CheckFailure = null;
        await h.CheckNowAsync();

        Assert.Equal($"Up to date. Checked at {CheckTime:t}.", h.ViewModel.Status);
    }

    /// <summary>
    /// One source of truth: the drawer shows the notifier's notification, and the bell shows its
    /// text. Nothing is downloaded until the button is clicked (#341). "Check now" stays beside the
    /// offer, so a newer version can still be found (#346 review).
    /// </summary>
    [Fact]
    public async Task FoundUpdate_DrawerShowsTheOffer_AndTheBellItsText()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);

        await h.CheckNowAsync();

        Assert.Equal("DAQiFi 3.4.0 is available.", h.ViewModel.Status);
        Assert.Equal(h.ViewModel.Notice!.Message, Assert.Single(h.Bell)!.Message);
        Assert.Equal("Download update", h.ViewModel.ActionText);
        Assert.True(h.ViewModel.HasAction);
        Assert.True(h.ViewModel.CanCheckNow);
        Assert.Equal(0, h.Service.Downloads);
    }

    /// <summary>The timer's check and a "Check now" click can come together; only one check runs.</summary>
    [Fact]
    public async Task TimedCheck_WhileACheckRuns_DoesNotStartASecondOne()
    {
        using var h = new Harness();
        h.Service.CheckGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var check = h.CheckNowAsync();

        _ = h.ViewModel.RunAsync();
        h.Waits.Release(AppUpdateViewModel.StartupDelay);
        await h.Waits.Pending(AppUpdateViewModel.CheckInterval);

        Assert.Equal(1, h.Service.Checks);

        h.Service.CheckGate.SetResult();
        await check;
    }

    [Fact]
    public async Task DownloadFromTheDrawer_ShowsItsProgress_ThenReady()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Service.DownloadBody = async (progress, _) =>
        {
            progress!.Report(42);
            await downloading.Task;
        };
        await h.CheckNowAsync();

        var download = h.ClickAction();

        Assert.Equal("Downloading DAQiFi 3.4.0... 42%", h.ViewModel.Status);
        Assert.Equal("Cancel", h.ViewModel.ActionText);
        Assert.Equal(h.ViewModel.Status, h.Bell.Last()!.Message);

        downloading.SetResult();
        await download;

        Assert.Equal("DAQiFi 3.4.0 is ready.", h.ViewModel.Status);
        Assert.Equal(0, h.Service.Applies);
    }

    [Fact]
    public async Task CancelFromTheDrawer_OffersTheUpdateAgain()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        h.Service.DownloadBody = (_, token) => Task.Delay(Timeout.Infinite, token);
        await h.CheckNowAsync();
        var install = h.ClickAction();

        ((IRelayCommand)h.ViewModel.ActionCommand!).Execute(null); // Cancel
        await install;

        Assert.Equal("DAQiFi 3.4.0 is available.", h.ViewModel.Status);
        Assert.Equal("Download update", h.ViewModel.ActionText);
        Assert.Equal(0, h.Service.Applies);
    }

    /// <summary>Downloading stops nothing, so the offer keeps its button while logging runs. Only the restart waits.</summary>
    [Fact]
    public async Task WhileLogging_TheOfferStillDownloads()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        h.Blocker = UpdateBlocker.Logging;

        await h.CheckNowAsync();

        Assert.Equal("DAQiFi 3.4.0 is available.", h.ViewModel.Status);
        Assert.Equal("Download update", h.ViewModel.ActionText);
        Assert.True(h.ViewModel.CanCheckNow);
    }

    /// <summary>This app stays open for hours: it checks again on a timer.</summary>
    [Fact]
    public async Task NoUpdate_ChecksAgainAfterTheInterval()
    {
        using var h = new Harness();
        _ = h.ViewModel.RunAsync();
        h.Waits.Release(AppUpdateViewModel.StartupDelay);
        await h.Waits.Pending(AppUpdateViewModel.CheckInterval);
        Assert.Equal(1, h.Service.Checks);

        h.Waits.Release(AppUpdateViewModel.CheckInterval);
        await h.Waits.Pending(AppUpdateViewModel.CheckInterval);

        Assert.Equal(2, h.Service.Checks);
        Assert.Equal($"Up to date. Checked at {CheckTime:t}.", h.ViewModel.Status);
    }

    [Fact]
    public async Task Dispose_StopsTheChecks()
    {
        using var h = new Harness();
        var run = h.ViewModel.RunAsync();

        h.ViewModel.Dispose();
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(0, h.Service.Checks);
    }

    // ---- PR #661 review, thread 1: an offer is refreshed while the app stays open ----

    /// <summary>A bench PC stays open across releases: a newer version replaces the one on offer, in the drawer and in the bell.</summary>
    [Fact]
    public async Task NewerVersion_ReplacesTheOffer_OnCheckNow()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        await h.CheckNowAsync();

        h.Service.Offer = new("3.4.1", null);
        await h.CheckNowAsync();

        Assert.Equal(2, h.Service.Checks);
        Assert.Equal("DAQiFi 3.4.1 is available.", h.ViewModel.Status);
        Assert.Equal("DAQiFi 3.4.1 is available.", h.Bell.Last()!.Message);
    }

    /// <summary>A version taken off the feed is no longer offered: both surfaces clear.</summary>
    [Fact]
    public async Task WithdrawnVersion_ClearsTheDrawerAndTheBell()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        await h.CheckNowAsync();

        h.Service.Offer = null;
        await h.CheckNowAsync();

        Assert.Null(h.ViewModel.Notice);
        Assert.Null(h.Bell.Last());
        Assert.Equal($"Up to date. Checked at {CheckTime:t}.", h.ViewModel.Status);
    }

    /// <summary>The timer goes on after an offer, so a newer release reaches an app that stays open.</summary>
    [Fact]
    public async Task TimedChecks_GoOnAfterAnOffer()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        _ = h.ViewModel.RunAsync();
        h.Waits.Release(AppUpdateViewModel.StartupDelay);
        await h.Waits.Pending(AppUpdateViewModel.CheckInterval);

        h.Service.Offer = new("3.4.1", null);
        h.Waits.Release(AppUpdateViewModel.CheckInterval);
        await h.Waits.Pending(AppUpdateViewModel.CheckInterval);

        Assert.Equal(2, h.Service.Checks);
        Assert.Equal("DAQiFi 3.4.1 is available.", h.ViewModel.Status);
    }

    /// <summary>No check runs while a download is under way: a new offer would replace its progress.</summary>
    [Fact]
    public async Task DuringADownload_NoCheckRuns()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        h.Service.DownloadBody = (_, token) => Task.Delay(Timeout.Infinite, token);
        await h.CheckNowAsync();
        _ = h.ClickAction();

        await h.CheckNowAsync();

        Assert.Equal(1, h.Service.Checks);
        Assert.False(h.ViewModel.CanCheckNow);
        Assert.StartsWith("Downloading DAQiFi 3.4.0", h.ViewModel.Status);
    }

    // ---- PR #661 review, thread 3: download first, then a separate restart ----

    /// <summary>A finished download does not restart the app. "Restart to update" does, when the user chooses.</summary>
    [Fact]
    public async Task FinishedDownload_WaitsForRestartToUpdate()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        await h.CheckNowAsync();

        await h.ClickAction().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, h.Service.Downloads);
        Assert.Equal(0, h.Service.Applies);
        Assert.Equal("DAQiFi 3.4.0 is ready.", h.ViewModel.Status);
        Assert.Equal("Restart to update", h.ViewModel.ActionText);

        await h.ClickAction().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, h.Service.Applies);
    }

    /// <summary>
    /// Downloading stops nothing, so it starts while logging runs. The restart would stop the
    /// session (#348, #653), so "Restart to update" has no button until logging stops.
    /// </summary>
    [Fact]
    public async Task RestartToUpdate_WhileLogging_HasNoButton_UntilLoggingStops()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        await h.CheckNowAsync();
        h.Blocker = UpdateBlocker.Logging;

        await h.ClickAction().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, h.Service.Downloads);
        Assert.Equal("DAQiFi 3.4.0 is ready. Restart when logging stops.", h.ViewModel.Status);
        Assert.False(h.ViewModel.HasAction);

        h.Blocker = UpdateBlocker.None;
        h.Waits.Release(AppUpdateNotifier.OfferRecheckInterval);
        await h.Waits.Pending(AppUpdateNotifier.OfferRecheckInterval);

        Assert.Equal("DAQiFi 3.4.0 is ready.", h.ViewModel.Status);
        Assert.Equal("Restart to update", h.ViewModel.ActionText);
        Assert.Equal(0, h.Service.Applies);
    }

    /// <summary>Installing closes every copy of DAQiFi on the PC, so a click while another runs restarts nothing and says why.</summary>
    [Fact]
    public async Task RestartToUpdate_WhileAnotherCopyRuns_RestartsNothing_AndSaysWhy()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        await h.CheckNowAsync();
        await h.ClickAction().WaitAsync(TimeSpan.FromSeconds(30));
        h.Service.InUseElsewhere = true;

        await h.ClickAction().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(0, h.Service.Applies);
        Assert.Equal("DAQiFi 3.4.0 is ready. Restart when other copies of DAQiFi on this PC are closed.", h.ViewModel.Status);
        Assert.Equal("Restart to update", h.ViewModel.ActionText);
    }

    /// <summary>On an install for all users, the administrator question comes with the restart, not with the download.</summary>
    [Fact]
    public async Task AllUsersInstall_AsksAtTheRestart_NotAtTheDownload()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        h.Service.ApplyNeedsElevation = true;
        await h.CheckNowAsync();

        await h.ClickAction().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Empty(h.Confirms);

        await h.ClickAction().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains("administrator", Assert.Single(h.Confirms));
        Assert.Equal(1, h.Service.Applies);
    }

    // ---- PR #661 review, thread 2: the bell entry opens the UPDATES section ----

    /// <summary>The bell says what the drawer says, and its button opens the drawer. It starts no download.</summary>
    [Fact]
    public async Task BellEntry_OpensTheSettings_AndStartsNoDownload()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        await h.CheckNowAsync();

        var entry = h.Bell.Last()!;
        Assert.Equal(h.ViewModel.Status, entry.Message);
        Assert.Equal("Open in Settings", entry.ActionText);

        entry.Action!.Execute(null);

        Assert.Equal(1, h.SectionOpened);
        Assert.Equal(0, h.Service.Downloads);
        Assert.Equal("Download update", h.ViewModel.ActionText);   // the drawer keeps its own button
    }

    /// <summary>Every state the bell shows opens the section, the download's progress included.</summary>
    [Fact]
    public async Task BellEntry_DuringADownload_StillOpensTheSettings()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        h.Service.DownloadBody = (_, token) => Task.Delay(Timeout.Infinite, token);
        await h.CheckNowAsync();
        _ = h.ClickAction();

        var entry = h.Bell.Last()!;
        Assert.StartsWith("Downloading DAQiFi 3.4.0", entry.Message);
        entry.Action!.Execute(null);

        Assert.Equal(1, h.SectionOpened);
        Assert.Equal("Cancel", h.ViewModel.ActionText);              // the bell did not cancel it
    }

    // ---- PR #661 review, round 2 ----

    /// <summary>
    /// A refresh is under way when the user clicks Download. The click must not start a download of
    /// the version the refresh may replace: when the refresh returns 3.4.1, a finished download of
    /// 3.4.0 would show "3.4.0 is ready", and its restart would fail (round 2, thread 1).
    /// </summary>
    [Fact]
    public async Task DownloadClickedDuringARefresh_DownloadsNothing_ThenTheNewOffer()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        await h.CheckNowAsync();
        var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Service.DownloadBody = (_, _) => downloading.Task;

        h.Service.CheckGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Service.Offer = new("3.4.1", null);
        var refresh = h.CheckNowAsync();
        Assert.False(h.ViewModel.ActionCommand!.CanExecute(null));
        var click = h.ClickAction();

        h.Service.CheckGate.SetResult();
        await refresh;
        downloading.SetResult();
        await click.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(0, h.Service.Downloads);
        Assert.Equal("DAQiFi 3.4.1 is available.", h.ViewModel.Status);

        h.Service.CheckGate = null;
        await h.ClickAction().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, h.Service.Downloads);
        Assert.Equal("DAQiFi 3.4.1 is ready.", h.ViewModel.Status);
    }

    /// <summary>The button greys out when a refresh starts and comes back when it ends: the view hears both changes.</summary>
    [Fact]
    public async Task Refresh_TellsTheButtonWhenItStartsAndEnds()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        await h.CheckNowAsync();
        var command = h.ViewModel.ActionCommand!;
        var changes = new List<bool>();
        command.CanExecuteChanged += (_, _) => changes.Add(command.CanExecute(null));

        await h.CheckNowAsync();

        Assert.Equal([false, true], changes);
    }

    /// <summary>"Restart to update" is held during a refresh as well, which can replace the ready version.</summary>
    [Fact]
    public async Task RestartClickedDuringARefresh_RestartsNothing()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        await h.CheckNowAsync();
        await h.ClickAction().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("Restart to update", h.ViewModel.ActionText);

        h.Service.CheckGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = h.CheckNowAsync();
        await h.ClickAction().WaitAsync(TimeSpan.FromSeconds(30));
        h.Service.CheckGate.SetResult();
        await refresh;

        Assert.Equal(0, h.Service.Applies);
        Assert.True(h.ViewModel.ActionCommand!.CanExecute(null));
    }

    /// <summary>
    /// Offline, a refresh over an offer says so, and the offer stays (round 2, thread 2). The line
    /// goes back to the plain offer when a check works, and when the user moves the update on.
    /// </summary>
    [Fact]
    public async Task FailedRefresh_OverAnOffer_SaysSo_AndKeepsTheOffer()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        await h.CheckNowAsync();

        h.Service.CheckFailure = new HttpRequestException("offline");
        await h.CheckNowAsync();

        Assert.Equal("Couldn't check for updates. DAQiFi 3.4.0 is available.", h.ViewModel.Status);
        Assert.Equal("Download update", h.ViewModel.ActionText);
        Assert.Equal("DAQiFi 3.4.0 is available.", h.Bell.Last()!.Message);

        h.Service.CheckFailure = null;
        await h.CheckNowAsync();

        Assert.Equal("DAQiFi 3.4.0 is available.", h.ViewModel.Status);
    }

    /// <summary>The view reads the failure line when it is told: the last Status change after a failed refresh carries it.</summary>
    [Fact]
    public async Task FailedRefresh_TellsTheViewTheNewLine()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        await h.CheckNowAsync();
        var lines = new List<string>();
        h.ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppUpdateViewModel.Status)) { lines.Add(h.ViewModel.Status); }
        };

        h.Service.CheckFailure = new HttpRequestException("offline");
        await h.CheckNowAsync();

        Assert.Equal("Couldn't check for updates. DAQiFi 3.4.0 is available.", lines.Last());
    }

    /// <summary>The failure belongs to the offer it was checked over: a download that starts after it shows its own line.</summary>
    [Fact]
    public async Task FailedRefresh_ThenDownload_ShowsTheDownloadAlone()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        await h.CheckNowAsync();
        h.Service.CheckFailure = new HttpRequestException("offline");
        await h.CheckNowAsync();

        await h.ClickAction().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal("DAQiFi 3.4.0 is ready.", h.ViewModel.Status);
    }

    // ---- PR #661 review, round 3 ----

    /// <summary>
    /// The timer fires while the administrator question for "Restart to update" is open, and the
    /// feed now has 3.4.1. The check is held until the question is answered, so the confirmed
    /// restart installs 3.4.0, the version the user confirmed. Before, the check made 3.4.1 the
    /// service's pending version and the restart failed with "Couldn't install the update."
    /// </summary>
    [Fact]
    public async Task TimedCheck_WhileTheRestartQuestionIsOpen_IsHeld_AndTheConfirmedVersionInstalls()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        h.Service.ApplyNeedsElevation = true;
        _ = h.ViewModel.RunAsync();
        h.Waits.Release(AppUpdateViewModel.StartupDelay);
        await h.Waits.Pending(AppUpdateViewModel.CheckInterval);
        await h.ClickAction().WaitAsync(TimeSpan.FromSeconds(30));   // download: 3.4.0 is ready
        h.ConfirmGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var restart = h.ClickAction();                                 // the question is open
        Assert.Single(h.Confirms);

        h.Service.Offer = new("3.4.1", null);
        h.Waits.Release(AppUpdateViewModel.CheckInterval);
        await h.Waits.Pending(AppUpdateViewModel.CheckInterval);

        Assert.Equal(1, h.Service.Checks);
        Assert.False(h.ViewModel.CanCheckNow);

        h.ConfirmGate.SetResult(true);
        await restart.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal("3.4.0", h.Service.AppliedVersion);
        Assert.DoesNotContain("Couldn't install", h.ViewModel.Status);
    }

    /// <summary>The hold ends with the question: after "Cancel", the next timed check runs and finds 3.4.1.</summary>
    [Fact]
    public async Task TimedCheck_AfterTheRestartQuestionIsDeclined_RunsAgain()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        h.Service.ApplyNeedsElevation = true;
        _ = h.ViewModel.RunAsync();
        h.Waits.Release(AppUpdateViewModel.StartupDelay);
        await h.Waits.Pending(AppUpdateViewModel.CheckInterval);
        await h.ClickAction().WaitAsync(TimeSpan.FromSeconds(30));
        h.ConfirmGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var restart = h.ClickAction();
        h.ConfirmGate.SetResult(false);
        await restart.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(h.ViewModel.CanCheckNow);

        h.Service.Offer = new("3.4.1", null);
        h.Waits.Release(AppUpdateViewModel.CheckInterval);
        await h.Waits.Pending(AppUpdateViewModel.CheckInterval);

        Assert.Equal(2, h.Service.Checks);
        Assert.Equal("DAQiFi 3.4.1 is available.", h.ViewModel.Status);
        Assert.Equal(0, h.Service.Applies);
    }

    // ---- PR #661 review, thread 4: the short build ID in every build ----

    /// <summary>
    /// The row shows the short commit in every configuration. A Debug test run cannot see a Release
    /// difference, so this pins the formula; the Release capture (desktop-6) shows the result.
    /// </summary>
    [Fact]
    public void Version_HasTheShortBuildId_WhenTheBuildHasOne()
    {
        using var h = new Harness();

        Assert.Equal(
            AppUpdateViewModel.FormatVersion(Daqifi.Desktop.Common.AppVersion.Semantic, Daqifi.Desktop.Common.AppVersion.ShortBuildMetadata),
            h.ViewModel.Version);
    }

    // ---- #347: the release notes of the pending update ----

    private static string Text(NoteBlock block) => string.Concat(block.Spans.Select(s => s.Text));

    /// <summary>The section shows the notes of the version on offer, before anything is downloaded.</summary>
    [Fact]
    public async Task FoundUpdate_ShowsTheNotesOfThePendingVersion()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        h.FetchNotes = _ => Task.FromResult(GitHubReleaseNotesTests.Answer(
            ("v3.4.0", false, "## Fixes\n- The graph no longer stalls."), ("v3.3.0", false, "Old.")));

        await h.CheckNowAsync();

        Assert.True(h.ViewModel.HasReleaseNotes);
        var section = Assert.Single(h.ViewModel.ReleaseNotes);
        Assert.Equal("3.4.0", section.Version);
        Assert.Equal(["Fixes", "The graph no longer stalls."], section.Blocks.Select(Text));
        Assert.Equal("Download update", h.ViewModel.ActionText);
        Assert.Equal(0, h.Service.Downloads);
    }

    /// <summary>Installed 3.3.0, offered 3.6.0: the notes of 3.6.0, 3.5.0 and 3.4.0, newest first, each under its version.</summary>
    [Fact]
    public async Task SkippedVersions_ShowEveryReleaseBetween_NewestFirst()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.6.0", null);
        h.FetchNotes = _ => Task.FromResult(GitHubReleaseNotesTests.Answer(
            ("v3.6.0", false, "Six."), ("v3.5.0", false, "Five."), ("v3.4.0", false, "Four."), ("v3.3.0", false, "Three.")));

        await h.CheckNowAsync();

        Assert.Equal(["3.6.0", "3.5.0", "3.4.0"], h.ViewModel.ReleaseNotes.Select(s => s.Version));
        Assert.Equal(["Six.", "Five.", "Four."], h.ViewModel.ReleaseNotes.Select(s => Text(s.Blocks.Single())));
    }

    /// <summary>
    /// Notes that cannot be fetched say so, with the release page. The update itself is not held:
    /// it downloads, and "Restart to update" installs it.
    /// </summary>
    [Fact]
    public async Task FailedNotesFetch_SaysUnavailable_AndTheUpdateStillInstalls()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        h.FetchNotes = _ => Task.FromException<string>(new HttpRequestException("rate limit exceeded"));

        await h.CheckNowAsync();

        var section = Assert.Single(h.ViewModel.ReleaseNotes);
        Assert.StartsWith("Release notes unavailable.", Text(section.Blocks.Single()));
        Assert.Contains(section.Blocks.Single().Spans, s => s.Link == GitHubReleaseNotes.ReleasePage("3.4.0"));
        Assert.Equal("DAQiFi 3.4.0 is available.", h.ViewModel.Status);

        await h.ClickAction().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, h.Service.Downloads);
        Assert.Equal("Restart to update", h.ViewModel.ActionText);

        await h.ClickAction().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("3.4.0", h.Service.AppliedVersion);
    }

    /// <summary>A fetch that never answers holds neither the check nor the update.</summary>
    [Fact]
    public async Task NotesFetchThatNeverEnds_HoldsNeitherTheCheckNorTheUpdate()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        h.FetchNotes = _ => new TaskCompletionSource<string>().Task;

        await h.CheckNowAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(h.ViewModel.IsChecking);
        Assert.False(h.ViewModel.HasReleaseNotes);
        Assert.Equal("Download update", h.ViewModel.ActionText);

        await h.ClickAction().WaitAsync(TimeSpan.FromSeconds(30));
        await h.ClickAction().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("3.4.0", h.Service.AppliedVersion);
    }

    /// <summary>The releases API allows few requests without a token: no offer, no fetch.</summary>
    [Fact]
    public async Task NoUpdate_FetchesNoNotes()
    {
        using var h = new Harness();
        h.FetchNotes = _ => Task.FromResult("[]");

        await h.CheckNowAsync();

        Assert.Equal(0, h.NotesFetches);
        Assert.False(h.ViewModel.HasReleaseNotes);
    }

    /// <summary>Each check finds the same offer again; its notes are fetched once.</summary>
    [Fact]
    public async Task SameOffer_FetchesItsNotesOnce()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        h.FetchNotes = _ => Task.FromResult(GitHubReleaseNotesTests.Answer(("v3.4.0", false, "Four.")));

        await h.CheckNowAsync();
        await h.CheckNowAsync();

        Assert.Equal(2, h.Service.Checks);
        Assert.Equal(1, h.NotesFetches);
    }

    /// <summary>A failed fetch is tried again at the next check, and its notes then replace the line.</summary>
    [Fact]
    public async Task FailedNotesFetch_IsTriedAgainAtTheNextCheck()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        var answer = Task.FromException<string>(new HttpRequestException("offline"));
        h.FetchNotes = _ => answer;
        await h.CheckNowAsync();

        answer = Task.FromResult(GitHubReleaseNotesTests.Answer(("v3.4.0", false, "Four.")));
        await h.CheckNowAsync();

        Assert.Equal(2, h.NotesFetches);
        Assert.Equal("Four.", Text(Assert.Single(h.ViewModel.ReleaseNotes).Blocks.Single()));
    }

    /// <summary>A newer version on offer gets its own notes; a withdrawn one takes its notes away.</summary>
    [Fact]
    public async Task NewerOffer_ReplacesTheNotes_AndAWithdrawnOneClearsThem()
    {
        using var h = new Harness();
        h.FetchNotes = _ => Task.FromResult(GitHubReleaseNotesTests.Answer(("v3.4.1", false, "Fix."), ("v3.4.0", false, "Four.")));
        h.Service.Offer = new("3.4.0", null);
        await h.CheckNowAsync();

        h.Service.Offer = new("3.4.1", null);
        await h.CheckNowAsync();

        Assert.Equal(2, h.NotesFetches);
        Assert.Equal(["3.4.1", "3.4.0"], h.ViewModel.ReleaseNotes.Select(s => s.Version));

        h.Service.Offer = null;
        await h.CheckNowAsync();

        Assert.False(h.ViewModel.HasReleaseNotes);
    }

    // ---- PR #695 review ----

    /// <summary>
    /// Thread 1: prereleases fill the first page, and the stable release in between is on page two.
    /// The section reads page two, and shows that release.
    /// </summary>
    [Fact]
    public async Task SkippedStableRelease_OnPageTwo_IsInTheNotes()
    {
        using var h = new Harness();
        h.Service.Offer = new("3.6.0", null);
        var next = new Uri("https://api.github.com/repositories/1/releases?per_page=100&page=2");
        h.FetchPage = (uri, _) => Task.FromResult(uri == next
            ? new ReleasesPage(GitHubReleaseNotesTests.Answer(("v3.5.0", false, "Five."), ("v3.3.0", false, "Three.")), null)
            : new ReleasesPage(GitHubReleaseNotesTests.Answer(("v3.6.0", false, "Six."), ("v3.6.0-rc.1", true, "rc")), next));

        await h.CheckNowAsync();

        Assert.Equal(["3.6.0", "3.5.0"], h.ViewModel.ReleaseNotes.Select(s => s.Version));
        Assert.Equal(2, h.NotesFetches);
    }

    /// <summary>
    /// Thread 2: while the notes of a newer offer are fetched, the notes of the older offer are not
    /// shown under it.
    /// </summary>
    [Fact]
    public async Task NewerOffer_ClearsTheOlderNotes_WhileItsOwnAreFetched()
    {
        using var h = new Harness();
        var held = new TaskCompletionSource<ReleasesPage>();
        h.FetchPage = (_, _) => h.NotesFetches == 1
            ? Task.FromResult(new ReleasesPage(GitHubReleaseNotesTests.Answer(("v3.4.0", false, "Four.")), null))
            : held.Task;
        h.Service.Offer = new("3.4.0", null);
        await h.CheckNowAsync();
        Assert.Equal(["3.4.0"], h.ViewModel.ReleaseNotes.Select(s => s.Version));

        h.Service.Offer = new("3.5.0", null);
        await h.CheckNowAsync();

        Assert.Equal("DAQiFi 3.5.0 is available.", h.ViewModel.Status);
        Assert.False(h.ViewModel.HasReleaseNotes);
        Assert.Empty(h.ViewModel.ReleaseNotes);

        held.SetResult(new ReleasesPage(GitHubReleaseNotesTests.Answer(("v3.5.0", false, "Five."), ("v3.4.0", false, "Four.")), null));

        Assert.Equal(["3.5.0", "3.4.0"], h.ViewModel.ReleaseNotes.Select(s => s.Version));
    }

    /// <summary>
    /// Thread 3: an answer without the offered release (empty, unreadable, or only older releases) is
    /// asked for again at the next check, as a failed request is. Only notes that hold the offered
    /// release are kept.
    /// </summary>
    [Theory]
    [InlineData("[]")]
    [InlineData("not json")]
    [InlineData("[{\"tag_name\":\"v3.3.0\",\"prerelease\":false,\"draft\":false,\"body\":\"Old.\"}]")]
    public async Task AnswerWithoutTheOfferedRelease_IsAskedForAgainAtTheNextCheck(string firstAnswer)
    {
        using var h = new Harness();
        h.Service.Offer = new("3.4.0", null);
        var answer = firstAnswer;
        h.FetchNotes = _ => Task.FromResult(answer);
        await h.CheckNowAsync();
        Assert.StartsWith("Release notes unavailable.", Text(Assert.Single(h.ViewModel.ReleaseNotes).Blocks.Single()));

        answer = GitHubReleaseNotesTests.Answer(("v3.4.0", false, "Four."));
        await h.CheckNowAsync();

        Assert.Equal(2, h.NotesFetches);
        Assert.Equal("Four.", Text(Assert.Single(h.ViewModel.ReleaseNotes).Blocks.Single()));

        await h.CheckNowAsync();

        Assert.Equal(2, h.NotesFetches);
    }
}

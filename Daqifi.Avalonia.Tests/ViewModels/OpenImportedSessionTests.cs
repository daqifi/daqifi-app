using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.DialogService;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Open session on an SD import's outcome (#1214, review of PR #1229). The desktop request is kept
/// by the shell, not the pane: the user can go to another tab during the import, and the pane is
/// then unloaded. A busy Logged Data pane delays the open, it does not drop it. Both heads find the
/// session again by its ID and its recording, because a deleted session's ID is reused.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class OpenImportedSessionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    #region Desktop
    /// <summary>
    /// The request selects Logged Data and asks for ON THIS COMPUTER at once, from any tab, then
    /// waits for a busy pane and opens the session when the pane is free.
    /// </summary>
    [Fact]
    public async Task The_desktop_opens_the_session_from_another_tab_after_a_busy_load()
    {
        Daqifi.Desktop.App.InitializeMobile();
        var vm = new DaqifiViewModel(new NullDialogService());
        var imported = new LoggingSession(91_214, "SD Import - log_20261217_185744");
        vm.LoggedData.LoggingSessions.Add(imported);
        try
        {
            vm.SelectedIndex = DaqifiViewModel.LiveGraphTabIndex;
            vm.LoggedData.IsLoggedDataBusy = true;

            var open = vm.OpenImportedSessionAsync(imported);

            Assert.Equal(DaqifiViewModel.LoggedDataTabIndex, vm.SelectedIndex);
            Assert.True(vm.ShowSessionsOnThisComputer);
            Assert.False(open.IsCompleted);
            Assert.NotSame(imported, vm.LoggedData.SelectedLoggingSession);

            vm.LoggedData.IsLoggedDataBusy = false;
            await open.WaitAsync(Timeout);

            Assert.Same(imported, vm.LoggedData.SelectedLoggingSession);
        }
        finally
        {
            vm.LoggedData.LoggingSessions.Remove(imported);
        }
    }

    /// <summary>
    /// The import's session was deleted and a new one took its ID: the new one is not opened under
    /// the import's request.
    /// </summary>
    [Fact]
    public async Task The_desktop_does_not_open_a_new_session_with_a_reused_id()
    {
        Daqifi.Desktop.App.InitializeMobile();
        var vm = new DaqifiViewModel(new NullDialogService());
        var imported = new LoggingSession(91_215, "SD Import - log_20261217_185744");
        var reused = new LoggingSession(91_215, "Session_91215");
        vm.LoggedData.LoggingSessions.Add(reused);
        try
        {
            await vm.OpenImportedSessionAsync(imported).WaitAsync(Timeout);

            Assert.NotSame(reused, vm.LoggedData.SelectedLoggingSession);
            Assert.NotSame(imported, vm.LoggedData.SelectedLoggingSession);
            Assert.Equal(DaqifiViewModel.LoggedDataTabIndex, vm.SelectedIndex);
        }
        finally
        {
            vm.LoggedData.LoggingSessions.Remove(reused);
        }
    }
    #endregion

    #region Phone
    /// <summary>The phone finds the listed copy of the imported session, by ID and recording.</summary>
    [Fact]
    public async Task The_phone_finds_the_imported_session_in_a_fresh_list()
    {
        var imported = new LoggingSession(7, "SD Import - log_20261217_185744");
        var fresh = new LoggingSession(7, imported.Name) { RecordingId = imported.RecordingId };
        var appLogs = await LoadedAppLogs(() => [new LoggingSession(6, "Session_6"), fresh]);

        Assert.Same(fresh, appLogs.FindListed(imported));
    }

    /// <summary>
    /// The notice stayed up while the user deleted the import and recorded a new session that got
    /// its ID. Open session opens nothing and says the session is gone.
    /// </summary>
    [Fact]
    public async Task The_phone_does_not_open_a_new_session_with_a_reused_id()
    {
        var imported = new LoggingSession(7, "SD Import - log_20261217_185744");
        var appLogs = await LoadedAppLogs(() => [new LoggingSession(7, "Session_7")]);

        Assert.Null(appLogs.FindListed(imported));
        await appLogs.OpenImportedSessionAsync(imported).WaitAsync(Timeout);

        Assert.False(appLogs.IsViewerOpen);
        Assert.Equal(LoggedSessionsMobileViewModel.ImportedSessionGone, appLogs.StatusMessage);
    }

    /// <summary>The user left the page while the list was read again: nothing opens behind the page that shows.</summary>
    [Fact]
    public async Task The_phone_opens_nothing_on_a_page_that_the_user_left()
    {
        var imported = new LoggingSession(7, "SD Import - log_20261217_185744");
        var appLogs = await LoadedAppLogs(() => [imported]);

        await appLogs.OpenImportedSessionAsync(imported, static () => false).WaitAsync(Timeout);

        Assert.False(appLogs.IsViewerOpen);
        Assert.NotEqual(LoggedSessionsMobileViewModel.ImportedSessionGone, appLogs.StatusMessage);
    }

    /// <summary>
    /// The import ended while an export or a share still ran on IN THIS APP, and that holds the list.
    /// Open session waits for it, as on the desktop, reads the list with the new session and goes on.
    /// Before, it said that the session was gone, and the list stayed without it.
    /// </summary>
    [Fact]
    public async Task The_phone_waits_for_a_running_export_before_it_opens_the_session()
    {
        var imported = new LoggingSession(7, "SD Import - log_20261217_185744");
        LoggingSession[] stored = [];
        var appLogs = await LoadedAppLogs(() => stored);
        stored = [imported];
        appLogs.IsBusy = true;
        LoggingSession? listedAtTheEnd = null;
        var isShown = true;

        var open = appLogs.OpenImportedSessionAsync(imported, () =>
        {
            // This check comes after the read of the list.
            listedAtTheEnd = appLogs.FindListed(imported);
            return isShown;
        });

        Assert.NotEqual(LoggedSessionsMobileViewModel.ImportedSessionGone, appLogs.StatusMessage);
        Assert.False(open.IsCompleted, "Open session did not wait for the export");

        // The real viewer needs a dispatcher, so the test stops before it.
        isShown = false;
        appLogs.StatusMessage = "Exported 1 session to log.csv.";
        appLogs.IsBusy = false;
        await open.WaitAsync(Timeout);

        Assert.Same(imported, listedAtTheEnd);
        Assert.Equal("Exported 1 session to log.csv.", appLogs.StatusMessage);
    }

    /// <summary>A deleted import with no replacement opens no empty plot either.</summary>
    [Fact]
    public async Task The_phone_says_a_deleted_import_is_gone()
    {
        var imported = new LoggingSession(7, "SD Import - log_20261217_185744");
        var appLogs = await LoadedAppLogs(() => []);

        await appLogs.OpenImportedSessionAsync(imported).WaitAsync(Timeout);

        Assert.False(appLogs.IsViewerOpen);
        Assert.Equal(LoggedSessionsMobileViewModel.ImportedSessionGone, appLogs.StatusMessage);
    }

    /// <summary>
    /// The phone viewer covers the list row and its rate chip, so its header shows the rate beside
    /// the name (review of PR #1229), and only when the rate is known.
    /// </summary>
    [Fact]
    public void The_phone_viewer_header_shows_the_rate_when_it_is_known()
    {
        var root = System.Xml.Linq.XDocument.Parse(
            BindingFacts.Source("Daqifi.Avalonia/Views/Mobile/LoggedSessionsMobileView.axaml")).Root!;
        var header = root.Descendants().Single(e => e.Attribute(System.Xml.Linq.XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml"))?.Value == "ViewerHeader");
        var rate = header.Descendants().Single(e => e.Attribute("AutomationProperties.AutomationId")?.Value == "ViewerRate");

        Assert.Equal("{Binding HasViewerRate}", rate.Attribute("IsVisible")?.Value);
        Assert.Contains(rate.Descendants(), e => e.Attribute("Text")?.Value == "{Binding ViewerRate}");
    }

    [Fact]
    public async Task The_phone_viewer_has_no_rate_for_a_session_with_none()
    {
        var appLogs = await LoadedAppLogs(() => []);
        var known = new LoggingSession(7, "SD Import - log_20261217_185744");
        known.DeviceMetadata.Add(new SessionDeviceMetadata { DeviceSerialNo = "777", SamplingFrequencyHz = 500 });
        var unknown = new LoggingSession(8, "SD Import - irregular");
        unknown.DeviceMetadata.Add(new SessionDeviceMetadata { DeviceSerialNo = "777", SamplingFrequencyHz = 0 });

        appLogs.ViewerRate = known.FrequencyDisplay;
        Assert.True(appLogs.HasViewerRate);
        Assert.Equal("500 Hz", appLogs.ViewerRate);

        appLogs.ViewerRate = unknown.FrequencyDisplay;
        Assert.False(appLogs.HasViewerRate);
    }

    private static async Task<LoggedSessionsMobileViewModel> LoadedAppLogs(Func<IReadOnlyList<LoggingSession>> snapshot)
    {
        var appLogs = new LoggedSessionsMobileViewModel(snapshot, action => { action(); return Task.CompletedTask; });
        await Eventually.True(() => appLogs.Loaded && !appLogs.IsBusy);

        return appLogs;
    }
    #endregion
}

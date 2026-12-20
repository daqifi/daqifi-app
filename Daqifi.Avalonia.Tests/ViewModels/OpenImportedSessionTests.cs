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
        vm.LoggingSessions.Add(imported);
        try
        {
            vm.SelectedIndex = DaqifiViewModel.LiveGraphTabIndex;
            vm.IsLoggedDataBusy = true;

            var open = vm.OpenImportedSessionAsync(imported);

            Assert.Equal(DaqifiViewModel.LoggedDataTabIndex, vm.SelectedIndex);
            Assert.True(vm.ShowSessionsOnThisComputer);
            Assert.False(open.IsCompleted);
            Assert.NotSame(imported, vm.SelectedLoggingSession);

            vm.IsLoggedDataBusy = false;
            await open.WaitAsync(Timeout);

            Assert.Same(imported, vm.SelectedLoggingSession);
        }
        finally
        {
            vm.LoggingSessions.Remove(imported);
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
        vm.LoggingSessions.Add(reused);
        try
        {
            await vm.OpenImportedSessionAsync(imported).WaitAsync(Timeout);

            Assert.NotSame(reused, vm.SelectedLoggingSession);
            Assert.NotSame(imported, vm.SelectedLoggingSession);
            Assert.Equal(DaqifiViewModel.LoggedDataTabIndex, vm.SelectedIndex);
        }
        finally
        {
            vm.LoggingSessions.Remove(reused);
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

    private static async Task<LoggedSessionsMobileViewModel> LoadedAppLogs(Func<IReadOnlyList<LoggingSession>> snapshot)
    {
        var appLogs = new LoggedSessionsMobileViewModel(snapshot, action => { action(); return Task.CompletedTask; });
        var deadline = DateTime.UtcNow + Timeout;
        while (!appLogs.Loaded || appLogs.IsBusy)
        {
            Assert.True(DateTime.UtcNow < deadline, "the APP LOGS load never finished");
            await Task.Delay(10);
        }

        return appLogs;
    }
    #endregion
}

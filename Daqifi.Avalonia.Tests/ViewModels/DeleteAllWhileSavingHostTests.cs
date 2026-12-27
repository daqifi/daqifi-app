using System.Reflection;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// #698 (b), the production half: the shell tells the session list that a stopped session is still
/// being saved, from <see cref="LoggingManager.IsSavingSession"/>, the same signal that holds an app
/// update. <see cref="DeleteAllDuringImportTests"/> covers what DELETE ALL does with the answer.
/// </summary>
/// <remarks>
/// Driven through the saver's counter, as <see cref="UpdateBlockerConditionTests"/> does, because the
/// save of a session with no samples ends at once. In <see cref="ConnectionManagerSingletonCollection"/>
/// because <c>LoggingManager.Instance</c> is process-wide.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class DeleteAllWhileSavingHostTests
{
    [Fact]
    public void TheShell_ReportsTheSave_UntilTheSessionIsSaved()
    {
        Daqifi.Desktop.App.InitializeMobile();
        ILoggingSessionListHost host = new DaqifiViewModel(new NullDialogService()).LoggedData;
        var counter = typeof(LoggingManager).GetField("_sessionsBeingSaved", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var manager = LoggingManager.Instance;
        var before = (int)counter.GetValue(manager)!;
        try
        {
            Assert.False(host.IsSavingSession);

            counter.SetValue(manager, before + 1);
            Assert.True(host.IsSavingSession);

            counter.SetValue(manager, before);
            Assert.False(host.IsSavingSession);
        }
        finally
        {
            counter.SetValue(manager, before);
        }
    }
}

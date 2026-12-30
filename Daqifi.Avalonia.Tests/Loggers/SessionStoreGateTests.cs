using Daqifi.Desktop.Logger;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// #682 review: the purge and the imports claim one gate. Imports may overlap each other; the purge
/// needs the store to itself; a claim is released once, when it is disposed.
/// </summary>
public class SessionStoreGateTests
{
    [Fact]
    public void APurge_CannotStartWhileAnImportHoldsAClaim_AndCanOnceItEnds()
    {
        var gate = new SessionStoreGate();
        var import = gate.TryBeginImport();
        Assert.NotNull(import);
        Assert.True(gate.IsImportRunning);

        Assert.Null(gate.TryBeginPurge());

        import.Dispose();
        Assert.False(gate.IsImportRunning);
        using var purge = gate.TryBeginPurge();
        Assert.NotNull(purge);
    }

    [Fact]
    public void AnImport_CannotStartWhileThePurgeHoldsTheStore_AndCanOnceItEnds()
    {
        var gate = new SessionStoreGate();
        var purge = gate.TryBeginPurge();
        Assert.NotNull(purge);

        Assert.Null(gate.TryBeginImport());
        Assert.Null(gate.TryBeginPurge());
        Assert.False(gate.IsImportRunning);

        purge.Dispose();
        using var import = gate.TryBeginImport();
        Assert.NotNull(import);
    }

    /// <summary>#1676: a late save does not stop a rewrite, which gives storage back.</summary>
    [Fact]
    public void A_late_save_leaves_a_rewrite_alone_and_holds_off_a_purge()
    {
        var gate = new SessionStoreGate();
        var rewrite = gate.TryBeginRewrite();
        Assert.NotNull(rewrite);
        Assert.Null(gate.TryBeginLateSave());
        Assert.False(rewrite.Stopping.IsCancellationRequested);
        rewrite.Dispose();

        var save = gate.TryBeginLateSave();
        Assert.NotNull(save);
        Assert.Null(gate.TryBeginPurge());
        save.Dispose();

        using var purge = gate.TryBeginPurge();
        Assert.NotNull(purge);
        Assert.Null(gate.TryBeginLateSave());
    }

    /// <summary>The phone reads its session list again at this event, so the import must be over then.</summary>
    [Fact]
    public void AnImport_SaysWhenItEnds_Once()
    {
        var gate = new SessionStoreGate();
        var running = new List<bool>();
        gate.ImportEnded += () => running.Add(gate.IsImportRunning);
        var import = gate.TryBeginImport();
        Assert.NotNull(import);
        Assert.Empty(running);

        import.Dispose();
        import.Dispose();

        Assert.Equal([false], running);
    }

    [Fact]
    public void Imports_MayOverlap_AndTheStoreIsFreeOnlyWhenTheLastEnds()
    {
        var gate = new SessionStoreGate();
        var first = gate.TryBeginImport();
        var second = gate.TryBeginImport();
        Assert.NotNull(first);
        Assert.NotNull(second);

        first.Dispose();
        first.Dispose(); // released once, however many times it is disposed
        Assert.True(gate.IsImportRunning);
        Assert.Null(gate.TryBeginPurge());

        second.Dispose();
        using var purge = gate.TryBeginPurge();
        Assert.NotNull(purge);
    }

    /// <summary>The rewrite after a delete is only housekeeping, so it stops for an import or a recording (#1039).</summary>
    [Fact]
    public void ARewrite_StopsForAnImport_WhichThenStarts()
    {
        var gate = new SessionStoreGate();
        var rewrite = gate.TryBeginRewrite();
        Assert.NotNull(rewrite);

        // On the thread of the import: a busy thread pool can start a task later than the import waits.
        using var stops = rewrite.Stopping.Register(rewrite.Dispose);

        using var import = gate.TryBeginImport();

        Assert.NotNull(import);
        Assert.Null(gate.TryBeginRewrite());
    }

    /// <summary>A rewrite that cannot stop any more: the caller can be the UI thread, so it waits only for a moment.</summary>
    [Fact]
    public void AnImport_IsRefusedWhileARewriteDoesNotStop_AndCanStartOnceItEnds()
    {
        var gate = new SessionStoreGate();
        var rewrite = gate.TryBeginRewrite();
        Assert.NotNull(rewrite);

        Assert.Null(gate.TryBeginImport());
        Assert.False(gate.IsImportRunning);

        rewrite.Dispose();
        using var import = gate.TryBeginImport();
        Assert.NotNull(import);
    }

    [Fact]
    public void DeleteAll_TakesTheStoreFromARewrite_AndTellsItToStop()
    {
        var gate = new SessionStoreGate();
        using var rewrite = gate.TryBeginRewrite();
        Assert.NotNull(rewrite);

        using var purge = gate.TryBeginPurge();

        Assert.NotNull(purge);
        Assert.True(rewrite.Stopping.IsCancellationRequested);
        rewrite.Dispose();
        Assert.Null(gate.TryBeginRewrite());
    }
}

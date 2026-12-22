using Daqifi.Desktop.Models;
using Xunit;

namespace Daqifi.Avalonia.Tests.Models;

/// <summary>The debug window's list, which device threads fill.</summary>
public sealed class DebugDataCollectionTests
{
    [Fact]
    public void Each_change_of_the_list_is_on_the_ui_thread()
    {
        var ui = new TestUiThread();
        var data = new DebugDataCollection { UiThread = ui };
        var changesOnUiThread = new List<bool>();
        data.Entries.CollectionChanged += (_, _) => changesOnUiThread.Add(ui.IsCurrent);

        data.AddEntry(new DebugDataModel());
        data.Clear();

        Assert.Equal([true, true], changesOnUiThread);
        Assert.Null(data.LatestEntry);
    }

    [Fact]
    public void The_list_keeps_the_newest_100_entries_with_the_newest_first()
    {
        var data = new DebugDataCollection();

        for (var i = 0; i < 101; i++) { data.AddEntry(new DebugDataModel { AnalogDataCount = i }); }

        Assert.Equal(Enumerable.Range(1, 100).Reverse(), data.Entries.Select(entry => entry.AnalogDataCount));
        Assert.Same(data.Entries[0], data.LatestEntry);
    }
}

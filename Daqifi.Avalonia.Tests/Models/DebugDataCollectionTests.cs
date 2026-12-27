using System.Collections.Specialized;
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
        ui.RunPosted();
        data.Clear();

        Assert.Equal([true, true], changesOnUiThread);
        Assert.Null(data.LatestEntry);
    }

    [Fact]
    public void The_list_keeps_the_newest_100_entries_with_the_newest_first()
    {
        var data = new DebugDataCollection();

        AddEntries(data, 0, 101);

        Assert.Equal(Newest100Of(101), Shown(data));
        Assert.Same(data.Entries[0], data.LatestEntry);
    }

    [Fact]
    public void A_ui_thread_that_stops_does_not_hold_the_device_thread_and_then_shows_the_newest_entries()
    {
        var ui = new TestUiThread();
        var data = new DebugDataCollection { UiThread = ui };
        var added = 0;
        var latestChanges = 0;
        data.Entries.CollectionChanged += (_, e) => added += e.Action == NotifyCollectionChangedAction.Add ? 1 : 0;
        data.PropertyChanged += (_, e) => latestChanges += e.PropertyName == nameof(data.LatestEntry) ? 1 : 0;

        AddEntries(data, 0, 250);

        Assert.Empty(data.Entries);
        Assert.Equal((0, 1), (ui.PostedCount, ui.PostedInBackgroundCount));

        ui.RunPosted();

        Assert.Equal(Newest100Of(250), Shown(data));
        Assert.Same(data.Entries[0], data.LatestEntry);

        // Only the entries that the list keeps waited for the UI thread.
        Assert.Equal((100, 1), (added, latestChanges));

        AddEntries(data, 250, 1);
        ui.RunPosted();

        Assert.Equal(Newest100Of(251), Shown(data));
    }

    [Fact]
    public void A_clear_also_removes_the_entries_that_wait_for_the_ui_thread()
    {
        var ui = new TestUiThread();
        var data = new DebugDataCollection { UiThread = ui };
        AddEntries(data, 0, 3);

        data.Clear();
        ui.RunPosted();

        Assert.Empty(data.Entries);
        Assert.Null(data.LatestEntry);
    }

    [Fact]
    public async Task Entries_of_several_devices_at_the_same_time_are_shown_in_the_order_of_each_device()
    {
        const int Devices = 4, EntriesOfEach = 2000;
        var ui = new TestUiThread();
        var data = new DebugDataCollection { UiThread = ui };

        var devices = Enumerable.Range(0, Devices).Select(device => Task.Run(() =>
        {
            for (var i = 0; i < EntriesOfEach; i++)
            {
                data.AddEntry(new DebugDataModel { DeviceId = $"{device}", AnalogDataCount = i });
            }
        })).ToArray();
        var allRead = Task.WhenAll(devices);
        while (!allRead.IsCompleted) { ui.RunPosted(); }
        await allRead;
        ui.RunPosted();

        Assert.Equal(100, data.Entries.Count);
        Assert.Equal(EntriesOfEach - 1, data.LatestEntry!.AnalogDataCount);
        Assert.All(data.Entries.GroupBy(entry => entry.DeviceId), device =>
            Assert.Equal(Enumerable.Range(0, device.Count()).Select(i => EntriesOfEach - 1 - i),
                         device.Select(entry => entry.AnalogDataCount)));
    }

    private static void AddEntries(DebugDataCollection data, int first, int count)
    {
        for (var i = first; i < first + count; i++) { data.AddEntry(new DebugDataModel { AnalogDataCount = i }); }
    }

    private static IEnumerable<int> Newest100Of(int count) => Enumerable.Range(count - 100, 100).Reverse();

    private static IEnumerable<int> Shown(DebugDataCollection data) => data.Entries.Select(entry => entry.AnalogDataCount);
}

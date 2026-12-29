using System.Collections.Specialized;
using Daqifi.Avalonia.Tests.Views;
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
        var clock = new ManualClock();
        var data = new DebugDataCollection { Clock = clock };

        for (var i = 0; i < 101; i++)
        {
            AddEntries(data, i, 1);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(Newest100Of(101), Shown(data));
        Assert.Same(data.Entries[0], data.LatestEntry);
    }

    [Fact]
    public void A_ui_thread_that_stops_does_not_hold_the_device_thread_and_then_shows_the_newest_entries()
    {
        var ui = new TestUiThread();
        var clock = new ManualClock();
        var data = new DebugDataCollection { UiThread = ui, Clock = clock };
        var listChanges = new List<NotifyCollectionChangedAction>();
        var latestChanges = 0;
        data.Entries.CollectionChanged += (_, e) => listChanges.Add(e.Action);
        data.PropertyChanged += (_, e) => latestChanges += e.PropertyName == nameof(data.LatestEntry) ? 1 : 0;

        AddEntries(data, 0, 250);

        Assert.Empty(data.Entries);
        Assert.Equal((0, 1), (ui.PostedCount, ui.PostedInBackgroundCount));

        ui.RunPosted();

        Assert.Equal(Newest100Of(250), Shown(data));
        Assert.Same(data.Entries[0], data.LatestEntry);

        // The grid lays out its rows once, not once for each entry.
        Assert.Equal([NotifyCollectionChangedAction.Reset], listChanges);
        Assert.Equal(1, latestChanges);

        clock.Advance(TimeSpan.FromSeconds(1));
        AddEntries(data, 250, 1);
        ui.RunPosted();

        Assert.Equal(Newest100Of(251), Shown(data));
    }

    [Fact]
    public async Task Entries_that_come_soon_after_an_update_wait_and_then_come_together()
    {
        var ui = new TestUiThread();
        var clock = new ManualClock();
        var data = new DebugDataCollection { UiThread = ui, Clock = clock };
        AddEntries(data, 0, 1);
        ui.RunPosted();
        var updates = 0;
        data.Entries.CollectionChanged += (_, _) => updates++;

        for (var i = 1; i < 20; i++)
        {
            AddEntries(data, i, 1);
            ui.RunPosted();
        }

        Assert.Equal((1, 0), (data.Entries.Count, updates));

        clock.Advance(TimeSpan.FromSeconds(1));
        clock.FireDueTimers();
        await Eventually.True(() =>
        {
            ui.RunPosted();
            return data.Entries.Count == 20;
        });

        Assert.Equal(1, updates);
    }

    [Fact]
    public async Task An_entry_that_comes_while_the_view_updates_waits_too()
    {
        var ui = new TestUiThread();
        var clock = new ManualClock();
        var data = new DebugDataCollection { UiThread = ui, Clock = clock };
        var updates = 0;
        data.Entries.CollectionChanged += (_, _) =>
        {
            if (++updates == 1) { Task.Run(() => AddEntries(data, 1, 1)).GetAwaiter().GetResult(); }
        };
        AddEntries(data, 0, 1);

        ui.RunPosted();
        ui.RunPosted();

        Assert.Equal((1, 1), (data.Entries.Count, updates));

        clock.Advance(TimeSpan.FromSeconds(1));
        clock.FireDueTimers();
        await Eventually.True(() =>
        {
            ui.RunPosted();
            return data.Entries.Count == 2;
        });

        Assert.Equal(2, updates);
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
        await Eventually.True(() =>
        {
            ui.RunPosted();
            return data.LatestEntry?.AnalogDataCount == EntriesOfEach - 1;
        });

        Assert.Equal(100, data.Entries.Count);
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

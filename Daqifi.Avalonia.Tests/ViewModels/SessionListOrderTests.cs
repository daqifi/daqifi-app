using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// The desktop Logged Data list, newest first (#1225). Before, it listed the oldest session at the
/// top, so after about 12 recordings the recording just made was below the visible part of the list.
/// <see cref="LoggingSessionListViewModel.ShowNewestFirst"/> keeps the list in that order one change
/// at a time: a reset would make the ListBox lose its selection and scroll to the top.
/// </summary>
public class SessionListOrderTests
{
    private static readonly DateTime Start = new(2026, 12, 20, 9, 0, 0, DateTimeKind.Local);

    private static LoggingSession Take(int id, int minutes) =>
        new(id, $"Session {id}") { SessionStart = Start.AddMinutes(minutes) };

    /// <summary>A shown list and a record of each change made to it.</summary>
    private static (ObservableCollection<LoggingSession> Shown, List<NotifyCollectionChangedEventArgs> Changes) Shown(
        IEnumerable<LoggingSession> sessions)
    {
        var shown = new ObservableCollection<LoggingSession>();
        LoggingSessionListViewModel.ShowNewestFirst(shown, sessions);
        var changes = new List<NotifyCollectionChangedEventArgs>();
        shown.CollectionChanged += (_, e) => changes.Add(e);
        return (shown, changes);
    }

    [Fact]
    public void The_loaded_sessions_are_shown_newest_first()
    {
        LoggingSession one = Take(1, 0), two = Take(2, 10), three = Take(3, 10), four = Take(4, 5);

        var (shown, _) = Shown([one, two, three, four]);

        // The latest start first; of two with the same start, the one stored last.
        Assert.Equal([three, two, four, one], shown);
    }

    [Fact]
    public void A_recording_added_after_the_load_is_inserted_as_the_top_row()
    {
        List<LoggingSession> sessions = [Take(1, 0), Take(2, 5), Take(3, 10)];
        var (shown, changes) = Shown(sessions);
        var newest = Take(4, 15);

        sessions.Add(newest);
        LoggingSessionListViewModel.ShowNewestFirst(shown, sessions);

        Assert.Same(newest, shown[0]);
        var change = Assert.Single(changes);
        Assert.Equal(NotifyCollectionChangedAction.Add, change.Action);
        Assert.Equal(0, change.NewStartingIndex);
    }

    /// <summary>An SD-card import keeps the start of its log, so a log from three days ago goes under
    /// the recordings made since then, as on the phone.</summary>
    [Fact]
    public void An_import_of_an_older_log_is_inserted_at_the_place_of_its_start()
    {
        LoggingSession one = Take(1, 0), two = Take(2, 5);
        List<LoggingSession> sessions = [one, two];
        var (shown, changes) = Shown(sessions);
        var import = new LoggingSession(3, "SD Import - old log") { SessionStart = Start.AddDays(-3) };

        sessions.Add(import);
        LoggingSessionListViewModel.ShowNewestFirst(shown, sessions);

        Assert.Equal([two, one, import], shown);
        Assert.Equal(NotifyCollectionChangedAction.Add, Assert.Single(changes).Action);
    }

    [Fact]
    public void A_delete_removes_only_that_row()
    {
        LoggingSession one = Take(1, 0), two = Take(2, 5), three = Take(3, 10);
        List<LoggingSession> sessions = [one, two, three];
        var (shown, changes) = Shown(sessions);

        sessions.Remove(two);
        LoggingSessionListViewModel.ShowNewestFirst(shown, sessions);

        Assert.Equal([three, one], shown);
        var change = Assert.Single(changes);
        Assert.Equal(NotifyCollectionChangedAction.Remove, change.Action);
        Assert.Equal(1, change.OldStartingIndex);
    }

    /// <summary>A reload of a session another writer changed (#353) gives a new object with the
    /// same ID. It takes the place of the old one.</summary>
    [Fact]
    public void A_session_replaced_by_a_new_object_keeps_its_place()
    {
        LoggingSession one = Take(1, 0), two = Take(2, 5), three = Take(3, 10);
        List<LoggingSession> sessions = [one, two, three];
        var (shown, _) = Shown(sessions);
        var reloaded = Take(2, 5);

        sessions[1] = reloaded;
        LoggingSessionListViewModel.ShowNewestFirst(shown, sessions);

        Assert.Equal([three, reloaded, one], shown);
    }

    [Fact]
    public void No_change_to_the_sessions_makes_no_change_to_the_list()
    {
        List<LoggingSession> sessions = [Take(1, 0), Take(2, 5)];
        var (shown, changes) = Shown(sessions);

        LoggingSessionListViewModel.ShowNewestFirst(shown, sessions);

        Assert.Empty(changes);
    }

    [Fact]
    public void Delete_all_clears_the_list()
    {
        var (shown, changes) = Shown([Take(1, 0), Take(2, 5)]);

        LoggingSessionListViewModel.ShowNewestFirst(shown, []);

        Assert.Empty(shown);
        Assert.Equal(NotifyCollectionChangedAction.Reset, Assert.Single(changes).Action);
    }
}

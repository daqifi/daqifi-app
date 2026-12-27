using System.Globalization;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// The search box above the Logged Data session list, and the one date format the list, the open
/// session's header, the mobile list and the search share. Before, the list had no search, so a lab
/// that logs many runs scrolled for the one it wanted, and every date was "M/d/yyyy h:mm tt" in
/// every locale.
/// </summary>
/// <remarks>
/// What the keys do in the real pane (Enter, Delete, F2, the search box's Escape and Down) is
/// HeadlessBench's <c>--scripted session-list-keys</c> (row LOGGED-KEYS), which CI runs: this project
/// constructs no control.
/// </remarks>
public class SessionSearchTests
{
    private static readonly DateTime Start = new(2026, 11, 20, 9, 5, 0, DateTimeKind.Local);

    private static readonly LoggingSession Pump = new(1, "Pump test") { SessionStart = Start };
    private static readonly LoggingSession Kiln = new(2, "Kiln ramp") { SessionStart = Start.AddDays(3) };
    private static readonly LoggingSession Tank = new(3, "TANK 4 overnight") { SessionStart = Start.AddMonths(1) };
    private static readonly LoggingSession[] All = [Pump, Kiln, Tank];

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Blank_text_shows_every_session_in_list_order(string? text) =>
        Assert.Equal(All, LoggingSessionListViewModel.FilterSessions(All, text));

    [Theory]
    [InlineData("kiln", 2)]
    [InlineData("KILN", 2)]
    [InlineData("tank 4", 3)]
    [InlineData("  ramp  ", 2)]
    public void Text_matches_the_name_ignoring_case_and_surrounding_spaces(string text, int expectedId) =>
        Assert.Equal([expectedId], LoggingSessionListViewModel.FilterSessions(All, text).Select(s => s.ID));

    /// <summary>The matches keep the order of the list they came from (newest first, in the app), not
    /// an order of their own.</summary>
    [Fact]
    public void Text_that_is_in_several_names_keeps_the_list_order()
    {
        using var _ = new CultureScope("de-DE");

        Assert.Equal([3, 2], LoggingSessionListViewModel.FilterSessions([Tank, Pump, Kiln], "n").Select(s => s.ID));
    }

    [Fact]
    public void Text_in_no_name_and_no_date_matches_nothing() =>
        Assert.Empty(LoggingSessionListViewModel.FilterSessions(All, "furnace"));

    /// <summary>The date the user searches for is the date the row shows, so it follows the locale:
    /// "11/23/2026" finds the Kiln run in en-US, "23.11.2026" finds it in de-DE, and neither finds
    /// it in the other locale.</summary>
    [Theory]
    [InlineData("en-US", "11/23/2026", "23.11.2026")]
    [InlineData("de-DE", "23.11.2026", "11/23/2026")]
    public void Text_matches_the_start_date_as_the_locale_writes_it(string culture, string shown, string foreign)
    {
        using var _ = new CultureScope(culture);

        Assert.Equal([2], LoggingSessionListViewModel.FilterSessions(All, shown).Select(s => s.ID));
        Assert.Empty(LoggingSessionListViewModel.FilterSessions(All, foreign));
    }

    [Fact]
    public void Text_matches_the_start_time_too()
    {
        using var _ = new CultureScope("de-DE");

        Assert.Equal(All, LoggingSessionListViewModel.FilterSessions(All, "09:05"));
    }

    /// <summary>One string, in the user's locale: short date and short time. Before, the desktop
    /// list wrote "11/20/2026 9:05 AM" for a German user too.</summary>
    [Theory]
    [InlineData("de-DE", "20.11.2026 09:05")]
    [InlineData("en-GB", "20/11/2026 09:05")]
    public void The_start_is_shown_as_the_locale_writes_a_short_date_and_time(string culture, string expected)
    {
        using var _ = new CultureScope(culture);

        Assert.Equal(expected, Pump.SessionStartDisplay);
    }

    [Fact]
    public void The_screen_reader_summary_says_the_same_date_the_row_shows()
    {
        using var _ = new CultureScope("de-DE");

        Assert.Contains(Pump.SessionStartDisplay, Pump.AccessibilitySummary, StringComparison.Ordinal);
    }

    /// <summary>A culture for the current thread only, put back afterwards.</summary>
    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo _culture = CultureInfo.CurrentCulture;

        public CultureScope(string name) => CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);

        public void Dispose() => CultureInfo.CurrentCulture = _culture;
    }
}

/// <summary>
/// The view model half of the search: what the session list binds. Read-only against the shared
/// session list, which other tests in the app host fill.
/// </summary>
[Collection(AppHostCollection.Name)]
public class SessionSearchViewModelTests
{
    private static DaqifiViewModel NewViewModel()
    {
        Daqifi.Desktop.App.InitializeMobile();
        return new DaqifiViewModel(new NullDialogService());
    }

    /// <summary>
    /// A blank box lists every session newest first (#1225), and always in the same live collection:
    /// a new copy on each change would make the ListBox reset its selection. Clearing a search must
    /// give that same collection back.
    /// </summary>
    [Fact]
    public void A_blank_search_lists_one_live_collection_newest_first_and_clearing_a_search_gives_it_back()
    {
        var vm = NewViewModel();
        var blank = vm.LoggedData.VisibleLoggingSessions;
        Assert.Equal(LoggingSessionListViewModel.SortNewestFirst(vm.LoggedData.LoggingSessions), blank);

        vm.LoggedData.SessionSearchText = "no session is called this";
        Assert.NotSame(blank, vm.LoggedData.VisibleLoggingSessions);

        vm.LoggedData.ClearSessionSearchCommand.Execute(null);
        Assert.Equal(string.Empty, vm.LoggedData.SessionSearchText);
        Assert.Same(blank, vm.LoggedData.VisibleLoggingSessions);
        Assert.False(vm.LoggedData.HasNoSessionSearchMatches);
    }

    /// <summary>
    /// The desktop list showed the oldest session at the top, and the recording just made under all
    /// the others (#1225). It and its search results are now newest first, as on the phone; an SD
    /// import keeps the start of its log. The sessions go in the shared list for this test only.
    /// </summary>
    [Fact]
    public void The_list_and_a_search_show_the_newest_session_first()
    {
        var vm = NewViewModel();
        var start = new DateTime(2026, 12, 20, 9, 0, 0, DateTimeKind.Local);
        var take1 = new LoggingSession(int.MaxValue - 12, "Order check take 1") { SessionStart = start };
        var take2 = new LoggingSession(int.MaxValue - 11, "Order check take 2") { SessionStart = start.AddMinutes(5) };
        var import = new LoggingSession(int.MaxValue - 10, "Order check SD import") { SessionStart = start.AddDays(-3) };
        LoggingSession[] added = [take1, take2, import];
        foreach (var session in added)
        {
            vm.LoggedData.LoggingSessions.Add(session);
        }

        try
        {
            vm.LoggedData.SessionSearchText = "order check";
            Assert.Equal([take2, take1, import], vm.LoggedData.VisibleLoggingSessions);

            vm.LoggedData.SessionSearchText = string.Empty;
            Assert.Equal([take2, take1, import], vm.LoggedData.VisibleLoggingSessions.Where(added.Contains));
        }
        finally
        {
            foreach (var session in added)
            {
                vm.LoggedData.LoggingSessions.Remove(session);
            }
        }
    }

    [Fact]
    public void A_search_that_matches_nothing_says_what_was_searched_for()
    {
        var vm = NewViewModel();
        var changed = new List<string?>();
        vm.LoggedData.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        vm.LoggedData.SessionSearchText = "  no session is called this ";

        Assert.Empty(vm.LoggedData.VisibleLoggingSessions);
        Assert.Equal("No sessions match 'no session is called this'", vm.LoggedData.SessionSearchNoMatchText);
        // Only with sessions to search: with none, the pane's own "NO SESSIONS" state shows instead.
        Assert.Equal(vm.LoggedData.HasLoggingSessions, vm.LoggedData.HasNoSessionSearchMatches);
        Assert.Contains(nameof(LoggedDataViewModel.VisibleLoggingSessions), changed);
        Assert.Contains(nameof(LoggedDataViewModel.HasNoSessionSearchMatches), changed);
    }
}

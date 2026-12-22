using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Models;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #1305: the notification count covered the end of the word NOTIFICATIONS in the phone's top
/// bar. The capture harness check <c>notification-badge-clear</c> measures the bar; these pin its rules.
/// </summary>
public class MobileNotificationBadgeTests
{
    [Theory]
    [InlineData(1, "1")]
    [InlineData(12, "12")]
    [InlineData(99, "99")]
    [InlineData(100, "99+")]
    public void The_badge_shows_two_digits_at_most(int count, string badge)
    {
        var viewModel = new MobileNotificationsViewModel();
        var raised = 0;
        viewModel.PropertyChanged += (_, e) => raised += e.PropertyName == nameof(viewModel.BadgeText) ? 1 : 0;

        // The list directly: Add goes through the dispatcher, which the test project does not pump.
        for (var i = 0; i < count; i++) { viewModel.NotificationList.Add(new Notifications { Message = $"{i}" }); }

        Assert.Equal(badge, viewModel.BadgeText);
        Assert.Equal(count, raised);
    }

    [Theory]
    [InlineData(384, 1.0, false)]  // the usual phone keeps the roomy bar
    [InlineData(326, 1.0, false)]
    [InlineData(320, 1.0, true)]   // a "99+" badge needs 324 px
    [InlineData(360, 1.3, true)]   // the words and the space left 2 px for a badge
    [InlineData(326, 1.3, true)]   // HELP was cut with no badge
    [InlineData(820, 1.3, false)]  // landscape
    public void The_top_bar_is_compact_only_when_the_words_and_a_badge_do_not_fit(
        double width, double scale, bool compact) =>
        Assert.Equal(compact, MobileMainView.CompactsTopBar(width, scale));

    [Theory]
    [InlineData(320, 1.0, false)]
    [InlineData(320, 1.3, false)]  // the smallest phone at the largest text keeps its words
    [InlineData(300, 1.0, false)]
    [InlineData(300, 1.3, true)]   // small split-screen and pop-up windows: HELP was off the screen
    [InlineData(260, 1.0, true)]
    [InlineData(250, 1.0, true)]
    public void The_top_bar_shows_only_icons_when_the_compact_words_do_not_fit(
        double width, double scale, bool iconsOnly) =>
        Assert.Equal(iconsOnly, MobileMainView.ShowsTopBarIconsOnly(width, scale));
}

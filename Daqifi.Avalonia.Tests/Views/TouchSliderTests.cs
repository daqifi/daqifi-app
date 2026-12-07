using System.Xml.Linq;
using Avalonia;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Models;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #915: on the phone, a vertical swipe that started on the Profiles drawer's FREQ slider
/// scrolled the drawer and also changed the saved profile from 10 to 50 Hz.
///
/// <para>
/// The first half drives <see cref="TouchSliderGesture"/>, the decision <see cref="TouchSlider"/>
/// makes for each touch, and writes to a real <see cref="ProfileDevice"/> only when the gesture says
/// the slider value must move, the way the slider does. The track is 300 px wide and holds the ten
/// stops of a 1000 Hz profile, so 10 Hz is at x = 100 and 50 Hz is at x = 167. The second half reads
/// the phone views: this test project cannot host an Avalonia control (no lifetime), so the
/// sliders that must use the behaviour are guarded as markup.
/// </para>
/// </summary>
public sealed class TouchSliderTests
{
    private const double TrackWidth = 300;
    private const double LockDistance = 5;

    private static ProfileDevice TenHertzProfile() => new() { SamplingFrequency = 10 };

    /// <summary>
    /// Plays one touch on the FREQ slider of <paramref name="device"/>: down at the first point,
    /// moves through the rest, and lifts at the last.
    /// </summary>
    private static void Touch(ProfileDevice device, params Point[] path)
    {
        var gesture = new TouchSliderGesture(null, path[0], LockDistance);
        foreach (var point in path.Skip(1))
        {
            if (gesture.Move(point)) { SetSliderAt(device, point); }
        }

        if (gesture.Release()) { SetSliderAt(device, path[^1]); }
    }

    private static void SetSliderAt(ProfileDevice device, Point point)
    {
        var raw = Math.Clamp(point.X / TrackWidth, 0, 1) * device.SamplingFrequencySliderMaximum;
        device.SamplingFrequencySliderPosition = (int)TouchSlider.ValueAt(raw, 0, 1, snapToTick: true);
    }

    [Fact]
    public void A_vertical_swipe_that_starts_on_the_slider_does_not_change_the_rate()
    {
        var device = TenHertzProfile();

        // The swipe of the field report: it starts over the 50 Hz stop and drifts sideways a little.
        Touch(device, new Point(167, 20), new Point(169, 24), new Point(171, 40), new Point(174, 120), new Point(176, 300));

        Assert.Equal(10, device.SamplingFrequency);
    }

    [Fact]
    public void A_horizontal_drag_changes_the_rate()
    {
        var device = TenHertzProfile();

        Touch(device, new Point(100, 20), new Point(110, 21), new Point(140, 22), new Point(167, 22));

        Assert.Equal(50, device.SamplingFrequency);
    }

    [Fact]
    public void A_diagonal_swipe_scrolls_and_does_not_change_the_rate()
    {
        var device = TenHertzProfile();

        Touch(device, new Point(100, 20), new Point(130, 50), new Point(200, 120));

        Assert.Equal(10, device.SamplingFrequency);
    }

    [Fact]
    public void A_swipe_that_turns_sideways_after_it_scrolls_does_not_change_the_rate()
    {
        var device = TenHertzProfile();

        Touch(device, new Point(100, 20), new Point(101, 40), new Point(250, 45));

        Assert.Equal(10, device.SamplingFrequency);
    }

    [Fact]
    public void A_drag_that_turns_vertical_keeps_moving_the_slider()
    {
        var device = TenHertzProfile();

        Touch(device, new Point(100, 20), new Point(120, 21), new Point(167, 90));

        Assert.Equal(50, device.SamplingFrequency);
    }

    [Fact]
    public void A_tap_on_the_track_moves_the_slider_to_the_tap()
    {
        var device = TenHertzProfile();

        Touch(device, new Point(167, 20), new Point(168, 22));

        Assert.Equal(50, device.SamplingFrequency);
    }

    [Fact]
    public void A_touch_that_has_not_moved_past_the_lock_distance_moves_nothing()
    {
        var gesture = new TouchSliderGesture(null, new Point(100, 20), LockDistance);

        Assert.False(gesture.Move(new Point(104, 24)));
        Assert.Equal(TouchSliderIntent.Undecided, gesture.Intent);
    }

    [Theory]
    [InlineData(3.4, 0, 1, true, 3)]
    [InlineData(3.6, 0, 1, true, 4)]
    [InlineData(3.6, 0, 1, false, 3.6)]
    [InlineData(7.4, 1, 2, true, 7)]
    [InlineData(3.6, 0, 0, true, 3.6)]
    public void The_value_snaps_to_a_tick_only_when_the_slider_snaps(
        double raw, double minimum, double tick, bool snap, double expected) =>
        Assert.Equal(expected, TouchSlider.ValueAt(raw, minimum, tick, snap), 6);

    /// <summary>
    /// Every slider on a phone page that scrolls must decide the direction first: both FREQ sliders
    /// in the Profiles drawer (the edit card and the new-profile form), and the PWM duty-cycle
    /// slider in the Channels pane, where a swipe changed the duty cycle of a live output.
    /// </summary>
    [Theory]
    [InlineData("Daqifi.Avalonia/Views/Mobile/ProfilesMobileView.axaml", 2)]
    [InlineData("Daqifi.Avalonia/Views/Mobile/ChannelsMobileView.axaml", 1)]
    public void Every_slider_in_a_scrolling_phone_view_is_scroll_safe(string view, int sliderCount)
    {
        var root = XDocument.Parse(BindingFacts.Source(view)).Root!;
        XNamespace avalonia = "https://github.com/avaloniaui";
        Assert.Equal("using:Daqifi.Avalonia.Views.Mobile", root.Attribute(XNamespace.Xmlns + "mobile")?.Value);
        XNamespace mobile = "using:Daqifi.Avalonia.Views.Mobile";

        var sliders = root.Descendants(avalonia + "Slider").ToList();

        Assert.Equal(sliderCount, sliders.Count);
        Assert.All(sliders, slider => Assert.Equal("True", slider.Attribute(mobile + "TouchSlider.ScrollSafe")?.Value));
    }
}

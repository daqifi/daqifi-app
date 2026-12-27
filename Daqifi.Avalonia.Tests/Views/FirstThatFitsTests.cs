using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Daqifi.Avalonia.Views;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// The stream button's label in the smallest pop-up windows (review of PR #1310): the full label
/// where it fits, or one word.
/// </summary>
public class FirstThatFitsTests
{
    [Theory]
    [InlineData(200, 120, 0)]
    [InlineData(120, 120, 0)]
    [InlineData(119, 0, 40)]
    [InlineData(20, 0, 20)]   // nothing fits: the last one shows
    public void Only_the_first_child_that_fits_gets_a_size(double available, double full, double brief)
    {
        var first = new Border { Child = new Border { Width = 120, Height = 16 } };
        var last = new Border { Child = new Border { Width = 40, Height = 16 } };
        var panel = new FirstThatFits { Children = { first, last } };

        panel.Measure(new Size(available, 50));
        panel.Arrange(new Rect(panel.DesiredSize));

        Assert.Equal((full, brief), (first.Bounds.Width, last.Bounds.Width));
    }

    [Theory]
    [InlineData("Stop recording", "STOP")]
    [InlineData("Start logging to device", "START")]
    [InlineData("Starting…", "STARTING…")]
    [InlineData(null, "")]
    public void The_short_label_is_the_first_word(string? label, string expected) =>
        Assert.Equal(expected, MobileShellView.FirstWordInCapitals.Convert(
            label, typeof(string), null, CultureInfo.InvariantCulture));
}

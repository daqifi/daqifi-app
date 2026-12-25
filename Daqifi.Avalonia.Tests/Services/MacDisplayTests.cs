using Daqifi.Avalonia.Services;
using Xunit;

namespace Daqifi.Avalonia.Tests.Services;

/// <summary>The wait at the start of the app while no display is on (#1458).</summary>
public class MacDisplayTests
{
    [Fact]
    public void With_a_display_on_the_app_starts_at_once_and_says_nothing() =>
        Assert.Empty(Run(offFor: 0));

    [Fact]
    public void With_no_display_on_it_says_so_once_and_waits_until_one_is_on() =>
        Assert.Equal(["DAQiFi: no display is on. The app starts when a display is on.", "wait", "wait", "wait"], Run(offFor: 3));

    private static List<string> Run(int offFor)
    {
        var did = new List<string>();
        MacDisplay.WaitUntilOn(
            isOn: () => offFor == 0,
            wait: () => { offFor--; did.Add("wait"); },
            say: did.Add);
        return did;
    }
}

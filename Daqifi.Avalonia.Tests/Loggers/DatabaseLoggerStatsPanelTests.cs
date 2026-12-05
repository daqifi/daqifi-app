using Daqifi.Desktop.Logger;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// The VISIBLE RANGE card under the Logged Data plot starts closed when the plot area is short
/// (#771 review), and the person's own open or close wins over that default.
/// </summary>
public sealed class DatabaseLoggerStatsPanelTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "stats-panel-" + Guid.NewGuid().ToString("N"));

    public DatabaseLoggerStatsPanelTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private DatabaseLogger Logger() => new(TestDatabase.Contexts(Path.Combine(_directory, "DAQiFiDatabase.db")));

    [Fact]
    public void Before_a_choice_the_card_follows_the_plot_area_height()
    {
        using var logger = Logger();
        Assert.True(logger.IsStatsPanelVisible);

        logger.FitStatsPanelToPlotArea(plotAreaIsShort: true);
        Assert.False(logger.IsStatsPanelVisible);

        logger.FitStatsPanelToPlotArea(plotAreaIsShort: false);
        Assert.True(logger.IsStatsPanelVisible);
    }

    [Fact]
    public void A_card_opened_on_a_short_plot_area_stays_open()
    {
        using var logger = Logger();
        logger.FitStatsPanelToPlotArea(plotAreaIsShort: true);

        logger.ToggleStatsPanelCommand.Execute(null);
        logger.FitStatsPanelToPlotArea(plotAreaIsShort: true);

        Assert.True(logger.IsStatsPanelVisible);
    }

    [Fact]
    public void A_card_closed_on_a_tall_plot_area_stays_closed()
    {
        using var logger = Logger();

        logger.ToggleStatsPanelCommand.Execute(null);
        logger.FitStatsPanelToPlotArea(plotAreaIsShort: false);

        Assert.False(logger.IsStatsPanelVisible);
    }
}

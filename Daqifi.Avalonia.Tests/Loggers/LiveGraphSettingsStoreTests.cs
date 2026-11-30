using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Desktop.Logger;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// Pins that the Live Graph's window, grid-line and Y-axis-decimals choices survive a restart
/// (issue #499), and that a missing or damaged settings file falls back to the defaults instead of
/// failing. Each test gets its own temp directory, so none depends on <c>DAQIFI_DATA_DIR</c>.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class LiveGraphSettingsStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "daqifi-live-graph-settings-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;

    public LiveGraphSettingsStoreTests()
    {
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, LiveGraphSettingsStore.FILE_NAME);
        Daqifi.Desktop.App.InitializeMobile();
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void Saved_settings_load_back_unchanged()
    {
        var saved = new LiveGraphSettings(WindowSeconds: 30, Precision: 7, MajorXGrid: false, MinorXGrid: true, MajorYGrid: false, MinorYGrid: true);
        new LiveGraphSettingsStore(_path).Save(saved);

        Assert.Equal(saved, new LiveGraphSettingsStore(_path).Load());
    }

    [Fact]
    public void A_missing_file_gives_the_defaults() =>
        Assert.Equal(new LiveGraphSettings(), new LiveGraphSettingsStore(_path).Load());

    [Fact]
    public void Bad_lines_fall_back_to_the_default_for_that_setting_only()
    {
        File.WriteAllText(_path, "window=7\nprecision=99\nmajorXGrid=maybe\nminorYGrid=True\nnot a setting\n");

        var loaded = new LiveGraphSettingsStore(_path).Load();

        Assert.Equal(new LiveGraphSettings(WindowSeconds: 0, Precision: LiveGraphSettings.MAX_PRECISION, MinorYGrid: true), loaded);
    }

    [Fact]
    public void The_plot_keeps_its_settings_from_one_run_to_the_next()
    {
        var store = new LiveGraphSettingsStore(_path);
        var firstRun = new PlotLogger(store)
        {
            TimeWindow = LiveGraphWindow.FromSeconds(10),
            Precision = 2,
            ShowingMajorXAxisGrid = false,
            ShowingMinorYAxisGrid = true
        };

        var nextRun = new PlotLogger(store);

        Assert.Equal(firstRun.TimeWindow, nextRun.TimeWindow);
        Assert.Equal(2, nextRun.Precision);
        Assert.False(nextRun.ShowingMajorXAxisGrid);
        Assert.False(nextRun.ShowingMinorXAxisGrid);
        Assert.True(nextRun.ShowingMajorYAxisGrid);
        Assert.True(nextRun.ShowingMinorYAxisGrid);
    }

    [Fact]
    public void A_new_install_shows_the_minor_grid_lines_off_and_writes_nothing()
    {
        var plotter = new PlotLogger(new LiveGraphSettingsStore(_path));

        Assert.Equal(LiveGraphWindow.Auto, plotter.TimeWindow);
        Assert.Equal(4, plotter.Precision);
        Assert.True(plotter.ShowingMajorXAxisGrid);
        Assert.False(plotter.ShowingMinorXAxisGrid);
        Assert.True(plotter.ShowingMajorYAxisGrid);
        Assert.False(plotter.ShowingMinorYAxisGrid);

        // Applying the loaded values is not a change, so nothing is saved until the user changes one.
        Assert.False(File.Exists(_path));
    }
}

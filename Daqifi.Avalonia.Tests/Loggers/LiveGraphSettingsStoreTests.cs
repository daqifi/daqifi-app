using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Desktop.Helpers;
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
        var saved = new LiveGraphSettings(WindowSeconds: 300, TimeLabels: TimeLabelMode.Clock, Display: LiveGraphDisplayMode.Sweep, Precision: 7, MajorXGrid: false, MinorXGrid: true, MajorYGrid: false, MinorYGrid: true);
        new LiveGraphSettingsStore(_path).Save(saved);

        Assert.Equal(saved, new LiveGraphSettingsStore(_path).Load());
    }

    /// <summary>A file saved by #736, before the labels and mode settings, keeps its window and gets the default labels and mode.</summary>
    [Fact]
    public void A_file_from_before_the_labels_setting_keeps_its_window()
    {
        File.WriteAllText(_path, "window=0\nprecision=4\n");

        var loaded = new LiveGraphSettingsStore(_path).Load();

        Assert.Equal(new LiveGraphSettings(WindowSeconds: 0, TimeLabels: TimeLabelMode.TimeAgo), loaded);
    }

    [Fact]
    public void A_missing_file_gives_the_defaults() =>
        Assert.Equal(new LiveGraphSettings(), new LiveGraphSettingsStore(_path).Load());

    [Fact]
    public void Bad_lines_fall_back_to_the_default_for_that_setting_only()
    {
        File.WriteAllText(_path, "window=7\nlabels=Sundial\nmode=Wipe\nprecision=99\nmajorXGrid=maybe\nminorYGrid=True\nnot a setting\n");

        var loaded = new LiveGraphSettingsStore(_path).Load();

        Assert.Equal(new LiveGraphSettings(Precision: LiveGraphSettings.MAX_PRECISION, MinorYGrid: true), loaded);
        Assert.Equal(10, loaded.WindowSeconds);
        Assert.Equal(TimeLabelMode.TimeAgo, loaded.TimeLabels);
        Assert.Equal(LiveGraphDisplayMode.Strip, loaded.Display);
    }

    /// <summary>A number names no label mode, even one that happens to be an enum value.</summary>
    [Theory]
    [InlineData("labels=2")]
    [InlineData("labels=7")]
    [InlineData("mode=1")]
    public void A_number_for_the_labels_or_the_mode_falls_back_to_the_default(string line)
    {
        File.WriteAllText(_path, line + "\n");

        var loaded = new LiveGraphSettingsStore(_path).Load();
        Assert.Equal(TimeLabelMode.TimeAgo, loaded.TimeLabels);
        Assert.Equal(LiveGraphDisplayMode.Strip, loaded.Display);
    }

    [Fact]
    public void The_plot_keeps_its_settings_from_one_run_to_the_next()
    {
        var store = new LiveGraphSettingsStore(_path);
        var firstRun = new PlotLogger(store)
        {
            TimeWindow = LiveGraphWindow.FromSeconds(300),
            TimeLabels = LiveGraphTimeLabels.From(TimeLabelMode.Clock),
            Display = LiveGraphDisplay.From(LiveGraphDisplayMode.Sweep),
            Precision = 2,
            ShowingMajorXAxisGrid = false,
            ShowingMinorYAxisGrid = true
        };

        var nextRun = new PlotLogger(store);

        Assert.Equal(firstRun.TimeWindow, nextRun.TimeWindow);
        Assert.Equal(300, nextRun.TimeWindow.Seconds);
        Assert.Equal(TimeLabelMode.Clock, nextRun.TimeLabels.Mode);
        Assert.True(nextRun.IsSweep);
        Assert.Equal(2, nextRun.Precision);
        Assert.False(nextRun.ShowingMajorXAxisGrid);
        Assert.False(nextRun.ShowingMinorXAxisGrid);
        Assert.True(nextRun.ShowingMajorYAxisGrid);
        Assert.True(nextRun.ShowingMinorYAxisGrid);
    }

    [Fact]
    public void A_new_install_shows_strip_a_10_s_window_time_ago_labels_and_the_minor_grid_lines_off_and_writes_nothing()
    {
        var plotter = new PlotLogger(new LiveGraphSettingsStore(_path));

        // 10 s, not Auto: the QA pass of 2026-12-06 saw Auto pack a 45 s preview into a solid block.
        Assert.Equal(LiveGraphWindow.Default, plotter.TimeWindow);
        Assert.Equal(10, plotter.TimeWindow.Seconds);
        Assert.Equal(TimeLabelMode.TimeAgo, plotter.TimeLabels.Mode);
        Assert.Equal(LiveGraphDisplayMode.Strip, plotter.Display.Mode);
        Assert.Equal(4, plotter.Precision);
        Assert.True(plotter.ShowingMajorXAxisGrid);
        Assert.False(plotter.ShowingMinorXAxisGrid);
        Assert.True(plotter.ShowingMajorYAxisGrid);
        Assert.False(plotter.ShowingMinorYAxisGrid);

        // Applying the loaded values is not a change, so nothing is saved until the user changes one.
        Assert.False(File.Exists(_path));
    }
}

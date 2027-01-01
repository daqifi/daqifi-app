using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.Exporter.Research;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.Exporter.Research;

/// <summary>What holds for each data file for analysis programs, and for its place in the export dialog.</summary>
public sealed class ResearchExporterTests : IDisposable
{
    private readonly ResearchRecordings _recordings = new();

    public void Dispose() => _recordings.Dispose();

    public static TheoryData<string> DataFiles => [.. ExportFileType.All.Where(t => t.Create != null).Select(t => t.Extension)];

    private static ExportFileType Type(string extension) => ExportFileType.All.Single(t => t.Extension == extension);

    [Theory]
    [MemberData(nameof(DataFiles))]
    public async Task No_samples_a_cancel_and_a_file_that_is_there_leave_everything_as_it_was(string extension)
    {
        var exporter = new ResearchExporter(_recordings.Contexts);
        var path = Path.Combine(_recordings.Root, "a." + extension);
        Assert.False(await exporter.ExportAsync(Type(extension).Create!, _recordings.Seed(times: 0), path, null, false));
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            exporter.ExportAsync(Type(extension).Create!, _recordings.Seed(), path, null, false, cancellationToken: cancel.Token));
        Assert.Empty(_recordings.Files);

        await File.WriteAllTextAsync(path, "keep me");
        await Assert.ThrowsAnyAsync<IOException>(() => exporter.ExportAsync(Type(extension).Create!, _recordings.Seed(), path, null, false));
        Assert.Equal(["a." + extension], _recordings.Files);
        Assert.Equal("keep me", await File.ReadAllTextAsync(path));
    }

    [Theory]
    [MemberData(nameof(DataFiles))]
    public async Task A_board_that_did_not_know_the_time_can_be_exported(string extension) =>
        Assert.True(new FileInfo(await _recordings.ExportAsync(Type(extension), _recordings.Seed(start: new DateTime(1, 1, 1, 0, 0, 5)))).Length > 0);

    [Theory]
    [MemberData(nameof(DataFiles))]
    public async Task The_dialog_exports_it(string extension)
    {
        var session = _recordings.Seed();
        using var dialog = new ExportDialogViewModel(_recordings.Contexts, session.ID, _ => "Pump test")
        {
            ExportFilePath = Path.Combine(_recordings.Root, "a.csv"), FileType = Type(extension),
        };

        Assert.Equal(Path.Combine(_recordings.Root, "a." + extension), dialog.ExportFilePath);
        Assert.Equal("a." + extension, dialog.ExportFilePickerOptions(dialog.ExportFilePath).SuggestedFileName);
        Assert.False(dialog.ExportAsCsv);
        await dialog.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.True(dialog.ExportSucceeded, dialog.ExportResultMessage);
        Assert.Equal(["a." + extension], _recordings.Files);
    }

    [Fact]
    public async Task Export_all_writes_a_data_file_for_each_session()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_recordings.Root, "all")).FullName;
        using var dialog = new ExportDialogViewModel(_recordings.Contexts, [_recordings.Seed(name: "Pump"), _recordings.Seed(name: "Pump")])
        {
            ExportFilePath = folder, FileType = ExportFileType.Hdf5,
        };
        Assert.DoesNotContain(ExportFileType.Page, dialog.FileTypes);

        await dialog.ExportLoggingSessionsCommand.ExecuteAsync(null);

        Assert.True(dialog.ExportSucceeded, dialog.ExportResultMessage);
        Assert.Equal(["Pump (2).h5", "Pump.h5"], Directory.GetFiles(folder).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Two_names_that_a_format_cannot_tell_apart_get_a_number()
    {
        var names = new UniqueNames(n => n.Replace('/', '_'), " ({0})", StringComparer.Ordinal);

        Assert.Equal(["a_b", "a_b (2)", "a", "a_b (3)"], new[] { "a/b", "a_b", "a", "a/b" }.Select(names.Next));
    }
}

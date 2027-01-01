using System.Collections.Generic;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Desktop.Exporter;

namespace Daqifi.Avalonia.Views.Mobile;

/// <summary>The question before an export or a share: which type of file.</summary>
/// <remarks>A spreadsheet has its own button, because it opens in an app.</remarks>
public sealed partial class FileTypeChoiceViewModel : ObservableObject
{
    private TaskCompletionSource<ExportFileType?>? _answer;

    /// <summary>CSV first, because every program reads it.</summary>
    public IReadOnlyList<ExportFileType> Types { get; } =
        [ExportFileType.Csv, ExportFileType.Hdf5, ExportFileType.Matlab, ExportFileType.Parquet, ExportFileType.Tdms];

    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private string _title = string.Empty;

    /// <summary>Asks, and returns the type that the user picks, or null after a cancel.</summary>
    public Task<ExportFileType?> ShowAsync(string title)
    {
        _answer?.TrySetResult(null);
        _answer = new TaskCompletionSource<ExportFileType?>();
        Title = title;
        IsOpen = true;
        return _answer.Task;
    }

    [RelayCommand]
    private void Pick(ExportFileType type) => Answer(type);

    [RelayCommand]
    public void Close() => Answer(null);

    private void Answer(ExportFileType? type)
    {
        IsOpen = false;
        _answer?.TrySetResult(type);
    }
}

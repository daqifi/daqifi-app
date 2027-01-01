using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Helpers;

namespace Daqifi.Setups;

/// <summary>The pages of the one-click setups. All of their state is in <see cref="SetupsViewModel"/>.</summary>
public partial class SetupsView : UserControl
{
    private SetupsViewModel? _vm;

    public SetupsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_vm is not null) { _vm.PageChanged -= ScrollToTop; }
            _vm = DataContext as SetupsViewModel;
            if (_vm is not null) { _vm.PageChanged += ScrollToTop; }
        };
    }

    // Posted: the bindings show the new page first.
    private void ScrollToTop() => Dispatcher.UIThread.Post(Page.ScrollToHome, DispatcherPriority.Loaded);

    private async void OnOpenFile(object? sender, RoutedEventArgs e)
    {
        if (_vm is not { } vm || TopLevel.GetTopLevel(this) is not { } top) { return; }
        try
        {
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Open a setup",
                FileTypeFilter =
                [
                    // A phone can give a file that came by mail another type, so the app reads any file and checks it.
                    new FilePickerFileType("DAQiFi setup") { Patterns = ["*.json"], MimeTypes = ["application/json", "application/octet-stream", "text/plain"], AppleUniformTypeIdentifiers = ["public.json", "public.text"] }.IgnoringCase(),
                ],
            });
            if (files is not [var file, ..]) { return; }
            await using var stream = await file.OpenReadAsync();
            await vm.ImportAsync(stream);
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, "Could not open a setup file.");
            vm.FailImport();
        }
    }
}

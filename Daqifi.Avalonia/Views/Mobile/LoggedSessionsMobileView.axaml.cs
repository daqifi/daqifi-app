using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Daqifi.Desktop.Exporter;
using Daqifi.Desktop.View;

namespace Daqifi.Avalonia.Views.Mobile;

public partial class LoggedSessionsMobileView : UserControl
{
    public LoggedSessionsMobileView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => WireResolver();

        // Where the last tap went up, for the iPad share popover (#1019). Tunnel + handledEventsToo:
        // the Share button handles the release itself, and this must still see it.
        AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (TopLevel.GetTopLevel(this) is { } top) { _lastTap = e.GetPosition(top); }
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        // Each change of the page: the Channels and Profiles tabs detach this view, and the Live Graph
        // tab and the DEVICE LOGS pivot only hide it. Settings and Notifications cover the page and the
        // user comes back to it, so they are no change of the page.
        ViewVisibility<LoggedSessionsMobileViewModel>.Track(this, static (vm, visible) => vm.SetViewVisible(visible));
    }

    /// <summary>The keyboard is open for a limit in the signal lab. The styles then leave the limits alone on the page.</summary>
    public static readonly StyledProperty<bool> IsTypingLimitProperty =
        AvaloniaProperty.Register<LoggedSessionsMobileView, bool>(nameof(IsTypingLimit));

    public bool IsTypingLimit { get => GetValue(IsTypingLimitProperty); set => SetValue(IsTypingLimitProperty, value); }

    /// <summary>The signal lab has the place of the plot, and it has numbers and buttons of its own around its graph.</summary>
    public static readonly StyledProperty<bool> IsLabOpenProperty =
        AvaloniaProperty.Register<LoggedSessionsMobileView, bool>(nameof(IsLabOpen));

    public bool IsLabOpen { get => GetValue(IsLabOpenProperty); set => SetValue(IsLabOpenProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsTypingLimitProperty) { Classes.Set("typing", IsTypingLimit); }
        if (change.Property == IsLabOpenProperty) { LimitLegend(Bounds.Size); }
    }

    /// <summary>The part of the viewer's height that the portrait legend can take (#1137).</summary>
    internal const double PortraitLegendShare = 0.35;

    /// <summary>
    /// The pitch of one row of legend chips: the chip button's MinHeight in the markup. The text
    /// at the largest supported size (1.3x) stays inside it, so every row has this height.
    /// </summary>
    internal const double LegendRowHeight = 44;

    /// <summary>
    /// The rows of chips above an open signal lab in portrait; the rest scrolls. With 16 channels, the measurements of
    /// a capture and a notice, the 5 rows above a plot left 40 px for the graph on a 384 x 800 phone.
    /// </summary>
    internal const int LabLegendRows = 2;

    /// <summary>
    /// The portrait legend's height limit: the share of the viewer, rounded down to whole chip rows,
    /// and at least 2 rows. A limit between two rows cut the last row in half on a Galaxy A16
    /// (#1178). A 384 x 646 viewer (a 384 x 800 phone) holds 5 rows: the all-channels chip and
    /// the 16 default channel names. A shorter viewer shows 4 rows, and the rest scrolls.
    /// </summary>
    internal static double PortraitLegendMaxHeight(Size size) =>
        Math.Max(2, Math.Floor(size.Height * PortraitLegendShare / LegendRowHeight)) * LegendRowHeight;

    /// <summary>
    /// Sets the "wide" class in landscape, the same test <see cref="MobileMainView"/> uses for its
    /// side rail. The styles in the markup then give the session plot the full height (#1021).
    /// </summary>
    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        var wide = IsWide(e.NewSize);
        Classes.Set("wide", wide);
        // The chips column is only as wide as the chips (#1201), and the plot keeps at least its
        // share; chips that need more scroll sideways. An Auto grid column measures its cells with
        // no width limit, so the limit goes on the cell.
        ViewerLegend.MaxWidth = wide ? LandscapeLegendMaxWidth(e.NewSize.Width) : double.PositiveInfinity;
        LimitLegend(e.NewSize);
    }

    private void LimitLegend(Size size)
    {
        // In portrait the chips cannot take the plot's height: 16 long names at a large text size
        // filled the whole view (#1137). The rest of the chips scroll.
        ViewerLegend.MaxHeight = IsWide(size) ? double.PositiveInfinity
            : IsLabOpen ? LabLegendRows * LegendRowHeight : PortraitLegendMaxHeight(size);
    }

    internal static bool IsWide(Size size) => size.Width > size.Height;

    /// <summary>The least part of a wide viewer's width that the plot keeps (#1201).</summary>
    internal const double MinimumLandscapePlotShare = 0.6;

    /// <summary>
    /// The rest of a wide viewer's width: its left and right margins and the gap left of the chips
    /// column (the "wide" styles in the markup).
    /// </summary>
    internal const double LandscapeSideMargins = 16 + 16 + 12;

    /// <summary>
    /// The chips column's width limit on a wide viewer. With a status bar and a navigation bar, a
    /// 360 dp phone has room for only 5 rows of chips, and 16 channels need a fourth column; the
    /// Live Graph's 40% limit then left the plot about 54% of the width (review of #1205).
    /// </summary>
    internal static double LandscapeLegendMaxWidth(double width) =>
        Math.Max(0, width * (1 - MinimumLandscapePlotShare) - LandscapeSideMargins);

    // After a pinch or a drag, a double tap or the Reset zoom button shows the whole session
    // again (#1129).
    private void OnSessionPlotDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (SessionPlot.Controller is TouchPlotController { LastTouchMoved: true }) { return; }
        TouchPlotController.ResetZoom(SessionPlot);
        e.Handled = true;
    }

    private void OnResetZoom(object? sender, RoutedEventArgs e) => TouchPlotController.ResetZoom(SessionPlot);

    // The VM owns the export logic but not the platform picker; the view (which has
    // the TopLevel) supplies the resolvers via StorageProvider — the same
    // cross-platform pickers the desktop loggers use. A single session exports to a
    // picked FILE; "Export all" exports one file per session into a picked FOLDER
    // (mirrors the desktop, which writes one file per session into a directory).
    private void WireResolver()
    {
        if (DataContext is LoggedSessionsMobileViewModel vm)
        {
            vm.SaveFileResolver = SaveFileAsync;
            vm.SaveTypeResolver = SaveTypeAsync;
            vm.FileTypeResolver = vm.FileTypeChoice.ShowAsync;
            vm.SaveFolderResolver = SaveFolderAsync;
            vm.ShareAnchorResolver = () => _lastTap is { } tap ? new Rect(tap, new Size(1, 1)) : null;
        }
    }

    private Point? _lastTap;

    // Both resolvers return the storage ITEM, never TryGetLocalPath(): on Android every pick
    // is a content:// URI with no path, and the old path-only resolvers returned null for it,
    // which the VM read as a cancel — so export wrote nothing and said nothing (#587). The VM
    // writes through the item's own stream (StorageExportWriter).
    private Task<IStorageFile?> SaveFileAsync(string suggestedName) =>
        SaveTypeAsync(suggestedName, ExportFileType.Csv);

    private Task<IStorageFile?> SaveTypeAsync(string suggestedName, ExportFileType type) =>
        SaveFileAsync(suggestedName, type == ExportFileType.Workbook ? "Save spreadsheet" : "Export logged data", type.Name, type.Extension,
            LoggedSessionsMobileViewModel.MimeType(type));

    private async Task<IStorageFile?> SaveFileAsync(string suggestedName, string title, string typeName, string extension, string mimeType)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) { return null; }

        return await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            // No extension in suggestedName: the picker appends DefaultExtension to it.
            SuggestedFileName = suggestedName,
            DefaultExtension = extension,
            FileTypeChoices = new[]
            {
                // MimeTypes is what the Android picker filters and creates by; Patterns is
                // what the desktop and iOS pickers use.
                new FilePickerFileType(typeName)
                {
                    Patterns = new[] { "*." + extension },
                    MimeTypes = new[] { mimeType },
                },
            },
        });
    }

    private async Task<IStorageFolder?> SaveFolderAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) { return null; }

        var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Export all sessions to folder",
            AllowMultiple = false,
        });

        return folders.Count > 0 ? folders[0] : null;
    }
}

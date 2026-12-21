using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Daqifi.Avalonia.Views.Mobile;

/// <summary>
/// The empty state of every phone tab (#1217): badge, title, body and an optional Scan for devices
/// button. One control, so that no tab can show a different design.
/// </summary>
public partial class MobileEmptyState : UserControl
{
    public static readonly StyledProperty<string?> IconProperty =
        AvaloniaProperty.Register<MobileEmptyState, string?>(nameof(Icon));

    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<MobileEmptyState, string?>(nameof(Title));

    public static readonly StyledProperty<string?> BodyProperty =
        AvaloniaProperty.Register<MobileEmptyState, string?>(nameof(Body));

    public static readonly StyledProperty<bool> ShowScanButtonProperty =
        AvaloniaProperty.Register<MobileEmptyState, bool>(nameof(ShowScanButton));

    public static readonly StyledProperty<bool> ShowProgressProperty =
        AvaloniaProperty.Register<MobileEmptyState, bool>(nameof(ShowProgress));

    /// <summary>
    /// Raised, bubbling, by the Scan for devices button. The scan controls are on the Live Graph
    /// tab, which no other tab can reach: <see cref="MobileMainView"/> handles the event, shows that
    /// tab and starts a scan.
    /// </summary>
    public static readonly RoutedEvent<RoutedEventArgs> ScanRequestedEvent =
        RoutedEvent.Register<MobileEmptyState, RoutedEventArgs>("ScanRequested", RoutingStrategies.Bubble);

    public MobileEmptyState() => InitializeComponent();

    /// <summary>The Material Design icon name in the badge, e.g. <c>mdi-chip</c>.</summary>
    public string? Icon
    {
        get => GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    /// <summary>The CAPS title, e.g. NO DEVICE CONNECTED.</summary>
    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    /// <summary>One sentence that says what to do next.</summary>
    public string? Body
    {
        get => GetValue(BodyProperty);
        set => SetValue(BodyProperty, value);
    }

    /// <summary>Shows the Scan for devices button: set it where the state means "no device".</summary>
    public bool ShowScanButton
    {
        get => GetValue(ShowScanButtonProperty);
        set => SetValue(ShowScanButtonProperty, value);
    }

    /// <summary>Shows a moving bar under the title, while the app works (#1270).</summary>
    public bool ShowProgress
    {
        get => GetValue(ShowProgressProperty);
        set => SetValue(ShowProgressProperty, value);
    }

    private void OnScan(object? sender, RoutedEventArgs e) => RaiseEvent(new RoutedEventArgs(ScanRequestedEvent));
}

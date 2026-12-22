using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;

namespace Daqifi.Avalonia.Views.Mobile;

/// <summary>
/// The card that a phone pane shows on its scrim while it is busy (#1347): a bar, a message and an
/// optional Cancel. One control, so that a small window and the rows below are handled in one place.
/// </summary>
public partial class MobileBusyCard : UserControl
{
    public static readonly StyledProperty<string?> MessageProperty =
        AvaloniaProperty.Register<MobileBusyCard, string?>(nameof(Message));

    public static readonly StyledProperty<int> PercentProperty =
        AvaloniaProperty.Register<MobileBusyCard, int>(nameof(Percent));

    public static readonly StyledProperty<bool> IsBarMovingProperty =
        AvaloniaProperty.Register<MobileBusyCard, bool>(nameof(IsBarMoving));

    public static readonly StyledProperty<bool> CanCancelProperty =
        AvaloniaProperty.Register<MobileBusyCard, bool>(nameof(CanCancel));

    public static readonly StyledProperty<ICommand?> CancelCommandProperty =
        AvaloniaProperty.Register<MobileBusyCard, ICommand?>(nameof(CancelCommand));

    public static readonly StyledProperty<string?> CancelAutomationIdProperty =
        AvaloniaProperty.Register<MobileBusyCard, string?>(nameof(CancelAutomationId));

    public static readonly StyledProperty<string?> MessageAutomationIdProperty =
        AvaloniaProperty.Register<MobileBusyCard, string?>(nameof(MessageAutomationId));

    public MobileBusyCard() => InitializeComponent();

    /// <summary>What the app does now, e.g. <c>Exporting Session 1… 72%</c>.</summary>
    public string? Message
    {
        get => GetValue(MessageProperty);
        set => SetValue(MessageProperty, value);
    }

    /// <summary>The part of the bar that is filled, when <see cref="IsBarMoving"/> is false.</summary>
    public int Percent
    {
        get => GetValue(PercentProperty);
        set => SetValue(PercentProperty, value);
    }

    /// <summary>The bar moves from side to side: the operation has no percentage. A small window then shows
    /// the bar and Cancel only, and not the message.</summary>
    public bool IsBarMoving
    {
        get => GetValue(IsBarMovingProperty);
        set => SetValue(IsBarMovingProperty, value);
    }

    /// <summary>Shows Cancel.</summary>
    public bool CanCancel
    {
        get => GetValue(CanCancelProperty);
        set => SetValue(CanCancelProperty, value);
    }

    /// <summary>What Cancel does.</summary>
    public ICommand? CancelCommand
    {
        get => GetValue(CancelCommandProperty);
        set => SetValue(CancelCommandProperty, value);
    }

    /// <summary>The automation id of Cancel, so each pane keeps its own.</summary>
    public string? CancelAutomationId
    {
        get => GetValue(CancelAutomationIdProperty);
        set => SetValue(CancelAutomationIdProperty, value);
    }

    /// <summary>The automation id of the message.</summary>
    public string? MessageAutomationId
    {
        get => GetValue(MessageAutomationIdProperty);
        set => SetValue(MessageAutomationIdProperty, value);
    }
}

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

    public static readonly DirectProperty<MobileBusyCard, string> ShortTextProperty =
        AvaloniaProperty.RegisterDirect<MobileBusyCard, string>(nameof(ShortText), card => card.ShortText);

    private string _shortText = "";

    public MobileBusyCard() => InitializeComponent();

    /// <summary>What a small window shows, where the message has no room: the percentage, or the first
    /// word of the message, e.g. <c>Importing…</c>.</summary>
    public string ShortText
    {
        get => _shortText;
        private set => SetAndRaise(ShortTextProperty, ref _shortText, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MessageProperty || change.Property == PercentProperty || change.Property == IsBarMovingProperty)
        {
            ShortText = Shorten(Message, IsBarMoving ? null : Percent);
        }
    }

    /// <summary>Sets the layout classes. The card fills its page, so they do not change this size.</summary>
    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        var layout = LayoutFor(e.NewSize);
        foreach (var name in new[] { "short", "brief", "narrow", "line", "tiny" }) { Pane.Classes.Set(name, layout.Contains(name)); }
    }

    /// <summary>
    /// The layout classes for a page of this size; none is the full layout. Not a <c>ContainerQuery</c>:
    /// in Avalonia 12.2.1, <c>max-height:230 and max-width:300</c> also matched a page 562 px high
    /// (review of PR #1349).
    /// </summary>
    internal static IReadOnlyList<string> LayoutFor(Size page)
    {
        // Large text gives the message of a card download four lines, or five on a narrow page.
        if (page.Height > (page.Width <= 300 ? 260 : 230)) { return []; }
        var layout = new List<string> { "short" };
        if (page.Height <= 160 || page.Width <= 300) { layout.Add("brief"); }
        if (page.Height <= 100) { layout.Add("line"); }
        else if (page.Width <= 235) { layout.Add("narrow"); }
        if (page.Height <= 50) { layout.Add("tiny"); }
        return layout;
    }

    internal static string Shorten(string? message, int? percent)
    {
        if (percent is not null) { return $"{percent}%"; }
        var word = (message ?? "").Split(' ')[0].TrimEnd('.', '…');
        return word.Length == 0 ? "" : word + "…";
    }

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

    /// <summary>The bar moves from side to side: the operation has no percentage.</summary>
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

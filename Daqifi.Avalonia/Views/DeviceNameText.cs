using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Media;
using Daqifi.Desktop.Device;

namespace Daqifi.Avalonia.Views;

/// <summary>
/// Shows a <see cref="DeviceLabel"/> where space is short: a tile or a legend row. The serial tells
/// two devices with one name apart, so it is never cut: the name gets the width that is left, with
/// an ellipsis. When the serial takes more than half of the width, it goes below the name (#1429).
/// </summary>
/// <remarks>
/// The ellipsis of the name is in its middle, because "Kiln 4, left oven" and "Kiln 4, right oven"
/// differ near the end. With very little width it is at the start, so that the end still shows. Set the font on this control with the <c>TextElement</c> properties.
/// </remarks>
public sealed class DeviceNameText : Panel
{
    /// <summary>Defines <see cref="Label"/>.</summary>
    public static readonly StyledProperty<DeviceLabel> LabelProperty =
        AvaloniaProperty.Register<DeviceNameText, DeviceLabel>(nameof(Label));

    /// <summary>Defines <see cref="OneLine"/>.</summary>
    public static readonly StyledProperty<bool> OneLineProperty =
        AvaloniaProperty.Register<DeviceNameText, bool>(nameof(OneLine));

    private readonly TextBlock _name = new() { TextTrimming = TextTrimming.PrefixCharacterEllipsis };
    private readonly TextBlock _serial = new() { TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.LeadingCharacterEllipsis };
    private bool _serialBelow;

    static DeviceNameText() => AffectsMeasure<DeviceNameText>(LabelProperty, OneLineProperty);

    /// <summary>Creates the control with no label.</summary>
    public DeviceNameText()
    {
        // One text for a screen reader: this control's own peer reads the full label.
        AutomationProperties.SetAccessibilityView(_name, AccessibilityView.Raw);
        AutomationProperties.SetAccessibilityView(_serial, AccessibilityView.Raw);
        Children.AddRange([_name, _serial]);
    }

    /// <summary>The label to show.</summary>
    public DeviceLabel Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    /// <summary>The serial stays beside the name, for a row that has the height of one line.</summary>
    public bool OneLine
    {
        get => GetValue(OneLineProperty);
        set => SetValue(OneLineProperty, value);
    }

    /// <summary>
    /// Shows the <see cref="DeviceLabel.ShortSerial"/>. For a parent that shares the width of one line,
    /// which sets it while it measures.
    /// </summary>
    internal bool UseShortSerial
    {
        get;
        set
        {
            if (field == value) { return; }
            field = value;
            ShowSerial();
            InvalidateMeasure();
        }
    }

    /// <summary>The width that the serial needs beside a name, or 0 with no serial. Known after a measure.</summary>
    internal double SerialWidth { get; private set; }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == OneLineProperty) { _serial.TextWrapping = OneLine ? TextWrapping.NoWrap : TextWrapping.Wrap; }
        if (change.Property != LabelProperty) { return; }
        _name.Text = Label.Name;
        ShowSerial();
    }

    private void ShowSerial()
    {
        _serial.Text = UseShortSerial && !string.IsNullOrEmpty(Label.ShortSerial) ? Label.ShortSerial : Label.Serial;
        _serial.IsVisible = !string.IsNullOrEmpty(_serial.Text);
    }

    /// <inheritdoc />
    protected override AutomationPeer OnCreateAutomationPeer() => new LabelPeer(this);

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        _name.Measure(Size.Infinity);
        _serial.Measure(Size.Infinity);
        var (name, serial) = (_name.DesiredSize, _serial.DesiredSize);
        var beside = SerialWidth = serial.Width > 0 ? serial.Width + Gap : 0;
        _serialBelow = !OneLine && name.Width + beside > availableSize.Width && beside > availableSize.Width / 2;
        var nameWidth = Math.Max(0, availableSize.Width - (_serialBelow ? 0 : beside));
        // Below about 13 characters, the 8 at the start would leave no room for the end.
        _name.TextTrimming = nameWidth < _name.FontSize * 7 ? TextTrimming.LeadingCharacterEllipsis : TextTrimming.PrefixCharacterEllipsis;
        _name.Measure(new Size(nameWidth, double.PositiveInfinity));
        _serial.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        (name, serial) = (_name.DesiredSize, _serial.DesiredSize);
        return _serialBelow
            ? new Size(Math.Max(name.Width, serial.Width), name.Height + serial.Height)
            : new Size(name.Width + beside, Math.Max(name.Height, serial.Height));
    }

    /// <inheritdoc />
    protected override Size ArrangeOverride(Size finalSize)
    {
        var name = _name.DesiredSize;
        _name.Arrange(new Rect(name));
        _serial.Arrange(_serialBelow
            ? new Rect(new Point(0, name.Height), _serial.DesiredSize)
            : new Rect(new Point(name.Width + Gap, 0), _serial.DesiredSize));
        return finalSize;
    }

    /// <summary>The width of a space, near enough, at the font size of the label.</summary>
    private double Gap => _name.FontSize * 0.3;

    private sealed class LabelPeer(DeviceNameText owner) : ControlAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;

        protected override string? GetNameCore() => AutomationProperties.GetName(Owner) ?? ((DeviceNameText)Owner).Label.Text;

        protected override bool IsControlElementCore() => true;
    }
}

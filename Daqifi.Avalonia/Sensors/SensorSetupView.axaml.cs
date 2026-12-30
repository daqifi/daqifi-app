using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Daqifi.Sensors;

/// <summary>The sensor setup of one channel. It shows the present value while it is on the screen.</summary>
public partial class SensorSetupView : UserControl
{
    private readonly DispatcherTimer _timer;

    public SensorSetupView()
    {
        InitializeComponent();
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background,
            (_, _) => (DataContext as SensorSetupViewModel)?.RefreshNow());
        _timer.Stop();
    }

    /// <summary>
    /// The setup opens below the settings of the channel, which can be below the part of the panel that shows. So the
    /// panel scrolls to it, after the layout has made room for it.
    /// </summary>
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is SensorSetupViewModel)
        {
            Dispatcher.UIThread.Post(() => this.BringIntoView(), DispatcherPriority.Background);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _timer.Stop();
    }
}

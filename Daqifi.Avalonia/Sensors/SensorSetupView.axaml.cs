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

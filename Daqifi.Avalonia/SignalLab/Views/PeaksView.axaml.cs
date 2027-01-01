using Avalonia.Controls;

namespace Daqifi.SignalLab.Views;

/// <summary>The peaks of a recorded signal over time.</summary>
public partial class PeaksView : UserControl
{
    private const double TableWidth = 340;

    public PeaksView()
    {
        InitializeComponent();
        _ = new LevelsLayout(this, All, Plot, Trend, Table, TableOrGraphs, TableWidth);
    }
}

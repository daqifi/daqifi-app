using Avalonia.Controls;

namespace Daqifi.SignalLab.Views;

/// <summary>The levels of a recorded signal in bands of frequencies.</summary>
public partial class BandsView : UserControl
{
    private const double TableWidth = 290;

    public BandsView()
    {
        InitializeComponent();
        _ = new LevelsLayout(this, All, Plot, Trend, Table, TableOrGraphs, TableWidth);
    }
}

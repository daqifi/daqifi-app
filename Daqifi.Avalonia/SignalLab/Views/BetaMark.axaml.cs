using Avalonia.Controls;

namespace Daqifi.SignalLab.Views;

/// <summary>Says that the signal lab is a beta version. It is on each part of the lab that the user can open alone.</summary>
public partial class BetaMark : UserControl
{
    /// <summary>
    /// What Beta means here, for the tooltip and for a screen reader. docs/signal-lab-guide.md says the same.
    /// Change both when the test of docs/signal-lab-board-test.md has passed on a real board.
    /// </summary>
    public const string Meaning =
        "Beta: the numbers were checked against simulated signals. Results on a real board are still being confirmed.";

    public BetaMark() => InitializeComponent();
}

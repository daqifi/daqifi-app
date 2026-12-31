using System.Globalization;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Core.Device.Capabilities;
using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// The analog outputs in the Channels pane (#1629), from the capability document of a board to the
/// command that the board gets.
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class AnalogOutputTests : IDisposable
{
    private readonly BoardWithOutputs _board = new();
    private readonly CultureInfo _culture = CultureInfo.CurrentCulture;

    public AnalogOutputTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
    }

    public void Dispose()
    {
        CultureInfo.CurrentCulture = _culture;
        ConnectionManager.Instance.UnregisterConnectedDevice(_board);
        _board.Dispose();
    }

    [Fact]
    public void The_pane_lists_the_outputs_that_the_board_describes_and_no_tile_for_them()
    {
        ConnectionManager.Instance.RegisterConnectedDevice(_board);
        using var pane = new ChannelsPaneViewModel();

        Assert.Equal(["AO0", "AO1"], pane.AnalogOutputs.Select(output => output.Name));
        Assert.Equal(["0 to 10 V", "-5 to 5 V"], pane.AnalogOutputs.Select(output => output.RangeText));
        Assert.All(pane.AnalogOutputs, output => Assert.Equal("Not set since the app connected", output.LastSetText));
        Assert.Single(pane.AnalogInputs);
        Assert.Equal(1, pane.TotalAnalogCount);
    }

    [Fact]
    public void A_board_without_outputs_shows_none()
    {
        using var nyquist1 = new CoreBackedBenchDevice(analogInputs: 1);

        Assert.Empty(nyquist1.AnalogOutputs);
    }

    [Fact]
    public void Only_SET_gives_the_board_the_voltage()
    {
        var output = Row(1);
        var before = _board.Sent.Count;

        output.Entry = "-2.5";
        Assert.Equal(before, _board.Sent.Count);
        output.SetCommand.Execute(null);

        Assert.Contains(_board.Sent.Skip(before), command => command.EndsWith(" 1,-2.5", StringComparison.Ordinal));
        Assert.Null(output.Error);
        Assert.Equal("Last set to -2.5 V", output.LastSetText);
    }

    [Theory]
    [InlineData("10.01", "AO0 takes 0 to 10 V.")]
    [InlineData("-1", "AO0 takes 0 to 10 V.")]
    [InlineData("NaN", "AO0 takes 0 to 10 V.")]
    [InlineData("", "Enter a voltage from 0 to 10 V.")]
    [InlineData("5 V", "Enter a voltage from 0 to 10 V.")]
    [InlineData("1,500", "Enter a voltage from 0 to 10 V.")]
    public void A_voltage_that_the_output_cannot_give_is_refused_with_the_range(string entry, string error)
    {
        var output = Row(0);
        var before = _board.Sent.Count;

        output.Entry = entry;
        output.SetCommand.Execute(null);

        Assert.Equal(error, output.Error);
        Assert.Equal(before, _board.Sent.Count);

        output.Entry = "1";
        Assert.False(output.HasError);
    }

    [Theory]
    [InlineData("1,5")]
    [InlineData("1.5")]
    public void A_comma_and_a_point_are_both_the_decimal_sign_in_German(string entry)
    {
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        var output = Row(0);

        output.Entry = entry;
        output.SetCommand.Execute(null);

        Assert.Equal("Last set to 1,5 V", output.LastSetText);
    }

    [Fact]
    public void Without_a_connection_the_row_says_so()
    {
        var output = Row(0);
        _board.Core.Disconnect();

        output.Entry = "1";
        output.SetCommand.Execute(null);

        Assert.True(output.HasError);
        Assert.Equal("Not set since the app connected", output.LastSetText);
    }

    /// <summary>Both panes hide the section when the count is 0, so other boards look as before.</summary>
    [Theory]
    [InlineData("Daqifi.Avalonia/Views/Mobile/ChannelsMobileView.axaml")]
    [InlineData("Daqifi.Avalonia/Daqifi.Desktop/View/Prototype/ChannelsPanePrototype.axaml")]
    public void Both_panes_show_the_section_only_when_there_are_outputs(string view) =>
        Assert.Matches(@"<views:AnalogOutputsView[^>]*IsVisible=""\{Binding AnalogOutputs\.Count,", BindingFacts.Source(view));

    private AnalogOutputViewModel Row(int number) =>
        new(_board, number, DeviceLabels.InPieces(_board), showDeviceLabel: false);

    private sealed class BoardWithOutputs : CoreBackedBenchDevice
    {
        public BoardWithOutputs() : base(analogInputs: 1)
        {
            Core.Metadata = Core.Metadata.WithCapabilityDocumentForTest(new CapabilityDocument
            {
                Channels =
                [
                    Output(1, -5, 5),
                    Output(0, 0, 10),
                    new CapabilityChannel { Id = 0, Kind = CapabilityChannelKind.AnalogInput },
                ],
            });
            Core.SyncAnalogOutputChannelsFromCapabilities();
            SyncFromCoreDevice(Core);
        }

        private static CapabilityChannel Output(int id, double minimum, double maximum) => new()
        {
            Id = id,
            Kind = CapabilityChannelKind.AnalogOutput,
            RangeMinimum = minimum,
            RangeMaximum = maximum,
        };
    }
}

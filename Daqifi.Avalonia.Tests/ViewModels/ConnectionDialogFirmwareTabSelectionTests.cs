using System.Reflection;
using System.Xml.Linq;
using Daqifi.Core.Device.Discovery;
using Daqifi.Desktop;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// Issue #802: in the connection dialog's Firmware tab, Open Firmware was enabled with no bootloader
/// selected, and a click did nothing. Now the tab keeps its selection the way the WiFi and USB tabs do
/// (issue #772): Open Firmware is disabled while nothing is selected, and a list of exactly one
/// bootloader has that bootloader selected.
/// </summary>
/// <remarks>
/// In the <c>ConnectionManager</c> singleton collection because the view model's constructor
/// subscribes to that singleton. Discovery is never started, and the bootloaders come from a watcher
/// that only keeps a list, so nothing here opens a port or a HID handle.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public class ConnectionDialogFirmwareTabSelectionTests
{
    [Fact]
    public void Open_firmware_is_disabled_with_no_bootloader()
    {
        using var viewModel = CreateViewModel(new ListOnlyBootloaderWatcher());

        Assert.Empty(viewModel.Value.SelectedHidDevices);
        Assert.False(viewModel.Value.ConnectHidCommand.CanExecute(viewModel.Value.SelectedHidDevices));
    }

    /// <summary>The watcher is app-global, so it can hold a bootloader before the dialog opens.</summary>
    [Fact]
    public void A_bootloader_held_before_the_dialog_opens_is_selected()
    {
        var watcher = new ListOnlyBootloaderWatcher();
        watcher.Hold("held-before-open");

        using var viewModel = CreateViewModel(watcher);

        Assert.Same(Assert.Single(viewModel.Value.AvailableHidDevices), Assert.Single(viewModel.Value.SelectedHidDevices));
        Assert.True(viewModel.Value.ConnectHidCommand.CanExecute(viewModel.Value.SelectedHidDevices));
    }

    [Fact]
    public void A_bootloader_that_arrives_is_selected_and_enables_open_firmware()
    {
        var watcher = new ListOnlyBootloaderWatcher();
        using var viewModel = CreateViewModel(watcher);
        var raised = 0;
        viewModel.Value.ConnectHidCommand.CanExecuteChanged += (_, _) => raised++;

        watcher.Hold("arrives");

        Assert.Same(Assert.Single(viewModel.Value.AvailableHidDevices), Assert.Single(viewModel.Value.SelectedHidDevices));
        Assert.True(raised > 0);
        Assert.True(viewModel.Value.ConnectHidCommand.CanExecute(viewModel.Value.SelectedHidDevices));
    }

    /// <summary>
    /// The watcher's change reaches the view model before the bound list has seen it. A row selected
    /// at that moment would be selected in a list that does not have it yet, so the selection must be
    /// queued until after the change, not made inside it.
    /// </summary>
    [Fact]
    public void The_selection_waits_until_the_list_has_the_new_bootloader()
    {
        var watcher = new ListOnlyBootloaderWatcher();
        var queued = new List<Action>();
        using var viewModel = CreateViewModel(watcher, queued.Add);

        watcher.Hold("arrives");

        Assert.Empty(viewModel.Value.SelectedHidDevices);
        Assert.Single(queued)();
        Assert.Single(viewModel.Value.SelectedHidDevices);
    }

    /// <summary>With two bootloaders the choice is the user's: the second does not change the first pick.</summary>
    [Fact]
    public void A_second_bootloader_is_left_for_the_user_to_pick()
    {
        var watcher = new ListOnlyBootloaderWatcher();
        using var viewModel = CreateViewModel(watcher);

        watcher.Hold("first");
        watcher.Hold("second");

        Assert.Equal("first", Assert.Single(viewModel.Value.SelectedHidDevices).DevicePath);
    }

    [Fact]
    public void Two_bootloaders_held_before_the_dialog_opens_are_left_for_the_user_to_pick()
    {
        var watcher = new ListOnlyBootloaderWatcher();
        watcher.Hold("first");
        watcher.Hold("second");

        using var viewModel = CreateViewModel(watcher);

        Assert.Empty(viewModel.Value.SelectedHidDevices);
        Assert.False(viewModel.Value.ConnectHidCommand.CanExecute(viewModel.Value.SelectedHidDevices));
    }

    [Fact]
    public void A_bootloader_that_leaves_the_list_leaves_the_selection()
    {
        var watcher = new ListOnlyBootloaderWatcher();
        using var viewModel = CreateViewModel(watcher);
        watcher.Hold("leaves");

        watcher.Drop("leaves");

        Assert.Empty(viewModel.Value.SelectedHidDevices);
        Assert.False(viewModel.Value.ConnectHidCommand.CanExecute(viewModel.Value.SelectedHidDevices));
    }

    /// <summary>When one of two bootloaders leaves, the one left is the only choice, so it is selected.</summary>
    [Fact]
    public void The_bootloader_left_when_another_leaves_is_selected()
    {
        var watcher = new ListOnlyBootloaderWatcher();
        using var viewModel = CreateViewModel(watcher);
        watcher.Hold("leaves");
        watcher.Hold("stays");

        watcher.Drop("leaves");

        Assert.Equal("stays", Assert.Single(viewModel.Value.SelectedHidDevices).DevicePath);
    }

    /// <summary>A click on a row selects it, and the button must hear about it to enable itself.</summary>
    [Fact]
    public void Selecting_a_row_enables_open_firmware_and_says_so()
    {
        var watcher = new ListOnlyBootloaderWatcher();
        watcher.Hold("first");
        watcher.Hold("second");
        using var viewModel = CreateViewModel(watcher);
        var raised = 0;
        viewModel.Value.ConnectHidCommand.CanExecuteChanged += (_, _) => raised++;

        viewModel.Value.SelectedHidDevices.Add(viewModel.Value.AvailableHidDevices[1]);

        Assert.True(raised > 0);
        Assert.True(viewModel.Value.ConnectHidCommand.CanExecute(viewModel.Value.SelectedHidDevices));
    }

    /// <summary>Without the app's watcher (as in the designer) the tab has nothing to open.</summary>
    [Fact]
    public void Open_firmware_is_disabled_without_a_watcher()
    {
        using var viewModel = CreateViewModel(null);

        Assert.False(viewModel.Value.ConnectHidCommand.CanExecute(viewModel.Value.SelectedHidDevices));
    }

    /// <summary>The view model's selection only reaches the screen, and the button, through these two bindings.</summary>
    [Theory]
    [InlineData("ListBox", "SelectedItems", "{Binding SelectedHidDevices, Mode=OneWay}")]
    [InlineData("Button", "CommandParameter", "{Binding SelectedHidDevices}")]
    public void The_firmware_tab_binds_the_view_models_selection(string element, string attribute, string binding)
    {
        var firmwareTab = Assert.Single(
            DialogMarkup().Descendants(AvaloniaNs + "TabItem"),
            tab => (string?)tab.Attribute("Header") == "Firmware");

        Assert.Single(firmwareTab.Descendants(AvaloniaNs + element), e => (string?)e.Attribute(attribute) == binding);
    }

    #region Harness
    private static readonly XNamespace AvaloniaNs = "https://github.com/avaloniaui";

    private static XElement DialogMarkup() =>
        XDocument.Parse(BindingFacts.Source("Daqifi.Avalonia/Daqifi.Desktop/View/ConnectionDialog.axaml")).Root!;

    /// <summary>
    /// A view model whose queued UI work runs inline unless <paramref name="queueOnUiThread"/> says
    /// otherwise: the test host never pumps <c>Dispatcher.UIThread</c>.
    /// </summary>
    private static ClosingViewModel CreateViewModel(ListOnlyBootloaderWatcher? watcher, Action<Action>? queueOnUiThread = null)
    {
        var viewModel = new ConnectionDialogViewModel(null!, watcher);
        SetPrivateField(viewModel, "_marshalToUiThread", (Action<Action>)(action => action()));
        SetPrivateField(viewModel, "_queueOnUiThread", queueOnUiThread ?? (action => action()));
        SetPrivateField(viewModel, "_createSerialFinder", (Func<SerialDeviceFinder>)(() => throw new InvalidOperationException("No discovery here.")));
        SetPrivateField(viewModel, "_createWifiFinder", (Func<WifiDeviceFinder>)(() => throw new InvalidOperationException("No discovery here.")));
        return new ClosingViewModel(viewModel);
    }

    private sealed class ClosingViewModel(ConnectionDialogViewModel value) : IDisposable
    {
        public ConnectionDialogViewModel Value { get; } = value;

        public void Dispose() => Value.Close();
    }

    private static void SetPrivateField(ConnectionDialogViewModel viewModel, string fieldName, object? value)
    {
        var field = typeof(ConnectionDialogViewModel).GetField(
            fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(viewModel, value);
    }
    #endregion
}

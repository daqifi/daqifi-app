using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows.Input;
using System.Xml.Linq;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.ViewModels;
using Xunit;
using CoreAnalogChannel = Daqifi.Core.Channel.AnalogChannel;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// The desktop window's keyboard shortcuts: Ctrl (Cmd on macOS) + 1 to 5 for the tabs, + comma for
/// Settings, + L for logging, + Shift + N to add a device, + 0 to reset the plot's zoom, and F1 for
/// help.
///
/// <para>
/// This project cannot host an Avalonia window (no application lifetime), so a key press is
/// reproduced in two halves. The XAML half reads <c>Window.KeyBindings</c> out of
/// <c>MainWindow.axaml</c>: which gesture is bound to which command, with which parameter. The view
/// model half then does with that binding exactly what <c>KeyBinding.TryHandle</c> does in Avalonia
/// 12: resolve the command on the window's <see cref="DaqifiViewModel"/>, ask
/// <c>CanExecute(parameter)</c> and only then <c>Execute(parameter)</c>. A test that "presses"
/// Ctrl+3 therefore goes through the gesture written in the view, not through a command name
/// typed into the test.
/// </para>
/// </summary>
/// <remarks>
/// In <see cref="ConnectionManagerSingletonCollection"/> because the logging rows register a device
/// with <c>ConnectionManager.Instance</c>, as <c>DroppedDeviceSessionStopTests</c> does.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MainWindowKeyBindingTests : IDisposable
{
    private const string View = "Daqifi.Avalonia/Daqifi.Desktop/MainWindow.axaml";

    private static readonly XNamespace Avalonia = "https://github.com/avaloniaui";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    /// <summary>One <c>KeyBinding</c>: its gesture off macOS and on macOS, its command and parameter.</summary>
    private sealed record Shortcut(KeyGesture Default, KeyGesture MacOS, string Command, object? Parameter);

    private readonly List<Desktop.Device.IStreamingDevice> _registered = [];

    // Before anything can touch LoggingManager.Instance (Dispose does): a Lazy that first runs
    // without the app host caches that failure for the rest of the test process.
    public MainWindowKeyBindingTests() => Daqifi.Desktop.App.InitializeMobile();

    public void Dispose()
    {
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
        foreach (var device in _registered)
        {
            try { ConnectionManager.Instance.UnregisterConnectedDevice(device); }
            catch { /* best-effort cleanup */ }
        }
    }

    private static DaqifiViewModel NewViewModel() => new(new NullDialogService());

    // ---------------------------------------------------------------------------------------------
    // The XAML half
    // ---------------------------------------------------------------------------------------------

    private static IReadOnlyList<Shortcut> Shortcuts()
    {
        var root = XDocument.Parse(BindingFacts.Source(View)).Root
                   ?? throw new InvalidOperationException($"{View} has no root element.");
        var keyBindings = root.Element(Avalonia + "Window.KeyBindings")
                          ?? throw new InvalidOperationException($"{View} declares no Window.KeyBindings.");

        return keyBindings.Elements(Avalonia + "KeyBinding").Select(binding =>
        {
            var gesture = binding.Attribute("Gesture")?.Value
                          ?? throw new InvalidOperationException($"{View}: a KeyBinding has no Gesture.");
            var (defaultGesture, macGesture) = PerPlatform(gesture);

            var command = Regex.Match(binding.Attribute("Command")?.Value ?? "", @"^\{Binding (\w+)\}$");
            Assert.True(command.Success, $"{View}: the KeyBinding for {gesture} does not bind a view-model command.");

            var parameter = binding.Element(Avalonia + "KeyBinding.CommandParameter")?.Element(Xaml + "Int32")?.Value;

            return new Shortcut(
                KeyGesture.Parse(defaultGesture),
                KeyGesture.Parse(macGesture),
                command.Groups[1].Value,
                parameter is null ? null : int.Parse(parameter, System.Globalization.CultureInfo.InvariantCulture));
        }).ToList();
    }

    /// <summary>Splits <c>{OnPlatform Ctrl+L, macOS=Cmd+L}</c>; a plain gesture is the same everywhere.</summary>
    private static (string Default, string MacOS) PerPlatform(string gesture)
    {
        var onPlatform = Regex.Match(gesture, @"^\{OnPlatform ([^,{}]+), macOS=([^,{}]+)\}$");
        return onPlatform.Success
            ? (onPlatform.Groups[1].Value.Trim(), onPlatform.Groups[2].Value.Trim())
            : (gesture, gesture);
    }

    /// <summary>
    /// Every shortcut the window offers, and nothing else: a binding added without a row here, or a
    /// row whose binding was dropped, fails.
    /// </summary>
    [Fact]
    public void The_window_binds_exactly_these_shortcuts()
    {
        var expected = new (string Gesture, string Command, object? Parameter)[]
        {
            ("Ctrl+D1", "SelectTabCommand", DaqifiViewModel.LiveGraphTabIndex),
            ("Ctrl+D2", "SelectTabCommand", DaqifiViewModel.LoggedDataTabIndex),
            ("Ctrl+D3", "SelectTabCommand", 2),
            ("Ctrl+D4", "SelectTabCommand", DaqifiViewModel.DevicesTabIndex),
            ("Ctrl+D5", "SelectTabCommand", 4),
            ("Ctrl+OemComma", "OpenAppSettingsCommand", null),
            ("Ctrl+L", "ToggleLoggingCommand", null),
            ("Ctrl+Shift+N", "AddDeviceCommand", null),
            ("Ctrl+D0", "ResetZoomCommand", null),
            ("F1", "OpenHelpCommand", null),
        };

        var actual = Shortcuts()
            .Select(s => (s.Default.ToString(), s.Command, s.Parameter))
            .OrderBy(s => s.Item1, StringComparer.Ordinal);
        Assert.Equal(
            expected.Select(e => (KeyGesture.Parse(e.Gesture).ToString(), e.Command, e.Parameter))
                .OrderBy(e => e.Item1, StringComparer.Ordinal),
            actual);
    }

    /// <summary>
    /// Ctrl on Windows and Linux, Cmd on macOS — the modifier each platform's own text editing uses,
    /// read from Avalonia's <see cref="PlatformHotkeyConfiguration"/> rather than written down here.
    /// A gesture with no modifier (F1) is the same on every platform.
    /// </summary>
    [Fact]
    public void Each_shortcut_uses_the_platform_command_modifier()
    {
        var other = OtherPlatforms.CommandModifiers;
        var mac = MacPlatform.CommandModifiers;

        foreach (var shortcut in Shortcuts())
        {
            if (shortcut.Default.KeyModifiers == KeyModifiers.None)
            {
                Assert.Equal(shortcut.Default, shortcut.MacOS);
                continue;
            }

            Assert.True(
                shortcut.Default.KeyModifiers.HasFlag(other),
                $"{shortcut.Default} does not use the command modifier ({other}) off macOS.");
            Assert.Equal(
                new KeyGesture(shortcut.Default.Key, (shortcut.Default.KeyModifiers & ~other) | mac),
                shortcut.MacOS);
        }
    }

    /// <summary>
    /// Avalonia matches a window's key bindings BEFORE the focused control gets the key, so a binding
    /// on a gesture a TextBox uses (copy, paste, undo, select all, cursor moves) would steal it from
    /// every text field in the window. None may, on either platform, and no two bindings may share
    /// a gesture.
    /// </summary>
    [Fact]
    public void No_shortcut_takes_a_gesture_a_text_box_uses()
    {
        var shortcuts = Shortcuts();

        Assert.Equal(shortcuts.Count, shortcuts.Select(s => s.Default).Distinct().Count());

        var otherTextGestures = TextEditingGestures(OtherPlatforms);
        var macTextGestures = TextEditingGestures(MacPlatform);
        Assert.NotEmpty(otherTextGestures);
        Assert.NotEmpty(macTextGestures);

        foreach (var shortcut in shortcuts)
        {
            Assert.DoesNotContain(shortcut.Default, otherTextGestures);
            Assert.DoesNotContain(shortcut.MacOS, macTextGestures);
        }
    }

    // Avalonia's own per-platform defaults. Both members are [PrivateApi], which the reference
    // assembly leaves out, so they are reached by reflection: if Avalonia drops them this fails
    // loudly rather than falling back to a list copied into this file.
    private static PlatformHotkeyConfiguration OtherPlatforms =>
        (PlatformHotkeyConfiguration)typeof(PlatformHotkeyConfiguration).GetConstructor(Type.EmptyTypes)!.Invoke(null);

    private static PlatformHotkeyConfiguration MacPlatform =>
        (PlatformHotkeyConfiguration)typeof(PlatformHotkeyConfiguration).GetProperty("Apple")!.GetValue(null)!;

    private static HashSet<KeyGesture> TextEditingGestures(PlatformHotkeyConfiguration configuration) =>
        typeof(PlatformHotkeyConfiguration)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.PropertyType == typeof(List<KeyGesture>))
            .SelectMany(p => (List<KeyGesture>)p.GetValue(configuration)!)
            .ToHashSet();

    // ---------------------------------------------------------------------------------------------
    // The view-model half
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Presses <paramref name="gesture"/> (written as on Windows) the way Avalonia 12's
    /// <c>KeyBinding.TryHandle</c> does, and returns whether the key was handled.
    /// </summary>
    private static bool Press(DaqifiViewModel vm, string gesture)
    {
        var shortcut = Assert.Single(Shortcuts(), s => s.Default == KeyGesture.Parse(gesture));
        var command = (ICommand?)typeof(DaqifiViewModel).GetProperty(shortcut.Command)?.GetValue(vm);
        Assert.NotNull(command);

        if (!command.CanExecute(shortcut.Parameter))
        {
            return false;
        }

        command.Execute(shortcut.Parameter);
        return true;
    }

    [Theory]
    [InlineData("Ctrl+D1", 0)]
    [InlineData("Ctrl+D2", 1)]
    [InlineData("Ctrl+D3", 2)]
    [InlineData("Ctrl+D4", 3)]
    [InlineData("Ctrl+D5", 4)]
    public void A_number_shortcut_shows_that_tab(string gesture, int tab)
    {
        var vm = NewViewModel();
        vm.SelectedIndex = tab == 2 ? 0 : 2;

        Assert.True(Press(vm, gesture));

        Assert.Equal(tab, vm.SelectedIndex);
    }

    [Fact]
    public void The_comma_shortcut_opens_settings()
    {
        var vm = NewViewModel();
        vm.OpenNotificationsCommand.Execute(null);

        Assert.True(Press(vm, "Ctrl+OemComma"));

        Assert.True(vm.IsAppSettingsOpen);
        Assert.False(vm.IsNotificationsOpen);
    }

    /// <summary>
    /// No active channel and nothing logging: the toggle on the Live Graph tab is disabled, and the
    /// shortcut must not reach around it and start a session with nothing to record.
    /// </summary>
    [Fact]
    public void The_logging_shortcut_does_nothing_while_the_toggle_is_disabled()
    {
        var vm = NewViewModel();
        Assert.False(vm.CanToggleLogging);

        Assert.False(Press(vm, "Ctrl+L"));

        Assert.False(vm.IsLogging);
        Assert.False(LoggingManager.Instance.Active);
    }

    [Fact]
    public void Output_only_blocks_the_record_shortcut_until_an_input_is_selected()
    {
        using var vm = NewViewModel();
        var device = new RecordingStreamingDevice("Nq1-DIO");
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
        vm.ConnectedDevices.Add(device);
        var pin = new PaneTestChannel("DIO0", Core.Channel.ChannelType.Digital,
            Core.Channel.ChannelDirection.Output, isActive: true)
        {
            DeviceSerialNo = device.DeviceSerialNo,
            IsOutput = true
        };
        device.DataChannels.Add(pin);
        var logger = LoggingManager.Instance;
        try
        {
            logger.Subscribe(pin);
            vm.UpdateUi(logger, new(nameof(logger.SubscribedChannels)));
            Assert.Same(pin, Assert.Single(vm.ActiveChannels));
            Assert.Empty(vm.ActiveInputChannels);
            Assert.False(vm.CanToggleLogging);
            Assert.False(Press(vm, "Ctrl+L"));
            Assert.False(vm.IsLogging);
            Assert.False(logger.Active);

            pin.IsOutput = false;
            Assert.Same(pin, Assert.Single(vm.ActiveInputChannels));
            Assert.Single(vm.LegendChannels);
            Assert.True(vm.CanToggleLogging);
            Assert.True(Press(vm, "Ctrl+L"));
            Release(vm);
            Assert.True(vm.IsRecording);

            pin.IsOutput = true;
            Assert.Empty(vm.ActiveInputChannels);
            Assert.Empty(vm.LegendChannels);
            Assert.True(Press(vm, "Ctrl+L")); // Stop must stay available.
            Release(vm);
            Assert.False(vm.IsLogging);
            Assert.False(vm.CanToggleLogging);
            Assert.False(Press(vm, "Ctrl+L"));
            Assert.True(pin.IsActive);
        }
        finally
        {
            if (vm.IsLogging) { vm.IsLogging = false; }
            logger.Unsubscribe(pin);
        }
    }

    [Fact]
    public void Losing_the_last_input_during_preview_keeps_stop_but_disables_record()
    {
        using var vm = NewViewModel();
        var device = new RecordingStreamingDevice("Nq1-PREVIEW-OUTPUT");
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
        vm.ConnectedDevices.Add(device);
        var pin = new PaneTestChannel("DIO0", Core.Channel.ChannelType.Digital,
            Core.Channel.ChannelDirection.Input, isActive: true) { DeviceSerialNo = device.DeviceSerialNo };
        device.DataChannels.Add(pin);
        var logger = LoggingManager.Instance;
        try
        {
            logger.Subscribe(pin);
            vm.UpdateUi(logger, new(nameof(logger.SubscribedChannels)));
            vm.ToggleStreamCommand.Execute(null);
            Assert.True(vm.IsPreviewing);
            Assert.True(vm.CanToggleRecording);
            pin.IsOutput = true;
            Assert.False(vm.CanToggleRecording);
            Assert.False(Press(vm, "Ctrl+L"));
            Assert.False(vm.IsRecording);
            Assert.True(vm.CanToggleLogging);
            vm.ToggleStreamCommand.Execute(null);
            Assert.False(vm.IsLogging);
            Assert.False(vm.CanToggleLogging);

            vm.SelectedLoggingMode = "Log to Device";
            Assert.True(vm.CanToggleRecording);
            vm.SelectedLoggingMode = "Stream to App";
            Assert.False(vm.CanToggleRecording);
        }
        finally
        {
            if (vm.IsLogging) { vm.IsLogging = false; }
            vm.SelectedLoggingMode = "Stream to App";
            logger.Unsubscribe(pin);
        }
    }

    /// <summary>A running session: the toggle is enabled, and the shortcut stops the run as a click does.</summary>
    [Fact]
    public void The_logging_shortcut_stops_a_running_session()
    {
        var vm = NewViewModel();
        var device = new RecordingStreamingDevice("Nq1-SHORTCUT");
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
        vm.ConnectedDevices.Add(device);
        vm.IsLogging = true;
        Assert.True(vm.CanToggleLogging);

        Assert.True(Press(vm, "Ctrl+L"));

        Assert.False(vm.IsLogging);
        Assert.False(LoggingManager.Instance.Active);
    }

    /// <summary>
    /// The window's key-up hook: the one <c>RoutedEventTriggerBehavior</c> on <c>MainWindow</c>, which
    /// must hear EVERY key-up (tunnelling, so no focused control can mark it handled first), and the
    /// view-model command it runs.
    /// </summary>
    private static string KeyUpCommand()
    {
        var root = XDocument.Parse(BindingFacts.Source(View)).Root!;
        var trigger = Assert.Single(root.Descendants(), e => e.Name.LocalName == "RoutedEventTriggerBehavior");
        Assert.Equal("Interaction.Behaviors", trigger.Parent?.Name.LocalName);
        Assert.Same(root, trigger.Parent?.Parent);
        Assert.Equal("{x:Static InputElement.KeyUpEvent}", trigger.Attribute("RoutedEvent")?.Value);
        Assert.Equal("Tunnel", trigger.Attribute("RoutingStrategies")?.Value);

        var action = Assert.Single(trigger.Elements(), e => e.Name.LocalName == "InvokeCommandAction");
        var command = Regex.Match(action.Attribute("Command")?.Value ?? "", @"^\{Binding (\w+)\}$");
        Assert.True(command.Success, $"{View}: the key-up trigger does not run a view-model command.");
        return command.Groups[1].Value;
    }

    /// <summary>Releases a key: what the window's tunnelling key-up hook does.</summary>
    private static void Release(DaqifiViewModel vm)
    {
        var command = (ICommand?)typeof(DaqifiViewModel).GetProperty(KeyUpCommand())?.GetValue(vm);
        Assert.NotNull(command);
        command.Execute(null);
    }

    /// <summary>
    /// Review of #728: a held key repeats its key-down. Two Cmd+L key-downs before the key-up started
    /// a run and stopped it again, so a held shortcut could end with logging off or split one run
    /// into several sessions. The toggle fires once per press, and the next press works again.
    /// </summary>
    /// <remarks>
    /// An active channel keeps the toggle enabled after a stop, as it is in real use. Without one,
    /// a stop disables the toggle, and that alone would block the repeat: measured, the test then
    /// passes with the once-per-press guard removed.
    /// </remarks>
    [Fact]
    public void A_held_logging_shortcut_toggles_once_per_press()
    {
        var vm = NewViewModel();
        var device = new RecordingStreamingDevice("Nq1-HELD");
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);
        vm.ConnectedDevices.Add(device);
        var input = new AnalogChannel(device, new CoreAnalogChannel(0)) { Name = "AI0" };
        vm.ActiveChannels.Add(input);
        vm.ActiveInputChannels.Add(input);

        // The reviewer's case: a key-down starts the run, and the key repeat must not stop it.
        vm.IsLogging = true;
        vm.IsLogging = false;
        Assert.True(vm.CanToggleLogging);

        Assert.True(Press(vm, "Ctrl+L"));
        Assert.True(vm.IsLogging);
        Assert.False(Press(vm, "Ctrl+L"), "a key repeat stopped the run it had just started");
        Assert.True(vm.IsLogging);

        // Let go and press again: that is a new press, and it stops the run.
        Release(vm);
        Assert.True(Press(vm, "Ctrl+L"), "the next press after a key-up did nothing");
        Assert.False(vm.IsLogging);
        Assert.True(vm.CanToggleLogging);
        Assert.False(Press(vm, "Ctrl+L"), "a key repeat started the run it had just stopped");
        Assert.False(vm.IsLogging);
    }

    /// <summary>
    /// The in-pane confirm prompts (a session delete, a firmware write) are not windows, so their keys
    /// would reach MainWindow. While one waits for an answer no shortcut fires: the prompt stays, and
    /// neither the tab nor the drawers move.
    /// </summary>
    [Theory]
    [InlineData(nameof(DaqifiViewModel.ConfirmOverlay))]
    [InlineData(nameof(FirmwareUpdateViewModel.FirmwareUpdateConfirm))]
    public void No_shortcut_fires_while_a_confirm_prompt_is_open(string prompt)
    {
        var vm = NewViewModel();
        vm.SelectedIndex = DaqifiViewModel.LoggedDataTabIndex;
        var overlay = prompt == nameof(DaqifiViewModel.ConfirmOverlay) ? vm.ConfirmOverlay : vm.Firmware.FirmwareUpdateConfirm;
        _ = overlay.ShowAsync("Delete session?", "This cannot be undone.");

        foreach (var gesture in new[] { "Ctrl+D3", "Ctrl+OemComma", "Ctrl+L", "Ctrl+Shift+N", "Ctrl+D0" })
        {
            Assert.False(Press(vm, gesture), $"{gesture} fired with the {prompt} prompt open.");
        }

        Assert.True(overlay.IsOpen);
        Assert.Equal(DaqifiViewModel.LoggedDataTabIndex, vm.SelectedIndex);
        Assert.False(vm.IsAppSettingsOpen);
    }

    /// <summary>Reset zoom acts on the plot of the tab that is showing; the other tabs have none.</summary>
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    public void The_reset_zoom_shortcut_works_only_on_a_tab_with_a_plot(int tab, bool available)
    {
        var vm = NewViewModel();
        vm.SelectedIndex = tab;

        Assert.Equal(available, vm.ResetZoomCommand.CanExecute(null));
    }
}

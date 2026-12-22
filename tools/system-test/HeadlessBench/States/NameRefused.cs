using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Desktop.ViewModels;

// --scripted name-refused: a device name that the app must refuse.

internal static partial class HeadlessBench
{
    /// <summary>
    /// DEV-NAME at the edge case issue #596 measured on the bench board: a name the device refuses.
    /// The drawer used to wait for SAVE NAME, then show Core's exception text, which ends in
    /// "(Parameter 'name')". It must instead say, in the app's own words, what is wrong while the
    /// name is still in the box, keep SAVE NAME disabled, and send nothing to the device.
    /// </summary>
    /// <remarks>
    /// The drawer is opened on the window's OWN pane view model (the one
    /// <c>DevicesPanePrototype</c> builds for itself), not on a second instance, because the PNGs
    /// are the point: a drawer opened on another instance changes the shell's state and leaves the
    /// window showing no drawer. SAVE NAME is pressed through <see cref="ApplyFriendlyName"/>,
    /// which executes the command without asking <c>CanExecute</c> - what the button did before
    /// #596 - so the command's own guard is exercised too.
    /// </remarks>
    private static void RunNameRefusedRow(Window main, DaqifiViewModel shell)
    {
        const string deviceName = "Lab Nyquist";
        const string refused = "Lab \"A\"";
        var device = new ScriptedDevice(ScriptedSerial) { FriendlyName = deviceName };
        ConnectScripted(shell, device);

        shell.SelectedIndex = DevicesTabIndex;
        PumpFor(TimeSpan.FromMilliseconds(500));
        var pane = main.GetVisualDescendants().OfType<Control>()
            .Select(c => c.DataContext).OfType<DevicesPaneViewModel>().FirstOrDefault();
        if (pane is null)
        {
            Step(1, "DEV-NAME", "limits", false,
                 "the Devices tab is showing but no control in the window has a DevicesPaneViewModel", null);
            return;
        }
        OpenDeviceDrawer(pane, device);
        PumpFor(TimeSpan.FromMilliseconds(800));
        var seeded = shell.PendingFriendlyName;
        var errorOnOpen = shell.FriendlyNameError;

        // Typing, as the NAME box's two-way binding does it.
        shell.PendingFriendlyName = refused;
        PumpFor(TimeSpan.FromMilliseconds(300));
        var typedShot = Capture(main, "t1-devname-typed");
        var errorWhileTyping = shell.FriendlyNameError;
        var saveButton = main.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Content as string == "SAVE NAME");
        var saveEnabled = saveButton?.IsEffectivelyEnabled;
        var errorShown = errorWhileTyping is not null
            && main.GetVisualDescendants().OfType<TextBlock>()
                   .Any(t => t.IsEffectivelyVisible && t.Text == errorWhileTyping);

        var errorAfterSave = ApplyFriendlyName(shell, refused);
        PumpFor(TimeSpan.FromMilliseconds(300));
        var savedShot = Capture(main, "t1-devname-refused");

        static bool ForPeople(string? text) =>
            !string.IsNullOrEmpty(text) && !text.Contains("Parameter", StringComparison.Ordinal)
            && !text.Contains("ASCII", StringComparison.Ordinal);

        Step(1, "DEV-NAME", "limits",
             seeded == deviceName && errorOnOpen is null
                 && ForPeople(errorWhileTyping) && errorShown && saveEnabled == false
                 && ForPeople(errorAfterSave)
                 && device.FriendlyNameWrites.Count == 0 && device.FriendlyName == deviceName,
             $"drawer opened on '{seeded}' with error={(errorOnOpen is null ? "none" : $"'{errorOnOpen}'")}; " +
             $"typing '{refused}' showed '{errorWhileTyping ?? "(nothing)"}' (rendered in the drawer={errorShown}) " +
             $"with SAVE NAME enabled={(saveEnabled is null ? "BUTTON NOT FOUND" : saveEnabled)} " +
             $"({typedShot ?? "no capture"}); pressing SAVE NAME anyway showed '{errorAfterSave ?? "(nothing)"}'; " +
             $"{device.FriendlyNameWrites.Count} name write(s) reached the device, which is still named " +
             $"'{device.FriendlyName}'",
             savedShot);
    }
}

using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;

internal static partial class HeadlessBench
{
    // #1290: on the phone, a saved profile must be one tap from its row. Hosts the phone Profiles
    // view at 360 dp with a scripted device, at text size 1.0 and 1.3 (FontScale.Max), and taps with
    // real pointer events. The last of many rows is used, so a refusal also has to scroll its reason
    // into view.
    private static void RunMobileProfileRows(DaqifiViewModel shell)
    {
        const string longName = "Tank 4 pressure, temperature and flow, second calibration at 100Hz"; // 66 characters
        var device = new ScriptedDevice(ScriptedSerial);
        var channels = Enumerable.Range(0, 16).Select(device.AddAnalogInput).ToList();
        Profile NewProfile(string name) => new()
        {
            Name = name,
            ProfileId = Guid.NewGuid(),
            CreatedOn = new DateTime(2026, 12, 21, 13, 43, 0),
            Devices =
            [
                new ProfileDevice
                {
                    DeviceName = device.Name,
                    DevicePartName = device.DevicePartNumber,
                    DeviceSerialNo = device.DeviceSerialNo,
                    MacAddress = device.MacAddress,
                    SamplingFrequency = 50,
                    Channels = channels.Select((c, i) => new ProfileChannel
                    {
                        Name = c.Name, Type = c.TypeString, Index = c.Index, IsChannelActive = i < 2, SerialNo = device.DeviceSerialNo,
                    }).ToList(),
                },
            ],
        };

        var vm = new ProfilesPaneViewModel();
        var added = new[] { "Kiln ramp", "Oven soak", "Pump test", "Bench supply", longName }.Select(NewProfile).ToList();
        foreach (var profile in added) { vm.Profiles.Add(profile); }
        var target = added[^1];
        var ok = true;
        var evidence = new List<string>();
        string? shot = null;
        try
        {
            foreach (var scale in new[] { 1.0, FontScale.Max })
            {
                var view = new ProfilesMobileView { DataContext = vm };
                var host = new Window { Width = 360, Height = 760, Content = view };
                FontScale.Apply(host.Resources, scale);
                host.Show();
                PumpFor(TimeSpan.FromMilliseconds(300));
                try
                {
                    var tag = scale > 1 ? "-large" : "";
                    Button? RowButton(string id) => view.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == id && ReferenceEquals(b.DataContext, target));
                    var edit = RowButton("ProfileSettingsButton")!;
                    edit.BringIntoView();
                    PumpFor(TimeSpan.FromMilliseconds(100));
                    Capture(host, "profile-rows" + tag);

                    // The editor: ACTIVATE is on the screen when it opens.
                    Click(host, edit);
                    var inEditor = (Button)ByAutomationId(host, "ActivateProfileButton")!;
                    var editorOk = vm.IsDrawerOpen && OnScreen(inEditor, host);
                    Capture(host, "profile-rows-editor" + tag);
                    vm.CloseDrawerCommand.Execute(null);
                    PumpFor(TimeSpan.FromMilliseconds(100));

                    if (RowButton("ActivateProfileRowButton") is not { } activate)
                    {
                        ok = false;
                        evidence.Add($"{scale:0.0}: no activate button in the row, activate in the editor on screen={editorOk}");
                        continue;
                    }

                    string Spoken() => ControlAutomationPeer.CreatePeerForElement(activate).GetName();
                    activate.BringIntoView();
                    PumpFor(TimeSpan.FromMilliseconds(100));
                    var gap = edit.TranslatePoint(default, activate)!.Value.X - activate.Bounds.Width;
                    var texts = activate.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("listRow"))
                        .GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).ToList();
                    var layoutOk = OnScreen(activate, host) && OnScreen(edit, host) && gap >= 16
                        && activate.Bounds.Height >= 44 && edit.Bounds.Height >= 44
                        && texts.All(t => OnScreen(t, host) && t.TextLayout.WidthIncludingTrailingWhitespace <= t.Bounds.Width + 1);
                    var idleOk = Equals(activate.Content, "ACTIVATE") && Spoken() == $"Activate profile {longName}";

                    // No device: the reason shows, and the rows are off while the editor is open.
                    Click(host, activate);
                    var reason = view.GetVisualDescendants().OfType<TextBlock>()
                        .FirstOrDefault(t => t.IsEffectivelyVisible && t.Text == vm.DrawerError);
                    var refusedOk = !target.IsProfileActive && vm.HasDrawerError && reason is not null && OnScreen(reason, host)
                        && !activate.IsEffectivelyEnabled;
                    Capture(host, "profile-rows-refused" + tag);
                    vm.CloseDrawerCommand.Execute(null);
                    PumpFor(TimeSpan.FromMilliseconds(100));

                    // One tap applies the channels and the rate; the next one switches them off.
                    ConnectScripted(shell, device);
                    Click(host, activate);
                    var green = host.FindResource("StatusGreen") as ISolidColorBrush;
                    var appliedOk = target.IsProfileActive && !vm.IsDrawerOpen && device.StreamingFrequency == 50
                        && channels.Count(c => c.IsActive) == 2 && Equals(activate.Content, "ACTIVE")
                        && activate.Foreground is ISolidColorBrush shown && shown.Color == green?.Color
                        && Spoken() == $"Profile {longName} is active. Deactivate" && OnScreen(activate, host) && OnScreen(edit, host);
                    shot = Capture(host, "profile-rows-active" + tag);
                    Click(host, activate);
                    var offOk = !target.IsProfileActive && channels.All(c => !c.IsActive) && Equals(activate.Content, "ACTIVATE");
                    ConnectionManager.Instance.Disconnect(device);
                    PumpUntil(() => !shell.ConnectedDevices.Contains(device), TimeSpan.FromSeconds(10));

                    ok &= editorOk && layoutOk && idleOk && refusedOk && appliedOk && offOk;
                    evidence.Add($"{scale:0.0}: ACTIVATE in the editor on screen={editorOk}, row layout={layoutOk} (gap {gap:0}, " +
                                 $"heights {activate.Bounds.Height:0} and {edit.Bounds.Height:0}), label and name={idleOk}, " +
                                 $"no device gives the reason on screen={refusedOk}, one tap applies={appliedOk}, a second tap switches off={offOk}");
                }
                finally
                {
                    host.Close();
                    view.DataContext = null;
                    Pump();
                }
            }
        }
        finally
        {
            foreach (var profile in added) { vm.Profiles.Remove(profile); }
            vm.Cleanup();
        }
        Step(1, "PROFILE-NAMES", "mobile-rows", ok, string.Join("; ", evidence), shot);
    }

    /// <summary>Whether all of <paramref name="control"/> is inside the window.</summary>
    private static bool OnScreen(Control control, Window host) =>
        control.TranslatePoint(default, host) is { } at
        && new Rect(host.ClientSize).Contains(new Rect(at, control.Bounds.Size));
}

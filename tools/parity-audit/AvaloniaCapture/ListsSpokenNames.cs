using System.Net;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Core.Device.Network;
using Daqifi.Desktop.Device.WiFiDevice;
using Daqifi.SignalLab;

internal static partial class AvaloniaCapture
{
    // ---- A list says its choice in the words that it shows ----
    //
    // On a Galaxy A16, the SIGNAL list of an alarm showed "AI0" and TalkBack got "Daqifi.SignalLab.LabSignal".
    // The value of a closed ComboBox is ToString() of the selected item, and not the text of its item template.
    //
    // This check reads the lists of the phone's Device sheet and of the alarm editor, for each choice. For the Device
    // sheet it also makes a choice in the list, which must change the setting. It uses its own windows and saves no picture.
    private static void CheckListsSpokenNames(MobileMainView mobile)
    {
        const string name = "lists-spoken-names";
        var problems = new List<string>();
        var spoken = new List<string>();

        void Read(ComboBox list)
        {
            Pump();
            var shown = list.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible && t.Name != "PlaceholderTextBlock").Select(t => t.Text).FirstOrDefault(t => !string.IsNullOrEmpty(t));
            var said = ((IValueProvider)ControlAutomationPeer.CreatePeerForElement(list)).Value;
            spoken.Add($"'{said}'");
            if (string.IsNullOrEmpty(shown) || said != shown)
            {
                problems.Add($"'{AutomationProperties.GetName(list)}' shows '{shown}' and says '{said}'");
            }
        }

        ComboBox List(Control view, string title) =>
            view.GetVisualDescendants().OfType<ComboBox>().Single(c => AutomationProperties.GetName(c) == title);

        try
        {
            var shell = (MobileShellViewModel)mobile.FindControl<MobileShellView>("StreamView")!.DataContext!;
            var sheet = new MobileDeviceSheetViewModel(shell, new DaqifiStreamingDevice(IPAddress.Loopback, 9760, "Nyquist 1"));
            var page = new DeviceMobileView { DataContext = sheet };
            InPhoneWindow(page, 384, 800, 1.0, () =>
            {
                var network = sheet.NetworkSettings;
                foreach (var mode in Enum.GetValues<WifiMode>()) { network.Mode = mode; Read(List(page, "Wi-Fi mode")); }
                foreach (var security in Enum.GetValues<WifiSecurityType>()) { network.SecurityType = security; Read(List(page, "Wi-Fi security")); }
                foreach (var index in new[] { 0, 1 })
                {
                    List(page, "Wi-Fi mode").SelectedIndex = index;
                    List(page, "Wi-Fi security").SelectedIndex = index;
                    Pump();
                    if (network.Mode != Enum.GetValues<WifiMode>().Single(m => m.Equals(Daqifi.Desktop.ViewModels.SettingChoice.WifiModes[index].Value))
                        || !network.SecurityType.Equals(Daqifi.Desktop.ViewModels.SettingChoice.WifiSecurityTypes[index].Value))
                    {
                        problems.Add($"choice {index} gave {network.Mode} and {network.SecurityType}");
                    }
                }
            });
            sheet.Dispose();

            // The list alone, with two signals: the editor needs a running lab.
            var editor = new Daqifi.SignalLab.Views.AlarmEditor();
            InPhoneWindow(editor, 384, 400, 1.0, () =>
            {
                var list = List(editor, "Signal of the alarm");
                LabSignal[] signals = [new(new SignalKey("SN1", "AI0"), Brushes.Red, "V"), new(new SignalKey("SN1", "AI1"), Brushes.Blue, "V")];
                list.ItemsSource = signals;
                foreach (var signal in signals) { list.SelectedItem = signal; Read(list); }
            });
        }
        catch (Exception ex)
        {
            problems.Add(ex.ToString());
        }

        if (problems.Count > 0) { _failed = true; }
        Console.WriteLine(problems.Count == 0
            ? $"[OK]   {name}: {string.Join(", ", spoken)}"
            : $"[FAIL] {name}: {string.Join("; ", problems)}");
    }
}

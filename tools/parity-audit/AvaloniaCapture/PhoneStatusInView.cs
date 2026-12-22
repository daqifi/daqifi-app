using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Daqifi.Desktop;
using ChannelType = Daqifi.Core.Channel.ChannelType;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: the answer to a tap on Start is on the screen (#1387) ----
    //
    // With a device connected, the status was the last line of the page, under the channel list and
    // the empty plot: about one screen below the Start button on a Galaxy A16. A start that waited
    // or failed then looked as if nothing had happened.
    //
    // This check poses a connected device with 16 channels on the real shell, in portrait and in
    // landscape, at 1.0x and 1.3x text. Each status that can show before a stream, and while the
    // device logs to its SD card, must be on the screen once and whole, with no scroll, directly
    // under the Start button. It saves no screen, and it puts the shell, the text size and the
    // window size back.
    private static readonly (string Status, bool Logging)[] StatusesBeforeAStream =
    [
        ("Connected: Nyquist 1 E898  •  Tap Start, or pick channels and a rate first.", false),
        ($"Connected: Nyquist 1 E898. {DeviceLostNotice.SdCardLogEndedText}", false),
        ("Turning on the channels. Streaming starts when they are on.", false),
        ("The channels changed. Tap Start to stream.", false),
        ("Select at least one input below or on the Channels tab.", false),
        ("Starting the stream…", false),
        ("Could not start the stream. The device did not answer. Check the WiFi connection, and then tap Start again.", false),
        ("Streaming stopped — the device stopped sending data. Reconnect to start again.", false),
        ("Starting the log on the device…", false),
        ("Logging to the device did not start. The SD card is full. Delete files on the Logged Data tab.", false),
        ("Logging 16 channel(s) on the device to log_20261222_014500.bin.", true),
    ];

    private static void CheckPhoneStatusInView(MobileMainView mobile, Window host)
    {
        const string name = "phone-status-in-view";
        var shell = mobile.FindControl<MobileShellView>("StreamView");
        var start = shell?.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Classes.Contains("streamToggle"));
        if (shell?.DataContext is not MobileShellViewModel vm || start is null)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no StreamView view model or no stream button");
            return;
        }

        var saved = vm.Status;
        var device = new PosedSerialDevice();
        vm.ConnectedDeviceName = "Nyquist 1 E898";
        vm.ConnectedDeviceDetail = "FW 3.9.1  •  192.168.1.30";
        vm.IsConnected = true;
        for (var i = 0; i < 16; i++)
        {
            vm.Channels.Add(new ChannelToggle(device, new PosedChannel($"AI{i}", ChannelType.Analog)));
        }
        try
        {
            foreach (var (width, height) in new[] { (360, 800), (384, 800), (360, 592), (320, 640), (820, 360) })
            {
                foreach (var scale in new[] { 1.0, FontScale.Max })
                {
                    FontScale.ApplyToApplication(scale);
                    Resize(host, width, height);
                    var viewport = shell.GetVisualDescendants().OfType<ScrollViewer>().First();
                    var bottomOfPage = viewport.TranslatePoint(new Point(0, viewport.Viewport.Height), host)?.Y ?? double.NaN;
                    var problems = new List<string>();
                    var lowest = 0.0;
                    foreach (var (status, logging) in StatusesBeforeAStream)
                    {
                        vm.IsLoggingToDevice = logging;
                        vm.Status = status;
                        Pump();
                        var shown = shell.GetVisualDescendants().OfType<TextBlock>()
                            .Where(b => b.IsEffectivelyVisible && b.Text == status).ToList();
                        if (shown.Count != 1)
                        {
                            problems.Add($"\"{status}\" shows {shown.Count} times");
                            continue;
                        }
                        var top = shown[0].TranslatePoint(default, host)?.Y ?? double.NaN;
                        var bottom = top + shown[0].TextLayout.Height;
                        lowest = Math.Max(lowest, bottom);
                        var underStart = top - (start.TranslatePoint(new Point(0, start.Bounds.Height), host)?.Y ?? double.NaN);
                        if (!(bottom <= bottomOfPage && underStart is >= 0 and <= 16))
                        {
                            problems.Add(string.Create(CultureInfo.InvariantCulture,
                                $"\"{status}\" is {underStart:0} px under Start and ends at {bottom:0}"));
                        }
                    }
                    if (problems.Count > 0) { _failed = true; }
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"[{(problems.Count > 0 ? "FAIL" : "OK")}]{(problems.Count > 0 ? "" : "  ")} {name} {width}x{height} {scale:0.0}x: " +
                        $"page ends at {bottomOfPage:0}, lowest status at {lowest:0}. {string.Join("; ", problems)}"));
                }
            }
        }
        finally
        {
            foreach (var toggle in vm.Channels) { toggle.Dispose(); }
            vm.Channels.Clear();
            vm.IsLoggingToDevice = false;
            vm.IsConnected = false;
            vm.ConnectedDeviceName = "";
            vm.ConnectedDeviceDetail = "";
            vm.Status = saved;
            FontScale.ApplyToApplication(1.0);
            Resize(host, 384, 800);
        }
    }
}

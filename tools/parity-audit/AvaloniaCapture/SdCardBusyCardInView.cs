using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Daqifi.Avalonia.Services;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: the busy cover of the DAQiFi SD CARD page is a solid card (#1347) ----
    //
    // The list showed through the text and Cancel, because the cover had no card. This check poses the
    // messages of an import, a CSV export and a refresh over a list of logs on the real shell, from 412x915
    // down to 220x220 (the smallest window of Android) at font scale 1.0 and 1.3. The cover must pass
    // the rules of BusyOverlayInView.cs. It saves no screen.
    private static void CheckSdCardBusyCardInView(MobileMainView mobile, Window host)
    {
        const string name = "sd-card-busy-card-in-view";
        if (!NavClick(mobile, "NavStorage")) { return; }
        var storage = mobile.FindControl<ContentControl>("SecondaryHost")?.Content as StorageMobileView;
        if (storage?.FindControl<RadioButton>("DeviceLogsTab") is { } tab)
        {
            tab.IsChecked = true;
            tab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
        }

        if (storage?.FindControl<ContentControl>("DeviceLogsHost")?.Content is not DeviceLogsMobileView { DataContext: DeviceLogsViewModel logs } view)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no DEVICE LOGS view or no DeviceLogsViewModel");
            return;
        }

        var device = new PosedSerialDevice();
        try
        {
            // Select first, then report connected, so no SD refresh starts.
            logs.ConnectedDevices.Add(device);
            logs.SelectedDevice = device;
            device.SetConnected(true);
            logs.SdCardState = SdCardState.Ok;
            logs.DeviceFiles = [.. Enumerable.Range(1, 12).Select(i => new SdCardFile
            {
                FileName = $"log_20261212_{i:000000}.bin", SizeInBytes = 10_752, CreatedDate = new DateTime(2026, 12, 12, 10, 24, 26),
            })];
            foreach (var scale in new[] { FontScale.Min, FontScale.Max })
            {
                FontScale.ApplyToApplication(scale);
                foreach (var (width, height) in new[] { (412, 915), (301, 740), (300, 740), (820, 360), (740, 320), (326, 235), (240, 280), (240, 220), (221, 220), (220, 220) })
                {
                    Resize(host, width, height);
                    foreach (var (message, percent, cancel) in new (string, int?, bool)[]
                             {
                                 ("Downloading file 12 of 78: log_20261212_102426.bin (P002)...\n102.1 of 147.5 MB", 69, true),
                                 ("Importing file 12 of 78: log_20261212_102426.bin (P002)...\n145,360 samples", null, true),
                                 // No byte has arrived for some seconds (#1252).
                                 ("Waiting for the SD card (file 12 of 78)...\n102.1 of 147.5 MB", null, true),
                                 // Cancel goes away before the copy into the selected file.
                                 ("Saving log_20261212_102426.csv...", null, false),
                                 ("Refreshing files...", null, false),
                             })
                    {
                        logs.BusyMessage = message;
                        logs.BusyPercent = percent;
                        logs.CanCancelBusyOperation = cancel;
                        logs.IsBusy = true;
                        Pump();

                        var problem = BusyOverlayProblem(view, message, cancel ? "DeviceLogsCancelButton" : null, percent);
                        if (problem is not null) { _failed = true; }
                        var label = $"{width}x{height} (pane {view.Bounds.Width:0}x{view.Bounds.Height:0}) " +
                                    $"font {scale.ToString("0.0", CultureInfo.InvariantCulture)} {message.Split(' ')[0]}";
                        Console.WriteLine(problem is null ? $"[OK]   {name} {label}" : $"[FAIL] {name} {label}: {problem}");
                        logs.IsBusy = false;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: {ex}");
        }
        finally
        {
            FontScale.ApplyToApplication(1.0);
            logs.IsBusy = false;
            logs.BusyPercent = null;
            logs.CanCancelBusyOperation = false;
            logs.BusyMessage = string.Empty;
            logs.DeviceFiles = [];
            device.SetConnected(false);
            logs.SelectedDevice = null!;
            logs.ConnectedDevices.Remove(device);
            Resize(host, 384, 800);
        }
    }
}

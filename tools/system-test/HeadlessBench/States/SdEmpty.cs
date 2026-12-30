using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;

// --scripted sd-empty: an SD card with no files.

internal static partial class HeadlessBench
{
    /// <summary>
    /// SD-LIST at the matrix's stated edge case: a card the device can read that has nothing on it.
    /// The three-way distinction is the whole row — an empty card is not "no SD card installed" and
    /// not "the listing failed", and all three land on the same corner of the same pane.
    /// </summary>
    /// <remarks>
    /// An empty listing is also what an unreachable device produces, so the row asserts that the
    /// app actually asked (<see cref="ScriptedDevice.SdListingRequests"/>) as well as what came
    /// back. Without that half, deleting the <c>RefreshSdCardFiles</c> call would leave it green.
    /// </remarks>
    private static void RunSdEmptyRow(Window main, DaqifiViewModel shell)
    {
        // SdCardListing is left empty: that IS the state.
        var device = new ScriptedDevice(ScriptedSerial);
        ConnectScripted(shell, device);

        // The Logged Data tab, then its DEVICE LOGS segment. Both are required and neither is
        // dressing: MainWindow's nav TabControl builds only the selected tab's content, and inside
        // the pane DeviceLogsView is gated on the DeviceLogsTab radio button
        // (LoggedDataPanePrototype.axaml), so without both the empty-state panel is either not
        // built or not effectively visible while every view-model flag still reads correctly. That
        // is the false green #305's first Qodo round found on LOGGED-LIST.
        shell.SelectedIndex = LoggedDataTabIndex;
        PumpFor(TimeSpan.FromMilliseconds(500));
        // #1077: connecting and opening the local sessions must not touch the card.
        var logs = shell.DeviceLogsViewModel;
        var beforeVisit = device.SdListingRequests;
        var deviceLogsTab = ByAutomationId(main, "DeviceLogsTab") as RadioButton;
        if (deviceLogsTab is not null) { deviceLogsTab.IsChecked = true; }
        PumpUntil(() => device.SdListingRequests > 0 && !logs.IsBusy, TimeSpan.FromSeconds(15));
        var onVisit = device.SdListingRequests;

        // REFRESH, on the instance the pane binds.
        var sw = Stopwatch.StartNew();
        var listing = logs.RefreshFilesCommand.ExecuteAsync(null);
        PumpUntil(() => listing.IsCompleted, TimeSpan.FromSeconds(30));
        PumpFor(TimeSpan.FromMilliseconds(300));
        sw.Stop();
        var shot = Capture(main, "t1-sdlist-empty");

        // The pane, not only the view model: NO FILES is what a user sees for an empty card, and
        // the file grid is what must not be showing beside it.
        var statusText = ByAutomationId(main, "SdCardStatusText") as TextBlock;
        var emptyPanelShown = NoFilesPanelVisible(main);
        var gridShown = FileGridVisible(main);
        // Snapshotted, because the control refresh below overwrites every one of them.
        var emptyCount = logs.DeviceFiles.Count;
        var emptyState = logs.SdCardState;
        var emptyHasNoFiles = logs.HasNoFiles;
        var emptyHasFiles = logs.HasFiles;
        var emptyNotPresent = logs.HasSdCardNotPresent;
        var emptyError = logs.HasSdCardError;
        var emptyStatusLine = logs.SdCardStatusLine;
        var emptyStatusText = statusText?.Text;

        // Then the SAME pane with one file on the card, because "the NO FILES panel is showing" is
        // not on its own evidence that the binding works. A binding that cannot resolve — a typo'd
        // path, a renamed property — leaves IsVisible at its DEFAULT, which is true, so the panel
        // stays on screen for the wrong reason and an empty-card-only check reads green. Measured,
        // not assumed: typing HasNoFiles as HasNoFilez in DeviceLogsView.axaml left this row green
        // until this second phase existed. One file is also the other half of what the matrix asks
        // of SD-LIST — the row has to tell an empty card from a card with something on it, and that
        // needs both.
        device.SdCardListing = [new SdCardFile { FileName = "control.bin", CreatedDate = DateTime.Now }];
        PumpUntil(() => logs.RefreshFilesCommand.CanExecute(null), TimeSpan.FromSeconds(10));
        var second = logs.RefreshFilesCommand.ExecuteAsync(null);
        PumpUntil(() => second.IsCompleted, TimeSpan.FromSeconds(30));
        PumpFor(TimeSpan.FromMilliseconds(300));
        var controlShot = Capture(main, "t1-sdlist-one-file");
        var emptyPanelHidden = !NoFilesPanelVisible(main);
        var gridShownWithFile = FileGridVisible(main);

        Step(1, "SD-LIST", "limits",
             beforeVisit == 0 && onVisit == 1 && device.SdListingRequests == 3
                 && emptyCount == 0 && emptyState == SdCardState.Ok
                 && emptyHasNoFiles && !emptyHasFiles && !emptyNotPresent && !emptyError
                 && emptyStatusLine == " · SD card OK · 0 files"
                 && emptyPanelShown && !gridShown
                 && logs.DeviceFiles.Count == 1 && logs.SdCardState == SdCardState.Ok
                 && !logs.HasNoFiles && logs.HasFiles
                 && logs.SdCardStatusLine == " · SD card OK · 1 file"
                 && emptyPanelHidden && gridShownWithFile,
             $"listings before DEVICE LOGS={beforeVisit}, on opening={onVisit}, after two manual refreshes={device.SdListingRequests}; " +
             $"first manual refresh got {emptyCount} file(s) back in {sw.Elapsed.TotalSeconds:F1} s; " +
             $"SdCardState={emptyState} (an empty card has to read Ok — NotPresent and Error are the " +
             $"two other panels this one is told apart from); HasNoFiles={emptyHasNoFiles} " +
             $"HasFiles={emptyHasFiles} HasSdCardNotPresent={emptyNotPresent} " +
             $"HasSdCardError={emptyError}; status line '{emptyStatusLine}'; the DEVICE LOGS segment " +
             $"was {(deviceLogsTab is null ? "NOT FOUND in the pane" : "selected")} and the pane shows " +
             $"the NO FILES panel={emptyPanelShown} beside a hidden file grid={!gridShown}" +
             (emptyStatusText is null ? "; the status line control was not found" : $"; it reads '{emptyStatusText}'") +
             $". Control — one file on the same card ({controlShot ?? "no capture"}): " +
             $"{logs.DeviceFiles.Count} file(s), SdCardState={logs.SdCardState}, " +
             $"HasNoFiles={logs.HasNoFiles} HasFiles={logs.HasFiles}, status line " +
             $"'{logs.SdCardStatusLine}', NO FILES panel hidden={emptyPanelHidden}, " +
             $"file grid shown={gridShownWithFile}",
             shot, sw.Elapsed.TotalSeconds);

        // The same card with a damaged entry: the file stays in reach, below a notice.
        var noticeHidden = !PartialNoticeVisible(main);
        device.IsSdCardListPartial = true;
        PumpUntil(() => logs.RefreshFilesCommand.CanExecute(null), TimeSpan.FromSeconds(10));
        var partial = logs.RefreshFilesCommand.ExecuteAsync(null);
        PumpUntil(() => partial.IsCompleted, TimeSpan.FromSeconds(30));
        PumpFor(TimeSpan.FromMilliseconds(300));
        Step(1, "SD-LIST", "partial",
             noticeHidden && PartialNoticeVisible(main) && FileGridVisible(main),
             $"notice hidden for a whole list={noticeHidden}, shown for a partial one={PartialNoticeVisible(main)}, " +
             $"file grid shown={FileGridVisible(main)}, status line '{logs.SdCardStatusLine}'",
             Capture(main, "t1-sdlist-partial"));
    }

    private static bool PartialNoticeVisible(Window main) =>
        ByAutomationId(main, "PartialListingNotice")?.IsEffectivelyVisible == true;

    /// <summary>Whether the Logged Data pane is showing its "NO FILES" empty state.</summary>
    private static bool NoFilesPanelVisible(Window main) =>
        ByAutomationId(main, "DeviceLogsNoFilesTitle")?.IsEffectivelyVisible == true;

    /// <summary>Whether the Logged Data pane is showing the SD file grid. Found by name rather
    /// than by type so the rig does not have to name Avalonia's DataGrid.</summary>
    private static bool FileGridVisible(Window main) =>
        main.GetVisualDescendants().OfType<Control>()
            .FirstOrDefault(c => c.Name == "DeviceFilesList")?.IsEffectivelyVisible == true;
}

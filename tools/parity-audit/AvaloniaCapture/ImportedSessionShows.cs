using System.Reflection;
using Avalonia.Controls;
using Daqifi.Avalonia.Views;
using Daqifi.Avalonia.Views.Mobile;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.Services;
using Daqifi.Desktop.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using DesktopApp = Daqifi.Desktop.App;

internal static partial class AvaloniaCapture
{
    // ---- Mobile: the session of an SD import shows when the import ends while IN THIS APP is open ----
    //
    // IN THIS APP read its list only when the user opened it (#463). A user who went there during an
    // import, to wait for the session, then saw no session, or a session that kept INCOMPLETE IMPORT.
    //
    // This check runs IMPORT with the real view model. Only the importer is a script: it stores a session
    // as the app does, and ends when the check says so. The page is open at two moments: during the
    // download, when the session has no row, and during the save, when its row says that it is not
    // complete. It saves no screen.
    private static void CheckImportedSessionShows(MobileMainView mobile, Window host)
    {
        const string name = "imported-session-shows";
        Resize(host, 384, 800);
        if (!NavClick(mobile, "NavStorage")
            || mobile.FindControl<ContentControl>("SecondaryHost")?.Content is not StorageMobileView storage)
        {
            _failed = true;
            Console.WriteLine($"[FAIL] {name}: no Logged Data page");
            return;
        }

        PivotTo(storage, "DeviceLogsTab");
        var logs = (DeviceLogsViewModel)((Control)storage.FindControl<ContentControl>("DeviceLogsHost")!.Content!).DataContext!;
        var list = (LoggedSessionsMobileViewModel)storage.FindControl<LoggedSessionsMobileView>("AppLogsHost")!.DataContext!;
        FieldInfo Field(string field) => typeof(DeviceLogsViewModel).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!;
        var importerField = Field("_importerOverride");
        // The phone shows the result in the page. This harness has a desktop window, which would get a dialog.
        var messageBoxField = Field("_messageBoxService");
        var messageBox = messageBoxField.GetValue(logs);
        messageBoxField.SetValue(logs, new NoMessageBox());
        var device = new PosedSerialDevice();
        logs.ConnectedDevices.Add(device);
        logs.SelectedDevice = device;
        device.SetConnected(true);
        logs.SdCardState = SdCardState.Ok;
        try
        {
            foreach (var duringSave in new[] { false, true })
            {
                var importer = new ScriptedImporter();
                importerField.SetValue(logs, importer);
                PivotTo(storage, "DeviceLogsTab");
                logs.ImportFileCommand.Execute(PosedLogs()[0]);
                if (duringSave) { importer.StoreRow(); }
                PivotTo(storage, "AppLogsTab");
                PumpUntil(() => !list.IsBusy);
                var during = Row();
                if (!duringSave) { importer.StoreRow(); }
                importer.End();
                PumpUntil(() => !logs.IsBusy && !list.IsBusy);
                for (var i = 0; i < 100 && Row() != "complete"; i++) { Pump(); Thread.Sleep(10); }

                var after = Row();
                var ok = during == (duringSave ? "incomplete" : "not listed") && after == "complete";
                if (!ok) { _failed = true; }
                Console.WriteLine($"[{(ok ? "OK" : "FAIL")}]{(ok ? "  " : "")} {name}, page opened during the {(duringSave ? "save" : "download")}: " +
                                  $"the session is {during} during the import and {after} after it");
                importer.Remove();

                string Row() => list.Sessions.FirstOrDefault(s => s.Name == ScriptedImporter.SessionName) is not { } row
                    ? "not listed" : row.IsIncompleteImport ? "incomplete" : "complete";
            }
        }
        finally
        {
            importerField.SetValue(logs, null);
            messageBoxField.SetValue(logs, messageBox);
            logs.ClearImportOutcomeCommand.Execute(null);
            device.SetConnected(false);
            logs.SelectedDevice = null!;
            logs.ConnectedDevices.Remove(device);
            list.ReloadCommand.Execute(null);
            PumpUntil(() => !list.IsBusy);
            PivotTo(storage, "AppLogsTab");
            NavClick(mobile, "NavStream");
        }
    }

    private sealed class NoMessageBox : IMessageBoxService
    {
        public Task<MessageBoxResult> ShowAsync(string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon) =>
            Task.FromResult(MessageBoxResult.None);
    }

    private sealed class ScriptedImporter : ISdCardSessionImporter
    {
        internal const string SessionName = "Scripted import";
        private readonly TaskCompletionSource _end = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly IDbContextFactory<LoggingContext> _database =
            DesktopApp.ServiceProvider.GetRequiredService<IDbContextFactory<LoggingContext>>();
        private readonly LoggingSession _session = new()
        {
            ID = 900_001, Name = SessionName, SessionStart = new DateTime(2026, 12, 12, 10, 24, 26),
            Status = SessionStatus.Importing, RecordingId = Guid.NewGuid(),
        };

        /// <summary>The session's row and its first sample, as in the first batch of an import.</summary>
        internal void StoreRow()
        {
            using var db = _database.CreateDbContext();
            db.Sessions.Add(_session);
            db.SaveChanges();
            db.Samples.Add(new DataSample
            {
                LoggingSessionID = _session.ID, DeviceName = SeedDeviceName, DeviceSerialNo = SeedSerialNumber,
                ChannelName = "AI0", Color = "#FF1E88E5", Value = 1, TimestampTicks = _session.SessionStart.Ticks,
            });
            db.SaveChanges();
        }

        internal void End()
        {
            using var db = _database.CreateDbContext();
            _session.Status = SessionStatus.Complete;
            _session.SampleCount = 1;
            db.Sessions.Where(s => s.ID == _session.ID)
                .ExecuteUpdate(s => s.SetProperty(x => x.Status, SessionStatus.Complete).SetProperty(x => x.SampleCount, 1L));
            _end.SetResult();
        }

        internal void Remove()
        {
            using var db = _database.CreateDbContext();
            db.Sessions.Where(s => s.ID == _session.ID).ExecuteDelete();
            LoggingManager.Instance.LoggingSessions.Remove(_session);
        }

        public async Task<SdCardImportResult> ImportFromDeviceAsync(
            IStreamingDevice device, string fileName, IProgress<ImportProgress>? progress = null, CancellationToken ct = default, IReadOnlyList<string>? laterParts = null)
        {
            await _end.Task;
            return new SdCardImportResult
            {
                Session = _session, SamplesImported = 1, ChannelCount = 1, SessionPersisted = true, OutcomeGuidance = "",
                TimestampQuality = new ImportTimestampQuality(),
            };
        }
    }
}

using System.Collections.Specialized;
using System.Xml.Linq;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.Services;
using Daqifi.Desktop.ViewModels;
using Xunit;
using IStreamingDevice = Daqifi.Desktop.Device.IStreamingDevice;
using SdOperationBlockedException = Daqifi.Desktop.Device.SdOperationBlockedException;
using SdOperationBlockedReason = Daqifi.Desktop.Device.SdOperationBlockedReason;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// What a finished SD card import leaves behind for a head that cannot show a dialog (issue #521).
///
/// <para>
/// The defect these pin was not a missing message. <c>HandleImportFailure</c> already composed a
/// good sentence and routed it to the log; the one surface that showed it to a user was
/// <c>IMessageBoxService</c>, and <c>AvaloniaMessageBoxService</c> opens a <c>MessageDialog</c> —
/// a <c>Window</c> owned by <c>IClassicDesktopStyleApplicationLifetime.MainWindow</c>. Under the
/// single-view lifetime Android and iOS run there is no window to own one, so <c>ShowAsync</c>
/// returns <c>MessageBoxResult.None</c> and draws nothing. Measured on a Galaxy A16: polling the
/// accessibility tree across a whole failing import, the only transient text that ever appeared
/// was the progress line. An import that failed, one that succeeded and one that did nothing were
/// indistinguishable.
/// </para>
///
/// <para>
/// So the outcome is now state as well as a dialog, and these assert the two properties of that
/// arrangement a reader has to be able to trust: the inline notice carries the SAME sentence the
/// dialog does (it is not a second message-building path that can drift from the first), and it is
/// set whether or not a dialog can be shown.
/// </para>
///
/// <para>
/// The <c>DescribeImport</c> facts drive the pure describer rather than the command: they check
/// the wording of a successful import, the half of #521 that had no on-screen trace at all.
/// </para>
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class DeviceLogsImportOutcomeTests : IDisposable
{
    private const string TheFile = "LOG_0001.bin";

    private readonly List<IStreamingDevice> _registered = [];
    private readonly RecordingMessageBox _dialogs = new();

    /// <summary>Every pane this test opened, disposed on teardown so it ignores later tests' devices (#833).</summary>
    private readonly List<DeviceLogsViewModel> _panes = [];

    public void Dispose()
    {
        foreach (var pane in _panes)
        {
            pane.Dispose();
        }

        foreach (var device in _registered)
        {
            try { ConnectionManager.Instance.UnregisterConnectedDevice(device); }
            catch { /* best-effort cleanup */ }
        }
    }

    #region A failure reaches a head with no dialog
    /// <summary>
    /// The headline fact of #521: after a failed import there is something on screen. Before this,
    /// every property a mobile view binds was exactly as it had been before the tap.
    /// </summary>
    [Fact]
    public async Task A_failed_import_leaves_the_failure_on_screen()
    {
        var (vm, importer) = await PaneWithOneFile();
        importer.Failures[TheFile] = new SdCardEmptyTransferException(TheFile);

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);

        Assert.True(vm.HasImportOutcome);
        Assert.True(vm.ImportOutcomeIsFailure);
        Assert.Contains(TheFile, vm.ImportOutcomeMessage);
    }

    /// <summary>
    /// And it is the message the app had already composed, not a new one written for this surface.
    /// Pinned against the classifier's own constant rather than a literal: the point is that the
    /// notice reports what <c>SdCardFailureClassifier</c> decided, so a reworded constant must not
    /// be able to leave the two surfaces saying different things.
    /// </summary>
    [Fact]
    public async Task The_notice_carries_the_guidance_the_classifier_produced()
    {
        var (vm, importer) = await PaneWithOneFile();
        importer.Failures[TheFile] = new SdCardEmptyTransferException(TheFile);

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);

        var expected = SdCardFailureClassifier.Classify(new SdCardEmptyTransferException(TheFile)).Guidance;
        Assert.Contains(expected, vm.ImportOutcomeMessage);
    }

    /// <summary>
    /// The anti-drift fact. One describer feeds both surfaces, so the dialog body and the inline
    /// notice are the same string — not merely similar. A future edit that words one of them in
    /// place fails here.
    /// </summary>
    [Fact]
    public async Task The_notice_and_the_dialog_say_the_same_thing()
    {
        var (vm, importer) = await PaneWithOneFile();
        // The exact failure #521 was measured on: a zero-byte log, which Core reports as a stall
        // with nothing received (daqifi-core#888 — a separate bug, and not one this depends on).
        importer.Failures[TheFile] = new SdCardTransferStalledException(
            TheFile, bytesReceived: 0, SdCardTransferStallReason.NoDataReceived, TimeSpan.FromSeconds(90));

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);

        var dialog = Assert.Single(_dialogs.Shown);
        Assert.Equal("Import Failed", dialog.Caption);
        Assert.Equal(dialog.Text, vm.ImportOutcomeMessage);
    }

    /// <summary>#1307: "Downloading ..." stayed behind the dialog although nothing downloaded.</summary>
    [Fact]
    public async Task The_busy_overlay_is_gone_when_the_dialog_opens()
    {
        var (vm, importer) = await PaneWithOneFile();
        importer.Failures[TheFile] = new SdOperationBlockedException(SdOperationBlockedReason.Streaming);
        bool? busy = null;
        _dialogs.OnShow = () => busy = vm.IsBusy;

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);

        Assert.False(busy);
        Assert.True(vm.HasSdCardBusy);
    }

    /// <summary>
    /// The report offers to open the new session, so the session is in the list before the report
    /// shows. The list is bound, so only the UI thread adds to it.
    /// </summary>
    [Fact]
    public async Task The_imported_session_is_listed_on_the_ui_thread_before_the_report_shows()
    {
        Daqifi.Desktop.App.InitializeMobile();
        var (vm, importer) = await PaneWithOneFile();
        var ui = new TestUiThread();
        vm.UiThread = ui;
        var session = new LoggingSession { ID = 1_421_001, RecordingId = Guid.NewGuid() };
        importer.Stored = session;
        var sessions = LoggingManager.Instance.LoggingSessions;
        var addedOnUiThread = new List<bool>();
        void OnAdded(object? sender, NotifyCollectionChangedEventArgs e) => addedOnUiThread.Add(ui.IsCurrent);
        sessions.CollectionChanged += OnAdded;
        bool? listed = null;
        _dialogs.OnShow = () => listed = sessions.Contains(session);
        try
        {
            await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);

            Assert.True(listed);
            Assert.Equal([true], addedOnUiThread);
        }
        finally
        {
            sessions.CollectionChanged -= OnAdded;
            sessions.Remove(session);
        }
    }

    /// <summary>
    /// #1404: IMPORT ALL and CSV started behind the busy cover, on top of the import that ran. Their
    /// buttons are off now, and a caller that does not ask gets the reason and starts nothing.
    /// </summary>
    [Fact]
    public async Task Nothing_starts_during_an_import_and_the_refusal_says_why()
    {
        var (vm, importer) = await PaneWithOneFile();
        var file = vm.DeviceFiles[0];
        IRelayCommand[] commands = [vm.ImportFileCommand, vm.ImportAllFilesCommand, vm.ExportFileToCsvCommand];
        Assert.All(commands, command => Assert.True(command.CanExecute(file)));
        var notified = 0;
        foreach (var command in commands) { command.CanExecuteChanged += (_, _) => notified++; }
        var started = new List<string>();
        importer.OnImport = started.Add;
        vm.PickCsvFile = name => { started.Add(name); return Task.FromResult<IStorageFile?>(null); };

        vm.BeginCancellableBusy(); // an import runs

        Assert.Equal(3, notified);
        Assert.All(commands, command => Assert.False(command.CanExecute(file)));
        await vm.ImportFileCommand.ExecuteAsync(file);
        await vm.ImportAllFilesCommand.ExecuteAsync(null);
        await vm.ExportFileToCsvCommand.ExecuteAsync(file);
        Assert.Empty(started);
        Assert.Equal(3, _dialogs.Shown.Count);
        Assert.All(_dialogs.Shown, dialog => Assert.Contains("The app is busy with the SD card.", dialog.Text));
        Assert.False(vm.ImportOutcomeIsFailure);
        Assert.True(vm.CanCancelBusyOperation); // the import that runs keeps its Cancel

        vm.EndBusy();
        Assert.All(commands, command => Assert.True(command.CanExecute(file)));
    }

    /// <summary>
    /// Issue #890: the device dropped during the import. The connection-lost notice already
    /// reports the drop, so the import shows no second dialog. The inline notice still says that
    /// the connection dropped, and nothing asks for a power cycle.
    /// </summary>
    [Fact]
    public async Task A_failure_from_a_device_that_dropped_shows_no_second_dialog()
    {
        var (vm, importer) = await PaneWithOneFile();
        var device = (RecordingStreamingDevice)vm.SelectedDevice;
        importer.Failures[TheFile] = new SdCardTransferStalledException(
            TheFile, bytesReceived: 0, SdCardTransferStallReason.TransportClosed, TimeSpan.FromSeconds(1));
        importer.OnImport = _ => device.IsConnected = false;

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);

        Assert.Empty(_dialogs.Shown);
        Assert.False(vm.IsBusy);
        Assert.True(vm.ImportOutcomeIsFailure);
        Assert.Contains(SdCardFailureClassifier.TRANSPORT_CLOSED_GUIDANCE, vm.ImportOutcomeMessage);
        Assert.DoesNotContain("Power-cycle", vm.ImportOutcomeMessage, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The user disconnected the device during the import (#890): no dialog, and the inline notice
    /// says that the import stopped because the device was disconnected.
    /// </summary>
    [Fact]
    public async Task A_disconnect_by_the_user_says_the_import_stopped_without_a_dialog()
    {
        var (vm, importer) = await PaneWithOneFile();
        var device = (RecordingStreamingDevice)vm.SelectedDevice;
        importer.Failures[TheFile] = new SdCardImportDisconnectedException(TheFile);
        importer.OnImport = _ => device.IsConnected = false;

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);

        Assert.Empty(_dialogs.Shown);
        Assert.Contains(SdCardFailureClassifier.DISCONNECTED_DURING_IMPORT_GUIDANCE, vm.ImportOutcomeMessage);
        Assert.DoesNotContain("lost", vm.ImportOutcomeMessage, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A failure the drop does not explain keeps its dialog, also when the device is gone. Here
    /// the download finished, the device then disconnected, and the local save failed: the user
    /// must still read how to recover from the storage error on the desktop.
    /// </summary>
    [Fact]
    public async Task A_storage_failure_after_the_device_went_away_still_shows_its_dialog()
    {
        var (vm, importer) = await PaneWithOneFile();
        var device = (RecordingStreamingDevice)vm.SelectedDevice;
        importer.Failures[TheFile] = new IOException("There is not enough space on the disk.");
        importer.OnImport = _ => device.IsConnected = false;

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);

        var dialog = Assert.Single(_dialogs.Shown);
        Assert.Equal("Import Failed", dialog.Caption);
    }

    /// <summary>
    /// The control: the same failure from a device that is still connected has no other dialog
    /// to speak for it, so the import shows its own.
    /// </summary>
    [Fact]
    public async Task The_same_failure_from_a_connected_device_still_shows_its_dialog()
    {
        var (vm, importer) = await PaneWithOneFile();
        importer.Failures[TheFile] = new SdCardTransferStalledException(
            TheFile, bytesReceived: 0, SdCardTransferStallReason.TransportClosed, TimeSpan.FromSeconds(1));

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);

        var dialog = Assert.Single(_dialogs.Shown);
        Assert.Equal("Import Failed", dialog.Caption);
    }

    /// <summary>
    /// A per-file failure must not paint the card-wide error panel — that is
    /// <c>HandleImportFailure</c>'s existing rule, and it is why the notice had to be a surface of
    /// its own rather than a reuse of <c>SdCardErrorMessage</c>. Binding the notice to the error
    /// panel instead would have hidden the file list (<c>HasFiles</c> needs <c>SdCardState.Ok</c>)
    /// over one empty log.
    /// </summary>
    [Fact]
    public async Task A_per_file_failure_reports_without_painting_the_card_wide_panel()
    {
        var (vm, importer) = await PaneWithOneFile();
        importer.Failures[TheFile] = new SdCardEmptyTransferException(TheFile);

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);

        Assert.True(vm.HasImportOutcome);
        Assert.Equal(SdCardState.Ok, vm.SdCardState);
        Assert.False(vm.HasSdCardError);
        Assert.True(vm.HasFiles);
    }
    #endregion

    #region An import that finished says so
    /// <summary>
    /// The other half of #521: a successful import was equally silent. A 9,112-sample import on the
    /// phone produced no on-screen confirmation at all — only a row in the app log.
    /// </summary>
    [Fact]
    public void A_persisted_import_is_confirmed_with_what_it_imported()
    {
        var outcome = SdCardImportReport.DescribeImport(TheFile, Persisted(samples: 9112));

        Assert.False(outcome.IsFailure);
        Assert.Contains(TheFile, outcome.Message);
        Assert.Contains("9,112 samples", outcome.Message);
    }

    /// <summary>One sample is one sample, not "1 samples".</summary>
    [Fact]
    public void A_single_sample_import_is_worded_in_the_singular()
    {
        var outcome = SdCardImportReport.DescribeImport(TheFile, Persisted(samples: 1));

        Assert.Contains("1 sample.", outcome.Message);
        Assert.DoesNotContain("1 samples", outcome.Message);
    }

    /// <summary>
    /// Issue #777: the count is one sample per channel per time point, and the sentence says how
    /// many channels it covers, so "1,157 samples" from one channel is not read as a count of time
    /// points across several.
    /// </summary>
    [Theory]
    [InlineData(1157, 1, "1,157 samples from 1 channel.")]
    [InlineData(2314, 2, "2,314 samples from 2 channels.")]
    public void A_persisted_import_says_how_many_channels_the_count_covers(long samples, int channels, string expected)
    {
        var result = Persisted(samples);
        var outcome = SdCardImportReport.DescribeImport(TheFile, new SdCardImportResult
        {
            Session = result.Session,
            SamplesImported = result.SamplesImported,
            ChannelCount = channels,
            SessionPersisted = true,
            OutcomeGuidance = string.Empty,
            TimestampQuality = result.TimestampQuality,
        });

        Assert.Contains(expected, outcome.Message);
    }

    /// <summary>
    /// A good import that still owes the user a word — readings that were NaN and were left out
    /// (#412) — keeps saying both things.
    /// </summary>
    [Fact]
    public void A_persisted_import_with_guidance_reports_both()
    {
        const string guidance = "Some readings could not be read and were left out.";
        var outcome = SdCardImportReport.DescribeImport(TheFile, Persisted(samples: 10, guidance));

        Assert.Contains("10 samples", outcome.Message);
        Assert.Contains(guidance, outcome.Message);
        Assert.False(outcome.IsFailure);
    }

    /// <summary>
    /// An empty log produced no session, and the notice says which file and why — but it is NOT a
    /// failure. Nothing went wrong with the device or the app; an interrupted recording leaves such
    /// a file behind routinely, and a card full of them must not read as a card full of errors.
    /// </summary>
    [Fact]
    public async Task A_log_that_produced_no_session_is_reported_without_being_called_a_failure()
    {
        var (vm, _) = await PaneWithOneFile();

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);

        Assert.True(vm.HasImportOutcome);
        Assert.False(vm.ImportOutcomeIsFailure);
        Assert.Contains(TheFile, vm.ImportOutcomeMessage);
        Assert.Contains(RecordingSessionImporter.NoSamplesGuidance, vm.ImportOutcomeMessage);
    }

    /// <summary>The Import All summary reaches the same surface — it was a dialog too.</summary>
    [Fact]
    public async Task The_import_all_summary_reaches_the_inline_notice_as_well()
    {
        var (vm, _) = await PaneWithOneFile();

        await vm.ImportAllFilesCommand.ExecuteAsync(null);

        var dialog = Assert.Single(_dialogs.Shown);
        Assert.Equal("No Files Imported", dialog.Caption);
        Assert.Equal(dialog.Text, vm.ImportOutcomeMessage);
        Assert.False(vm.ImportOutcomeIsFailure);
        // Not green: the card has the only copy.
        Assert.True(vm.ImportOutcomeIsWarning);
    }
    #endregion

    #region The notice does not go stale
    /// <summary>
    /// Dismissable, because this notice is inline rather than modal: nothing else takes it off the
    /// screen once the user has read it.
    /// </summary>
    [Fact]
    public async Task The_notice_can_be_dismissed()
    {
        var (vm, importer) = await PaneWithOneFile();
        importer.Failures[TheFile] = new SdCardEmptyTransferException(TheFile);
        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);
        Assert.True(vm.HasImportOutcome);

        vm.ClearImportOutcomeCommand.Execute(null);

        Assert.False(vm.HasImportOutcome);
        Assert.False(vm.ImportOutcomeIsFailure);
        Assert.False(vm.ImportOutcomeIsWarning);
        Assert.Equal(string.Empty, vm.ImportOutcomeTitle);
        Assert.Equal(string.Empty, vm.ImportOutcomeMessage);
    }

    /// <summary>
    /// And the next import clears the previous one before it starts. A modal could not go stale —
    /// the user had dismissed it to get here; an inline notice can, and the failure of file A
    /// sitting beside a running import of file B is worse than no notice at all.
    /// </summary>
    [Fact]
    public async Task A_new_import_clears_the_previous_notice_before_it_runs()
    {
        var (vm, importer) = await PaneWithOneFile();
        importer.Failures[TheFile] = new SdCardEmptyTransferException(TheFile);
        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);
        Assert.True(vm.ImportOutcomeIsFailure);

        var noticeWhileRunning = "not observed";
        importer.Failures.Clear();
        importer.OnImport = _ => noticeWhileRunning = vm.ImportOutcomeMessage;

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);

        Assert.Equal(string.Empty, noticeWhileRunning);
        Assert.False(vm.ImportOutcomeIsFailure);
    }
    #endregion

    #region The outcome opens the session it made (#1214)
    /// <summary>
    /// The desktop dialog of a finished import has an Open session button beside OK. A click on it
    /// asks the host to open the new session, and the notice goes, because its session is open now.
    /// </summary>
    [Fact]
    public async Task Open_session_on_the_dialog_opens_the_imported_session()
    {
        var (vm, _) = await PaneWithOneFile();
        var session = new LoggingSession(7, "SD Import - LOG_0001");
        var opened = new List<LoggingSession>();
        vm.OpenSessionRequested += opened.Add;
        _dialogs.ActionAnswer = MessageBoxResult.Yes;

        await vm.ReportImportOutcome(SdCardImportReport.DescribeImport(TheFile, Persisted(10)), importedSession: session);

        var dialog = Assert.Single(_dialogs.Shown);
        Assert.Equal("Import Complete", dialog.Caption);
        Assert.Equal(DeviceLogsViewModel.OpenSessionLabel, dialog.Action);
        Assert.Same(session, Assert.Single(opened));
        Assert.False(vm.HasImportOutcome);
        Assert.False(vm.CanOpenImportedSession);
    }

    /// <summary>OK only closes the dialog: nothing opens, and the notice keeps its action.</summary>
    [Fact]
    public async Task OK_on_the_dialog_opens_nothing()
    {
        var (vm, _) = await PaneWithOneFile();
        var opened = new List<LoggingSession>();
        vm.OpenSessionRequested += opened.Add;
        _dialogs.ActionAnswer = MessageBoxResult.OK;

        await vm.ReportImportOutcome(
            SdCardImportReport.DescribeImport(TheFile, Persisted(10)), importedSession: new LoggingSession(7, "x"));

        Assert.Equal(DeviceLogsViewModel.OpenSessionLabel, Assert.Single(_dialogs.Shown).Action);
        Assert.Empty(opened);
        Assert.True(vm.HasImportOutcome);
        Assert.True(vm.CanOpenImportedSession);
    }

    /// <summary>
    /// A head with no dialog (the phone) gets no answer from it. Its notice has the action instead,
    /// and the action opens the session and dismisses the notice.
    /// </summary>
    [Fact]
    public async Task The_notice_opens_the_session_on_a_head_with_no_dialog()
    {
        var (vm, _) = await PaneWithOneFile();
        var session = new LoggingSession(7, "SD Import - LOG_0001");
        var opened = new List<LoggingSession>();
        vm.OpenSessionRequested += opened.Add;
        _dialogs.ActionAnswer = MessageBoxResult.None;

        await vm.ReportImportOutcome(SdCardImportReport.DescribeImport(TheFile, Persisted(10)), importedSession: session);
        Assert.Empty(opened);
        Assert.True(vm.CanOpenImportedSession);

        vm.OpenImportedSessionCommand.Execute(null);

        Assert.Same(session, Assert.Single(opened));
        Assert.False(vm.HasImportOutcome);
        Assert.False(vm.CanOpenImportedSession);
    }

    /// <summary>A dismissed notice has no session left to open.</summary>
    [Fact]
    public async Task A_dismissed_notice_opens_nothing()
    {
        var (vm, _) = await PaneWithOneFile();
        var opened = new List<LoggingSession>();
        vm.OpenSessionRequested += opened.Add;
        _dialogs.ActionAnswer = MessageBoxResult.None;
        await vm.ReportImportOutcome(
            SdCardImportReport.DescribeImport(TheFile, Persisted(10)), importedSession: new LoggingSession(7, "x"));

        vm.ClearImportOutcomeCommand.Execute(null);
        vm.OpenImportedSessionCommand.Execute(null);

        Assert.False(vm.CanOpenImportedSession);
        Assert.Empty(opened);
    }

    /// <summary>
    /// Only an import that made a session offers to open one: not a failure, not a log that made no
    /// session, and not the Import All summary, which keeps its plain OK dialog.
    /// </summary>
    [Fact]
    public async Task An_outcome_with_no_new_session_offers_no_action()
    {
        var (vm, importer) = await PaneWithOneFile();

        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);
        Assert.False(vm.CanOpenImportedSession);

        await vm.ImportAllFilesCommand.ExecuteAsync(null);
        Assert.False(vm.CanOpenImportedSession);

        importer.Failures[TheFile] = new SdCardEmptyTransferException(TheFile);
        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);
        Assert.False(vm.CanOpenImportedSession);

        Assert.Equal(3, _dialogs.Shown.Count);
        Assert.All(_dialogs.Shown, dialog => Assert.Null(dialog.Action));
    }

    /// <summary>A new import takes the action of the previous one away before it runs.</summary>
    [Fact]
    public async Task A_new_import_clears_the_previous_session_before_it_runs()
    {
        var (vm, importer) = await PaneWithOneFile();
        _dialogs.ActionAnswer = MessageBoxResult.None;
        await vm.ReportImportOutcome(
            SdCardImportReport.DescribeImport(TheFile, Persisted(10)), importedSession: new LoggingSession(7, "x"));

        var openableWhileRunning = true;
        importer.OnImport = _ => openableWhileRunning = vm.CanOpenImportedSession;
        await vm.ImportFileCommand.ExecuteAsync(vm.DeviceFiles[0]);

        Assert.False(openableWhileRunning);
    }
    #endregion

    #region The mobile view actually shows it
    /// <summary>
    /// The view-model half is useless on its own: #521 is a view-model that knew and a view that
    /// never asked. The compiler owns the member names in this file (<c>x:CompileBindings</c> is on
    /// — see <see cref="Views.DeviceLogsMobileViewBindingTests"/>); what it cannot see is the
    /// notice being deleted from the markup, which would put the pane back exactly where the issue
    /// found it with every other test still green.
    /// </summary>
    [Theory]
    [InlineData("HasImportOutcome")]
    [InlineData("ImportOutcomeMessage")]
    [InlineData("ImportOutcomeIsFailure")]
    [InlineData("ImportOutcomeIsWarning")]
    [InlineData("ImportOutcomeTitle")]
    [InlineData("ClearImportOutcomeCommand")]
    [InlineData("CanOpenImportedSession")]
    [InlineData("OpenImportedSessionCommand")]
    public void The_mobile_pane_binds_the_import_outcome(string member) =>
        Assert.Contains(
            $"{{Binding {member}}}",
            BindingFacts.Source("Daqifi.Avalonia/Views/Mobile/DeviceLogsMobileView.axaml"),
            StringComparison.Ordinal);

    /// <summary>
    /// And the size, on both heads. Parsed rather than searched: each of these views carries a
    /// comment that names <c>SizeDisplay</c>, so a whole-file substring check would be satisfied by
    /// the prose after the binding itself was gone.
    /// </summary>
    [Theory]
    [InlineData("Daqifi.Avalonia/Views/Mobile/DeviceLogsMobileView.axaml")]
    [InlineData("Daqifi.Avalonia/Daqifi.Desktop/View/DeviceLogsView.axaml")]
    public void Both_log_listings_show_the_file_size(string view)
    {
        var root = XDocument.Parse(BindingFacts.Source(view)).Root!;

        var bound = root.Descendants()
            .Where(e => e.Name.LocalName == "TextBlock")
            .Any(e => e.Attribute("Text")?.Value == "{Binding SizeDisplay}");

        Assert.True(bound, $"{view}: no TextBlock binds SizeDisplay, so the log listing does not " +
                           "show how big each file is (#521).");
    }
    #endregion

    #region Harness
    private async Task<(DeviceLogsViewModel Vm, RecordingSessionImporter Importer)> PaneWithOneFile()
    {
        var device = new RecordingStreamingDevice("AAAA0001")
        {
            SdCardFiles = [new SdCardFile { FileName = TheFile }],
        };
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _registered.Add(device);

        var importer = new RecordingSessionImporter();
        var vm = new DeviceLogsViewModel(new RecordingAppLogger(), importer, _dialogs);
        _panes.Add(vm);
        vm.SetViewVisible(true);

        if (vm.InitialRefreshTask != null)
        {
            await vm.InitialRefreshTask;
        }

        Assert.Same(device, vm.SelectedDevice);
        Assert.Equal(SdCardState.Ok, vm.SdCardState);
        Assert.Single(vm.DeviceFiles);

        return (vm, importer);
    }

    /// <summary>
    /// A result standing for an import that landed a finished session — the branch the view model
    /// cannot be driven through here, which is why the wording is described by a pure method.
    /// </summary>
    private static SdCardImportResult Persisted(long samples, string guidance = "") =>
        new()
        {
            Session = new LoggingSession(),
            SamplesImported = samples,
            SessionPersisted = true,
            OutcomeGuidance = guidance,
            TimestampQuality = new ImportTimestampQuality(),
        };

    /// <summary>
    /// Records what it was asked for and can be told to fail a named file. A request it does not
    /// fail answers with a result carrying no persisted session.
    /// </summary>
    private sealed class RecordingSessionImporter : ISdCardSessionImporter
    {
        internal const string NoSamplesGuidance = "The log held no samples.";

        internal Dictionary<string, Exception> Failures { get; } = [];

        internal Action<string>? OnImport { get; set; }

        /// <summary>The session that an import stores; none, and the log gives no session.</summary>
        internal LoggingSession? Stored { get; set; }

        public Task<SdCardImportResult> ImportFromDeviceAsync(
            IStreamingDevice device,
            string fileName,
            IProgress<ImportProgress>? progress = null,
            CancellationToken ct = default, IReadOnlyList<string>? laterParts = null)
        {
            OnImport?.Invoke(fileName);

            if (Failures.TryGetValue(fileName, out var failure))
            {
                return Task.FromException<SdCardImportResult>(failure);
            }

            return Task.FromResult(new SdCardImportResult
            {
                Session = Stored ?? new LoggingSession(),
                SamplesImported = Stored is null ? 0 : 1,
                SessionPersisted = Stored is not null,
                OutcomeGuidance = Stored is null ? NoSamplesGuidance : string.Empty,
                TimestampQuality = new ImportTimestampQuality(),
            });
        }
    }

    /// <summary>Records every dialog instead of showing it.</summary>
    private sealed class RecordingMessageBox : IMessageBoxService
    {
        /// <summary>Each dialog, with the label of its action button, or null for OK only.</summary>
        internal List<(string Caption, string Text, string? Action)> Shown { get; } = [];

        /// <summary>Runs when a dialog opens, so a test can read what the pane shows behind it.</summary>
        internal Action? OnShow { get; set; }

        /// <summary>The button a dialog with an action answers with.</summary>
        internal MessageBoxResult ActionAnswer { get; set; } = MessageBoxResult.OK;

        public Task<MessageBoxResult> ShowAsync(
            string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon)
        {
            OnShow?.Invoke();
            Shown.Add((caption, messageBoxText, null));
            return Task.FromResult(MessageBoxResult.OK);
        }

        public Task<MessageBoxResult> ShowWithActionAsync(
            string messageBoxText, string caption, string actionLabel, MessageBoxImage icon)
        {
            OnShow?.Invoke();
            Shown.Add((caption, messageBoxText, actionLabel));
            return Task.FromResult(ActionAnswer);
        }
    }
    #endregion
}

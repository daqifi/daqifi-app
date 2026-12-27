using System.ComponentModel;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.DiskSpace;
using Daqifi.Desktop.DiskSpace;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// A run from its start to its stop: START (a preview), REC, and the <see cref="DaqifiViewModel.IsLogging"/>
/// setter. The threads of a start are in <see cref="StartOffUiThreadTests"/>, the refusals in
/// <see cref="DeviceRefusalCrashTests"/>.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class LoggingRunTests : IDisposable
{
    private readonly DaqifiViewModel _shell;
    private readonly RecordingStreamingDevice _device = new("Nq1-RUN");
    private readonly List<string> _seen = [];

    public LoggingRunTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        LoggingManager.Instance.Active = false;
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        _shell = new DaqifiViewModel(new NullDialogService());
        _shell.ConnectedDevices.Add(_device);
    }

    public void Dispose()
    {
        try { _shell.IsLogging = false; } catch { /* best-effort cleanup */ }
        LoggingManager.Instance.Active = false;
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        _shell.Dispose();
    }

    /// <summary>
    /// A view reads the state when a property is announced, and the logging manager opens and closes
    /// the session between two announcements. So the order, the state behind each announcement and
    /// the place of the device commands are what the user sees.
    /// </summary>
    [Theory]
    [MemberData(nameof(Orders))]
    public void ARun_AnnouncesItsPartsInThisOrder(string name, string[] expected)
    {
        Watch();
        Scenarios[name](this);
        Assert.Equal(expected, _seen.Where(line => Parts.Contains(line.Split(' ')[0])));
    }

    /// <summary>The state of the run and the device commands. The rest follows from these in the shell.</summary>
    private static readonly HashSet<string> Parts =
    [
        "IsLogging", "IsRecording", "IsPreviewing", "IsStartingRun", "CanToggleLogging", "IsSdCardLoggingActive",
        "RecordingOutcome", "InitializeStreaming", "StopStreaming", "StartSdCardLogging", "StopSdCardLogging", "--",
    ];

    private static readonly Dictionary<string, Action<LoggingRunTests>> Scenarios = new()
    {
        ["START, then STOP"] = t =>
        {
            t._shell.ToggleStreamCommand.Execute(null);
            t._seen.Add("--");
            t._shell.ToggleStreamCommand.Execute(null);
        },
        ["REC from idle, then REC off"] = t =>
        {
            t._shell.IsRecording = true;
            t._seen.Add("--");
            t._shell.IsRecording = false;
        },
        ["REC in a preview, then REC off"] = t =>
        {
            t._shell.ToggleStreamCommand.Execute(null);
            t._seen.Clear();
            t._shell.IsRecording = true;
            t._seen.Add("--");
            t._shell.IsRecording = false;
        },
        ["the setter on, then off"] = t =>
        {
            t._shell.IsLogging = true;
            t._seen.Add("--");
            t._shell.IsLogging = false;
        },
        ["START that the device refuses"] = t =>
        {
            t._device.Refusals["InitializeStreaming"] = new InvalidOperationException("no");
            t._shell.ToggleStreamCommand.Execute(null);
        },
        ["REC to the SD card, then REC off"] = t =>
        {
            t._shell.SelectedLoggingMode = "Log to Device";
            t._seen.Clear();
            t._shell.IsRecording = true;
            t._seen.Add("--");
            t._shell.IsRecording = false;
        },
    };

    public static TheoryData<string, string[]> Orders => new()
    {
        {
            "START, then STOP",
            [
                "IsLogging [LP ]", "IsRecording [LP ]", "IsPreviewing [LP ]", "CanToggleLogging [LPS ]",
                "IsStartingRun [LPS ]", "InitializeStreaming [LPS Ap]", "CanToggleLogging [LP Ap]",
                "IsStartingRun [LP Ap]", "IsLogging [LP Ap]", "IsRecording [LP Ap]", "IsPreviewing [LP Ap]",
                "IsSdCardLoggingActive [LP Ap]", "CanToggleLogging [LP Ap]",
                "--",
                "IsLogging [ Ap]", "IsRecording [ Ap]", "IsPreviewing [ Ap]", "StopStreaming [ ]",
                "IsLogging [ ]", "IsRecording [ ]", "IsPreviewing [ ]", "IsSdCardLoggingActive [ ]",
                "CanToggleLogging [ ]",
            ]
        },
        {
            "REC from idle, then REC off",
            [
                "IsLogging [LR ]", "IsRecording [LR ]", "IsPreviewing [LR ]", "CanToggleLogging [LRS ]",
                "IsStartingRun [LRS ]", "InitializeStreaming [LRS A]", "CanToggleLogging [LR A]",
                "IsStartingRun [LR A]", "IsLogging [LR A]", "IsRecording [LR A]", "IsPreviewing [LR A]",
                "IsSdCardLoggingActive [LR A]", "CanToggleLogging [LR A]",
                "--",
                "IsLogging [ A]", "IsRecording [ A]", "IsPreviewing [ A]", "RecordingOutcome [ ]",
                "StopStreaming [ ]", "IsLogging [ ]", "IsRecording [ ]", "IsPreviewing [ ]",
                "IsSdCardLoggingActive [ ]", "CanToggleLogging [ ]",
            ]
        },
        {
            "REC in a preview, then REC off",
            [
                "CanToggleLogging [LPS Ap]", "IsStartingRun [LPS Ap]", "CanToggleLogging [LP Ap]",
                "IsStartingRun [LP Ap]", "IsRecording [LR A]", "IsPreviewing [LR A]",
                "--",
                "RecordingOutcome [LP Ap]", "IsRecording [LP Ap]", "IsPreviewing [LP Ap]",
            ]
        },
        {
            "the setter on, then off",
            [
                "IsLogging [LR ]", "IsRecording [LR ]", "IsPreviewing [LR ]", "InitializeStreaming [LR A]",
                "IsLogging [LR A]", "IsRecording [LR A]", "IsPreviewing [LR A]", "IsSdCardLoggingActive [LR A]",
                "CanToggleLogging [LR A]",
                "--",
                "IsLogging [ A]", "IsRecording [ A]", "IsPreviewing [ A]", "RecordingOutcome [ ]",
                "StopStreaming [ ]", "IsLogging [ ]", "IsRecording [ ]", "IsPreviewing [ ]",
                "IsSdCardLoggingActive [ ]", "CanToggleLogging [ ]",
            ]
        },
        {
            "START that the device refuses",
            [
                "IsLogging [LP ]", "IsRecording [LP ]", "IsPreviewing [LP ]", "CanToggleLogging [LPS ]",
                "IsStartingRun [LPS ]", "InitializeStreaming [LPS Ap]", "CanToggleLogging [LP Ap]",
                "IsStartingRun [LP Ap]", "IsLogging [ ]", "IsRecording [ ]", "IsPreviewing [ ]",
                "IsSdCardLoggingActive [ ]", "CanToggleLogging [ ]",
            ]
        },
        {
            "REC to the SD card, then REC off",
            [
                "IsLogging [LR ]", "IsRecording [LR ]", "IsPreviewing [LR ]", "CanToggleLogging [LRS ]",
                "IsStartingRun [LRS ]", "StartSdCardLogging [LRS A]", "CanToggleLogging [LR A]",
                "IsStartingRun [LR A]", "IsLogging [LR A]", "IsRecording [LR A]", "IsPreviewing [LR A]",
                "IsSdCardLoggingActive [LR A]", "CanToggleLogging [LR A]",
                "--",
                "IsLogging [LR A]", "IsRecording [LR A]", "IsPreviewing [LR A]", "StopSdCardLogging [LR ]",
                "RecordingOutcome [ ]", "RecordingOutcome [ ]", "IsLogging [ ]", "IsRecording [ ]",
                "IsPreviewing [ ]", "IsSdCardLoggingActive [ ]", "CanToggleLogging [ ]",
            ]
        },
    };

    /// <summary>
    /// The disk is too full: no recording starts, from idle or in a preview, and the switch goes
    /// back. A preview writes nothing, so it starts, and it continues after a refused REC.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFullDisk_StopsARecordingBeforeItStarts_ButNoPreview(bool inPreview)
    {
        var monitor = Disk(DiskSpaceLevel.Critical);
        if (inPreview)
        {
            _shell.ToggleStreamCommand.Execute(null);
            Assert.True(_shell.IsPreviewing);
        }

        var announced = new List<string?>();
        _shell.PropertyChanged += (_, e) => announced.Add(e.PropertyName);
        _device.Commands.Clear();

        _shell.IsRecording = true;

        Assert.False(_shell.IsRecording);
        Assert.Contains(nameof(DaqifiViewModel.IsRecording), announced);
        Assert.False(_shell.IsStartingRun);
        Assert.Equal(inPreview, _shell.IsPreviewing);
        Assert.Equal(inPreview, LoggingManager.Instance.Active);
        Assert.False(LoggingManager.Instance.IsRecording);
        Assert.Empty(_device.Commands);
        Assert.Empty(monitor.StartCalls);
    }

    /// <summary>
    /// The monitor runs only while a run records, and it does not repeat a warning that the start
    /// already showed.
    /// </summary>
    [Theory]
    [InlineData(DiskSpaceLevel.Ok, false, false)]
    [InlineData(DiskSpaceLevel.Warning, false, true)]
    [InlineData(DiskSpaceLevel.Ok, true, false)]
    [InlineData(DiskSpaceLevel.Warning, true, true)]
    public void TheDiskIsWatched_WhileARunRecords(DiskSpaceLevel level, bool inPreview, bool warningShown)
    {
        var monitor = Disk(level);
        if (inPreview)
        {
            _shell.ToggleStreamCommand.Execute(null);
            Assert.Empty(monitor.StartCalls);
        }

        _shell.IsRecording = true;
        Assert.True(_shell.IsRecording);
        Assert.Equal([warningShown], monitor.StartCalls);

        var stops = monitor.StopCalls;
        _shell.IsRecording = false;
        Assert.True(monitor.StopCalls > stops);
        Assert.Equal(inPreview, _shell.IsPreviewing);
    }

    /// <summary>
    /// A log to the SD card saves no samples on this computer, so a full disk here does not refuse
    /// it, and nothing watches the disk while it runs.
    /// </summary>
    [Theory]
    [InlineData(DiskSpaceLevel.Ok, false)]
    [InlineData(DiskSpaceLevel.Critical, false)]
    [InlineData(DiskSpaceLevel.Critical, true)]
    public void ALogToTheSdCard_DoesNotDependOnTheDisk(DiskSpaceLevel level, bool throughTheSetter)
    {
        var monitor = Disk(level);
        _shell.SelectedLoggingMode = "Log to Device";
        _device.Commands.Clear();

        if (throughTheSetter) { _shell.IsLogging = true; } else { _shell.IsRecording = true; }

        Assert.Equal(["StartSdCardLogging"], _device.Commands);
        Assert.Empty(monitor.StartCalls);
    }

    /// <summary>
    /// A board can still write a log to its card from before it connected, while the app is in Stream
    /// to App. The run then saves the samples of the other board here, so the disk counts.
    /// </summary>
    [Theory]
    [InlineData(DiskSpaceLevel.Critical, false)]
    [InlineData(DiskSpaceLevel.Ok, true)]
    public void ARunToTheApp_DependsOnTheDisk_WhenAnotherBoardLogsToItsCard(DiskSpaceLevel level, bool starts)
    {
        var monitor = Disk(level);
        var other = new RecordingStreamingDevice("Nq1-CARD");
        other.StartSdCardLogging();
        _shell.ConnectedDevices.Add(other);
        _device.Commands.Clear();

        _shell.IsLogging = true;

        Assert.Equal(starts, _device.Commands.Contains("InitializeStreaming"));
        Assert.Equal(starts ? 1 : 0, monitor.StartCalls.Count);
    }

    /// <summary>A start that every device refuses records nothing, so nothing watches the disk.</summary>
    [Fact]
    public void ARefusedStart_StopsTheDiskMonitor()
    {
        var monitor = Disk(DiskSpaceLevel.Ok);
        _device.Refusals["InitializeStreaming"] = new InvalidOperationException("no");

        _shell.IsRecording = true;

        Assert.False(_shell.IsLogging);
        Assert.Single(monitor.StartCalls);
        Assert.Equal(1, monitor.StopCalls);
    }

    /// <summary>
    /// REC from idle when the session row cannot be written (#183): the switch goes back, the user
    /// reads why, and no device starts.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARecordingWithNoSessionRow_DoesNotStart(bool throughTheSetter)
    {
        using var broken = new BrokenAppDatabase();

        if (throughTheSetter) { _shell.IsLogging = true; } else { _shell.IsRecording = true; }

        Assert.False(_shell.IsLogging);
        Assert.False(_shell.IsStartingRun);
        Assert.False(LoggingManager.Instance.Active);
        Assert.NotNull(LoggingManager.Instance.SessionStartFailure);
        Assert.Contains(_shell.NotificationList, n => n.Message == LoggingManager.Instance.SessionStartFailure);
        Assert.Empty(_device.Commands);
    }

    private FakeDiskSpaceMonitor Disk(DiskSpaceLevel level)
    {
        var monitor = new FakeDiskSpaceMonitor { PreLoggingResult = new(40L * 1024 * 1024, level) };
        _shell.Run.DiskSpace = new DiskSpaceMonitorCoordinator(new SilentHost(), monitor, new RecordingAppLogger());
        return monitor;
    }

    /// <summary>
    /// Writes down each announcement and each device command. The letters are what a reader finds
    /// then: L logging, R recording, P preview, S starting; the manager: A active, p preview.
    /// </summary>
    private void Watch()
    {
        _device.OnCommand = command => _seen.Add($"{command} [{State()}]");
        _shell.PropertyChanged += (_, e) => _seen.Add($"{e.PropertyName} [{State()}]");
    }

    private string State() => string.Concat(
        _shell.IsLogging ? "L" : "", _shell.IsRecording ? "R" : "", _shell.IsPreviewing ? "P" : "",
        _shell.IsStartingRun ? "S" : "", " ",
        LoggingManager.Instance.Active ? "A" : "", LoggingManager.Instance.IsPreview ? "p" : "");

    /// <summary>
    /// Gives the logging manager a database with no tables, as a damaged one has (#183), until the
    /// test ends.
    /// </summary>
    private sealed class BrokenAppDatabase : IDisposable
    {
        private readonly string _directory =
            Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "broken-" + Guid.NewGuid().ToString("N"));

        private readonly object? _real = StartOffUiThreadTests.AppDatabaseField.GetValue(LoggingManager.Instance);

        public BrokenAppDatabase()
        {
            Directory.CreateDirectory(_directory);
            var path = Path.Combine(_directory, "DAQiFiDatabase.db");
            File.WriteAllBytes(path, []);
            StartOffUiThreadTests.AppDatabaseField.SetValue(LoggingManager.Instance, TestDatabase.Contexts(path));
        }

        public void Dispose()
        {
            StartOffUiThreadTests.AppDatabaseField.SetValue(LoggingManager.Instance, _real);
            try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    private sealed class SilentHost : IDiskSpaceMonitorHost
    {
        public void StopLogging() { }

        public Task ShowDiskSpaceMessageAsync(string title, string message) => Task.CompletedTask;
    }
}

using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.ViewModels;
using Daqifi.Avalonia.Views;
using Daqifi.Desktop;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// #980: a session stored the rate the user asked for, not the rate the device recorded at. The
/// session row is saved before the devices start, and each device lowers its rate during its start
/// to what its enabled channels can sustain (<c>HoldRateToCurrentConfigurationCap</c>). Logged
/// Data showed "22 kHz" for a recording made at 3518 Hz. The figures are the bench board's: 16
/// analog inputs at 22000 Hz record at 3518 Hz.
/// </summary>
/// <remarks>
/// In <see cref="ConnectionManagerSingletonCollection"/>: the session start reads
/// <c>ConnectionManager.Instance</c> for its device rows, and the desktop start writes
/// <c>LoggingManager.Instance</c>.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class SessionRecordedRateTests : IDisposable
{
    private const int RequestedHz = 22000;
    private const int CappedHz = 3518;

    private readonly RecordingStreamingDevice _device =
        new("Nq1-980") { StreamingFrequency = RequestedHz, MaxStreamingFrequency = RequestedHz };

    private readonly PaneTestChannel _ai0 = new("AI0", ChannelType.Analog, ChannelDirection.Input, isActive: true);

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "session-rate-" + Guid.NewGuid().ToString("N"));

    private readonly List<IDisposable> _disposables = [];

    public SessionRecordedRateTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _ai0.DeviceSerialNo = _device.DeviceSerialNo;
        _device.DataChannels = [_ai0];
        ConnectionManager.Instance.RegisterConnectedDevice(_device);
    }

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            try { disposable.Dispose(); } catch { /* best-effort cleanup */ }
        }
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
        try { LoggingManager.Instance.Unsubscribe(_ai0); } catch { /* best-effort cleanup */ }
        try { ConnectionManager.Instance.UnregisterConnectedDevice(_device); } catch { /* best-effort cleanup */ }
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    /// <summary>The issue's first check: REC from idle, and the device lowers the rate as it starts.</summary>
    [Fact]
    public void A_recording_from_idle_stores_the_rate_the_device_lowered_to()
    {
        LowersTheRateWhenItStarts();
        var shell = Shell();

        shell.IsRecording = true;

        AssertSessionRate(CappedHz, "3.52 kHz");
    }

    /// <summary>The same for the LOGGING toggle, which starts the devices on the UI thread.</summary>
    [Fact]
    public void A_start_from_the_logging_toggle_stores_the_rate_the_device_lowered_to()
    {
        LowersTheRateWhenItStarts();
        var shell = Shell();

        shell.IsLogging = true;

        AssertSessionRate(CappedHz, "3.52 kHz");
    }

    /// <summary>The issue's fourth check: a rate under the cap is stored as it was asked for.</summary>
    [Fact]
    public void A_rate_under_the_cap_is_stored_unchanged()
    {
        _device.StreamingFrequency = 1000;
        var shell = Shell();

        shell.IsRecording = true;

        AssertSessionRate(1000, "1 kHz");
        Assert.Empty(shell.NotificationList);
    }

    /// <summary>
    /// The issue's second check: the start that lowers the rate shows one notice in the bell, and it
    /// names both rates. Before, only the log file said so.
    /// </summary>
    [Fact]
    public void A_lowered_rate_gives_one_notice_that_names_both_rates()
    {
        LowersTheRateWhenItStarts();
        var shell = Shell();

        shell.IsRecording = true;

        var notice = Assert.Single(shell.NotificationList);
        Assert.Equal(
            $"{_device.ShortLabel}: The 22 kHz you set is too fast for the enabled channels, so the device runs at 3.52 kHz.",
            notice.Message);
        // Owned by the device, so the bell drops it when the device disconnects.
        Assert.Equal(_device.DeviceSerialNo, notice.DeviceSerialNo);
        Assert.Equal(1, shell.NotificationCount);
    }

    /// <summary>A preview is lowered the same way, and says so the same way.</summary>
    [Fact]
    public void A_preview_at_a_lowered_rate_gives_the_notice_too()
    {
        LowersTheRateWhenItStarts();
        var shell = Shell();

        shell.StartLiveViewCommand.Execute(null);

        Assert.True(shell.IsPreviewing, "Arrangement: START did not start a preview.");
        Assert.Contains("so the device runs at 3.52 kHz.", Assert.Single(shell.NotificationList).Message);
    }

    /// <summary>The same lowering at the next start does not add a second notice.</summary>
    [Fact]
    public void The_same_lowering_again_does_not_add_a_second_notice()
    {
        LowersTheRateWhenItStarts();
        var shell = Shell();
        shell.IsRecording = true;
        shell.IsLogging = false;

        shell.IsRecording = true;

        Assert.Single(shell.NotificationList);
    }

    /// <summary>
    /// The phone's recorder, over a manager and database of the test's own: the rate the device
    /// streams at after its start replaces the one the session row was saved with.
    /// </summary>
    [Fact]
    public void The_phone_recorder_stores_the_rate_the_device_lowered_to()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        var contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(contexts, path);
        var manager = new LoggingManager(contexts, Path.Combine(_directory, "profiles.xml")) { CurrentMode = LoggingMode.Stream };
        // The session is opened here as Start opens it, but without a DatabaseLogger: its writer
        // marshals to the UI thread, and no dispatcher runs in this project. No sample is written.
        manager.Subscribe(_ai0);
        manager.Active = true;
        var recorder = new LoggingManagerStreamRecorder(
            () => manager, () => contexts, _ => throw new InvalidOperationException("No writer here."), TimeSpan.FromSeconds(30));
        try
        {
            Assert.Equal(RequestedHz, StoredRate(contexts, manager.Session.ID));

            _device.RunningStreamingFrequency = CappedHz;
            recorder.RecordStreamingRate(_device);

            Assert.Equal(CappedHz, StoredRate(contexts, manager.Session.ID));
            Assert.Equal("3.52 kHz", manager.Session.FrequencyDisplay);
        }
        finally
        {
            manager.Active = false;
        }
    }

    /// <summary>
    /// REC during a preview that the start lowered: the session row is saved without a new start,
    /// so the row itself must hold the rate the device runs at (review of #1258).
    /// </summary>
    [Fact]
    public void A_recording_started_during_a_lowered_preview_stores_the_rate_the_device_runs_at()
    {
        LowersTheRateWhenItStarts();
        var shell = Shell();
        shell.StartLiveViewCommand.Execute(null);
        Assert.True(shell.IsPreviewing, "Arrangement: START did not start a preview.");

        shell.IsRecording = true;

        Assert.Equal(1, _device.Commands.Count(c => c == "InitializeStreaming"));
        AssertSessionRate(CappedHz, "3.52 kHz");
    }

    /// <summary>
    /// The same on the phone: REC during a stream opens the session row while the device already
    /// runs at the lowered rate, with no start to correct it after.
    /// </summary>
    [Fact]
    public void The_phone_session_opened_during_a_lowered_stream_stores_the_rate_the_device_runs_at()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "DAQiFiDatabase.db");
        var contexts = TestDatabase.Contexts(path);
        DatabaseMigrator.ApplyMigrations(contexts, path);
        var manager = new LoggingManager(contexts, Path.Combine(_directory, "profiles.xml")) { CurrentMode = LoggingMode.Stream };
        _device.RunningStreamingFrequency = CappedHz;
        manager.Subscribe(_ai0);
        try
        {
            manager.Active = true;

            Assert.Equal(CappedHz, StoredRate(contexts, manager.Session.ID));
            Assert.Equal("3.52 kHz", manager.Session.FrequencyDisplay);
        }
        finally
        {
            manager.Active = false;
        }
    }

    /// <summary>With no session open (a preview), nothing is written and nothing throws.</summary>
    [Fact]
    public void Without_an_open_session_nothing_is_written()
    {
        var shell = Shell();
        shell.StartLiveViewCommand.Execute(null);
        Assert.True(shell.IsPreviewing, "Arrangement: START did not start a preview.");

        LoggingManager.Instance.RecordStreamingRates([_device]);

        Assert.False(LoggingManager.Instance.IsRecording);
    }

    /// <summary>
    /// What <c>HoldRateToCurrentConfigurationCap</c> does inside the start: the device runs at a
    /// lowered copy, and the rate that was set stays (#1254).
    /// </summary>
    private void LowersTheRateWhenItStarts() =>
        _device.OnCommand = command =>
        {
            if (command == "InitializeStreaming")
            {
                _device.RunningStreamingFrequency = CappedHz;
            }
        };

    private DaqifiViewModel Shell()
    {
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        LoggingManager.Instance.Subscribe(_ai0);
        var shell = new DaqifiViewModel(new NullDialogService())
        {
            StreamingFrequencyMemory = new DaqifiSettings(Path.Combine(_directory, "DAQifiConfiguration.xml"))
        };
        _disposables.Add(shell);
        shell.ConnectedDevices.Add(_device);
        // Disposed before the shell, so the run ends while the shell can still stop it.
        _disposables.Insert(0, new Cleanup(() => shell.IsLogging = false));
        return shell;
    }

    /// <summary>The rate the open session holds in memory (the list row) and in the database (Logged Data).</summary>
    private static void AssertSessionRate(int expectedHz, string expectedDisplay)
    {
        var manager = LoggingManager.Instance;
        Assert.True(manager.IsRecording, "Arrangement: the start opened no session.");
        Assert.Equal(expectedHz, Assert.Single(manager.Session.DeviceMetadata).SamplingFrequencyHz);
        Assert.Equal(expectedDisplay, manager.Session.FrequencyDisplay);
        var contexts = Daqifi.Desktop.App.ServiceProvider.GetRequiredService<IDbContextFactory<LoggingContext>>();
        Assert.Equal(expectedHz, StoredRate(contexts, manager.Session.ID));
    }

    private static int StoredRate(IDbContextFactory<LoggingContext> contexts, int sessionId)
    {
        using var context = contexts.CreateDbContext();
        return context.SessionDeviceMetadata.Single(m => m.LoggingSessionID == sessionId).SamplingFrequencyHz;
    }

    private sealed class Cleanup(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}

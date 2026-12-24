using Daqifi.Desktop.UpdateVersion;
using Xunit;

namespace Daqifi.Avalonia.Tests.UpdateVersion;

/// <summary>
/// "Restart to update" ends the Sentry session of the old version, so that Sentry records it as
/// <c>exited</c>, not <c>abnormal</c>. The updater exits the app itself, so the lifetime <c>Exit</c>
/// work does not run unless <see cref="UpdaterHandOff"/> runs it. These tests record the order of the
/// steps. What they cannot show is Velopack itself: <c>Update.exe</c> and its wait for this process.
/// </summary>
public sealed class UpdaterHandOffTests : IDisposable
{
    private readonly List<string> _steps = [];
    private readonly string _notes = Path.Combine(Path.GetTempPath(), $"daqifi-handoff-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_notes, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    private void Run(Action? startUpdater = null, Action? closeLogging = null, Action? beforeExit = null) =>
        UpdaterHandOff.Run(
            startUpdater ?? (() => _steps.Add("start updater")),
            beforeExit ?? (() => _steps.Add("stop devices")),
            closeLogging ?? (() => _steps.Add("close logging")),
            () => _steps.Add("exit"));

    [Fact]
    public void The_session_ends_after_the_updater_starts_and_before_the_app_exits()
    {
        Run();

        Assert.Equal(["start updater", "stop devices", "close logging", "exit"], _steps);
    }

    /// <summary>The app continues, so its Sentry session and logging must continue too.</summary>
    [Fact]
    public void An_updater_that_cannot_start_leaves_logging_open_and_the_app_running()
    {
        var failure = new InvalidOperationException("Update.exe could not be started.");

        var thrown = Assert.Throws<InvalidOperationException>(() => Run(startUpdater: () => throw failure));

        Assert.Same(failure, thrown);
        Assert.Empty(_steps);
    }

    /// <summary>The updater already waits for this process: the app must exit all the same.</summary>
    [Fact]
    public void Logging_that_fails_to_close_does_not_stop_the_exit()
    {
        Run(closeLogging: () =>
        {
            _steps.Add("close logging");
            throw new ObjectDisposedException("Sentry");
        });

        Assert.Equal(["start updater", "stop devices", "close logging", "exit"], _steps);
    }

    [Fact]
    public void Devices_that_do_not_stop_do_not_stop_the_exit()
    {
        Run(beforeExit: () => throw new IOException("The port is gone."));

        Assert.Equal(["start updater", "close logging", "exit"], _steps);
    }

    /// <summary>
    /// <see cref="PendingUpdateMarker.HandOver"/> runs the hand-off only when the install goes ahead.
    /// When another copy runs from the install, nothing is installed and the session stays open.
    /// </summary>
    [Fact]
    public void An_install_in_use_elsewhere_does_not_end_the_session()
    {
        var marker = new PendingUpdateMarker(_notes, Path.Combine(_notes, "install"), new AppCopy(@"PC\alice", 1, 1001, "DAQiFi"));

        Assert.Throws<InvalidOperationException>(() =>
            PendingUpdateMarker.HandOver(marker, "4.0.1", needsElevation: true, isInstallInUseElsewhere: () => true, () => Run()));

        Assert.Empty(_steps);
    }

    /// <summary>On an install for all users with nowhere to write the note, nothing is installed either.</summary>
    [Fact]
    public void An_install_refused_for_want_of_a_note_does_not_end_the_session()
    {
        Assert.Throws<InvalidOperationException>(() =>
            PendingUpdateMarker.HandOver(null, "4.0.1", needsElevation: true, isInstallInUseElsewhere: () => false, () => Run()));

        Assert.Empty(_steps);
    }

    [Fact]
    public void An_install_that_goes_ahead_runs_the_whole_hand_off()
    {
        var marker = new PendingUpdateMarker(_notes, Path.Combine(_notes, "install"), new AppCopy(@"PC\alice", 1, 1001, "DAQiFi"));

        PendingUpdateMarker.HandOver(marker, "4.0.1", needsElevation: true, isInstallInUseElsewhere: () => false, () => Run());

        Assert.Equal(["start updater", "stop devices", "close logging", "exit"], _steps);
    }
}

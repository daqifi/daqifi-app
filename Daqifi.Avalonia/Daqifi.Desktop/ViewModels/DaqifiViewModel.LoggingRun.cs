namespace Daqifi.Desktop.ViewModels;

/// <summary>
/// The run in the shell: the values that the views and the tools bind, and what the run tells the
/// user. The run itself is in <see cref="LoggingRun"/>.
/// </summary>
public partial class DaqifiViewModel
{
    /// <summary>The run. The shell announces its changes under the same names.</summary>
    internal LoggingRun Run { get; }

    /// <summary>
    /// True while a run is on, or while a connected device logs to its SD card. The START button, the
    /// labels and the header chips read it. A write starts or stops the run at once.
    /// </summary>
    // @port: Daqifi.Desktop.ViewModels.DaqifiViewModel.IsLogging
    public bool IsLogging { get => Run.IsLogging; set => Run.IsLogging = value; }

    /// <inheritdoc cref="LoggingRun.IsStartingRun"/>
    public bool IsStartingRun => Run.IsStartingRun;

    /// <summary>
    /// True while the run records. The REC switch and Ctrl/Cmd+L write it. See
    /// <see cref="LoggingRun.IsRecording"/>.
    /// </summary>
    public bool IsRecording { get => Run.IsRecording; set => Run.IsRecording = value; }

    /// <inheritdoc cref="LoggingRun.IsPreviewing"/>
    public bool IsPreviewing => Run.IsPreviewing;

    /// <summary>
    /// The Channels pane keeps the clicks it gets during this start and applies them in one restart
    /// when it ends (#1255). Before, a click during the restart was refused with no sign: 25 of 30
    /// fast clicks were lost. A recording start says false, so the pane keeps its lock then.
    /// </summary>
    bool IChannelSelectionHost.IsStartingPreview => Run.IsStartingPreview;

    bool ILoggingDevicesHost.IsQuitting => _isQuitting;

    void ILoggingDevicesHost.ReportLoggingProblem(string title, string message) => ReportLoggingProblem(title, message);

    void ILoggingDevicesHost.OnLoggingModeChanged() => RefreshCanToggleLogging();

    ClosingRecording? ILoggingRunHost.RecordingAboutToClose() => RecordingAboutToClose();

    ClosingSdRecording ILoggingRunHost.SdRecordingAboutToClose() => SdRecordingAboutToClose();

    void ILoggingRunHost.ReportClosedRecording(ClosingRecording? closed) => ReportClosedRecording(closed);

    void ILoggingRunHost.ReportClosedSdRecording(ClosingSdRecording closed) => ReportClosedSdRecording(closed);

    void ILoggingRunHost.DismissRecordingOutcome() => DismissRecordingOutcome();

    void ILoggingRunHost.ReportRefusedScaling() => ReportRefusedScaling();

    void ILoggingRunHost.ReportLoggingCouldNotStart(string message) => ReportLoggingCouldNotStart(message);

    // The alarms and the math channels must know a new name before the first sample.
    void ILoggingRunHost.OnRunOpened() => SignalLab?.RefreshAlways();

    void ILoggingRunHost.RefreshCanToggleLogging() => RefreshCanToggleLogging();

    void ILoggingRunHost.NotifyStreamingStopped()
    {
        DeviceLogsViewModel?.NotifyStreamingStopped();
        // Here, not when IsLogging changes: after that one more sample can come and raise an alarm that never ends.
        SignalLab?.EndRun();
    }
}

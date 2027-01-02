using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Models;

namespace Daqifi.Desktop.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    private readonly DaqifiSettings _settings;
    private readonly ErrorReports _reports;

    /// <summary>
    /// Downstream addition. Both heads construct this view model once, the first time their
    /// settings pane is opened, which is the moment to hand over anything the settings load had
    /// to report.
    /// </summary>
    public SettingsViewModel()
        : this(DaqifiSettings.Instance)
    {
    }

    /// <summary>
    /// Takes the settings directly, so that a test can use a throwaway settings file instead of the
    /// real one behind <see cref="DaqifiSettings.Instance"/>.
    /// </summary>
    internal SettingsViewModel(DaqifiSettings settings, ErrorReports? reports = null)
    {
        _settings = settings;
        _reports = reports ?? AppLogger.Instance.Reports;
        _sendsErrorReports = _reports.IsOn;

        // Built once, so the pane must follow a delimiter that something else sets, such as the
        // import from an earlier version (#512). The setter below relies on this too. Both live
        // for the whole run, so the handler is never removed.
        _settings.CsvDelimiterChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(CsvDelimiter));
            OnPropertyChanged(nameof(IsCommaDelimiter));
            OnPropertyChanged(nameof(IsSemicolonDelimiter));
        };

        // Taken here rather than read on each open: it is one-shot, and this is the first place
        // in either head that can show it. DaqifiViewModel deliberately does not touch
        // DaqifiSettings.Instance during startup (its constructor does filesystem IO), so the
        // desktop notification list — where the damaged-database notice from #181 goes — is not
        // available to this one without undoing that.
        RecoveryNotice = _settings.TakeQuarantineNotice() ?? string.Empty;
    }

    /// <summary>
    /// What to tell the user when the settings file was found damaged and moved aside (#193);
    /// empty on every ordinary launch. Without it their channel names, scaling, colours and
    /// sample rates are gone and their CSV delimiter silently reverts to a comma, with nothing anywhere saying why.
    /// </summary>
    public string RecoveryNotice { get; }

    /// <summary>Whether <see cref="RecoveryNotice"/> has anything to show. Drives its visibility.</summary>
    public bool HasRecoveryNotice => !string.IsNullOrEmpty(RecoveryNotice);

    /// <summary>The desktop's way to the app log. The phone has "Share app logs".</summary>
    [RelayCommand]
    private static Task SaveAppLog() => AppLogSaver.SaveAsync();

    public string CsvDelimiter
    {
        get => _settings.CsvDelimiter;
        set
        {
            if (_settings.CsvDelimiter == value) return;
            // Raises CsvDelimiterChanged, which notifies this property and the two below.
            _settings.CsvDelimiter = value;
        }
    }

    public bool IsCommaDelimiter
    {
        get => CsvDelimiter == ",";
        set
        {
            if (value) CsvDelimiter = ",";
        }
    }

    public bool IsSemicolonDelimiter
    {
        get => CsvDelimiter == ";";
        set
        {
            if (value) CsvDelimiter = ";";
        }
    }

    /// <summary>What a report holds, in one sentence. The privacy policy has the whole list.</summary>
    public string ErrorReportsHelp =>
        "The app sends DAQiFi its errors with the messages before them, whether it closed normally, its version, the kind of computer and device, and a random ID, but never a recording.";

    [ObservableProperty]
    private bool _sendsErrorReports;

    /// <summary>The choice could not be saved; empty otherwise.</summary>
    [ObservableProperty]
    private string _errorReportsProblem = string.Empty;

    /// <summary>The last change of the choice, which a test waits for.</summary>
    internal Task ErrorReportsChange { get; private set; } = Task.CompletedTask;

    private bool _isFollowing;

    partial void OnSendsErrorReportsChanged(bool value)
    {
        if (!_isFollowing) { ErrorReportsChange = ChangeErrorReportsAsync(value, ErrorReportsChange); }
    }

    /// <summary>
    /// Shows the choice that another running copy of the app made. For each time the user can look at the switch again:
    /// the settings open, or the window gets the focus. It saves nothing.
    /// </summary>
    public void FollowErrorReports()
    {
        if (!ErrorReportsChange.IsCompleted) { return; } // a click that still has its turn is newer

        var on = _reports.IsOn;
        if (on != SendsErrorReports)
        {
            _isFollowing = true;
            SendsErrorReports = on;
            _isFollowing = false;
            ErrorReportsProblem = string.Empty;
        }
        if (on) { ErrorReportsChange = Task.Run(_reports.Follow); }
    }

    // Off the UI thread: to stop the sender can take two seconds. One after the other, so the last click counts.
    private async Task ChangeErrorReportsAsync(bool on, Task before)
    {
        if (!before.IsCompleted) { await before; }
        if (!on && !_reports.IsOn) { return; }
        var problem = await Task.Run(() => _reports.Change(on));
        ErrorReportsProblem = problem ?? string.Empty;
        // Still off after a click on "on". A later click has its own turn.
        if (on && !_reports.IsOn) { SendsErrorReports = false; }
    }
}

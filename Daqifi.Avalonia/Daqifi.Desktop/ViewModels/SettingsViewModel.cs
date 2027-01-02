using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Avalonia.Services;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.Models;

namespace Daqifi.Desktop.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    private readonly DaqifiSettings _settings;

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
    internal SettingsViewModel(DaqifiSettings settings)
    {
        _settings = settings;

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

    /// <summary>
    /// The one way to a backup, or to another computer with all recordings. The folder is hidden on Windows and the Mac.
    /// </summary>
    [RelayCommand]
    private static void ShowDataFolder() => ExternalLaunch.ShowInFileManager(AppDataPaths.DataDirectory);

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
}

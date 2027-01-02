using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Helpers;
using Daqifi.Desktop.UpdateVersion;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Xml;
using System.Xml.Linq;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Models;

/// <summary>
/// The app's own settings — the CSV delimiter, the last streaming rate the user chose (#770), the
/// WiFi devices that connected last (#837) and the name, scaling and colour of each input (#999) —
/// and the file they live in.
/// </summary>
/// <remarks>
/// <para>
/// The recovery in here exists because of #193. Every repair path was keyed on
/// <c>DAQifiConfiguration.xml</c> being <b>absent</b>, so a file that was present but unparseable
/// was never repaired: <see cref="XElement.Load(string)"/> threw on it, the catch called
/// <c>AppLogger.Error</c> — which captures to Sentry — and the file was left exactly where it
/// was. One damaged settings file therefore became a fresh crash-report event on every launch for
/// the life of that file, while the user's delimiter silently reverted and stayed reverted. An
/// interrupted <c>xml.Save</c> (a plain in-place truncate-and-write) was enough to produce it.
/// </para>
/// <para>
/// Three rules follow, the same three <c>ProfileXmlStore</c> applies to the profiles file for the
/// same reason (#184/#192):
/// </para>
/// <list type="number">
/// <item><description>
/// A file that cannot be read is <b>quarantined</b> — renamed aside, never deleted — and a
/// working one written in its place, so the failure is reported once instead of for ever.
/// </description></item>
/// <item><description>
/// A write goes to a temporary file and is renamed over the real one, so an interrupted write
/// cannot leave the truncated file that starts this story.
/// </description></item>
/// <item><description>
/// What comes out of the file is validated against <see cref="CsvDelimiterOptions"/> rather than
/// trusted, so an empty or absurd delimiter cannot reach the exporter and concatenate every
/// column of a CSV.
/// </description></item>
/// </list>
/// <para>
/// Still a singleton, and still resolved from a static initializer, so nothing here may throw:
/// the first touch of <see cref="Instance"/> would arrive at its caller as a
/// <c>TypeInitializationException</c>.
/// </para>
/// </remarks>
public class DaqifiSettings
{
    #region Private Data
    /// <summary>
    /// What a fresh install gets, and what a file that cannot supply a supported delimiter falls
    /// back to. Comma because that is what CSV means to a spreadsheet in most locales.
    /// </summary>
    private const string DefaultCsvDelimiter = ",";

    private string _csvDelimiter = DefaultCsvDelimiter;

    /// <summary>
    /// Whether <see cref="_csvDelimiter"/> is the default that the first launch wrote, rather than
    /// a value that someone set. Stored in the file as <see cref="ChosenByUserAttribute"/>.
    /// </summary>
    private bool _csvDelimiterIsFirstLaunchDefault = true;

    /// <summary>
    /// The attribute on <c>&lt;CsvDelimiter&gt;</c> that records whether the user set it. The value
    /// alone cannot say: a comma the user selects is the same text as the first-launch default.
    /// </summary>
    private const string ChosenByUserAttribute = "chosenByUser";

    // Use the shared per-user data directory (AppDataPaths). Keeps settings writable and
    // with the database and logs, instead of upstream's admin-owned machine-wide file.
    private static readonly string AppDirectory = Daqifi.Desktop.Common.AppDataPaths.DataDirectory;
    // Path.Combine, not upstream's `AppDirectory + "\\..."`. A backslash is a legal filename
    // character on macOS/Linux, so the concatenation does not fail there — it silently creates
    // a file literally named `DAQiFi\DAQifiConfiguration.xml` NEXT TO the data directory
    // instead of inside it, splitting settings away from the database and logs. Path.Combine
    // produces the identical string on Windows, so this is a no-op there.
    private static readonly string DefaultSettingsXmlPath = Path.Combine(AppDirectory, "DAQifiConfiguration.xml");

    /// <summary>
    /// The settings file this instance reads and writes. An instance field rather than the static
    /// it used to be, so a test can point one at a throwaway directory instead of the developer's
    /// real <c>~/Library/Application Support/DAQiFi</c>.
    /// </summary>
    private readonly string _settingsXmlPath;

    /// <summary>
    /// Set when a damaged file has been moved aside and not yet reported to anyone. Read once, by
    /// <see cref="TakeQuarantineNotice"/> — see that method for why it is one-shot.
    /// </summary>
    private string? _pendingQuarantineNotice;

    /// <summary>
    /// Guards <see cref="_lastChosenStreamingFrequency"/> and
    /// <see cref="_streamingFrequencyBySerial"/>: the UI thread writes them, and the import from an
    /// earlier version can save the file from another thread.
    /// </summary>
    private readonly object _streamingFrequencyLock = new();

    /// <summary>The last rate in Hz the user chose for any device; <c>null</c> until one is chosen.</summary>
    private int? _lastChosenStreamingFrequency;

    /// <summary>
    /// The last rate in Hz the user chose for each device, by serial number. Compared without case,
    /// the rule <see cref="Daqifi.Desktop.Device.DeviceSerials.SameDevice"/> uses.
    /// </summary>
    private readonly Dictionary<string, int> _streamingFrequencyBySerial = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many WiFi devices <see cref="RecentWifiDevices"/> keeps (issue #837).</summary>
    internal const int MaxRecentWifiDevices = 5;

    /// <summary>
    /// The WiFi devices that connected last, the most recent first, one entry per serial number.
    /// Guarded by itself, for the same reason as <see cref="_streamingFrequencyLock"/>.
    /// </summary>
    private readonly List<RecentWifiDevice> _recentWifiDevices = [];

    /// <summary>The user's answer to "Receive beta updates" (#349); <c>null</c> until the user chooses.</summary>
    private bool? _receiveBetaUpdates;
    private bool? _compactRecordings;
    private bool _convertOldRecordings;

    /// <summary>
    /// The name, scaling and colour the user gave each input, by serial number and then by input
    /// (issue #999). An input with the default settings has no entry. Guarded by itself, for the
    /// same reason as <see cref="_streamingFrequencyLock"/>.
    /// </summary>
    private readonly Dictionary<string, Dictionary<(ChannelType Type, int Index), ChannelUserSettings>> _channelSettingsBySerial =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The inputs that were on when each board was last used, by serial number. Guarded by itself.</summary>
    private readonly Dictionary<string, List<(ChannelType Type, int Index)>> _channelSetBySerial =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The rate that a profile gave a board in this run (<see cref="NoteProfileRate"/>). Guarded by <see cref="_channelSetBySerial"/>.</summary>
    private readonly Dictionary<string, int> _profileRateBySerial = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The rate of a profile that was saved with the inputs of a board. Guarded by <see cref="_channelSetBySerial"/>.</summary>
    private readonly Dictionary<string, int> _rateOfSetBySerial = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The changes of this run that the file does not have yet, the oldest first. Each one changes only
    /// its own entry, so that a save keeps what another copy of the app wrote. A change stays here when
    /// its save fails, and goes with the next save. Guarded by itself.
    /// </summary>
    private readonly List<Action<XElement>> _unsavedChanges = [];
    #endregion

    #region Properties
    public ObservableCollection<string> CsvDelimiterOptions { get; } = [",", ";"];

    public string CsvDelimiter
    {
        get => _csvDelimiter;
        set
        {
            var previous = _csvDelimiter;

            // Validated on the way in as well as on the way out of the file, so what
            // OptimizedLoggingSessionExporter reads from here is always a delimiter this app
            // supports. The Settings UI only ever offers the two in CsvDelimiterOptions, so this
            // changes nothing about how the app behaves; it makes the guarantee a property of the
            // type rather than of who happens to be calling it.
            _csvDelimiter = SupportedDelimiterOrDefault(value, "A caller");

            // A value set here is the user's choice from now on. When it cannot be saved it is
            // still used for this session, as before.
            _csvDelimiterIsFirstLaunchDefault = false;
            var delimiter = _csvDelimiter;
            SaveSettings(xml => SetElement(xml, DelimiterToXml(delimiter, chosenByUser: true)));
            RaiseIfChanged(previous);
        }
    }

    /// <summary>
    /// Raised after <see cref="CsvDelimiter"/> changes. The Settings pane is built once, so this is
    /// how it shows a delimiter that something else set: the import from an earlier version (#512).
    /// </summary>
    public event EventHandler? CsvDelimiterChanged;

    /// <summary>
    /// Whether the delimiter is still the default that the first launch wrote: nobody set it, and
    /// the file says so. A file from an earlier build does not say, so its delimiter counts as set.
    /// The import from an earlier version (#512) replaces only a delimiter for which this is true.
    /// </summary>
    internal bool CsvDelimiterIsFirstLaunchDefault => _csvDelimiterIsFirstLaunchDefault;

    /// <summary>
    /// Whether the delimiter must not be replaced any more: it was set in this copy, or the file
    /// says now that it was chosen (here, in another running copy, by an import, or by a Dismiss).
    /// The import from an earlier version asks this first, so a finished part ends before any old
    /// file is read, and a locked old file cannot bring the offer back (#512 review round 4).
    /// Reads the file; never throws.
    /// </summary>
    internal bool CsvDelimiterIsSettled()
    {
        if (!_csvDelimiterIsFirstLaunchDefault)
        {
            return true;
        }

        try
        {
            return ReadStoredDelimiter(_settingsXmlPath) is { } stored && stored.ChosenByUser != false;
        }
        catch
        {
            // Cannot tell from the file: the import then decides under the writers' lock.
            return false;
        }
    }

    /// <summary>What <see cref="ImportCsvDelimiter"/> did.</summary>
    internal enum DelimiterImportResult
    {
        /// <summary>The delimiter was replaced and saved.</summary>
        Copied,

        /// <summary>Someone chose the delimiter (in this copy, or the file says so), so it was kept.</summary>
        KeptChosen,

        /// <summary>The file could not be read, locked or written. Nothing changed; a later try can work.</summary>
        NotSaved,
    }

    /// <summary>
    /// Sets the delimiter as the import from an earlier version does. Under the writers' lock it
    /// reads the file again and replaces the delimiter only while the file still says it is the
    /// first-launch default, because another copy of the app may have saved the user's choice
    /// since this one loaded it (#512 review round 2). Nothing changes in memory unless the new
    /// delimiter reached disk, so a failed try leaves the next try something to write (#512 review).
    /// </summary>
    internal DelimiterImportResult ImportCsvDelimiter(string value)
    {
        var previous = _csvDelimiter;
        try
        {
            EnsureSettingsDirectory();
            using var held = AppDataFile.HoldWriteLock(_settingsXmlPath);

            // This copy's own choice first, at the moment of the copy: the user may have set the
            // delimiter here after the import began, and that save may have failed because
            // another writer held the lock, so the file alone still says "first-launch default"
            // (#512 review round 5). Then the file, for a choice saved by another copy.
            if (!_csvDelimiterIsFirstLaunchDefault
                || (ReadStoredDelimiter(_settingsXmlPath) is { } stored && stored.ChosenByUser != false))
            {
                return DelimiterImportResult.KeptChosen;
            }

            var delimiter = SupportedDelimiterOrDefault(value, "The import from an earlier version");
            WriteSettingsFile(xml => SetElement(xml, DelimiterToXml(delimiter, chosenByUser: true)));
            _csvDelimiter = delimiter;
            _csvDelimiterIsFirstLaunchDefault = false;
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, "The CSV delimiter from an earlier DAQiFi version could not be saved");
            return DelimiterImportResult.NotSaved;
        }

        RaiseIfChanged(previous);
        return DelimiterImportResult.Copied;
    }

    /// <summary>
    /// Records that the user keeps the current delimiter: what Dismiss on the import from an
    /// earlier version means. Writes the same "chosen" flag that the import's own write sets, so
    /// the import never replaces this delimiter afterwards and the offer does not come back for it
    /// (#512 review round 3). Under the writers' lock, and only while the file still says the
    /// delimiter is the first-launch default. Best effort: logged, never thrown.
    /// </summary>
    /// <returns>Whether the file now records the delimiter as chosen.</returns>
    internal bool KeepCsvDelimiter()
    {
        try
        {
            EnsureSettingsDirectory();
            using var held = AppDataFile.HoldWriteLock(_settingsXmlPath);

            if (ReadStoredDelimiter(_settingsXmlPath) is not { } stored || stored.ChosenByUser == false)
            {
                WriteSettingsFile(xml => SetElement(xml, DelimiterToXml(_csvDelimiter, chosenByUser: true)));
            }

            _csvDelimiterIsFirstLaunchDefault = false;
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, "Could not record that the user keeps the current CSV delimiter");
            return false;
        }
    }

    /// <summary>
    /// The rate in Hz the user last chose for the device with serial number
    /// <paramref name="serial"/>, or else the last rate the user chose for any device; <c>null</c>
    /// when the user never chose one (#770).
    /// </summary>
    /// <remarks>
    /// The value is not checked against a device: the caller holds it to the device it applies it
    /// to.
    /// </remarks>
    internal int? RememberedStreamingFrequency(string? serial)
    {
        lock (_streamingFrequencyLock)
        {
            return !string.IsNullOrWhiteSpace(serial) && _streamingFrequencyBySerial.TryGetValue(serial, out var hz)
                ? hz
                : _lastChosenStreamingFrequency;
        }
    }

    /// <summary>
    /// Records a rate the user chose, for the device with serial number <paramref name="serial"/>
    /// and as the rate for a device that has none recorded, and saves it (#770). A rate below 1 Hz
    /// is not a rate and is ignored. Saves only when something changed. Best effort: a failed save
    /// is logged, and the rate is still remembered for this session.
    /// </summary>
    internal void RememberStreamingFrequency(string? serial, int hz)
    {
        if (hz < 1)
        {
            return;
        }

        lock (_streamingFrequencyLock)
        {
            var changed = _lastChosenStreamingFrequency != hz;
            _lastChosenStreamingFrequency = hz;
            if (!string.IsNullOrWhiteSpace(serial)
                && (!_streamingFrequencyBySerial.TryGetValue(serial, out var stored) || stored != hz))
            {
                _streamingFrequencyBySerial[serial] = hz;
                changed = true;
            }

            // This choice replaces the rate of a profile, also the one saved with the inputs.
            if (ForgetProfileRate(serial)) { changed = true; }

            if (!changed)
            {
                return;
            }
        }

        SaveSettings(xml =>
        {
            var rates = GetOrAddElement(xml, StreamingFrequenciesElement);
            rates.SetAttributeValue(LastChosenAttribute, hz.ToString(CultureInfo.InvariantCulture));
            if (string.IsNullOrWhiteSpace(serial)) { return; }

            xml.Element(ActiveChannelsElement)?.Elements(DeviceElement).Where(entry => HasSerial(entry, serial))
                .Attributes(HzAttribute).Remove();

            rates.Elements(DeviceElement).Where(entry => HasSerial(entry, serial)).Remove();
            rates.Add(RateToXml(serial, hz));
        });
    }

    /// <summary>
    /// The WiFi devices that connected last, the most recent first, at most
    /// <see cref="MaxRecentWifiDevices"/> (issue #837). A WiFi scan probes each one by unicast.
    /// </summary>
    internal IReadOnlyList<RecentWifiDevice> RecentWifiDevices
    {
        get
        {
            lock (_recentWifiDevices)
            {
                return [.. _recentWifiDevices];
            }
        }
    }

    /// <summary>
    /// Records a WiFi device that has just connected, in place of an older entry with the same
    /// serial number, drops the oldest entry past <see cref="MaxRecentWifiDevices"/>, and saves
    /// (issue #837). Best effort: a failed save is logged, and the entry is still used for this
    /// session.
    /// </summary>
    internal void RememberRecentWifiDevice(RecentWifiDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);

        lock (_recentWifiDevices)
        {
            _recentWifiDevices.RemoveAll(entry =>
                string.Equals(entry.SerialNumber, device.SerialNumber, StringComparison.OrdinalIgnoreCase));
            _recentWifiDevices.Insert(0, device);
            if (_recentWifiDevices.Count > MaxRecentWifiDevices)
            {
                _recentWifiDevices.RemoveRange(MaxRecentWifiDevices, _recentWifiDevices.Count - MaxRecentWifiDevices);
            }
        }

        SaveSettings(xml =>
        {
            var recent = GetOrAddElement(xml, RecentWifiDevicesElement);
            recent.Elements(DeviceElement).Where(entry => HasSerial(entry, device.SerialNumber)).Remove();
            recent.AddFirst(RecentWifiDeviceToXml(device));
            recent.Elements(DeviceElement).Skip(MaxRecentWifiDevices).Remove();
        });
    }

    /// <summary>
    /// The inputs that were on when the board <paramref name="serial"/> was last used; <c>null</c>
    /// when none is recorded.
    /// </summary>
    internal IReadOnlyList<(ChannelType Type, int Index)>? RememberedChannelSet(string serial)
    {
        lock (_channelSetBySerial)
        {
            return _channelSetBySerial.GetValueOrDefault(serial);
        }
    }

    /// <summary>
    /// Records the inputs that are on for the board <paramref name="serial"/>, and saves them. An
    /// empty set removes the entry. Saves each time, also a set that this copy of the app saved
    /// before: another copy can have saved a different one since. Best effort: a failed save is logged.
    /// </summary>
    internal void RememberChannelSet(string serial, IReadOnlyCollection<(ChannelType Type, int Index)> selected)
    {
        var set = selected.Order().ToList();
        int? rate;
        lock (_channelSetBySerial)
        {
            rate = _profileRateBySerial.TryGetValue(serial, out var given) ? given : null;
            if (set.Count == 0) { _channelSetBySerial.Remove(serial); }
            else { _channelSetBySerial[serial] = set; }
            if (set.Count == 0 || rate is null) { _rateOfSetBySerial.Remove(serial); }
            else { _rateOfSetBySerial[serial] = rate.Value; }
        }

        SaveSettings(xml =>
        {
            var sets = GetOrAddElement(xml, ActiveChannelsElement);
            sets.Elements(DeviceElement).Where(entry => HasSerial(entry, serial)).Remove();
            if (set.Count > 0) { sets.Add(ChannelSetToXml(serial, set, rate)); }
            if (!sets.HasElements) { sets.Remove(); }
        });
    }

    /// <summary>
    /// A profile gave the board <paramref name="serial"/> the rate <paramref name="hz"/>, or <c>null</c>: the
    /// board has no rate of a profile. It does not replace the rate that the user chose
    /// (<see cref="RememberStreamingFrequency"/>). <see cref="RememberChannelSet"/> saves it with the inputs, so
    /// that they do not come back after a restart at another rate than the one they ran at.
    /// </summary>
    internal void NoteProfileRate(string? serial, int? hz)
    {
        if (string.IsNullOrWhiteSpace(serial)) { return; }
        lock (_channelSetBySerial)
        {
            if (hz is { } rate) { _profileRateBySerial[serial] = rate; }
            else { _profileRateBySerial.Remove(serial); }
        }
    }

    /// <summary>The rate of a profile that <see cref="RememberedChannelSet"/> ran at; <c>null</c> when it ran at the rate the user chose.</summary>
    internal int? RememberedProfileRate(string serial)
    {
        lock (_channelSetBySerial)
        {
            return _rateOfSetBySerial.TryGetValue(serial, out var hz) ? hz : null;
        }
    }

    /// <summary>Returns whether a rate was saved with the inputs of the board.</summary>
    private bool ForgetProfileRate(string? serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) { return false; }
        lock (_channelSetBySerial)
        {
            _profileRateBySerial.Remove(serial);
            return _rateOfSetBySerial.Remove(serial);
        }
    }

    /// <summary>
    /// The name, scaling and colour the user last gave input <paramref name="index"/> of type
    /// <paramref name="type"/> on the device with serial number <paramref name="serial"/>; <c>null</c>
    /// when the input has the default settings (issue #999).
    /// </summary>
    internal ChannelUserSettings? RememberedChannelSettings(string? serial, ChannelType type, int index)
    {
        if (string.IsNullOrWhiteSpace(serial))
        {
            return null;
        }

        lock (_channelSettingsBySerial)
        {
            return _channelSettingsBySerial.TryGetValue(serial, out var inputs)
                && inputs.TryGetValue((type, index), out var settings)
                    ? settings
                    : null;
        }
    }

    /// <summary>
    /// Records the name, scaling and colour the user gave an input, and saves them (issue #999).
    /// <c>null</c> means the default settings, and removes the entry. A device without a serial
    /// number cannot be told from another one, so nothing is recorded for it. Saves only when
    /// something changed. Best effort: a failed save is logged, and the settings are still
    /// remembered for this session.
    /// </summary>
    internal void RememberChannelSettings(string? serial, ChannelType type, int index, ChannelUserSettings? settings)
    {
        if (string.IsNullOrWhiteSpace(serial))
        {
            return;
        }

        lock (_channelSettingsBySerial)
        {
            _channelSettingsBySerial.TryGetValue(serial, out var inputs);
            var stored = inputs is not null && inputs.TryGetValue((type, index), out var entry) ? entry : null;
            if (Equals(stored, settings))
            {
                return;
            }

            if (settings is null)
            {
                inputs!.Remove((type, index));
                if (inputs.Count == 0)
                {
                    _channelSettingsBySerial.Remove(serial);
                }
            }
            else
            {
                if (inputs is null)
                {
                    inputs = [];
                    _channelSettingsBySerial[serial] = inputs;
                }

                inputs[(type, index)] = settings;
            }

            AddUnsavedChange(xml =>
            {
                var channels = GetOrAddElement(xml, ChannelSettingsElement);
                channels.Elements(ChannelElement).Where(entry => HasSerial(entry, serial)
                    && (string?)entry.Attribute(TypeAttribute) == type.ToString()
                    && (string?)entry.Attribute(IndexAttribute) == index.ToString(CultureInfo.InvariantCulture)).Remove();
                channels.Add(ChannelToXml(serial, type, index, settings));
                if (!channels.HasElements) { channels.Remove(); }
            });

            if (_channelSettingsSaveHeld)
            {
                _channelSettingsSaveWaits = true;
                return;
            }
        }

        SaveSettings();
    }

    // Guarded by _channelSettingsBySerial.
    private bool _channelSettingsSaveHeld;
    private bool _channelSettingsSaveWaits;

    /// <summary>
    /// Runs <paramref name="change"/>, and saves what it gives <see cref="RememberChannelSettings"/>
    /// one time at its end. A profile changes four settings of each of 16 inputs, and each change
    /// would write the file on the UI thread.
    /// </summary>
    internal void SaveChannelSettingsOnce(Action change)
    {
        lock (_channelSettingsBySerial) { _channelSettingsSaveHeld = true; }
        try
        {
            change();
        }
        finally
        {
            bool save;
            lock (_channelSettingsBySerial)
            {
                save = _channelSettingsSaveWaits;
                _channelSettingsSaveHeld = _channelSettingsSaveWaits = false;
            }

            if (save) { SaveSettings(); }
        }
    }

    /// <summary>
    /// Whether the in-app updater offers betas (#349): <c>true</c> or <c>false</c> once the user
    /// chose in Settings, <c>null</c> before that, when <see cref="Daqifi.Desktop.UpdateVersion.UpdateChannel"/>
    /// decides from the installed version. Setting it saves it. Best effort: a failed save is
    /// logged, and the value is still used for this session.
    /// </summary>
    internal bool? ReceiveBetaUpdates
    {
        get => _receiveBetaUpdates;
        set
        {
            _receiveBetaUpdates = value;
            SaveSettings(xml =>
            {
                xml.Elements(ReceiveBetaUpdatesElement).Remove();
                xml.Add(value is { } chosen ? new XElement(ReceiveBetaUpdatesElement, chosen) : null);
            });
        }
    }

    /// <summary>
    /// Whether new recordings and imports are stored in the compact format (<c>SampleChunkStore</c>): what
    /// <c>&lt;CompactRecordings&gt;</c> in the settings file says, <c>true</c> or <c>false</c>. A file that does not say
    /// it means yes. No part of the app offers the choice. A recording stays readable with either value.
    /// </summary>
    internal bool CompactRecordings => _compactRecordings ?? true;

    /// <summary>
    /// Whether the app also moves the recordings that are there to the compact format, in the background
    /// (<c>OldRecordings</c>). False until someone writes <c>&lt;ConvertOldRecordings&gt;true&lt;/ConvertOldRecordings&gt;</c>
    /// into the settings file, and <c>&lt;CompactRecordings&gt;true&lt;/CompactRecordings&gt;</c> too. The default
    /// does not count: an earlier version left a file with only the first of the two after someone turned the format off.
    /// </summary>
    internal bool ConvertOldRecordings => _convertOldRecordings && _compactRecordings == true;

    private void RaiseIfChanged(string previous)
    {
        if (_csvDelimiter != previous)
        {
            CsvDelimiterChanged?.Invoke(this, EventArgs.Empty);
        }
    }
    #endregion

    #region Singleton Constructor / Initalization
    private static readonly DaqifiSettings _instance = new(DefaultSettingsXmlPath);

    /// <summary>
    /// Downstream addition — upstream's constructor takes nothing and reads a static path.
    /// Visible to <c>Daqifi.Avalonia.Tests</c> only, via InternalsVisibleTo in
    /// Daqifi.Avalonia.csproj.
    /// </summary>
    internal DaqifiSettings(string settingsXmlPath)
    {
        _settingsXmlPath = settingsXmlPath;
        LoadDAQiFiSettings();
    }

    public static DaqifiSettings Instance => _instance;

    #endregion

    #region Settings Methods
    private void LoadDAQiFiSettings()
    {
        try
        {
            EnsureSettingsDirectory();

            // No file at all is the ordinary fresh-install case, not damage: nothing to recover
            // and nothing to quarantine (a new install must not be littered with .corrupt-
            // files). Write the defaults so there is a file from here on, and stop — upstream
            // fell through to re-read the file it had just written, which only ever returned the
            // value already in hand.
            if (!File.Exists(_settingsXmlPath))
            {
                LoadDefaultValues();
                return;
            }

            // A file with no <CsvDelimiter> at all — older, or hand-trimmed — is not damaged and
            // is not complained about; the default simply stands.
            if (ReadStoredDelimiter(_settingsXmlPath) is { } stored)
            {
                _csvDelimiter = SupportedDelimiterOrDefault(stored.Value, "The settings file");
                // Only a file that says "not chosen" holds the first-launch default. A file from an
                // earlier build says nothing, so its delimiter counts as chosen, and the import
                // from an earlier version keeps it rather than guess (#512 review).
                _csvDelimiterIsFirstLaunchDefault = stored.ChosenByUser == false;
            }

            var settings = LoadSettingsElement(_settingsXmlPath);
            LoadStreamingFrequencies(settings);
            LoadRecentWifiDevices(settings);
            LoadReceiveBetaUpdates(settings);
            _compactRecordings = bool.TryParse(settings?.Element(CompactRecordingsElement)?.Value, out var compact) ? compact : null;
            _convertOldRecordings = bool.TryParse(settings?.Element(ConvertOldRecordingsElement)?.Value, out var convert) && convert;
            LoadChannelSettings(settings);
            LoadChannelSets(settings);
        }
        catch (Exception ex) when (IsUnreadableContent(ex))
        {
            RecoverFromUnreadableSettingsFile(ex);
        }
        catch (Exception ex)
        {
            // Reached the file but could not read it — locked by another process, a permission
            // problem, a volume that went away. The CONTENT is not implicated, so it is
            // emphatically not quarantined: this run uses the defaults and the next attempt may
            // well work. This is the one path that can still log on every launch, and correctly
            // so — it describes a condition outside the app that is still true.
            AppLogger.Instance.Error(ex, "Problem Loading DAQiFi Settings");
        }
    }

    /// <summary>
    /// Moves an unreadable settings file aside and writes a working one in its place.
    /// </summary>
    /// <remarks>
    /// This is the whole of #193. The <c>Error</c> below is a Sentry event, and it is only the
    /// right level BECAUSE the file that caused it is about to stop existing: raising it once per
    /// damaged file is a report worth having, raising it once per launch for ever is noise that
    /// buries real crashes.
    /// </remarks>
    private void RecoverFromUnreadableSettingsFile(Exception cause)
    {
        AppLogger.Instance.Error(
            cause, $"The settings file could not be read and is being moved aside: {_settingsXmlPath}");

        if (MoveDamagedFileAside() is not { } quarantinePath)
        {
            // The damaged file is still sitting there, so the next launch will fail on it again.
            // That is an environmental fault — an unwritable data directory — reported until
            // someone fixes it, rather than the self-inflicted permanent condition this method
            // exists to end. Writing a replacement is not an option: with the original still in
            // place there is nowhere to put one that does not destroy it.
            return;
        }

        // Moving the file aside and getting a working one back in its place are two outcomes, not
        // one, and SaveSettings can fail on exactly the conditions that damage the file in the
        // first place (a full disk, an unwritable directory). Announcing the second before
        // attempting it told the user settings were saving again when nothing on disk held them.
        var replacementWritten = LoadDefaultValues();

        AppLogger.Instance.Warning(replacementWritten
            ? $"The damaged settings file was moved to {quarantinePath}; settings load and save normally from now on."
            : $"The damaged settings file was moved to {quarantinePath}, but a replacement could not be written.");

        _pendingQuarantineNotice = DescribeQuarantineForUser(quarantinePath, replacementWritten);
    }

    /// <summary>
    /// What to tell the user about a settings file that was moved aside.
    /// </summary>
    /// <param name="quarantinePath">Where the damaged file went.</param>
    /// <param name="replacementWritten">
    /// Whether a working settings file was written in its place. When it was not, the delimiter is
    /// still correct for this session but nothing on disk holds it, and saying otherwise is the
    /// same false reassurance #181 had to fix.
    /// </param>
    internal static string DescribeQuarantineForUser(string quarantinePath, bool replacementWritten) =>
        replacementWritten
            ? $"Your settings could not be read, so the damaged file was moved to {quarantinePath}. " +
              $"{WhatWentWithTheFile} " +
              $"The CSV delimiter has been reset to \"{DefaultCsvDelimiter}\"."
            : $"Your settings could not be read, so the damaged file was moved to {quarantinePath}. " +
              $"{WhatWentWithTheFile} " +
              $"The CSV delimiter is \"{DefaultCsvDelimiter}\" for this session, but a replacement settings " +
              "file could not be written — check that DAQiFi can write to its data folder.";

    /// <summary>What the damaged file held besides the CSV delimiter. A new setting in the file belongs here too.</summary>
    private const string WhatWentWithTheFile =
        "The channel names, scaling, colors and sample rates you set are gone. " +
        "So are the recent WiFi devices and any choice about beta updates.";

    /// <summary>
    /// Renames the damaged settings file out of the way.
    /// </summary>
    /// <returns>Where it went, or <c>null</c> when it could not be moved at all.</returns>
    private string? MoveDamagedFileAside() =>
        AppDataFile.MoveAside(_settingsXmlPath,
            $"{_settingsXmlPath}.corrupt-{DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture)}");

    /// <summary>
    /// The message to show the user once, the first time they open Settings after a damaged file
    /// was moved aside; <c>null</c> when there is nothing to report.
    /// </summary>
    /// <remarks>
    /// One-shot — reading it clears it. The user needs telling once why their channel settings
    /// and delimiter changed and where their old file went; repeating it every time the pane opens would be noise they
    /// cannot dismiss.
    /// </remarks>
    internal string? TakeQuarantineNotice() => Interlocked.Exchange(ref _pendingQuarantineNotice, null);

    /// <summary>
    /// Whether an exception means the settings file's CONTENT is unusable — as opposed to the
    /// file being momentarily out of reach, which must never cost the user their file.
    /// </summary>
    /// <remarks>
    /// A shorter list than <c>ProfileXmlStore.IsUnreadableContent</c>'s, and deliberately so: this
    /// reader makes no conversions. It reads one element's <c>Value</c> as the string it already
    /// is and validates it against <see cref="CsvDelimiterOptions"/>, so the FormatException /
    /// InvalidCastException / OverflowException family that a profile's Guid, DateTime, int and
    /// bool casts can raise cannot arise here. Listing them would be a claim about code that does
    /// not exist.
    /// <para>
    /// <see cref="IOException"/> and <see cref="UnauthorizedAccessException"/> are absent for the
    /// opposite reason: a locked or unreachable file is a perfectly good file the process cannot
    /// see right now, and quarantining on one would move a healthy file aside.
    /// </para>
    /// </remarks>
    internal static bool IsUnreadableContent(Exception exception) => exception is XmlException;

    /// <summary>
    /// What a settings file stores for the delimiter.
    /// </summary>
    /// <param name="Value">The delimiter text, not yet checked against <see cref="CsvDelimiterOptions"/>.</param>
    /// <param name="ChosenByUser">
    /// What the file says about who set it; <c>null</c> when it says nothing (a file from an earlier
    /// build, or the release WPF app's file).
    /// </param>
    internal readonly record struct StoredDelimiter(string Value, bool? ChosenByUser);

    /// <summary>
    /// The delimiter stored in a settings file. <c>null</c> when there is no file or the file has
    /// no <c>&lt;CsvDelimiter&gt;</c>.
    /// </summary>
    /// <remarks>
    /// Never moves, repairs or creates the file, so it also reads the file that an earlier DAQiFi
    /// version left in <c>%ProgramData%\DAQiFi</c>, which is not this app's (#512). Opened for
    /// reading only and shared for writing and deletion, so that the release WPF app can still save
    /// it during the read.
    /// </remarks>
    /// <exception cref="XmlException">The file is damaged (<see cref="IsUnreadableContent"/>).</exception>
    /// <exception cref="IOException">The file could not be reached.</exception>
    /// <exception cref="UnauthorizedAccessException">The file could not be reached.</exception>
    internal static StoredDelimiter? ReadStoredDelimiter(string settingsXmlPath)
    {
        if (LoadSettingsElement(settingsXmlPath)?.Element(CsvDelimiterElement) is not { } element)
        {
            return null;
        }

        // TryParse, not a cast: a hand-edited attribute must not make the whole file unreadable.
        return new StoredDelimiter(
            element.Value,
            bool.TryParse((string?)element.Attribute(ChosenByUserAttribute), out var chosen) ? chosen : null);
    }

    /// <summary>
    /// The root element of a settings file; <c>null</c> when there is no file.
    /// </summary>
    /// <exception cref="XmlException">The file is damaged (<see cref="IsUnreadableContent"/>).</exception>
    /// <exception cref="IOException">The file could not be reached.</exception>
    /// <exception cref="UnauthorizedAccessException">The file could not be reached.</exception>
    private static XElement? LoadSettingsElement(string settingsXmlPath)
    {
        try
        {
            // Opened, not tested with File.Exists first: File.Exists is also false for a file the
            // process may not look at, and "cannot read" must not pass for "nothing there" (#512
            // review round 3). Only a file or folder that is really not there counts as absent.
            using var stream = new FileStream(settingsXmlPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return XElement.Load(stream);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the remembered streaming rates (#770) from a settings file's root element. A file
    /// from an earlier build has none, which is not damage. An entry that is not a whole number of
    /// at least 1 Hz, or that has no serial number, is skipped: a hand-edited entry must not make
    /// the file unreadable or put an impossible rate on a device.
    /// </summary>
    private void LoadStreamingFrequencies(XElement? settings)
    {
        if (settings?.Element(StreamingFrequenciesElement) is not { } rates)
        {
            return;
        }

        lock (_streamingFrequencyLock)
        {
            _lastChosenStreamingFrequency = ParseRate((string?)rates.Attribute(LastChosenAttribute));
            foreach (var device in rates.Elements(DeviceElement))
            {
                var serial = (string?)device.Attribute(SerialAttribute);
                if (!string.IsNullOrWhiteSpace(serial) && ParseRate((string?)device.Attribute(HzAttribute)) is { } hz)
                {
                    _streamingFrequencyBySerial[serial] = hz;
                }
            }
        }
    }

    private static int? ParseRate(string? text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var hz) && hz >= 1 ? hz : null;

    /// <summary>
    /// The remembered streaming rates as the element <see cref="LoadStreamingFrequencies"/> reads;
    /// <c>null</c> when none is remembered, so a file stays as it was until the user chooses a rate.
    /// </summary>
    private XElement? StreamingFrequenciesToXml()
    {
        lock (_streamingFrequencyLock)
        {
            if (_lastChosenStreamingFrequency is not { } last)
            {
                return null;
            }

            return new XElement(StreamingFrequenciesElement,
                new XAttribute(LastChosenAttribute, last.ToString(CultureInfo.InvariantCulture)),
                _streamingFrequencyBySerial.Select(entry => RateToXml(entry.Key, entry.Value)));
        }
    }

    private static XElement RateToXml(string serial, int hz) =>
        new(DeviceElement,
            new XAttribute(SerialAttribute, serial),
            new XAttribute(HzAttribute, hz.ToString(CultureInfo.InvariantCulture)));

    /// <summary>
    /// Reads the recent WiFi devices (issue #837) from a settings file's root element. A file from
    /// an earlier build has none, which is not damage. An entry without a serial number, a valid IP
    /// address, a TCP port or a time is skipped, so a hand-edited entry cannot make the file
    /// unreadable or send a probe to an address that is not one.
    /// </summary>
    private void LoadRecentWifiDevices(XElement? settings)
    {
        if (settings?.Element(RecentWifiDevicesElement) is not { } recent)
        {
            return;
        }

        var loaded = new List<RecentWifiDevice>();
        foreach (var device in recent.Elements(DeviceElement))
        {
            var serial = (string?)device.Attribute(SerialAttribute);
            var ip = (string?)device.Attribute(IpAttribute);
            if (string.IsNullOrWhiteSpace(serial)
                || !System.Net.IPAddress.TryParse(ip, out _)
                || !int.TryParse((string?)device.Attribute(PortAttribute), NumberStyles.None, CultureInfo.InvariantCulture, out var port)
                || port is < 1 or > 65535
                || !DateTime.TryParse((string?)device.Attribute(LastConnectedAttribute), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var lastConnected)
                || loaded.Any(entry => string.Equals(entry.SerialNumber, serial, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            loaded.Add(new RecentWifiDevice(serial, (string?)device.Attribute(LabelAttribute) ?? string.Empty, ip!, port, lastConnected));
        }

        lock (_recentWifiDevices)
        {
            _recentWifiDevices.Clear();
            _recentWifiDevices.AddRange(loaded.OrderByDescending(entry => entry.LastConnectedUtc).Take(MaxRecentWifiDevices));
        }
    }

    /// <summary>
    /// The recent WiFi devices as the element <see cref="LoadRecentWifiDevices"/> reads; <c>null</c>
    /// when there are none, so a file stays as it was until a WiFi device connects.
    /// </summary>
    private XElement? RecentWifiDevicesToXml()
    {
        lock (_recentWifiDevices)
        {
            if (_recentWifiDevices.Count == 0)
            {
                return null;
            }

            return new XElement(RecentWifiDevicesElement, _recentWifiDevices.Select(RecentWifiDeviceToXml));
        }
    }

    private static XElement RecentWifiDeviceToXml(RecentWifiDevice entry) =>
        new(DeviceElement,
            new XAttribute(SerialAttribute, entry.SerialNumber),
            new XAttribute(LabelAttribute, entry.Label),
            new XAttribute(IpAttribute, entry.IpAddress),
            new XAttribute(PortAttribute, entry.Port.ToString(CultureInfo.InvariantCulture)),
            new XAttribute(LastConnectedAttribute, entry.LastConnectedUtc.ToString("O", CultureInfo.InvariantCulture)));

    /// <summary>
    /// Reads the "Receive beta updates" choice (#349). A file from an earlier build has none, and a
    /// value that is not <c>true</c> or <c>false</c> counts as no choice, so the installed version decides.
    /// </summary>
    private void LoadReceiveBetaUpdates(XElement? settings) =>
        _receiveBetaUpdates = bool.TryParse(settings?.Element(ReceiveBetaUpdatesElement)?.Value, out var chosen)
            ? chosen
            : null;

    /// <summary>The choice as the element <see cref="LoadReceiveBetaUpdates"/> reads; <c>null</c> until the user chooses.</summary>
    private XElement? ReceiveBetaUpdatesToXml() =>
        ReceiveBetaUpdates is { } chosen ? new XElement(ReceiveBetaUpdatesElement, chosen) : null;

    private const string ReceiveBetaUpdatesElement = "ReceiveBetaUpdates";

    private const string CompactRecordingsElement = "CompactRecordings";
    private const string ConvertOldRecordingsElement = "ConvertOldRecordings";

    /// <summary>
    /// Reads the inputs that were on for each board. A file from an earlier build has none, which is
    /// not damage. An entry without a serial number, a known channel type or an input number is skipped.
    /// </summary>
    private void LoadChannelSets(XElement? settings)
    {
        lock (_channelSetBySerial)
        {
            foreach (var device in settings?.Element(ActiveChannelsElement)?.Elements(DeviceElement) ?? [])
            {
                var set = device.Elements(ChannelElement).Select(ChannelKeyOf).OfType<(ChannelType, int)>().Distinct().Order().ToList();
                if ((string?)device.Attribute(SerialAttribute) is { } serial && !string.IsNullOrWhiteSpace(serial) && set.Count > 0)
                {
                    _channelSetBySerial[serial] = set;
                    if (ParseRate((string?)device.Attribute(HzAttribute)) is { } rate) { _rateOfSetBySerial[serial] = rate; }
                }
            }
        }
    }

    /// <summary>The type and the number of the input that <paramref name="channel"/> names; <c>null</c> when it names none.</summary>
    private static (ChannelType Type, int Index)? ChannelKeyOf(XElement channel) =>
        Enum.TryParse<ChannelType>((string?)channel.Attribute(TypeAttribute), out var type)
        && Enum.IsDefined(type)
        && int.TryParse((string?)channel.Attribute(IndexAttribute), NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            ? (type, index)
            : null;

    /// <summary>The sets as the element <see cref="LoadChannelSets"/> reads; <c>null</c> when none is recorded.</summary>
    private XElement? ChannelSetsToXml()
    {
        lock (_channelSetBySerial)
        {
            return _channelSetBySerial.Count == 0 ? null
                : new XElement(ActiveChannelsElement, _channelSetBySerial.Select(entry => ChannelSetToXml(
                    entry.Key, entry.Value, _rateOfSetBySerial.TryGetValue(entry.Key, out var rate) ? rate : null)));
        }
    }

    private static XElement ChannelSetToXml(string serial, IEnumerable<(ChannelType Type, int Index)> set, int? rate) =>
        new(DeviceElement,
            new XAttribute(SerialAttribute, serial),
            rate is { } hz ? new XAttribute(HzAttribute, hz.ToString(CultureInfo.InvariantCulture)) : null,
            set.Select(channel => new XElement(ChannelElement,
                new XAttribute(TypeAttribute, channel.Type.ToString()),
                new XAttribute(IndexAttribute, channel.Index.ToString(CultureInfo.InvariantCulture)))));

    /// <summary>
    /// Reads the name, scaling and colour of each input (issue #999) from a settings file's root
    /// element. A file from an earlier build has none, which is not damage. An entry without a
    /// serial number, a known channel type, an input number or a name is skipped, so a hand-edited
    /// entry cannot make the file unreadable. The colour is checked where it is applied.
    /// </summary>
    private void LoadChannelSettings(XElement? settings)
    {
        if (settings?.Element(ChannelSettingsElement) is not { } channels)
        {
            return;
        }

        lock (_channelSettingsBySerial)
        {
            foreach (var channel in channels.Elements(ChannelElement))
            {
                var serial = (string?)channel.Attribute(SerialAttribute);
                var name = (string?)channel.Attribute(NameAttribute);
                if (string.IsNullOrWhiteSpace(serial) || name is null || ChannelKeyOf(channel) is not { } input)
                {
                    continue;
                }

                if (!_channelSettingsBySerial.TryGetValue(serial, out var inputs))
                {
                    inputs = [];
                    _channelSettingsBySerial[serial] = inputs;
                }

                inputs[input] = ChannelUserSettings.FromXml(name, channel);
            }
        }
    }

    /// <summary>
    /// The settings of each input as the element <see cref="LoadChannelSettings"/> reads; <c>null</c>
    /// when every input has the default settings, so a file stays as it was until the user changes one.
    /// </summary>
    private XElement? ChannelSettingsToXml()
    {
        lock (_channelSettingsBySerial)
        {
            if (_channelSettingsBySerial.Count == 0)
            {
                return null;
            }

            return new XElement(ChannelSettingsElement,
                _channelSettingsBySerial.SelectMany(device => device.Value
                    .Select(input => ChannelToXml(device.Key, input.Key.Type, input.Key.Index, input.Value))));
        }
    }

    /// <summary>The entry of one input; <c>null</c> for the default settings, and for text that XML cannot hold.</summary>
    private static XElement? ChannelToXml(string serial, ChannelType type, int index, ChannelUserSettings? settings) =>
        settings is not null && IsXmlText(settings.Name) && IsXmlText(settings.ScaleExpression) && IsXmlText(settings.Color) && IsXmlText(settings.ScaledUnit)
            ? new XElement(ChannelElement,
                new XAttribute(SerialAttribute, serial),
                new XAttribute(TypeAttribute, type.ToString()),
                new XAttribute(IndexAttribute, index.ToString(CultureInfo.InvariantCulture)),
                new XAttribute(NameAttribute, settings.Name),
                settings.ToXmlAttributes())
            : null;

    /// <summary>
    /// Whether <paramref name="text"/> can go in an XML file. A name with a control character that
    /// XML does not allow would make every later save of the file fail, so that input is not saved.
    /// </summary>
    private static bool IsXmlText(string? text)
    {
        if (text is null)
        {
            return true;
        }

        try
        {
            XmlConvert.VerifyXmlChars(text);
            return true;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private const string ActiveChannelsElement = "ActiveChannels";
    private const string ChannelSettingsElement = "ChannelSettings";
    private const string ChannelElement = "Channel";
    private const string TypeAttribute = "type";
    private const string IndexAttribute = "index";
    private const string NameAttribute = "name";

    private const string RecentWifiDevicesElement = "RecentWifiDevices";
    private const string LabelAttribute = "label";
    private const string IpAttribute = "ip";
    private const string PortAttribute = "port";
    private const string LastConnectedAttribute = "lastConnectedUtc";

    private const string StreamingFrequenciesElement = "StreamingFrequencies";
    private const string LastChosenAttribute = "lastChosenHz";
    private const string DeviceElement = "Device";
    private const string SerialAttribute = "serial";
    private const string HzAttribute = "hz";

    /// <summary>
    /// The given delimiter if this app supports it, otherwise the default.
    /// </summary>
    /// <remarks>
    /// The second half of #193: <c>CsvDelimiter</c>'s value went straight into
    /// <c>OptimizedLoggingSessionExporter</c>, so a well-formed file holding
    /// <c>&lt;CsvDelimiter&gt;&lt;/CsvDelimiter&gt;</c> produced CSVs with every column
    /// concatenated. Nothing in the UI can create that — it offers only the two options — but the
    /// file is hand-editable and nothing rejected it.
    /// <para>
    /// <c>Warning</c>, not <c>Error</c>: it raises no Sentry event. A hand-edited file is a user
    /// condition, not a fault in the app, and reporting a standing condition as a fresh error on
    /// every launch is the exact thing this ticket is about. The file is deliberately NOT
    /// rewritten either — it is well-formed and it is the user's; choosing a delimiter in Settings
    /// is what makes it valid again.
    /// </para>
    /// </remarks>
    private string SupportedDelimiterOrDefault(string? candidate, string source)
    {
        if (candidate is not null && CsvDelimiterOptions.Contains(candidate))
        {
            return candidate;
        }

        AppLogger.Instance.Warning(
            $"{source} supplied the CSV delimiter \"{candidate}\", which this app does not support; " +
            $"using \"{DefaultCsvDelimiter}\" instead.");

        return DefaultCsvDelimiter;
    }

    /// <summary>
    /// Resets to the shipped defaults and writes them.
    /// </summary>
    /// <returns>
    /// Whether the file was written. Upstream returns void; the recovery needs the answer, because
    /// moving the damaged file aside and getting a working one back are separate outcomes and only
    /// one of them means settings will persist again.
    /// </returns>
    private bool LoadDefaultValues()
    {
        // The field, not the property: the property's setter saves, and SaveSettings is called
        // immediately below anyway. Upstream sets both and writes the file twice.
        _csvDelimiter = DefaultCsvDelimiter;
        return SaveSettings();
    }

    /// <summary>
    /// Writes the changes that the file does not have yet, <paramref name="change"/> included.
    /// </summary>
    /// <returns>
    /// Whether the write reached disk. Still logs on failure exactly as before — the return value
    /// is for callers that must not claim more than happened, not a change of reporting.
    /// </returns>
    private bool SaveSettings(Action<XElement>? change = null)
    {
        if (change is not null) { AddUnsavedChange(change); }

        try
        {
            EnsureSettingsDirectory();

            // Under the writers' lock, so that a save never lands between the import's read and
            // its write (#512 review round 2). The wait is short and bounded: the Settings pane
            // saves on the UI thread.
            using var held = AppDataFile.HoldWriteLock(_settingsXmlPath);
            WriteSettingsFile();
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error(ex, "Problem Saving DAQiFi Settings");
            return false;
        }
    }

    private void AddUnsavedChange(Action<XElement> change)
    {
        lock (_unsavedChanges) { _unsavedChanges.Add(change); }
    }

    /// <summary>
    /// Reads the settings file, applies <see cref="_unsavedChanges"/> and then
    /// <paramref name="change"/>, and writes it back. The caller holds the writers' lock.
    /// </summary>
    /// <remarks>
    /// Not from memory: this copy read the file at its start. Another copy may have saved since, or the
    /// read may have failed, and either way the memory here would replace good settings. A file that
    /// cannot be read now is not written, for the same reason. Only a file that is absent or damaged has
    /// nothing to keep, and is written from memory.
    /// </remarks>
    private void WriteSettingsFile(Action<XElement>? change = null)
    {
        XElement? stored;
        try
        {
            stored = LoadSettingsElement(_settingsXmlPath);
        }
        catch (Exception ex) when (IsUnreadableContent(ex))
        {
            stored = null;
        }

        var xml = stored ?? SettingsToXml();
        Action<XElement>[] unsaved;
        lock (_unsavedChanges) { unsaved = [.. _unsavedChanges]; }
        foreach (var unsavedChange in unsaved) { unsavedChange(xml); }
        change?.Invoke(xml);

        // Through a temporary file, because XElement.Save truncates its target first: a power
        // cut, a full disk or a crash part-way through that write is exactly how the unreadable
        // file in #193 comes about. AppDataFile.WriteAtomically holds the rule and the reasons.
        AppDataFile.WriteAtomically(_settingsXmlPath, xml.Save);

        // Only the holder of the writers' lock removes, so these are still the first ones.
        lock (_unsavedChanges) { _unsavedChanges.RemoveRange(0, unsaved.Length); }
    }

    /// <summary>All that this run knows, as a whole settings file.</summary>
    private XElement SettingsToXml() =>
        new("DAQifiSettings",
            DelimiterToXml(CsvDelimiter, chosenByUser: !_csvDelimiterIsFirstLaunchDefault),
            StreamingFrequenciesToXml(),
            RecentWifiDevicesToXml(),
            ReceiveBetaUpdatesToXml(),
            _compactRecordings is { } compact ? new XElement(CompactRecordingsElement, compact) : null,
            _convertOldRecordings ? new XElement(ConvertOldRecordingsElement, true) : null,
            ChannelSettingsToXml(),
            ChannelSetsToXml());

    private static XElement DelimiterToXml(string delimiter, bool chosenByUser) =>
        new(CsvDelimiterElement, new XAttribute(ChosenByUserAttribute, chosenByUser), delimiter);

    private const string CsvDelimiterElement = "CsvDelimiter";

    /// <summary>Puts <paramref name="element"/> in place of the setting with the same name.</summary>
    private static void SetElement(XElement settings, XElement element)
    {
        settings.Elements(element.Name).Remove();
        settings.AddFirst(element);
    }

    private static XElement GetOrAddElement(XElement settings, string name)
    {
        if (settings.Element(name) is not { } element)
        {
            element = new XElement(name);
            settings.Add(element);
        }

        return element;
    }

    private static bool HasSerial(XElement entry, string serial) =>
        string.Equals((string?)entry.Attribute(SerialAttribute), serial, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Creates the directory the settings file lives in, if it is not there already.
    /// </summary>
    /// <remarks>
    /// Derived from the file's own path rather than referring to <see cref="AppDirectory"/>, so
    /// the directory created is always the one about to be written to. Identical in production,
    /// where the path is built from <see cref="AppDirectory"/> anyway.
    /// <para>
    /// <c>Path.GetDirectoryName</c> returns null for a root path and empty for a bare filename;
    /// neither is a directory anything needs created, and <c>Directory.CreateDirectory("")</c>
    /// throws.
    /// </para>
    /// </remarks>
    private void EnsureSettingsDirectory()
    {
        var directory = Path.GetDirectoryName(_settingsXmlPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }
    #endregion
}

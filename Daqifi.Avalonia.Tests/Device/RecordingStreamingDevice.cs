using System.ComponentModel;
using Daqifi.Core.Device.Network;
using Daqifi.Core.Device.SdCard;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Device.Firmware;
using Daqifi.Desktop.Models;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
using ConnectionType = Daqifi.Desktop.Device.ConnectionType;
using CoreDeviceErrorEventArgs = Daqifi.Core.Device.DeviceErrorEventArgs;
using CoreSendFailedEventArgs = Daqifi.Core.Communication.Producers.MessageSendFailedEventArgs<string>;
using DeviceType = Daqifi.Core.Device.DeviceType;

namespace Daqifi.Avalonia.Tests.Device;

/// <summary>
/// An <see cref="IStreamingDevice"/> that records the logging commands it is given and can be told
/// to refuse any of them.
/// </summary>
/// <remarks>
/// <para>
/// The tests for issue #214 need to distinguish "the fan-out reached this device" from "the fan-out
/// stopped at the one before it", which is the whole of what the fix changes. No subclass of
/// <see cref="AbstractStreamingDevice"/> can answer that: its logging commands are non-virtual and
/// all four of them go through <c>GetConnectedCoreDevice</c>, so a double with no Core device
/// behind it refuses everything and a double with one would need a live transport.
/// </para>
/// <para>
/// So the devices that are supposed to SUCCEED are these, and the devices that are supposed to
/// REFUSE are real <see cref="DroppableTestDevice"/>s throwing from real production frames — the
/// refusal is the part that must not be simulated.
/// </para>
/// </remarks>
internal sealed class RecordingStreamingDevice : IStreamingDevice
{
    public RecordingStreamingDevice(string serialNumber = "SN-OK", ConnectionType connectionType = ConnectionType.Usb)
    {
        DeviceSerialNo = serialNumber;
        Name = serialNumber;
        ConnectionType = connectionType;
    }

    /// <summary>Logging commands this device accepted, in order.</summary>
    internal List<string> Commands { get; } = [];

    /// <summary>When set, the named command throws this instead of being recorded.</summary>
    internal Dictionary<string, Exception> Refusals { get; } = [];

    /// <summary>
    /// Runs when a command arrives, before it is recorded or refused. The one test that needs it
    /// uses it to disconnect this device — i.e. to remove it from the very collection the fan-out
    /// is walking, which is what a command surfacing as a lost connection really does.
    /// </summary>
    internal Action<string>? OnCommand { get; set; }

    private void Accept(string command)
    {
        OnCommand?.Invoke(command);

        if (Refusals.TryGetValue(command, out var refusal))
        {
            throw refusal;
        }

        Commands.Add(command);
    }

    #region The members these tests actually exercise
    public DeviceMode Mode { get; private set; }

    public ConnectionType ConnectionType { get; }

    public bool IsLoggingToSdCard { get; private set; }

    public bool IsRetryingSdCardLog { get; set; }

    /// <summary>
    /// When set, <see cref="StartSdCardLogging"/> and <see cref="StopSdCardLogging"/> announce
    /// <see cref="IsLoggingToSdCard"/> the way <c>AbstractStreamingDevice</c> does after the device
    /// answers. Opt-in, because a view model that hears the start runs the SD elapsed-time
    /// <c>DispatcherTimer</c>, which the tests that do not ask for it have no reason to start.
    /// </summary>
    internal bool AnnouncesSdCardLogging { get; init; }

    public void SwitchMode(DeviceMode newMode)
    {
        Accept($"SwitchMode({newMode})");
        Mode = newMode;
    }

    public void InitializeStreaming() => Accept("InitializeStreaming");

    public void StopStreaming() => Accept("StopStreaming");

    public void StartSdCardLogging()
    {
        Accept("StartSdCardLogging");
        IsLoggingToSdCard = true;
        AnnounceSdCardLogging();
    }

    public void StopSdCardLogging()
    {
        Accept("StopSdCardLogging");
        IsLoggingToSdCard = false;
        AnnounceSdCardLogging();
    }

    /// <summary>What the device answers after an SD stop (#1318). The default confirms it at once.</summary>
    internal Func<CancellationToken, Task<bool>> SdStopConfirmation { get; set; } = _ => Task.FromResult(true);

    public Task<bool> ConfirmSdCardLoggingStoppedAsync(CancellationToken cancellationToken) =>
        SdStopConfirmation(cancellationToken);

    private void AnnounceSdCardLogging()
    {
        if (AnnouncesSdCardLogging)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsLoggingToSdCard)));
        }
    }

    /// <summary>Raises <see cref="PropertyChanged"/> for <paramref name="propertyName"/>, the way the
    /// real device announces a change the test has no command for (a mode switch, say).</summary>
    internal void Announce(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    /// <summary>The frames the test says arrived (#1152). Only a change has a meaning.</summary>
    public long ReceivedStreamFrameCount { get; set; }

    public string DeviceDisplayName => DeviceSerialNo;
    public string ShortLabel => DeviceLabels.For(this);
    public string PickerLabel => DeviceLabels.WithConnection(this);
    #endregion

    #region The rest of the interface, which no test here touches
    public event EventHandler<ConnectionLostEventArgs>? ConnectionLost;

    /// <summary>
    /// What a USB unplug does to a real device (#890): <see cref="IsConnected"/> goes false, then
    /// <see cref="ConnectionLost"/> is raised on the caller's thread, as Core raises it on its own.
    /// </summary>
    internal void LoseConnection()
    {
        IsConnected = false;
        ConnectionLost?.Invoke(this, new ConnectionLostEventArgs("connection lost"));
    }

    /// <summary>How many handlers <see cref="ConnectionLost"/> has, so a test can see one was removed.</summary>
    internal int ConnectionLostHandlerCount => ConnectionLost?.GetInvocationList().Length ?? 0;

    /// <summary>
    /// What the user's DISCONNECT does to a real device (#890): <see cref="IsConnected"/> goes
    /// false and the change is announced, but no <see cref="ConnectionLost"/> is raised.
    /// </summary>
    internal void DisconnectByUser()
    {
        IsConnected = false;
        Announce(nameof(IsConnected));
    }

    /// <summary>How many handlers <see cref="PropertyChanged"/> has, so a test can see one was removed.</summary>
    internal int PropertyChangedHandlerCount => PropertyChanged?.GetInvocationList().Length ?? 0;

#pragma warning disable CS0067 // Part of IDevice; nothing in these tests raises them.
    public event EventHandler<CoreDeviceErrorEventArgs>? ErrorOccurred;

    public event EventHandler<CoreSendFailedEventArgs>? SendFailed;
#pragma warning restore CS0067

    /// <summary>Raised for <see cref="IsLoggingToSdCard"/> when <see cref="AnnouncesSdCardLogging"/>
    /// is set, and by <see cref="Announce"/>.</summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    public int Id { get; set; }

    public Task RebootAsync() => Task.CompletedTask;

    public string Name { get; set; }

    /// <summary>
    /// Settable so a test can take the device away mid-run. Defaults to true, which is what every
    /// test that does not care about the drop expects; <c>ImportAllFiles</c> re-reads it on every
    /// iteration, so clearing it from <see cref="OnCommand"/> or from a fake importer stands in for
    /// a USB removal part-way through a batch.
    /// </summary>
    public bool IsConnected { get; internal set; } = true;

    /// <summary>
    /// The listing the device serves to <c>RefreshSdCardFiles</c>. Empty by default; a test that
    /// needs the Device Logs pane to have files in it sets this before the pane selects the device.
    /// </summary>
    public IReadOnlyList<SdCardFile> SdCardFiles { get; internal set; } = [];

    /// <summary>Whether the listing is one of a card that the device could not read in full.</summary>
    public bool IsSdCardListPartial { get; internal set; }

    public SdCardLogFormat SdCardLogFormat { get; set; } = SdCardLogFormat.Protobuf;

    public string DevicePartNumber => string.Empty;

    /// <summary>Settings the device can take, so APPLY NETWORK SETTINGS is enabled by default (issue
    /// #700). Core's own default has an empty SSID, which the drawer refuses.</summary>
    public NetworkConfiguration NetworkConfiguration { get; } = new()
    {
        Ssid = "DAQiFi",
        Password = "test-passphrase",
    };

    public string MacAddress { get; set; } = string.Empty;

    public string DeviceSerialNo { get; set; }

    public string DeviceVersion { get; set; } = string.Empty;

    public bool IsFirmwareOutdated { get; set; }

    public DeviceType DeviceType { get; init; } = DeviceType.Unknown;

    public bool HasWincWifiModule => false;

    /// <summary>What Core would answer for SD file operations over WiFi; set by a test (#857).</summary>
    public bool SupportsSdOverWifi { get; set; }

    public bool IsWifiFirmwareOutdated { get; set; }

    public string WifiFirmwareVersion { get; set; } = string.Empty;

    public string IpAddress { get; set; } = string.Empty;

    public int StreamingFrequency { get; set; } = 1;

    /// <summary>
    /// <see cref="StreamingFrequency"/> until a test sets a lower rate, as a start that the enabled
    /// channels cap does on a real device (#1254).
    /// </summary>
    public int RunningStreamingFrequency
    {
        get => _runningStreamingFrequency ?? StreamingFrequency;
        set => _runningStreamingFrequency = value;
    }

    private int? _runningStreamingFrequency;

    public int MaxStreamingFrequency { get; set; } = 1;

    public string DisplayIdentifier => DeviceSerialNo;

    /// <summary>The name stored on the device; empty, as on a new board, unless a test sets one.</summary>
    public string FriendlyName { get; set; } = string.Empty;

    public List<IChannel> DataChannels { get; set; } = [];

    public int PwmFrequencyHz { get; set; }

    public int PwmFrequencyFloorHz { get; set; } = Daqifi.Core.Device.DaqifiStreamingDevice.MinimumPwmFrequencyHz;

    public bool Connect() => true;

    public bool Disconnect()
    {
        CommandsBeforeDisconnect ??= [.. Commands];
        return true;
    }

    /// <summary>The commands this device had accepted when it was first disconnected; null until then.</summary>
    internal List<string>? CommandsBeforeDisconnect { get; private set; }

    public void Write(string text) { }

    /// <summary>
    /// How many SD listings this device was sent. Counted rather than put in <see cref="Commands"/>
    /// because the Device Logs pane sends them from a pool thread (issue #410's tests).
    /// </summary>
    internal int SdCardListings => Volatile.Read(ref _sdCardListings);

    private int _sdCardListings;

    /// <summary>When set, <see cref="RefreshSdCardFiles"/> counts the listing and then throws this —
    /// what the real device does when it refuses a listing while it streams.</summary>
    internal Exception? SdListingRefusal { get; set; }

    /// <summary>Runs during a listing, before it is served or refused.</summary>
    internal Action? OnSdListing { get; set; }

    public void RefreshSdCardFiles()
    {
        Interlocked.Increment(ref _sdCardListings);
        OnSdListing?.Invoke();
        if (SdListingRefusal is { } refusal)
        {
            throw refusal;
        }
    }

    public void UpdateSdCardFiles(List<SdCardFile> files) { }

    /// <summary>Names this device was asked to write, in order (issue #596's tests: a refused name
    /// must never get this far).</summary>
    internal List<string> FriendlyNameWrites { get; } = [];

    /// <summary>When set, <see cref="SetFriendlyName"/> throws this instead of recording — what the
    /// real device does when Core's validator refuses the name.</summary>
    internal Exception? FriendlyNameRefusal { get; set; }

    /// <summary>Set when a name write has started; with <see cref="FriendlyNameWriteGate"/> it lets
    /// a test act while the write is still running.</summary>
    internal ManualResetEventSlim FriendlyNameWriteStarted { get; } = new();

    /// <summary>When set, <see cref="SetFriendlyNameAsync"/> waits for it before it records — a slow
    /// device write.</summary>
    internal ManualResetEventSlim? FriendlyNameWriteGate { get; set; }

    public Task SetFriendlyNameAsync(string name)
    {
        FriendlyNameWriteStarted.Set();
        FriendlyNameWriteGate?.Wait(TimeSpan.FromSeconds(10));
        if (FriendlyNameRefusal is not null)
        {
            throw FriendlyNameRefusal;
        }

        FriendlyNameWrites.Add(name);
        return Task.CompletedTask;
    }

    /// <summary>Channels this device was told to enable, in order.</summary>
    internal List<IChannel> AddedChannels { get; } = [];

    /// <summary>Runs when a channel is enabled, so a test can see the run state at that moment.</summary>
    internal Action<IChannel>? OnAddChannel { get; set; }

    public void AddChannel(IChannel channel)
    {
        OnAddChannel?.Invoke(channel);
        AddedChannels.Add(channel);
    }

    /// <summary>Runs when a channel is disabled, so a test can make its double follow the device.</summary>
    internal Action<IChannel>? OnRemoveChannel { get; set; }

    public void RemoveChannel(IChannel channel) => OnRemoveChannel?.Invoke(channel);

    public void AddChannels(IEnumerable<IChannel> channels) { }

    public void RemoveAllChannels() { }

    public void SetChannelOutputValue(IChannel channel, double value) { }

    public void SetChannelDirection(IChannel channel, ChannelDirection direction) { }

    public void SetChannelPwmEnabled(IChannel channel, bool enabled) { }

    public void SetChannelPwmDutyCycle(IChannel channel, int dutyCyclePercent) { }

    /// <summary>How many times the drawer's APPLY NETWORK SETTINGS reached this device.</summary>
    internal int UpdateNetworkConfigurationCalls { get; private set; }

    /// <summary>What <see cref="UpdateNetworkConfiguration"/> throws, if anything.</summary>
    internal Exception? UpdateNetworkConfigurationFailure { get; set; }

    public Task UpdateNetworkConfiguration()
    {
        UpdateNetworkConfigurationCalls++;
        return UpdateNetworkConfigurationFailure is { } failure
            ? Task.FromException(failure)
            : Task.CompletedTask;
    }

    /// <summary>What the device reports after an apply. Unset, it has the settings it was sent.</summary>
    internal Func<ReportedNetworkSettings?>? ReportsNetworkSettings { get; set; }

    public Task<ReportedNetworkSettings?> ReadNetworkSettingsAsync() => Task.FromResult(ReportsNetworkSettings is { } report
        ? report()
        : new ReportedNetworkSettings(NetworkConfiguration.Mode, NetworkConfiguration.Ssid, NetworkConfiguration.SecurityType));

    /// <summary>
    /// What <see cref="DownloadSdCardFileAsync"/> does. Unset, the download is not supported. Issue
    /// #548's tests set it to write a log file and then take the device's channels away before
    /// returning, which is what a DISCONNECT during the download does.
    /// </summary>
    internal Func<string, CancellationToken, Task<SdCardDownloadResult>>? OnDownload { get; set; }

    /// <summary>What the last download reports its bytes to, as Core does for each chunk (#1252).</summary>
    internal IProgress<SdCardTransferProgress>? DownloadProgress { get; private set; }

    public Task<SdCardDownloadResult> DownloadSdCardFileAsync(
        string fileName,
        IProgress<SdCardTransferProgress>? progress = null,
        CancellationToken ct = default)
    {
        DownloadProgress = progress;
        return OnDownload?.Invoke(fileName, ct) ?? throw new NotSupportedException();
    }

    /// <summary>What <see cref="DeleteSdCardFileAsync"/> does. Unset, the delete is not supported.</summary>
    internal Func<string, Task>? OnDelete { get; set; }

    public Task DeleteSdCardFileAsync(string fileName, CancellationToken ct = default) =>
        OnDelete?.Invoke(fileName) ?? throw new NotSupportedException();

    /// <summary>
    /// What <see cref="GetSdCardParseConfiguration"/> returns. Null by default: a device with no
    /// configuration to give. How a real device builds one is Core's
    /// <c>SdCardDeviceConfiguration.FromDevice</c>, pinned by <c>SdCardParseConfigurationTests</c>.
    /// </summary>
    internal SdCardDeviceConfiguration? SdCardConfiguration { get; set; }

    public SdCardDeviceConfiguration? GetSdCardParseConfiguration() => SdCardConfiguration;
    #endregion
}

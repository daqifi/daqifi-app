using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Views;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using CoreStreamingDevice = Daqifi.Core.Device.DaqifiStreamingDevice;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// Issue #770 on the phone: the rate the user picks is remembered, and the next connect puts it on
/// the device and the picker, held to the device maximum. A profile comes after it.
/// </summary>
/// <remarks>
/// The device setup is the one <c>MobileShellChannelIdentityTests</c> uses. In the
/// <c>ConnectionManager</c> singleton collection because the shell's adopt step registers the
/// device there. Each test has its own settings file.
/// </remarks>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class MobileRememberedSampleRateTests : IDisposable
{
    private const string Serial = "SN-MOBILE-770";

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "daqifi-avalonia-tests", "mobile-rate-" + Guid.NewGuid().ToString("N"));

    private readonly CapturingTransport _transport = new();
    private readonly CoreStreamingDevice _core;
    private readonly ShellTestDevice _device;
    private readonly MobileShellViewModel _shell = new();
    private readonly DaqifiSettings _memory;

    public MobileRememberedSampleRateTests()
    {
        _memory = new DaqifiSettings(Path.Combine(_directory, "DAQifiConfiguration.xml"));
        _shell.PostToUiThread = action => action();
        _shell.StreamingFrequencyMemory = _memory;

        _core = new TestCoreDevice("core", _transport, NullLogger.Instance);
        _core.Connect();
        _core.PopulateChannelsFromStatus(new DaqifiOutMessage { AnalogInPortNum = 2, AnalogInRes = 65535 });

        _device = new ShellTestDevice("Remembered rate test device");
        _device.Metadata = _device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 } };
        _device.AttachCore(_core);
        _device.SyncFromCore(_core);
        _device.DeviceSerialNo = Serial;
    }

    public void Dispose()
    {
        _shell.Dispose();
        _transport.CloseStream();
        _core.Dispose();
        _transport.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    [Fact]
    public void A_remembered_rate_above_the_device_maximum_starts_at_the_maximum()
    {
        _memory.RememberStreamingFrequency(Serial, 5000);

        _device.AdoptInto(_shell);

        Assert.Equal(1000, _shell.SampleRate);
        Assert.Equal(1000, RateAfterStart());
        Assert.Equal(5000, _memory.RememberedStreamingFrequency(Serial));
    }

    [Fact]
    public void A_device_connects_at_the_default_when_the_user_never_picked_a_rate()
    {
        _device.AdoptInto(_shell);

        Assert.Equal(AbstractStreamingDevice.DefaultStreamingFrequency, _shell.SampleRate);
    }

    [Fact]
    public void A_device_connects_at_the_rate_last_picked_for_it_and_the_connect_records_nothing()
    {
        _memory.RememberStreamingFrequency(Serial, 500);
        _memory.RememberStreamingFrequency("SN-OTHER", 50);

        _device.AdoptInto(_shell);

        Assert.Equal(500, _shell.SampleRate);
        // Putting the rate on the picker is not a pick: the rate for every other device is unchanged.
        Assert.Equal(50, _memory.RememberedStreamingFrequency("SN-NEW"));
    }

    /// <summary>What <c>ProfilesPaneViewModel.ApplyProfileToDevices</c> does to the device rate.</summary>
    private void ActivateProfileAt(int hz) => _device.StreamingFrequency = hz;

    private int RateAfterStart()
    {
        // The connect changes no channel (#838); pick every analog input, as a user's All does.
        _shell.SelectAllChannelsCommand.Execute(null);
        _shell.StreamToggleCommand.Execute(null);
        Assert.True(_shell.IsStreaming, $"Streaming did not start ({_shell.Status}).");
        return _device.StreamingFrequency;
    }

    [Fact]
    public void A_profile_activated_after_connect_wins_at_the_start_and_is_not_remembered()
    {
        _memory.RememberStreamingFrequency(Serial, 500);
        _device.AdoptInto(_shell);
        Assert.Equal(500, _shell.SampleRate);

        ActivateProfileAt(10);

        Assert.Equal(10, _shell.SampleRate); // the picker offers 10 Hz, so it shows it
        Assert.Equal(10, RateAfterStart());
        Assert.Equal(500, _memory.RememberedStreamingFrequency(Serial));
    }

    [Fact]
    public void A_custom_profile_rate_is_shown_on_the_picker_and_wins_at_the_start()
    {
        _memory.RememberStreamingFrequency(Serial, 500);
        _device.AdoptInto(_shell);

        ActivateProfileAt(250);

        // The picker shows the exact rate the start uses, not the nearest standard rate.
        Assert.Equal(250, _shell.SampleRate);
        Assert.Contains(250, _shell.AvailableRates);
        Assert.Equal(250, RateAfterStart());
        Assert.Equal(500, _memory.RememberedStreamingFrequency(Serial));
    }

    [Fact]
    public void A_standard_rate_picked_over_a_custom_profile_rate_wins_at_the_start()
    {
        _device.AdoptInto(_shell);
        ActivateProfileAt(250);

        _shell.SampleRate = 200;

        Assert.Equal(200, RateAfterStart());
        Assert.Equal(200, _memory.RememberedStreamingFrequency(Serial));
    }

    [Fact]
    public void A_later_standard_profile_rate_removes_the_earlier_custom_rate_from_the_picker()
    {
        _device.AdoptInto(_shell);
        ActivateProfileAt(250);

        ActivateProfileAt(10);

        Assert.Equal(10, _shell.SampleRate);
        Assert.Equal([10, 50, 100, 200, 500, 1000], _shell.AvailableRates);
    }

    [Fact]
    public void A_custom_profile_rate_that_applies_on_reconnect_is_shown_on_the_picker()
    {
        _memory.RememberStreamingFrequency(Serial, 500);

        WithProfileAppliedOnListing(250, () => _device.AdoptInto(_shell));

        Assert.Equal(250, _shell.SampleRate);
        Assert.Equal(250, RateAfterStart());
    }

    private void Stop()
    {
        _shell.StreamToggleCommand.Execute(null);
        Assert.False(_shell.IsStreaming);
    }

    [Fact]
    public void A_profile_rate_holds_for_every_start_of_the_connection()
    {
        _memory.RememberStreamingFrequency(Serial, 500);
        _device.AdoptInto(_shell);
        ActivateProfileAt(250);

        Assert.Equal(250, RateAfterStart());
        Stop();
        Assert.Equal(250, RateAfterStart());
    }

    [Fact]
    public void The_cap_of_one_start_does_not_become_the_rate_of_the_next()
    {
        _device.AdoptInto(_shell);
        ActivateProfileAt(250);
        Assert.Equal(250, RateAfterStart());

        // What HoldRateToCurrentConfigurationCap does during a start: it lowers the device only.
        // Here it arrives after the start, while streaming, which is ignored the same way.
        _device.StreamingFrequency = 200;
        Stop();

        Assert.Equal(250, _device.StreamingFrequency); // the request is back on the device
        Assert.Equal(250, RateAfterStart());
    }

    /// <summary>
    /// A profile at the rate the device held before the connect assigns a value that, on a device
    /// still at that rate, raises no change. The connect puts the remembered rate on the device, so
    /// the profile is a change and wins.
    /// </summary>
    [Fact]
    public void A_profile_at_the_default_rate_wins_over_the_remembered_rate()
    {
        _memory.RememberStreamingFrequency(Serial, 500);
        Assert.Equal(AbstractStreamingDevice.DefaultStreamingFrequency, _device.StreamingFrequency);
        _device.AdoptInto(_shell);
        Assert.Equal(500, _device.StreamingFrequency);

        ActivateProfileAt(AbstractStreamingDevice.DefaultStreamingFrequency);

        Assert.Equal(AbstractStreamingDevice.DefaultStreamingFrequency, RateAfterStart());
        Assert.Equal(500, _memory.RememberedStreamingFrequency(Serial));
    }

    /// <summary>
    /// A start that caps the rate and then fails leaves the device idle. The requested rate must be
    /// back on the device, or a profile at the cap raises no change and the retry asks for the old
    /// rate.
    /// </summary>
    [Fact]
    public void A_profile_at_the_cap_of_a_failed_start_still_wins_at_the_retry()
    {
        _device.AdoptInto(_shell);
        _shell.SelectAllChannelsCommand.Execute(null);
        _shell.SampleRate = 500;

        // While the start arms the device, the device rate is lowered to 200 Hz and the start then
        // throws, as InitializeStreaming can after HoldRateToCurrentConfigurationCap. The hook is
        // the first live-plot series the start adds, a point inside the start's try.
        var failed = false;
        void CapThenFail(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (failed || e.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Add) { return; }
            failed = true;
            _device.StreamingFrequency = 200;
            throw new InvalidOperationException("start refused after the cap");
        }
        _shell.Series.CollectionChanged += CapThenFail;
        _shell.StreamToggleCommand.Execute(null);
        _shell.Series.CollectionChanged -= CapThenFail;
        Assert.True(failed);
        Assert.False(_shell.IsStreaming);
        Assert.Equal(500, _device.StreamingFrequency); // the request is back on the idle device

        ActivateProfileAt(200);

        Assert.Equal(200, RateAfterStart());
    }

    [Fact]
    public void A_profile_at_the_rate_the_device_holds_after_a_capped_stream_still_wins()
    {
        _device.AdoptInto(_shell);
        _shell.SampleRate = 500;
        Assert.Equal(500, RateAfterStart());
        _device.StreamingFrequency = 200; // the cap of that stream
        Stop();

        ActivateProfileAt(200);

        Assert.Equal(200, RateAfterStart());
    }

    [Fact]
    public void Another_profile_replaces_the_profile_rate()
    {
        _device.AdoptInto(_shell);
        ActivateProfileAt(250);
        Assert.Equal(250, RateAfterStart());
        Stop();

        ActivateProfileAt(750);

        Assert.Equal(750, RateAfterStart());
    }

    [Fact]
    public void A_pick_after_the_profile_is_the_newer_choice_and_wins_at_the_start()
    {
        _device.AdoptInto(_shell);
        ActivateProfileAt(250);

        _shell.SampleRate = 200;

        Assert.Equal(200, RateAfterStart());
        Assert.Equal(200, _memory.RememberedStreamingFrequency(Serial));
    }

    [Fact]
    public void A_reconnect_that_no_profile_applies_to_starts_at_the_remembered_rate()
    {
        _memory.RememberStreamingFrequency(Serial, 500);
        _device.AdoptInto(_shell);
        ActivateProfileAt(250);

        // The drop unlists the device. Nothing here applies a profile during the reconnect, so
        // the request is the remembered rate that the connect puts on the device. A profile that
        // applies when the device is listed comes after it: see the next tests.
        ConnectionManager.Instance.UnregisterConnectedDevice(_device);
        _device.AdoptInto(_shell);

        Assert.Equal(500, _shell.SampleRate);
        Assert.Equal(500, RateAfterStart());
    }

    /// <summary>
    /// The order on a connect is the default, then the remembered rate, then a profile, as on the
    /// desktop. The remembered rate goes on before the device is listed, so a profile that applies
    /// when the device is listed (a re-applied active profile) is the rate the start asks for.
    /// </summary>
    [Fact]
    public void A_profile_that_applies_when_the_device_is_listed_wins_over_the_remembered_rate()
    {
        _memory.RememberStreamingFrequency(Serial, 500);

        WithProfileAppliedOnListing(250, () => _device.AdoptInto(_shell));

        Assert.Equal(250, _device.StreamingFrequency);
        Assert.Equal(250, RateAfterStart());
        Assert.Equal(500, _memory.RememberedStreamingFrequency(Serial));
    }

    /// <summary>
    /// The Android USB connector lists the device before the shell adopts it. It puts the
    /// remembered rate on first, so a profile that applies at the listing still wins, the same as
    /// the WiFi path above.
    /// </summary>
    [Fact]
    public void A_profile_that_applies_when_the_usb_connector_lists_the_device_wins_at_the_start()
    {
        _memory.RememberStreamingFrequency(Serial, 500);

        WithProfileAppliedOnListing(10, ListAsTheUsbConnectorDoes);
        _device.AdoptInto(_shell);

        Assert.Equal(10, _shell.SampleRate);
        Assert.Equal(10, RateAfterStart());
        Assert.Equal(500, _memory.RememberedStreamingFrequency(Serial));
    }

    [Fact]
    public void A_device_the_usb_connector_listed_with_no_profile_starts_at_the_remembered_rate()
    {
        _memory.RememberStreamingFrequency(Serial, 500);

        ListAsTheUsbConnectorDoes();
        _device.AdoptInto(_shell);

        Assert.Equal(500, _shell.SampleRate);
        Assert.Equal(500, RateAfterStart());
    }

    /// <summary>What <c>UsbDeviceConnector.BuildConnectedDeviceAsync</c> does after the connect.</summary>
    private void ListAsTheUsbConnectorDoes()
    {
        ConnectionManager.ApplyRememberedStreamingFrequency(_device, _memory);
        ConnectionManager.Instance.RegisterConnectedDevice(_device);
    }

    /// <summary>
    /// Runs <paramref name="connect"/> while a profile at <paramref name="hz"/> applies to the
    /// device the moment it is listed, as an active profile that is applied again does.
    /// </summary>
    private void WithProfileAppliedOnListing(int hz, Action connect)
    {
        void ApplyProfileOnListing(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ConnectionManager.ConnectedDevices)
                && ConnectionManager.Instance.ConnectedDevices.Contains(_device))
            {
                ActivateProfileAt(hz);
            }
        }

        ConnectionManager.Instance.PropertyChanged += ApplyProfileOnListing;
        try
        {
            connect();
        }
        finally
        {
            ConnectionManager.Instance.PropertyChanged -= ApplyProfileOnListing;
        }
    }

    [Fact]
    public void A_rate_the_user_picks_is_remembered_for_the_connected_device()
    {
        _device.AdoptInto(_shell);

        _shell.SampleRate = 200;

        Assert.Equal(200, _memory.RememberedStreamingFrequency(Serial));
        Assert.Equal(200, new DaqifiSettings(Path.Combine(_directory, "DAQifiConfiguration.xml"))
            .RememberedStreamingFrequency(Serial));
    }
}

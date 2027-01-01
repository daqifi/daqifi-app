using System.Text;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Core.Device;
using Daqifi.Desktop;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.Device;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Daqifi.Setups;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using Xunit;

namespace Daqifi.Avalonia.Tests.Setups;

/// <summary>A setup, from the list to the board: what the page says, and what the board and the app then have.</summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class SetupsViewModelTests : IDisposable
{

    /// <summary>A board of its own for each test: the app remembers the names and the scaling of a board's inputs.</summary>
    private readonly string _serial = $"SETUPS-{Guid.NewGuid():N}";
    private readonly List<CoreBackedBenchDevice> _devices = [];
    private readonly SignalLabEngine _engine = new();
    private readonly SignalLabViewModel _lab;
    private readonly ProfilesPaneViewModel _pane;

    public SetupsViewModelTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _pane = new ProfilesPaneViewModel();
        _lab = new SignalLabViewModel(_engine);
        _pane.Setups.Lab = () => _lab;
    }

    private SetupsViewModel Setups => _pane.Setups;

    public void Dispose()
    {
        LoggingManager.Instance.Active = false;
        foreach (var profile in LoggingManager.Instance.SubscribedProfiles.ToList())
        {
            profile.IsProfileActive = false;
            LoggingManager.Instance.UnsubscribeProfile(profile);
        }

        foreach (var device in _devices)
        {
            foreach (var channel in device.DataChannels) { LoggingManager.Instance.Unsubscribe(channel); }
            ConnectionManager.Instance.UnregisterConnectedDevice(device);
            device.Dispose();
        }

        foreach (var entry in SetupLibrary.CreateDefault().Own()) { SetupLibrary.CreateDefault().Delete(entry); }
        _pane.Cleanup();
        _lab.Dispose();
        _engine.Dispose();
    }

    private CoreBackedBenchDevice Connect(string? serial = null, int analog = 4)
    {
        serial ??= _serial;
        var device = new CoreBackedBenchDevice(analog, digitalChannels: 4) { Name = serial, DeviceSerialNo = serial };
        device.Metadata = device.Metadata with { Capabilities = new DeviceCapabilities { MaximumSampleRateHz = 1000 }, PartNumber = "Nq1" };
        for (var i = 0; i < analog; i++) { device.AddAnalogInput(i, $"AI{i}"); }
        for (var i = 0; i < 4; i++) { device.AddDigitalChannel(i, $"DIO{i}"); }
        ConnectionManager.Instance.RegisterConnectedDevice(device);
        _devices.Add(device);
        return device;
    }

    private void Choose(string name)
    {
        Setups.OpenCommand.Execute(null);
        Setups.SelectCommand.Execute(Setups.Entries.Single(e => e.Setup.Name == name));
    }

    private void Apply()
    {
        Setups.ApplyCommand.Execute(null);
        Assert.Equal(string.Empty, Setups.Problem);
        Assert.False(Setups.IsOpen);
    }

    private static IChannel Channel(CoreBackedBenchDevice device, string terminal) => device.DataChannels.Single(c => c.PhysicalName == terminal);

    private static string[] On(CoreBackedBenchDevice device) => [.. device.DataChannels.Where(c => c.IsActive).Select(c => $"{c.PhysicalName} {c.Name}")];

    [Fact]
    public void Freezer_SetsNamesScalesRateAndAlarms_AndSaysItBefore()
    {
        var device = Connect();
        device.StreamingFrequency = 100;
        device.AddChannel(Channel(device, "AI2"));

        Choose("Freezer monitor");

        Assert.Equal(["Turns on AI0 Freezer, AI1 Room, DIO0 Door open.", "Turns off AI2.", "Sets 1 sample a second. It is 100 now.",
            "Adds 3 alarms.", "Switches no output on."], Setups.Changes);
        Assert.Equal(100, device.StreamingFrequency);
        Assert.Empty(_lab.Alarms.Alarms);

        Apply();

        Assert.Equal(["AI0 Freezer", "AI1 Room", "DIO0 Door open"], On(device));
        Assert.Equal(1, device.StreamingFrequency);
        var freezer = Channel(device, "AI0");
        Assert.Equal(("(x - 0.5) * 100", "°C", true), (freezer.ScaleExpression, freezer.ScaledUnit, freezer.AppliesScaling));
        var key = new SignalKey(_serial, "AI0");
        Assert.Equal(new AlarmDefinition(key, "Freezer", AlarmKind.Above, -12, 2), _lab.Alarms.Alarms[0].Definition);
        Assert.Equal(3, _lab.Alarms.Alarms.Count);
        Assert.Equal("Freezer monitor", _pane.ActiveProfileName);
        Assert.Equal("Freezer monitor is on. Press START to see the values.", _pane.Notice);
        Assert.DoesNotContain(device.Sent, s => s.Contains("DIO:PORt:STATe", StringComparison.Ordinal) || s.Contains("DIRection", StringComparison.Ordinal));
    }

    /// <summary>The freezer then had no alarm, and nothing said so.</summary>
    [Theory]
    [InlineData(0, "")]
    [InlineData(1, "Freezer monitor is on. Your alarm Freezer above -12.00 is off. To use it, turn it on in the list of alarms.")]
    [InlineData(3, "Freezer monitor is on. 3 of your alarms on its inputs are off. To use them, turn them on in the list of alarms.")]
    public async Task BackToAnEarlierProfile_SaysWhichAlarmsAreOff(int off, string notice)
    {
        Connect();
        Choose("Freezer monitor");
        Apply();
        Choose("Water flow meter");
        Apply();
        var alarms = _lab.Alarms.Alarms.Take(3).ToList();
        foreach (var alarm in alarms.Where(a => !a.IsOn)) { alarm.Definition = alarm.Definition with { IsOn = true }; }
        _lab.Alarms.TurnOff(alarms[..off]);

        var change = _pane.ActivateProfileCommand.ExecuteAsync(_pane.Profiles.Single(p => p.Name == "Freezer monitor"));
        _pane.ConfirmOverlay.AffirmativeCommand.Execute(null);
        await change;

        Assert.Equal("Freezer monitor", _pane.ActiveProfileName);
        Assert.Equal(notice, _pane.Notice);
    }

    /// <summary>The board lacks one channel of the profile. The others are on, so their alarms count.</summary>
    [Fact]
    public async Task AProfileThatFitsInPart_SaysWhatIsMissing_AndWhichAlarmsAreOff()
    {
        Connect();
        Choose("Freezer monitor");
        Apply();
        var profile = _pane.Profiles.Single(p => p.Name == "Freezer monitor");
        Choose("Water flow meter");
        Apply();
        var entry = profile.Devices[0].Channels[0];
        profile.Devices[0].Channels.Add(new ProfileChannel { Name = "AI99", Type = entry.Type, IsChannelActive = true, SerialNo = entry.SerialNo });
        _lab.Alarms.TurnOff([.. _lab.Alarms.Alarms.Take(3)]);

        var change = _pane.ActivateProfileCommand.ExecuteAsync(profile);
        _pane.ConfirmOverlay.AffirmativeCommand.Execute(null);
        await change;

        Assert.Contains("AI99", _pane.DrawerError, StringComparison.Ordinal);
        Assert.StartsWith("Freezer monitor is on. 3 of your alarms on its inputs are off.", _pane.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public void Fahrenheit_ChangesScaleLevelAndWayBack()
    {
        var device = Connect();
        Choose("Freezer monitor");
        Setups.IsFahrenheit = true;
        Assert.Equal("10.4", Setups.Alarms[0].Level);
        Assert.Equal("°F", Setups.Alarms[0].Unit);
        Setups.IsFahrenheit = false;
        Assert.Equal("-12", Setups.Alarms[0].Level);
        Setups.IsFahrenheit = true;
        Setups.Alarms[0].Level = "14";
        Apply();

        Assert.Equal(("((x - 0.5) * 100) * 1.8 + 32", "°F"), (Channel(device, "AI0").ScaleExpression, Channel(device, "AI0").ScaledUnit));
        Assert.True(Channel(device, "AI0").AppliesScaling);
        Assert.Equal((14, 3.6), (_lab.Alarms.Alarms[0].Definition.Level, _lab.Alarms.Alarms[0].Definition.Hysteresis));
    }

    /// <summary>An alarm for volts would see degrees, and switch its output.</summary>
    [Fact]
    public void AnAlarmOfTheUser_OnAnInputOfTheSetup_IsTurnedOff_AndStaysInTheList()
    {
        var device = Connect();
        var pump = new AlarmDefinition(new SignalKey(_serial, "AI0"), "Tank", AlarmKind.Above, 3, Output: new AlarmOutput(new SignalKey(_serial, "DIO3"), "DIO3"));
        var other = new AlarmDefinition(new SignalKey(_serial, "AI3"), "Other", AlarmKind.Above, 3);
        _lab.Alarms.Load([pump, other]);

        Choose("Freezer monitor");
        Assert.Contains(Setups.Changes, c => c.StartsWith("Turns off your alarm Tank above 3.000", StringComparison.Ordinal));
        Apply();

        Assert.Equal(pump with { IsOn = false }, _lab.Alarms.Alarms[0].Definition);
        Assert.Equal(other, _lab.Alarms.Alarms[1].Definition);
        Assert.All(_lab.Alarms.Alarms.Skip(2), a => Assert.Null(a.Definition.Output));
    }

    [Fact]
    public void TheSameSetupAgain_AddsNoSecondAlarm()
    {
        Connect();
        Choose("Freezer monitor");
        Apply();
        Choose("Freezer monitor");
        Assert.DoesNotContain(Setups.Changes, c => c.Contains("alarm", StringComparison.Ordinal));
        Assert.Contains("Turns off the profile Freezer monitor, which stays in the list.", Setups.Changes);
        Apply();
        Assert.Equal(3, _lab.Alarms.Alarms.Count);
        Assert.Equal("Freezer monitor (2)", _pane.ActiveProfileName);
    }

    [Fact]
    public void AnInputThatIsNotChosen_StaysOff_WithItsAlarm()
    {
        var device = Connect();
        Choose("Thermocouple logger");
        Assert.Equal(2, Setups.Inputs.Count(i => i.IsChosen));
        Setups.Inputs[1].IsChosen = false;
        Assert.Equal(["Probe 1 above", "Probe 1 below"], Setups.Alarms.Where(a => a.IsShown).Select(a => a.Title));
        // This board has four inputs.
        Assert.False(Setups.Inputs[4].CanChoose);
        Apply();
        Assert.Equal(["AI0 Probe 1"], On(device));
        Assert.Equal(2, _lab.Alarms.Alarms.Count);
    }

    [Fact]
    public void Water_AddsTheFlow()
    {
        var device = Connect();
        Choose("Water flow meter");
        Assert.False(Setups.HasTemperature);
        Apply();
        Assert.Equal(1000, device.StreamingFrequency);
        var flow = Assert.Single(_lab.Math.Channels);
        Assert.Equal(("Flow (L/min)", "freq(AI0, 1, 2.3) / 7.5", _serial), (flow.Name, flow.Formula, flow.Definition.Device));
        _lab.SetChannels(device.DataChannels.Where(c => c.IsActive));
        Assert.NotNull(flow.Task);
    }

    /// <summary>The same formula can be another measurement, here the air of a fan in cubic feet.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheMathOfTheUser_WithTheFormulaOfTheSetup_IsNotTakenForIt(bool isVisible)
    {
        Connect();
        var formula = SetupLibrary.BuiltIn.Single(e => e.Setup.Name == "Water flow meter").Setup.Math[0].Formula;
        _lab.Math.Load([new("Air (CFM)", formula, "#FFFFD54F", isVisible, _serial)]);
        Choose("Water flow meter");
        Assert.Equal(isVisible, Setups.Changes.Any(line => line.StartsWith("Hides your math channel Air (CFM),", StringComparison.Ordinal)));
        Apply();
        Assert.Equal([("Air (CFM)", false), ("Flow (L/min)", true)], _lab.Math.Channels.Select(c => (c.Name, c.IsVisible)));

        Choose("Water flow meter");
        Apply();
        Assert.Equal([("Air (CFM)", false), ("Flow (L/min)", true)], _lab.Math.Channels.Select(c => (c.Name, c.IsVisible)));
    }

    /// <summary>The user has a Flow of their own, so the one of the setup gets a number, and only one time.</summary>
    [Fact]
    public void TheMathOfASetup_WithANumber_IsFoundAgain()
    {
        Connect();
        _lab.Math.Load([new("Flow (L/min)", "AI0 * 2", "#FFFFD54F", Device: _serial)]);
        for (var i = 0; i < 2; i++)
        {
            Choose("Water flow meter");
            Apply();
            Assert.Equal([("Flow (L/min)", false), ("Flow (L/min) 2", true)], _lab.Math.Channels.Select(c => (c.Name, c.IsVisible)));
        }
    }

    /// <summary>A live view starts again by itself, so the text doesn't ask for START.</summary>
    [Fact]
    public void Apply_InALiveView_DoesNotAskForStart()
    {
        Connect();
        var pane = new ProfilesPaneViewModel(new LiveHost());
        try
        {
            pane.Setups.Lab = () => _lab;
            pane.Setups.OpenCommand.Execute(null);
            pane.Setups.SelectCommand.Execute(pane.Setups.Entries.First(e => e.Setup.Name == "Freezer monitor"));
            pane.Setups.ApplyCommand.Execute(null);
            Assert.Equal("Freezer monitor is on.", pane.Notice);
        }
        finally { pane.Cleanup(); }
    }

    private sealed class LiveHost : IChannelSelectionHost
    {
        public bool IsPreviewRunning => true;
        public void RestartPreview(Action applyChange) => applyChange();
        public void StopRecording() { }
    }

    [Theory]
    [InlineData("My setup", "My setup.json")]
    [InlineData("Setup 2", "Setup 2.json")]
    [InlineData("Oven: 2", "Oven_ 2 setup.json")]
    public void TheFileOfASetup_SaysSetupOnce(string name, string file) =>
        Assert.Equal(file, SetupLibrary.FileNameOf(new ApplicationSetup { Name = name }));

    /// <summary>The flow of the water meter would be a wrong value on the graph of the freezer.</summary>
    [Fact]
    public void TheMathOfAnotherSetup_IsHidden_AndShowsAgainWithIt()
    {
        Connect();
        Choose("Water flow meter");
        Assert.Contains("Adds the math channel Flow (L/min).", Setups.Changes);
        Apply();
        Choose("Water flow meter");
        Assert.DoesNotContain(Setups.Changes, line => line.Contains("math channel", StringComparison.Ordinal));
        Choose("Freezer monitor");
        Assert.Contains("Hides your math channel Flow (L/min), because its inputs have other values after this.", Setups.Changes);
        Apply();
        var flow = Assert.Single(_lab.Math.Channels);
        Assert.False(flow.IsVisible);
        Choose("Water flow meter");
        Assert.DoesNotContain(Setups.Changes, line => line.StartsWith("Hides", StringComparison.Ordinal));
        Assert.Contains("Shows the math channel Flow (L/min) again.", Setups.Changes);
        Apply();
        Assert.Same(flow, Assert.Single(_lab.Math.Channels));
        Assert.True(flow.IsVisible);
    }

    /// <summary>The speed needs the magnet sensor, which is off until the user chooses it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Vibration_AddsTheSpeed_OnlyWithTheMagnetSensor(bool hasMagnetSensor)
    {
        var device = Connect(analog: 16);
        Choose("Vibration monitor");
        Assert.Equal(["AI4"], Setups.Inputs.Where(i => i.IsChosen).Select(i => i.Input.Terminal));
        Setups.Inputs[1].IsChosen = hasMagnetSensor;
        // This board runs at 1,000 samples a second at most.
        Assert.Contains(Setups.Changes, line => line.StartsWith("Sets 1,000 ", StringComparison.Ordinal) || line.StartsWith("Keeps 1,000 ", StringComparison.Ordinal));
        Assert.Contains("The setup is made for 7,000 samples a second, but this board can't go that fast.", Setups.Changes);
        Apply();
        Assert.Equal(hasMagnetSensor ? ["AI4 Vibration", "AI8 Shaft pulses"] : ["AI4 Vibration"], On(device));
        Assert.Equal(hasMagnetSensor ? ["Speed (turns/min)"] : [], _lab.Math.Channels.Select(m => m.Name));
    }

    /// <summary>A digital input turns on the digital port, and with it every output that has a level.</summary>
    [Fact]
    public void AnOutputThatIsHigh_StopsASetupWithADigitalInput()
    {
        var device = Connect();
        Channel(device, "DIO2").Direction = Daqifi.Core.Channel.ChannelDirection.Output;
        Channel(device, "DIO2").IsDigitalOn = true;
        Choose("Freezer monitor");
        Setups.ApplyCommand.Execute(null);
        Assert.Contains("DIO2 is an output that is not LOW", Setups.Problem);
        Assert.Empty(On(device));
        Assert.Empty(_lab.Alarms.Alarms);
    }

    /// <summary>A board that went silent: an alarm set the output LOW, and nobody knows if the board got it.</summary>
    [Fact]
    public void AnOutputOfUnknownLevel_StopsASetupWithADigitalInput()
    {
        var device = Connect();
        var output = (DigitalChannel)Channel(device, "DIO2");
        output.Direction = Daqifi.Core.Channel.ChannelDirection.Output;
        output.ShowLevelOfBoard(null);
        Choose("Freezer monitor");
        Setups.ApplyCommand.Execute(null);
        Assert.Contains("DIO2 is an output that is not LOW", Setups.Problem);
        Assert.Empty(On(device));
        output.ShowLevelOfBoard(false);
        Apply();
        Assert.Equal(3, On(device).Length);
    }

    [Fact]
    public void AnInputThatIsAnOutput_IsLeftAlone()
    {
        var device = Connect();
        Channel(device, "DIO0").Direction = Daqifi.Core.Channel.ChannelDirection.Output;
        Choose("Freezer monitor");
        Assert.Contains("It is an output now", Setups.Inputs[2].Detail);
        Assert.DoesNotContain("DIO0", Setups.Changes[0]);
    }

    [Fact]
    public void WhenTheBoardChanged_ItShowsTheChangesAgain_First()
    {
        var device = Connect();
        Choose("Freezer monitor");
        device.StreamingFrequency = 50;
        Setups.ApplyCommand.Execute(null);
        Assert.Contains("changed since", Setups.Problem);
        Assert.Equal(50, device.StreamingFrequency);
        Assert.Contains("Sets 1 sample a second. It is 50 now.", Setups.Changes);
        Apply();
    }

    [Theory]
    [InlineData("")]
    [InlineData("cold")]
    [InlineData("NaN")]
    public void ALevelThatIsNoNumber_IsRefused(string level)
    {
        var device = Connect();
        Choose("Freezer monitor");
        Setups.Alarms[0].Level = level;
        Setups.ApplyCommand.Execute(null);
        Assert.Equal("Give a number for the alarm Freezer above.", Setups.Problem);
        Assert.Empty(On(device));
    }

    [Fact]
    public void WhileAStreamIsOn_NothingChanges()
    {
        var device = Connect();
        _lab.Alarms.Load([new AlarmDefinition(new SignalKey(_serial, "AI0"), "Tank", AlarmKind.Above, 3)]);
        Choose("Freezer monitor");
        LoggingManager.Instance.Active = true;
        Setups.ApplyCommand.Execute(null);
        Assert.Equal("Stop streaming first.", Setups.Problem);
        Assert.Empty(On(device));
        Assert.True(Assert.Single(_lab.Alarms.Alarms).IsOn);
        Assert.Empty(LoggingManager.Instance.SubscribedProfiles);
    }

    [Fact]
    public void WithTwoBoards_TheUserMustChoose()
    {
        Connect();
        Choose("Freezer monitor");
        Assert.NotNull(Setups.Device);
        var second = Connect("SETUPS-2");
        Choose("Freezer monitor");
        // The names that the boards have everywhere else, not their whole serial numbers.
        Assert.Equal(ConnectionManager.Instance.ConnectedDevices.Select(DeviceLabels.For), Setups.Devices.Select(d => d.Label));
        Setups.Device = null;
        Assert.False(Setups.ApplyCommand.CanExecute(null));
        Setups.Device = Setups.Devices.Single(d => ReferenceEquals(d.Value, second));
        Apply();
        Assert.Equal(3, On(second).Length);
        Assert.Empty(On(_devices[0]));
    }

    /// <summary>The page must not go on with the board that is left: the user never chose that one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WhenTheChosenBoardLeaves_TheOtherOneIsNotSetUp(bool isSeenBeforeThePress)
    {
        var first = Connect();
        var second = Connect("SETUPS-2");
        Choose("Freezer monitor");
        Setups.Device = Setups.Devices.Single(d => ReferenceEquals(d.Value, second));
        ConnectionManager.Instance.UnregisterConnectedDevice(second);
        if (isSeenBeforeThePress)
        {
            Setups.RefreshDevices();
            Assert.Equal("The board is not connected any more. Choose a board.", Setups.Problem);
            Assert.False(Setups.ApplyCommand.CanExecute(null));
        }

        for (var press = 0; press < 2; press++)
        {
            Setups.ApplyCommand.Execute(null);
            Setups.RefreshDevices();
        }

        Assert.Null(Setups.Device);
        Assert.Empty(On(first));
        Assert.Empty(_lab.Alarms.Alarms);
        Assert.Empty(LoggingManager.Instance.SubscribedProfiles);

        // The choice shows with one board too, and after it the setup works.
        Assert.True(Setups.HasDeviceChoice);
        Setups.Device = Assert.Single(Setups.Devices);
        Assert.Equal(string.Empty, Setups.Problem);
        Apply();
        Assert.Equal(3, On(first).Length);
    }

    [Fact]
    public async Task TheSettingsOfABoard_BecomeAFile_ThatSetsUpAnotherBoard()
    {
        var device = Connect();
        Choose("Water flow meter");
        Apply();
        Choose("Freezer monitor");
        Setups.Inputs[1].IsChosen = false;
        Apply();
        var alarm = _lab.Alarms.Alarms[0];
        alarm.Definition = alarm.Definition with { Output = new AlarmOutput(new SignalKey(_serial, "DIO3"), "DIO3"), StartsRecording = true };

        Setups.OpenCommand.Execute(null);
        Setups.BeginSaveCommand.Execute(null);
        Setups.NewName = "Garage";
        Setups.NewNotes = "Sensor on the top shelf.\n\nDoor on the left.";
        Setups.SaveCommand.Execute(null);

        Assert.True(Setups.IsSetupShown);
        var text = Setups.Setup!.Write();
        Assert.DoesNotContain(_serial, text);
        Assert.DoesNotContain("DIO3", text);
        Assert.Equal(["Sensor on the top shelf.", "Door on the left."], Setups.Setup.Notes);
        Assert.Equal(["AI0 Freezer", "DIO0 Door open"], Setups.Setup.Inputs.Select(i => $"{i.Terminal} {i.Name}"));
        Assert.Equal(2, Setups.Setup.Alarms.Count);
        // AI0 gives degrees now, and the formula of the water meter is still there. It is a part of the settings.
        Assert.Equal("Flow (L/min)", Assert.Single(Setups.Setup.Math).Name);

        var other = Connect("SETUPS-2");
        await Setups.ImportAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)));
        Assert.Equal("Garage (2)", Setups.Setup!.Name);
        Setups.Device = Setups.Devices.Single(d => ReferenceEquals(d.Value, other));
        Apply();
        Assert.Equal(["AI0 Freezer", "DIO0 Door open"], On(other));
        Assert.Equal(1, other.StreamingFrequency);
        Assert.Contains(_lab.Alarms.Alarms, a => a.Definition == new AlarmDefinition(new SignalKey("SETUPS-2", "AI0"), "Freezer", AlarmKind.Above, -12, 2));
    }

    [Fact]
    public async Task AFileOfAnotherKind_SaysWhy()
    {
        Setups.OpenCommand.Execute(null);
        await Setups.ImportAsync(new MemoryStream("PK\u0003\u0004"u8.ToArray()));
        Assert.Equal("This file is not a setup, or it is damaged.", Setups.Problem);
        Assert.Equal(4, Setups.Entries.Count);
    }

    [Fact]
    public void Delete_AsksFirst_AndNeverDeletesOneOfTheApp()
    {
        var device = Connect();
        device.AddChannel(Channel(device, "AI1"));
        Setups.OpenCommand.Execute(null);
        Setups.BeginSaveCommand.Execute(null);
        Setups.SaveCommand.Execute(null);
        Assert.Equal(5, Setups.Entries.Count);
        Setups.DeleteCommand.Execute(null);
        Assert.Equal(5, Setups.Entries.Count);
        Setups.DeleteCommand.Execute(null);
        Assert.Equal(4, Setups.Entries.Count);
        Assert.True(Setups.IsListShown);
        Choose("Freezer monitor");
        Setups.DeleteCommand.Execute(null);
        Assert.False(Setups.IsAskingDelete);
    }
}

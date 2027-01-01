using System.Globalization;
using System.Reflection;
using Daqifi.Avalonia.Tests.Device;
using Daqifi.Avalonia.Tests.Views;
using Daqifi.Desktop.DialogService;
using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// The clock button beside REC: a recording stops after a time, or starts at an alarm. The phone half is in
/// <c>MobileShellRecordTests</c>.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class RecordingPlanTests : IDisposable
{
    private static readonly AlarmViewModel Alarm = new(new(new SignalKey("SN-1", "AI0"), "AI0", AlarmKind.Above, 3));

    private readonly DaqifiViewModel _viewModel;
    private readonly LivePlotFeed _plot;
    private readonly ManualClock _clock = new();
    private readonly PaneTestChannel _input = new("AI0", Core.Channel.ChannelType.Analog, Core.Channel.ChannelDirection.Input, isActive: true);
    private readonly CultureInfo _culture = CultureInfo.CurrentCulture;

    public RecordingPlanTests()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Daqifi.Desktop.App.InitializeMobile();
        LoggingManager.Instance.CurrentMode = LoggingMode.Stream;
        _viewModel = new DaqifiViewModel(new NullDialogService()) { LoggingClock = _clock };
        _plot = new LivePlotFeed(_viewModel);
        var device = new RecordingStreamingDevice("Nq1-PLAN");
        _viewModel.ConnectedDevices.Add(device);
        // REC needs an input.
        LoggingManager.Instance.Subscribe(_input);
        _viewModel.UpdateUi(LoggingManager.Instance, new(nameof(LoggingManager.SubscribedChannels)));
    }

    public void Dispose()
    {
        CultureInfo.CurrentCulture = _culture;
        try { _viewModel.IsLogging = false; } catch { /* best-effort cleanup */ }
        try { LoggingManager.Instance.Active = false; } catch { /* best-effort cleanup */ }
        LoggingManager.Instance.Unsubscribe(_input);
        _viewModel.Dispose();
        _plot.Dispose();
    }

    [Theory]
    [InlineData("", 1, null, "", false)]
    [InlineData("90", 0, 90.0, "90 s", false)]
    [InlineData(" 1.5 ", 2, 5400.0, "1.5 h", false)]
    [InlineData("0", 1, null, "", true)]
    [InlineData("-5", 1, null, "", true)]
    [InlineData("NaN", 1, null, "", true)]
    [InlineData("1e300", 1, null, "", true)]
    [InlineData("soon", 1, null, "", true)]
    public void The_text_is_a_length_or_an_error(string amount, int unit, double? seconds, string summary, bool isError)
    {
        var plan = new RecordingPlan { Amount = amount, Unit = RecordingPlan.Units[unit] };
        plan.Apply();

        Assert.Equal(seconds, plan.Length?.TotalSeconds);
        Assert.Equal(summary, plan.Summary);
        Assert.Equal(isError, plan.HasError);
        Assert.Equal(seconds is not null, plan.IsSet);
    }

    /// <summary>
    /// With a German system the box refused "1.5", and a recording then had no limit. The number keyboard of a phone
    /// can have the point only.
    /// </summary>
    [Theory]
    [InlineData("1,5")]
    [InlineData("1.5")]
    public void The_length_can_have_the_decimal_mark_of_the_country_or_a_point(string amount)
    {
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        var plan = new RecordingPlan { Amount = amount, Unit = RecordingPlan.Units[2] };
        plan.Apply();

        Assert.False(plan.HasError);
        Assert.Equal(TimeSpan.FromMinutes(90), plan.Length);
    }

    [Fact]
    public void A_recording_from_idle_stops_after_its_length_and_the_stream_with_it()
    {
        SetLength("10");
        _viewModel.IsRecording = true;

        // The clock waits for the first sample, and so does the length.
        Advance(60);
        Assert.True(_viewModel.IsRecording);

        _plot.Sample();
        Advance(9);
        Assert.True(_viewModel.IsRecording);
        Advance(1);
        Assert.False(_viewModel.IsRecording);
        Assert.False(_viewModel.IsLogging);
    }

    /// <summary>From 30 seconds to 1 hour: the number changes first, and a tick can come before the unit does.</summary>
    [Fact]
    public void A_half_edited_length_does_not_stop_the_recording()
    {
        SetLength("30");
        _viewModel.IsRecording = true;
        _plot.Sample();
        Advance(10);

        var plan = _viewModel.RecordingPlan;
        plan.Amount = "1";
        Advance(1);
        Assert.True(_viewModel.IsRecording);
        plan.Unit = RecordingPlan.Units[2];
        Advance(1);
        Assert.Equal("30 s", plan.Summary);

        plan.Apply();
        Advance(3587);
        Assert.True(_viewModel.IsRecording);
        Advance(1);
        Assert.False(_viewModel.IsRecording);
    }

    [Fact]
    public void A_recording_during_a_preview_goes_back_to_the_preview()
    {
        SetLength("10");
        StartPreview();
        Advance(100);
        Assert.True(_viewModel.IsPreviewing);

        _viewModel.IsRecording = true;
        Advance(10);

        Assert.True(_viewModel.IsPreviewing);
    }

    [Fact]
    public void Each_alarm_starts_a_recording_when_the_user_asked_for_it()
    {
        SetLength("10");
        StartPreview();
        _viewModel.StartRecordingAtAlarm(Alarm);
        Assert.False(_viewModel.IsRecording);

        _viewModel.RecordingPlan.StartsOnAlarm = true;
        for (var i = 0; i < 2; i++)
        {
            _viewModel.StartRecordingAtAlarm(Alarm);
            Assert.True(_viewModel.IsRecording);
            // One more alarm during the recording changes nothing.
            _viewModel.StartRecordingAtAlarm(Alarm);
            Assert.True(_viewModel.IsRecording);
            Advance(10);
            Assert.True(_viewModel.IsPreviewing);
        }
    }

    [Fact]
    public void An_alarm_that_records_needs_no_plan()
    {
        StartPreview();
        _viewModel.StartRecordingAtAlarm(new AlarmViewModel(Alarm.Definition with { StartsRecording = true }));
        Assert.True(_viewModel.IsRecording);
    }

    /// <summary>The next alarm, less than a second later, switched REC on again, so the user could not switch it off.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void After_the_user_switched_rec_off_no_alarm_switches_it_on_until_the_next_stream(bool byShortcut)
    {
        var alarm = new AlarmViewModel(Alarm.Definition with { StartsRecording = true });
        using var engine = new SignalLabEngine();
        _viewModel.SignalLab = new SignalLabViewModel(engine);
        _viewModel.SignalLab.Alarms.Alarms.Add(alarm);
        StartPreview();
        _viewModel.RecordingPlan.StartsOnAlarm = true;
        _viewModel.StartRecordingAtAlarm(alarm);
        Assert.True(_viewModel.IsRecording);

        (byShortcut ? _viewModel.ToggleLoggingCommand : _viewModel.ToggleRecordingCommand).Execute(null);
        _viewModel.StartRecordingAtAlarm(alarm);
        Assert.True(_viewModel.IsPreviewing);
        Assert.EndsWith("record after the next START  ·  channel off", alarm.Row);
        Assert.False(_viewModel.RecordingPlan.StartsOnAlarm);

        _viewModel.IsLogging = false;
        StartPreview();
        _viewModel.StartRecordingAtAlarm(alarm);
        Assert.True(_viewModel.IsRecording);
    }

    [Fact]
    public void An_alarm_without_a_stream_starts_nothing()
    {
        _viewModel.RecordingPlan.StartsOnAlarm = true;
        _viewModel.StartRecordingAtAlarm(Alarm);
        Assert.False(_viewModel.IsLogging);
    }

    private void SetLength(string seconds)
    {
        _viewModel.RecordingPlan.Unit = RecordingPlan.Units[0];
        _viewModel.RecordingPlan.Amount = seconds;
        _viewModel.RecordingPlan.Apply();
    }

    private void StartPreview()
    {
        _viewModel.ToggleStreamCommand.Execute(null);
        _plot.Sample();
        Assert.True(_viewModel.IsPreviewing);
    }

    private void Advance(int seconds)
    {
        _clock.Advance(TimeSpan.FromSeconds(seconds));
        typeof(DaqifiViewModel).GetMethod("OnLoggingElapsedTimerTick", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(_viewModel, [null, EventArgs.Empty]);
    }
}

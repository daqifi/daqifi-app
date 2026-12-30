using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Daqifi.Core.Device;
using Daqifi.Desktop.Channel;
using Daqifi.Desktop.ViewModels;
using Daqifi.SignalLab;

namespace Daqifi.Sensors;

/// <summary>One box of the sensor setup.</summary>
public sealed partial class SensorFieldViewModel : ObservableObject
{
    private readonly SensorSetupViewModel _setup;

    internal SensorFieldViewModel(SensorField field, SensorSetupViewModel setup)
    {
        _setup = setup;
        Field = field;
        _text = field.Default?.ToString(CultureInfo.CurrentCulture) ?? string.Empty;
    }

    public SensorField Field { get; }

    /// <summary>The field in words, for a screen reader.</summary>
    public string SpokenName => Field.Unit.Length == 0 ? Field.Label : $"{Field.Label}, {Field.Unit}";

    [ObservableProperty]
    private string _text;

    /// <summary>How far the samples of the measured voltage were apart. 0 for a number that the user typed.</summary>
    internal double Noise { get; private set; }

    partial void OnTextChanged(string value)
    {
        Noise = 0;
        _setup.HasTyped = true;
        _setup.Refresh();
    }

    /// <summary>The number in the box, with the decimal mark of the country or a point.</summary>
    internal double? Value => LabFormat.TryRead(Text, out var value) ? value : null;

    /// <summary>Puts the voltage that the board measures now in the box.</summary>
    [RelayCommand]
    private async Task Measure()
    {
        if (await _setup.MeasureAsync() is not { } measured) { return; }
        Text = measured.Mean.ToString("0.####", CultureInfo.CurrentCulture);
        Noise = measured.Noise;
        _setup.Refresh();
    }
}

/// <summary>
/// The sensor setup of one analog channel: the user picks a sensor and fills in what they know, and the app writes the
/// scale expression and the unit.
/// </summary>
public sealed partial class SensorSetupViewModel : ObservableObject
{
    /// <summary>A measured point is the mean of the samples of this time, because one sample has the noise of the input.</summary>
    internal static readonly TimeSpan MeasureTime = TimeSpan.FromMilliseconds(500);
    /// <summary>How long a measurement waits for its first sample. The slowest rate is one in a second.</summary>
    internal static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Two points need this many steps of the converter between them, or the user gets a warning. At 5, one step is a
    /// fifth of the whole distance. On a Nyquist 1 that is 6 mV, so a sensor that gives 10 mV has no warning.
    /// </summary>
    internal const int FewestSteps = 5;

    private readonly TimeProvider _clock;
    /// <summary>The smallest change of the voltage that the board can see, or 0 when the channel does not know it.</summary>
    private readonly double _voltageStep;
    /// <summary>Only for the Nyquist 1 is the load known. The other boards have other converters, and get no correction.</summary>
    private readonly bool _hasInputLoad;

    public SensorSetupViewModel(IChannel channel, TimeProvider? clock = null, double? voltageStep = null)
    {
        Channel = channel;
        _voltageStep = voltageStep ?? (channel as AnalogChannel)?.VoltageStep ?? 0;
        _hasInputLoad = DeviceTypeDetector.DetectFromPartNumber(channel.DeviceName) == DeviceType.Nyquist1;
        _clock = clock ?? TimeProvider.System;
        _kind = Kinds[0];
        Start();
    }

    public IChannel Channel { get; }

    public IReadOnlyList<SensorKind> Kinds => SensorKind.All;

    [ObservableProperty]
    private SensorKind _kind;

    [ObservableProperty]
    private IReadOnlyList<SensorFieldViewModel> _fields = [];

    [ObservableProperty]
    private string _unit = string.Empty;

    /// <summary>The scale expression, or empty while a number is missing or wrong.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyCommand))]
    private string _expression = string.Empty;

    /// <summary>The user wrote in a box of this sensor. Before that, an empty box is not a mistake.</summary>
    internal bool HasTyped { get; set; }

    /// <summary>What the user must still do, or null.</summary>
    [ObservableProperty]
    private string? _problem;

    /// <summary>Why the result will be poor, or null. The user can use the setup all the same.</summary>
    [ObservableProperty]
    private string? _warning;

    /// <summary>What the channel measures now and what it means: "2.500 V is 37.500 °C".</summary>
    [ObservableProperty]
    private string? _now;

    /// <summary>The setup is done, or the user leaves it.</summary>
    public event EventHandler? Closed;

    partial void OnKindChanged(SensorKind value) => Start();
    partial void OnUnitChanged(string value) => Refresh();

    private void Start()
    {
        HasTyped = false;
        // The boxes first: a new unit reads them.
        Fields = [.. Kind.Fields.Where(field => _hasInputLoad || !field.IsInputLoad).Select(field => new SensorFieldViewModel(field, this))];
        Unit = Kind.Unit;
        Refresh();
    }

    /// <summary>Makes the expression from the boxes.</summary>
    internal void Refresh()
    {
        string? problem = null;
        // The first one only: with four empty boxes, four messages would say one thing.
        foreach (var field in Fields)
        {
            if (field.Value is not { } value)
            {
                problem = field.Text.Trim().Length == 0 ? $"Fill in: {field.Field.Label}." : $"{field.Field.Label}: this is not a number.";
                break;
            }
            if (field.Field.IsPositive && value <= 0)
            {
                problem = $"{field.Field.Label}: must be more than 0.";
                break;
            }
        }

        if (problem is null)
        {
            var numbers = Fields.ToDictionary(field => field.Field.Key, field => field.Value!.Value);
            problem = Kind.Check(numbers);
            Expression = problem is null ? Kind.Expression(numbers) : string.Empty;
        }
        else
        {
            Expression = string.Empty;
        }

        Problem = HasTyped ? problem : null;
        Warning = Expression.Length > 0 ? WarningOfClosePoints() : null;
        RefreshNow();
    }

    /// <summary>
    /// Two points that differ by no more than the noise of the input make a line of noise: MEASURE twice with nothing
    /// changed at the sensor gives numbers that look right and a result that jumps.
    /// </summary>
    private string? WarningOfClosePoints()
    {
        if (Kind.Distance is not { } distance) { return null; }
        var (volts, value) = distance(Fields.ToDictionary(field => field.Field.Key, field => field.Value!.Value));
        var noise = Math.Max(_voltageStep, Fields.Max(field => field.Noise));
        if (volts >= Math.Max(FewestSteps * _voltageStep, noise)) { return null; }

        var jump = $"{Rough(value / volts * noise)} {AbstractChannel.CleanUnit(Unit)}".TrimEnd();
        return $"The two voltages are only {Rough(volts * 1000)} mV apart, and the input itself moves by about "
            + $"{Rough(noise * 1000)} mV. The result can jump by {jump}. Change what the sensor measures before you measure the second point.";
    }

    /// <summary>Two digits that count, for a number that is only about right.</summary>
    private static string Rough(double value)
    {
        var place = Math.Pow(10, Math.Floor(Math.Log10(value)) - 1);
        return (Math.Round(value / place) * place).ToString("0.######", CultureInfo.CurrentCulture);
    }

    /// <summary>Shows the present value. The view calls it on a timer.</summary>
    public void RefreshNow()
    {
        ApplyCommand.NotifyCanExecuteChanged();
        if (Channel.UnscaledValue is not { } volts || !Channel.IsActive)
        {
            Now = "Start the channel to see its value here.";
            return;
        }

        var measured = ChannelValueFormatter.Format(volts, isAnalog: true, isScaled: false);
        if (Expression.Length == 0 || !AbstractChannel.TryReadScaleExpression(Expression, out var scale, out _))
        {
            Now = $"Now {measured}";
            return;
        }

        Now = ScaleExpressionReader.TryScale(scale!, volts, out var scaled, out _)
            ? $"Now {measured} is {ChannelValueFormatter.Format(scaled, isAnalog: true, isScaled: true, ScaleExpressionReader.DecimalsOf(scale!), AbstractChannel.CleanUnit(Unit))}"
            : $"Now {measured}, which this sensor cannot give.";
    }

    /// <summary>
    /// The mean of the samples that come in <see cref="MeasureTime"/> from now, and the width of the band that holds
    /// 95 % of them (four standard deviations). Null when none came in
    /// <see cref="LongestWait"/>, and <see cref="Problem"/> then says what to do.
    /// </summary>
    internal async Task<(double Mean, double Noise)?> MeasureAsync()
    {
        var gate = new Lock();
        var samples = new List<double>();
        // On the device thread, once for each sample: the value that this sample brought.
        void Take(object? sender, EventArgs e)
        {
            if (Channel.UnscaledValue is not { } volts) { return; }
            lock (gate) { samples.Add(volts); }
        }

        Channel.SampleReceived += Take;
        try
        {
            for (var waited = TimeSpan.Zero; waited < LongestWait; waited += MeasureTime)
            {
                await Task.Delay(MeasureTime, _clock);
                lock (gate)
                {
                    if (samples.Count == 0) { continue; }
                    var mean = samples.Average();
                    return (mean, 4 * Math.Sqrt(samples.Average(volts => (volts - mean) * (volts - mean))));
                }
            }
        }
        finally
        {
            Channel.SampleReceived -= Take;
        }

        Problem = "No reading came from this input. Turn the channel on, start the live view, and measure again.";
        return null;
    }

    /// <summary>Gives the channel the expression and the unit, and turns its scaling on.</summary>
    [RelayCommand(CanExecute = nameof(CanApply))]
    private void Apply()
    {
        // The expression first, as ConnectionManager.ApplyChannelSettings does, so scaling never runs with the old one.
        Channel.ScaleExpression = Expression;
        Channel.ScaledUnit = Unit;
        Channel.IsScalingActive = true;
        Closed?.Invoke(this, EventArgs.Empty);
    }

    private bool CanApply() => Expression.Length > 0 && !Channel.IsScalingLocked;

    [RelayCommand]
    private void Cancel() => Closed?.Invoke(this, EventArgs.Empty);
}

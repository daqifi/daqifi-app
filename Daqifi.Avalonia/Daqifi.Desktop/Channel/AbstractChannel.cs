using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Device;
using NCalc;
using System.ComponentModel.DataAnnotations.Schema;
using Brush = Avalonia.Media.IBrush;
using IImmutableBrush = Avalonia.Media.IImmutableBrush;
using CommunityToolkit.Mvvm.ComponentModel;
using ChannelDirection = Daqifi.Core.Channel.ChannelDirection;
using ChannelType = Daqifi.Core.Channel.ChannelType;

namespace Daqifi.Desktop.Channel;

public abstract partial class AbstractChannel : ObservableObject, IChannel
{
    #region Private Data
    private string _scaledExpression;
    private DataSample? _activeSample;
    private bool _suppressDigitalOutputCommand;
    protected IStreamingDevice _owner;
    #endregion

    #region Properties
    public int ID { get; set; }

    /// <summary>
    /// Gets or sets the channel name. Implemented by derived classes to delegate to core.
    /// </summary>
    public abstract string Name { get; set; }

    /// <inheritdoc />
    public virtual string NameText { get => Name; set => Name = value; }

    // Written on the UI thread when a session starts, read on the device reader thread by every
    // sample, hence the volatile accesses.
    private string? _recordedName;

    /// <inheritdoc />
    public string RecordedName => Volatile.Read(ref _recordedName) ?? Name;

    /// <inheritdoc />
    public void SetRecordedName(string recordedName) => Volatile.Write(ref _recordedName, recordedName);

    /// <summary>
    /// Gets or sets the channel direction. Implemented by derived classes to delegate to core.
    /// </summary>
    public abstract ChannelDirection Direction { get; set; }

    [ObservableProperty]
    private Brush _channelColorBrush;

    // Written on the UI thread by each colour change, read on the device reader thread by every
    // sample, hence the volatile accesses. Null unless the brush is immutable.
    private string? _channelColorText;

    /// <inheritdoc />
    public string? ChannelColorText =>
        Volatile.Read(ref _channelColorText) ?? DataSample.FormatColor(ChannelColorBrush);

    [ObservableProperty]
    private bool _isOutput;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLevelLow), nameof(IsLevelHigh))]
    private bool _isDigitalOn;

    /// <inheritdoc cref="IChannel.IsLevelUnknown"/>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLevelLow), nameof(IsLevelHigh))]
    private bool _isLevelUnknown;

    /// <inheritdoc />
    public bool IsLevelLow
    {
        get => !IsLevelUnknown && !IsDigitalOn;
        set { if (value) { SetLevel(false); } }
    }

    /// <inheritdoc />
    public bool IsLevelHigh
    {
        get => !IsLevelUnknown && IsDigitalOn;
        set { if (value) { SetLevel(true); } }
    }

    private void SetLevel(bool isHigh)
    {
        if (IsDigitalOn != isHigh) { IsDigitalOn = isHigh; }
        // The app does not know what the board has, so the level goes out also when it is the one from before.
        else if (IsLevelUnknown) { _owner?.SetChannelOutputValue(this, isHigh ? 1 : 0); }
        else { return; }

        // The board can have refused it. The button that was clicked must not stay selected then.
        OnPropertyChanged(nameof(IsLevelLow));
        OnPropertyChanged(nameof(IsLevelHigh));
    }

    /// <summary>
    /// Whether this channel's hardware supports PWM output. Only digital channels can be
    /// PWM-capable; <see cref="DigitalChannel"/> overrides with Core's board-mask answer.
    /// </summary>
    public virtual bool IsPwmCapable => false;

    /// <summary>
    /// Whether PWM output is enabled. No-op on channel types without PWM support;
    /// <see cref="DigitalChannel"/> overrides to command the device through Core.
    /// </summary>
    public virtual bool IsPwmEnabled
    {
        get => false;
        set { }
    }

    /// <summary>
    /// The PWM duty cycle in whole percent. No-op on channel types without PWM support;
    /// <see cref="DigitalChannel"/> overrides with Core-backed bookkeeping.
    /// </summary>
    public virtual int PwmDutyCyclePercent
    {
        get => 0;
        set { }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsScaleExpressionError))]
    private bool _isScalingActive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsScaleExpressionError))]
    private bool _hasValidExpression;

    /// <summary>
    /// Why the current <see cref="ScaleExpression"/> was refused, in the words the red label
    /// under the scaling box shows. Defaults to the generic wording the label used to carry
    /// verbatim, so an ordinary syntax error still reads exactly as it did before (#311).
    /// </summary>
    [ObservableProperty]
    private string _scaleExpressionError = InvalidExpressionMessage;

    /// <summary>
    /// Gets the channel index. Implemented by derived classes to delegate to core.
    /// </summary>
    public abstract int Index { get; }

    /// <inheritdoc />
    // Downstream-only (issue #779). Implemented by derived classes to delegate to core.
    public abstract string PhysicalName { get; }

    /// <inheritdoc />
    // Downstream-only: no upstream counterpart.
    public Models.ChannelUserSettings DefaultSettings
    {
        get
        {
            var stated = _owner?.DescriptionOf(Type, Index);
            var name = stated?.Name ?? PhysicalName;
            return IsAnalog && stated?.Sensor is { } sensor
                ? new(name, Sensors.SensorKind.Linear(sensor.Slope, sensor.Intercept), true, null, CleanUnit(sensor.Unit))
                : new(name, null, false, null);
        }
    }

    public string DeviceName { get; set; }

    /// <summary>The device of the channel, or null without one. Downstream-only (issue #662).</summary>
    [NotMapped]
    internal IStreamingDevice? Owner => _owner;

    /// <summary>The short label of the channel's device (<see cref="IStreamingDevice.ShortLabel"/>), or null without one.</summary>
    // Downstream-only (issue #816).
    [NotMapped]
    public string? DeviceLabel => _owner?.ShortLabel;

    public string DeviceSerialNo { get; set; }

    public abstract ChannelType Type { get; }

    [NotMapped]
    public bool IsBidirectional { get; set; }

    [NotMapped]
    public abstract bool IsActive { get; }

    /// <summary>
    /// Announces a change of <see cref="IsActive"/> after the owning device ran Core's channel
    /// command, which is what changes it.
    /// </summary>
    internal void RaiseIsActiveChanged() => OnPropertyChanged(nameof(IsActive));

    [NotMapped]
    public abstract bool IsDigital { get; }

    [NotMapped]
    public abstract bool IsAnalog { get; }

    [NotMapped]
    // IsAnalog is tested first because the two `if`s this replaces ran in the other order and the
    // second overwrote the first, so analog wins for anything claiming to be both.
    public string TypeString =>
        (IsAnalog ? "Analog " : IsDigital ? "Digital " : string.Empty)
        + Direction switch
        {
            ChannelDirection.Input => "Input",
            ChannelDirection.Output => "Output",
            _ => "Unknown"
        };

    /// <summary>
    /// Longest expression the scaling box will hand to the parser.
    ///
    /// <para>
    /// This started at 256, chosen against a Steinhart-Hart thermistor conversion (124
    /// characters) as "about the most involved thing anyone writes here". That was wrong, and
    /// #316 is the report: thermocouple linearisation is the other main class of calibration a
    /// DAQ user writes, and it is longer. Measured here, as an expression in <c>x</c>:
    /// </para>
    ///
    /// <list type="bullet">
    /// <item>Steinhart-Hart thermistor — <b>124</b> characters, nesting 4.</item>
    /// <item>Type-K direct, ITS-90 0-1372 °C, degree 9 plus the Gaussian term, at 7 significant
    /// figures — <b>267</b> characters, nesting 2. <em>This one was refused by 11 characters.</em></item>
    /// <item>The same at the full 12-significant-figure NIST precision — <b>389</b>.</item>
    /// <item>Type-K <em>inverse</em>, full range: the NIST inverse function is piecewise over
    /// three sub-ranges, so linearising a thermocouple in one box is an <c>if()</c> chain over
    /// three polynomials — <b>639</b> characters as a person types it, nesting 3, and about
    /// <b>993</b> with all three polynomials at full NIST precision.</item>
    /// </list>
    ///
    /// <para>
    /// 1,024 clears every one of those. The price is known and linear, which is why raising it
    /// is safe: with <see cref="MaxScaleExpressionDepth"/> holding the contiguous run of <c>(</c>
    /// at 8, the exponent is already bounded and what is left grows in proportion to the text.
    /// Measured on macOS/arm64 against NCalcSync 7.1.0, the worst input found that satisfies both
    /// caps (8 <c>(</c> then <c>!</c> filler) costs 1.4 s at 256, 1.7 s at 512, 2.4 s at 768 and
    /// <b>3.2 s at 1,024</b> — roughly 3 ms per character. So this constant buys expression room
    /// at a fixed rate rather than opening anything up; the ceiling moves, it does not disappear,
    /// and #311's 48 s and its process abort are both still out of reach.
    /// </para>
    ///
    /// <para>
    /// It is also still far below the other stack-growth shapes: ~1,700 characters of nested
    /// parentheses (which the depth cap refuses long before this one) and the ~25,600 leading
    /// <c>-</c> at which NCalc's recursive-descent parser overflows an 8 MB stack. Checked on a
    /// deliberately small 1 MiB stack rather than assumed — 1,023 leading <c>-</c>, <c>!</c> or
    /// <c>~</c>, 511 <c>+1</c> terms, 340 <c>*</c> factors and 204 nested ternaries all parse in
    /// under 40 ms, and none of them comes near overflowing.
    /// </para>
    /// </summary>
    public const int MaxScaleExpressionLength = 1024;

    /// <summary>
    /// Deepest parenthesis nesting the scaling box will hand to the parser. The Steinhart-Hart
    /// expression above reaches 4, so 8 leaves real headroom. The cap exists because NCalc's
    /// grammar backtracks exponentially over a <em>contiguous</em> run of unclosed <c>(</c>:
    /// measured Release on macOS, a bare run of open parentheses costs 0.06 s at 6, 0.27 s at 8,
    /// 0.87 s at 9, 3.5 s at 10 and over 12 s at 11 — see
    /// <see cref="MaxScaleExpressionLength"/> for the other half of the bound.
    ///
    /// <para>
    /// This cap is worth more than the counting it is applied to, which is why there is no
    /// wall-clock backstop beside it. <see cref="DeepestParenthesisNesting(string)"/> returns the
    /// larger of two readings, and one of them counts raw characters: it increments on every
    /// <c>(</c> and decrements at most once per <c>)</c>, with a floor at zero. Over a run of
    /// <c>k</c> consecutive <c>(</c> that reading reaches at least <c>k</c>, whatever the counter
    /// stood at beforehand. So an accepted expression contains <b>at most 8 consecutive <c>(</c>
    /// characters</b> — a lexical fact about the text that holds however NCalc's grammar chooses
    /// to interpret it, and therefore however a future disagreement between the two readings
    /// turns out. Separated runs do not backtrack into one another: 14 blocks of 8 open
    /// parentheses (112 parser-level opens in 252 characters) parse in 0.000 s, and the slowest
    /// input found that satisfies both caps costs 3.2 s at the 1,024-character cap.
    /// </para>
    ///
    /// <para>
    /// This is the cap that is <em>not</em> raised, and #316 asks about it: a polynomial written
    /// in Horner form nests once per degree, so degree 8 sits exactly here and degree 9 is
    /// refused. Raising it is the one change that would move the exponent — 9 costs 0.9 s where 8
    /// costs 0.22 s, 10 costs 3.5 s and 11 over 12 s — so the answer for a high-degree polynomial
    /// is the expanded <c>Pow(x, n)</c> form, which nests once and now has the length budget to
    /// fit: the full-range type-K inverse above is nesting 3 at 639 characters.
    /// </para>
    /// </summary>
    public const int MaxScaleExpressionDepth = 8;

    /// <summary>The message the INVALID EXPRESSION label carries for an ordinary parse failure.</summary>
    public const string InvalidExpressionMessage = "INVALID EXPRESSION";

    [NotMapped]
    public string ScaleExpression
    {
        get => _scaledExpression;
        set
        {
            _scaledExpression = value;

            // A new expression starts a new count: the samples the old one dropped say nothing
            // about this one.
            ResetRejectedScaleResults();
            ValidateScaleExpression();
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowsScaleExpressionError));
        }
    }

    /// <summary>
    /// Whether the red label under the scaling box shows: scaling is on and the text the user
    /// typed is refused. An empty box is not an error the user made, so it shows nothing; with no
    /// expression the channel keeps its raw values (#1034).
    /// </summary>
    public bool ShowsScaleExpressionError =>
        IsScalingActive && !HasValidExpression && !string.IsNullOrWhiteSpace(_scaledExpression);

    /// <inheritdoc />
    [NotMapped]
    public bool AppliesScaling => IsScalingActive && HasValidExpression;

    /// <summary>The scaling that an open recording keeps: no expression for raw values.</summary>
    private sealed record HeldScaling(Expression? Expression, byte Decimals, string? Unit);

    /// <inheritdoc />
    [NotMapped]
    public string ScaledUnit
    {
        get => Volatile.Read(ref _scaledUnit) ?? string.Empty;
        set
        {
            var unit = CleanUnit(value);
            if (unit != Volatile.Read(ref _scaledUnit)) { Volatile.Write(ref _scaledUnit, unit); }
            // Always, so that a box shows the text without what the unit cannot hold.
            OnPropertyChanged();
        }
    }

    // Null, never empty, with no unit. Written on the UI thread, read on the device reader thread.
    private string? _scaledUnit;

    /// <summary>The most characters of a unit: enough for "m³/h" or "µmol/m²/s", and short enough for a plot.</summary>
    internal const int MaxUnitLength = 12;

    /// <summary>
    /// <paramref name="text"/> as a unit, or null when nothing is left. A unit has no brackets, because a CSV header
    /// has it in brackets, and it is not the text that marks a digital column there.
    /// </summary>
    internal static string? CleanUnit(string? text)
    {
        var unit = new string([.. (text ?? string.Empty).Where(c => !char.IsControl(c) && !char.IsSurrogate(c) && c is not ('(' or ')' or '[' or ']'))]).Trim();
        if (unit.Length > MaxUnitLength) { unit = unit[..MaxUnitLength].TrimEnd(); }
        return unit.Length == 0 || unit == Logger.RecordedChannel.DIGITAL_UNIT ? null : unit;
    }

    /// <inheritdoc />
    [NotMapped]
    public double? UnscaledValue => Volatile.Read(ref _unscaledValue) is var value && double.IsNaN(value) ? null : value;

    private double _unscaledValue = double.NaN;

    // For the samples that Expression scales. Written on the UI thread before Expression is.
    private byte _scaledDecimals;

    // Written on the UI thread when a recording opens or closes, read on the device reader thread.
    private HeldScaling? _heldScaling;

    /// <inheritdoc />
    public void HoldScaling()
    {
        Hold(new HeldScaling(AppliesScaling ? Expression : null, _scaledDecimals, _scaledUnit));
        if (ShowsScaleExpressionError)
        {
            ScaleResultsRejected?.Invoke(this);
        }
    }

    /// <inheritdoc />
    public void HoldScalingOf(IChannel? recorded) =>
        Hold((recorded as AbstractChannel)?._heldScaling ?? new HeldScaling(null, 0, null));

    /// <inheritdoc />
    public void ReleaseScaling() => Hold(null);

    private void Hold(HeldScaling? scaling)
    {
        Volatile.Write(ref _heldScaling, scaling);
        OnPropertyChanged(nameof(IsScalingLocked));
    }

    /// <inheritdoc />
    [NotMapped]
    public bool IsScalingLocked => Volatile.Read(ref _heldScaling) is not null;

    /// <summary>
    /// Checks <see cref="ScaleExpression"/> and publishes it as <see cref="Expression"/> only when
    /// it is safe to evaluate; otherwise says why in <see cref="ScaleExpressionError"/>.
    /// </summary>
    private void ValidateScaleExpression()
    {
        // Built and checked in a local, and published only once it has passed. The device
        // reader thread scales every sample with whatever Expression holds, so publishing first
        // let it evaluate text nobody had checked: typing "x*2" passes through "x*", and a
        // sample landing in that window threw, was dropped and counted as rejected after the
        // count above was reset. Validating the published instance also had both threads
        // writing its Parameters at once. Now the UI thread is done with the instance before
        // the reader can see it.
        if (!TryReadScaleExpression(_scaledExpression, out var expression, out var error))
        {
            Reject(error);
            return;
        }

        _scaledDecimals = ScaleExpressionReader.DecimalsOf(expression!);
        Expression = expression;
        HasValidExpression = true;
        ScaleExpressionError = InvalidExpressionMessage;
    }

    /// <summary>
    /// Makes a new expression from <paramref name="text"/>, or says why the app refuses it. The one
    /// check of scale text, for the SCALING box and for the expression that an SD card log was
    /// recorded with (#1345).
    /// </summary>
    internal static bool TryReadScaleExpression(string text, out Expression? expression, out string error) =>
        TryReadExpression(text, ScaleExpressionReader.ScaleInput, "USE x", out expression, out error);

    /// <summary>
    /// The same check for a text whose inputs are <paramref name="inputs"/> and not <c>x</c>: a math
    /// channel. <paramref name="nameHint"/> says which names the user can write.
    /// </summary>
    internal static bool TryReadExpression(
        string text, IReadOnlyList<string> inputs, string nameHint, out Expression? expression, out string error)
    {
        expression = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = InvalidExpressionMessage;
            return false;
        }

        // Bound the text BEFORE it reaches NCalc. This is the one place user-entered
        // expression text enters the parser, and the parser cannot be made safe from the
        // outside: an exponential parse never throws, so the catch below never sees it, and
        // a StackOverflowException cannot be caught at all — the runtime fails fast and the
        // process dies with the logging session in it. Both bounds are pure functions of the
        // text, so the same expression is accepted or refused identically on an idle laptop
        // and a thrashing one (#311).
        if (text.Length > MaxScaleExpressionLength)
        {
            error = $"EXPRESSION TOO LONG (LIMIT {MaxScaleExpressionLength} CHARACTERS)";
            return false;
        }

        if (DeepestParenthesisNesting(text) > MaxScaleExpressionDepth)
        {
            error = $"TOO MANY NESTED PARENTHESES (LIMIT {MaxScaleExpressionDepth})";
            return false;
        }

        // No wall-clock deadline around this parse, deliberately. An earlier revision of this
        // PR wrapped it in a 250 ms CancellationTokenSource as a backstop against the depth
        // counting disagreeing with NCalc's grammar a third time. That made the guard
        // load-dependent, and it misfired on exactly the input it was never meant to touch:
        // measured here, a cold `x / 0` — five characters — was refused in 19 of 30 starved
        // runs and told the user it was TOO COMPLEX, because the budget is charged from before
        // the parse and so pays for scheduling delay, GC and JIT out of the user's allowance.
        // A guard that refuses valid input is a worse defect than the freeze it was insuring
        // against, and the insurance was never load-bearing: see MaxScaleExpressionDepth for
        // why the caps bound a contiguous run of '(' lexically, whatever the grammar does.
        return ScaleExpressionReader.TryRead(text, inputs, nameHint, out expression, out error);
    }

    /// <summary>
    /// Marks the current expression unusable and says why. <see cref="ScaleExpressionError"/> is
    /// what the red label under the scaling box shows, so a refusal the user cannot explain —
    /// a pasted fragment silently doing nothing — is not one of the outcomes here.
    /// </summary>
    private void Reject(string reason)
    {
        HasValidExpression = false;
        Expression = null;
        ScaleExpressionError = reason;
    }

    /// <summary>
    /// The most <c>(</c> open at once, counted the pessimistic way: the larger of two readings of
    /// the same text, one that treats quotes as string delimiters and one that does not.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Both readings are needed because each is wrong in a different direction, and Qodo found
    /// both. Reading the text raw lets a <c>)</c> <em>inside</em> a string literal cancel a real
    /// <c>(</c> that it does not close, so <c>((((((((')))))))))' + ((((</c> reports 8 while the
    /// parser is handed 12. Reading it quote-aware lets a quote that is <em>not</em> a delimiter
    /// — NCalc's <c>[bracket-delimited]</c> parameter names may contain one — leave the scan
    /// stuck inside an imaginary string for the rest of the input, so <c>['x] + ((((((((((((</c>
    /// reports 0 while the parser is handed 12 and takes 78 seconds over it.
    /// </para>
    /// <para>
    /// Taking the maximum refuses both, and errs toward refusing rather than accepting whenever
    /// the two disagree — the only safe direction for a guard that is deliberately not a full
    /// implementation of somebody else's grammar.
    /// </para>
    /// <para>
    /// A third disagreement is always possible, and the maximum is what contains one: because the
    /// raw reading is one of the two, the answer is never below the longest run of consecutive
    /// <c>(</c> in the text (see <see cref="MaxScaleExpressionDepth"/>), and a contiguous run is
    /// what the exponential backtracking needs. That bound is lexical, so it survives a grammar
    /// disagreement rather than depending on there not being one — which is why no timer is
    /// needed here, and why adding one made things worse.
    /// </para>
    /// </remarks>
    private static int DeepestParenthesisNesting(string expression) =>
        Math.Max(
            DeepestParenthesisNesting(expression, skipStringLiterals: false),
            DeepestParenthesisNesting(expression, skipStringLiterals: true));

    /// <summary>
    /// One reading of the text. Unmatched <c>)</c> are ignored rather than driving the count
    /// negative, so <c>))((((</c> counts as 4: what costs the parser is how many parentheses are
    /// open when it starts backtracking, and a leading <c>)</c> cannot cancel one out.
    /// </summary>
    /// <param name="expression">The text the user typed.</param>
    /// <param name="skipStringLiterals">
    /// When true, <c>'…'</c> and <c>"…"</c> runs are skipped whole — NCalc 7.1.0 accepts both
    /// quoting forms and escapes with <c>\</c> inside each, checked against the package rather
    /// than assumed.
    /// </param>
    private static int DeepestParenthesisNesting(string expression, bool skipStringLiterals)
    {
        var open = 0;
        var deepest = 0;
        var quote = '\0';
        var escaped = false;

        foreach (var character in expression)
        {
            if (quote != '\0')
            {
                if (escaped) { escaped = false; }
                else if (character == '\\') { escaped = true; }
                else if (character == quote) { quote = '\0'; }
                continue;
            }

            if (skipStringLiterals && character is '\'' or '"')
            {
                quote = character;
            }
            else if (character == '(')
            {
                open++;
                if (open > deepest) { deepest = open; }
            }
            else if (character == ')' && open > 0)
            {
                open--;
            }
        }

        return deepest;
    }

    private Expression? _expression;

    /// <summary>
    /// The expression samples are scaled with: set only by <see cref="ScaleExpression"/>, and only
    /// to an instance that has already passed validation, so non-null means valid. That is what lets
    /// the reader thread decide with this one read instead of pairing it with
    /// <see cref="HasValidExpression"/>, which is set separately for the drawer. After publication
    /// only the reader thread evaluates the instance, so its Parameters have one writer.
    /// </summary>
    // WPF divergence: upstream has a public setter and publishes the expression before validating it.
    public Expression? Expression
    {
        get => Volatile.Read(ref _expression);
        private set => Volatile.Write(ref _expression, value);
    }

    [ObservableProperty]
    private bool _isVisible = true;

    public DataSample? ActiveSample
    {
        get => _activeSample;
        set
        {
            // Read once: the user can replace or clear the expression on the UI thread while a
            // sample is being scaled here, and a null read halfway through would be counted as a
            // sample the expression could not scale. A non-null expression has already been
            // validated, so HasValidExpression is not consulted here. A recording keeps the
            // scaling that it started with.
            var held = Volatile.Read(ref _heldScaling);
            var expression = held is not null ? held.Expression
                : IsScalingActive ? Expression
                : null;

            // Ahead of the scale check: a dropped sample is still data from the device, and the
            // phone's watchdog counts these to decide whether the connection is alive (#540).
            if (value != null)
            {
                Volatile.Write(ref _unscaledValue, value.Value);
                SampleReceived?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                // The stream stopped: the last voltage is no longer the one on the input.
                Volatile.Write(ref _unscaledValue, double.NaN);
            }

            if (expression != null && value != null && !TryScale(
                    expression, value, held?.Decimals ?? _scaledDecimals, held is not null ? held.Unit : Volatile.Read(ref _scaledUnit)))
            {
                // Dropped, not published: the previous sample stays the active one, and no logger
                // sees this one. A gap in the data is true; the raw value in scaled units is not,
                // and NaN or Infinity would poison the plot, the statistics and the export (#540).
                return;
            }

            _activeSample = value;
            if (_activeSample != null)
            {
                NotifyChannelUpdated(this, _activeSample);
            }

            // No PropertyChanged here (#620). This setter runs on the device reader thread once per
            // sample, and Avalonia marshals every PropertyChanged that a background thread raises
            // to the UI thread BEFORE its bindings filter by name. The Live Graph legend binds this
            // channel object, so each sample put one empty job on the UI thread: about 16,900 a
            // second at 16 channels x 1 kHz, even with the graph off screen. No binding or handler
            // reads ActiveSample by name. The readers that show it poll at display cadence instead:
            // the Channels pane tiles on their 100 ms ValueRefresh timer, the Live Graph legend on a
            // 250 ms timer while a session streams (DaqifiViewModel.RefreshLegendValues), and the phone in
            // MobileShellViewModel.PollActiveSamples. Loggers take each sample through
            // NotifyChannelUpdated, and the phone watchdog through SampleReceived.
            // WPF divergence: upstream raises PropertyChanged for ActiveSample on every sample.
        }
    }

    /// <summary>
    /// Rewrites <paramref name="sample"/> with <paramref name="expression"/>'s result. Returns false, and
    /// leaves the sample alone, when the expression has no finite result for this input.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A valid expression can have no answer for one input: <c>Sqrt</c> of a negative noise
    /// sample, <c>Ln</c> of zero, <c>1 / x</c> at zero. NCalc gives NaN or Infinity for those
    /// without throwing, and an expression can also throw for some inputs only (a branch that
    /// returns text, say). Both are a property of the SAMPLE, not of the expression.
    /// </para>
    /// <para>
    /// So neither one touches <see cref="HasValidExpression"/> any more. It used to: the first
    /// such sample set it false, and since only the <see cref="ScaleExpression"/> setter ever sets
    /// it back, scaling stayed off for the rest of the session. One file then held scaled values
    /// followed by raw ones in one column, with no mark at the change, and the drawer said
    /// INVALID EXPRESSION about an expression that was valid (#540).
    /// </para>
    /// </remarks>
    private bool TryScale(Expression expression, DataSample sample, byte decimals, string? unit)
    {
        if (!ScaleExpressionReader.TryScale(expression, sample.Value, out var scaledValue, out var reason))
        {
            RecordRejectedScaleResult(reason);
            return false;
        }

        sample.Value = scaledValue;
        sample.IsScaled = true;
        sample.ScaledDecimals = decimals;
        sample.ScaledUnit = unit;
        return true;
    }

    /// <summary>
    /// Raised, from the thread the sample arrived on, for the FIRST sample of a session that the
    /// channel's scale expression could not scale. Once per channel per session, however many
    /// samples follow, so a subscriber can show one notification rather than one per sample. Also
    /// raised when a recording opens while the expression is refused, so it has the raw values.
    /// <see cref="RejectedScaleResultsNotification"/> says which.
    /// </summary>
    /// <remarks>
    /// Static because it is a statement about the app as a whole that both shells' notification
    /// lists need, and neither shell tracks channels: the desktop list lives on
    /// <c>DaqifiViewModel</c> and the phone's on <c>MobileMainView</c>. Each subscribes once for its
    /// lifetime and must marshal to the UI thread, because a notification list is an
    /// <c>ObservableCollection</c> and Avalonia does not marshal <c>CollectionChanged</c>.
    /// </remarks>
    public static event Action<AbstractChannel>? ScaleResultsRejected;

    private long _rejectedScaleResultCount;

    /// <summary>
    /// How many samples this session the scale expression gave no valid result for. None of them
    /// were recorded. Cleared when streaming starts and when the expression changes.
    /// </summary>
    [NotMapped]
    public long RejectedScaleResultCount => Interlocked.Read(ref _rejectedScaleResultCount);

    /// <summary>Whether any sample this session was dropped because it could not be scaled.</summary>
    [NotMapped]
    public bool HasRejectedScaleResults => RejectedScaleResultCount > 0;

    /// <summary>
    /// What the amber label under the scaling box says while <see cref="HasRejectedScaleResults"/>
    /// is true: how many samples were dropped. Empty otherwise.
    /// </summary>
    [NotMapped]
    public string RejectedScaleResultsMessage => DescribeRejectedScaleResults(RejectedScaleResultCount);

    /// <summary>The drawer's wording for <paramref name="count"/> dropped samples.</summary>
    internal static string DescribeRejectedScaleResults(long count) => count switch
    {
        <= 0 => string.Empty,
        1 => "NO VALID RESULT FOR 1 SAMPLE. THE APP DID NOT RECORD IT.",
        _ => $"NO VALID RESULT FOR {count.ToString(System.Globalization.CultureInfo.InvariantCulture)} SAMPLES. " +
             "THE APP DID NOT RECORD THEM."
    };

    /// <summary>
    /// The notification text for a channel whose expression dropped samples, or whose expression is
    /// refused, so that a recording has its raw values.
    /// </summary>
    public string RejectedScaleResultsNotification => ShowsScaleExpressionError && Volatile.Read(ref _heldScaling)?.Expression is null
        ? $"Channel {Name}: the app cannot use the scale expression ({ScaleExpressionError}). " +
          "The recording has the raw values of this channel."
        : $"Channel {Name}: the scale expression gave no valid result for some samples. " +
        "The app did not record those samples.";

    /// <summary>
    /// Starts a new count of dropped samples. Called when streaming starts, so that each session
    /// gets its own count and its own notification, and when the expression changes.
    /// </summary>
    public void ResetRejectedScaleResults()
    {
        if (Interlocked.Exchange(ref _rejectedScaleResultCount, 0) == 0)
        {
            return;
        }

        OnPropertyChanged(nameof(RejectedScaleResultCount));
        OnPropertyChanged(nameof(HasRejectedScaleResults));
        OnPropertyChanged(nameof(RejectedScaleResultsMessage));
    }

    private void RecordRejectedScaleResult(string reason)
    {
        var occurrence = Interlocked.Increment(ref _rejectedScaleResultCount);

        // The same two-band throttle as the device's own non-finite-reading report: the first ten
        // in full, then powers of ten. A channel whose every sample fails at 1 kHz must not write
        // a thousand log lines a second.
        if (AbstractStreamingDevice.IsReportedDiscardOccurrence(occurrence))
        {
            AppLogger.Instance.Warning(
                $"Dropped a sample on channel {PrivateDetails.InMessage(Name)}: {reason}. Scaling stays on. " +
                $"{occurrence.ToString(System.Globalization.CultureInfo.InvariantCulture)} dropped on this channel " +
                "so far this session.");
        }

        // One notification per bad sample, so the drawer's label always shows the true count. Raised
        // on the reader thread, each one is a UI job, but only while the expression rejects
        // samples; a good sample raises no notification at all (#620).
        // RejectedScaleResultCount is not bound anywhere, so it is not raised here.
        OnPropertyChanged(nameof(RejectedScaleResultsMessage));

        if (occurrence == 1)
        {
            OnPropertyChanged(nameof(HasRejectedScaleResults));
            ScaleResultsRejected?.Invoke(this);
        }
    }
    #endregion

    partial void OnIsOutputChanged(bool value)
    {
        Direction = value ? ChannelDirection.Output : ChannelDirection.Input;
        OnPropertyChanged(nameof(TypeString));
    }

    partial void OnChannelColorBrushChanged(Brush value)
    {
        // Upstream froze the incoming WPF brush here; Avalonia has no Freezable —
        // ChannelColorManager hands out ImmutableSolidColorBrush instances instead.
        // Render the colour once per change rather than once per sample (16 channels at 1 kHz is
        // 16,000 strings a second otherwise). Every sample then carries this one instance, so the
        // live plot's "has the colour changed?" test is a reference check. Only an immutable brush
        // is cached: a mutable one can change colour without being reassigned, so it is rendered
        // on each read. Both colour sources (ChannelColorManager and the picker's palette) hand
        // out immutable brushes.
        Volatile.Write(ref _channelColorText, value is IImmutableBrush ? DataSample.FormatColor(value) : null);
    }

    partial void OnIsDigitalOnChanged(bool value)
    {
        if (_suppressDigitalOutputCommand)
        {
            return;
        }

        _owner?.SetChannelOutputValue(this, value ? 1 : 0);
    }

    /// <summary>
    /// Sets <see cref="IsDigitalOn"/> from already-known device/Core state — hydration,
    /// not a user action — so the change notifies the UI without re-issuing the output
    /// command that a user-driven change sends.
    /// </summary>
    protected void HydrateIsDigitalOn(bool value)
    {
        _suppressDigitalOutputCommand = true;
        try
        {
            IsDigitalOn = value;
            IsLevelUnknown = false;
        }
        finally
        {
            _suppressDigitalOutputCommand = false;
        }
    }

    #region Events/Handlers
    public event OnChannelUpdatedHandler OnChannelUpdated;

    /// <inheritdoc />
    public event EventHandler? SampleReceived;

    public void NotifyChannelUpdated(object sender, DataSample e)
    {
        OnChannelUpdated?.Invoke(sender, e);
    }
    #endregion

    #region Object overrides
    /// <summary>
    /// Whether two channels stand for the same input: the same device, the same type and the same
    /// index. Type and index are what the device and Core key their channels by.
    /// </summary>
    /// <remarks>
    /// The name is not part of it. Upstream compares the name alone, and the user can edit the name
    /// at any time and give two channels the same one. With two channels named <c>AI0</c>, a click on
    /// the second tile found the first channel, so the board streamed the input nobody chose and the
    /// session recorded nothing (#670).
    /// </remarks>
    // WPF divergence: upstream compares Name only.
    public static bool IsSameInput(IChannel left, IChannel right) =>
        ReferenceEquals(left, right)
        || (left.Type == right.Type && left.Index == right.Index && IsSameDevice(left, right));

    /// <summary>
    /// Whether two channels belong to one device, by the rule <c>ConnectionManager</c> uses to tell
    /// two boards apart: Core's <see cref="Daqifi.Core.Device.DeviceIdentity"/>, which compares the
    /// serial number and, when either side has none, the MAC address. A board can report neither (Core
    /// accepts a status with no serial, and a USB board has no MAC), and then nothing durable tells
    /// it from another such board; only the same device wrapper is the same device. Comparing two
    /// blank serials as equal made input 0 of a second such board the same channel as the first's,
    /// so its readings were never recorded (PR #678 review).
    /// </summary>
    internal static bool IsSameDevice(IChannel left, IChannel right)
    {
        var leftOwner = (left as AbstractChannel)?._owner;
        var rightOwner = (right as AbstractChannel)?._owner;
        if (leftOwner is not null && ReferenceEquals(leftOwner, rightOwner)) { return true; }

        return Daqifi.Core.Device.DeviceIdentity.Create(left.DeviceSerialNo, leftOwner?.MacAddress)
            .Matches(Daqifi.Core.Device.DeviceIdentity.Create(right.DeviceSerialNo, rightOwner?.MacAddress));
    }

    /// <summary>Same input of the same device; see <see cref="IsSameInput"/>.</summary>
    public override bool Equals(object? obj) => obj is AbstractChannel channel && IsSameInput(this, channel);

    /// <summary>
    /// Type and index only. The device takes part in <see cref="Equals(object?)"/> but not here,
    /// because its serial number and MAC address arrive after the channel exists and a hash code must
    /// not change while the channel is in a hashed collection. Equal channels still hash equally. The name hash
    /// that this replaces moved a channel to another bucket on every rename.
    /// </summary>
    public override int GetHashCode() => HashCode.Combine(Type, Index);
    #endregion
}

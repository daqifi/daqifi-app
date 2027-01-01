using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml;
using Daqifi.Desktop.Channel;
using Daqifi.SignalLab;
using Daqifi.SignalLab.Analysis;

namespace Daqifi.Setups;

/// <summary>
/// The settings for one application, such as a freezer monitor: which inputs, what is connected to them, the rate and
/// the alarms. It is a file that people share, so it names no board, and everything in it is checked before use. It
/// cannot hold an output: a setup never switches one. See docs/application-setups.md.
/// </summary>
public sealed partial record ApplicationSetup
{
    public const string FormatName = "daqifi-setup";

    /// <summary>The newest version that this app reads. A new field that an older app can leave out needs no new version.</summary>
    public const int NewestVersion = 1;

    /// <summary>More than any setup needs. A file of another kind must not fill the memory.</summary>
    public const int LongestFile = 64 * 1024;

    private const int LongestName = 60;
    private const int LongestLabel = 40;
    private const int LongestUnit = 12;
    private const int LongestText = 1000;
    private const int MostRows = 64;
    private const int HighestRate = 1_000_000;

    // Not init: the generated reader gives an init property that the file leaves out null, and not the value below.
    public string Format { get; set; } = string.Empty;
    public int Version { get; set; }
    public string Name { get; set; } = string.Empty;

    /// <summary>One or two sentences for the list.</summary>
    public string Summary { get; set; } = string.Empty;

    /// <summary>Nobody has built it and tried it, so the user must check each value.</summary>
    public bool IsStartingPoint { get; set; }

    /// <summary>Samples in a second.</summary>
    public int Rate { get; set; }

    public IReadOnlyList<SetupInput> Inputs { get; set; } = [];
    public IReadOnlyList<SetupMath> Math { get; set; } = [];
    public IReadOnlyList<SetupAlarm> Alarms { get; set; } = [];
    public IReadOnlyList<SetupWire> Wiring { get; set; } = [];
    public IReadOnlyList<string> Notes { get; set; } = [];

    /// <summary>Reads and checks a file. <paramref name="problem"/> is a sentence for the user.</summary>
    public static ApplicationSetup? Read(string text, out string problem)
    {
        if (text.Length > LongestFile)
        {
            problem = "This file is too large for a setup.";
            return null;
        }

        ApplicationSetup? setup;
        try
        {
            setup = JsonSerializer.Deserialize(text, SetupJson.Default.ApplicationSetup);
        }
        catch (JsonException)
        {
            problem = "This file is not a setup, or it is damaged.";
            return null;
        }

        problem = setup?.Problem() ?? (setup is null ? "This file is not a setup, or it is damaged." : string.Empty);
        return problem.Length == 0 ? setup : null;
    }

    public string Write() => JsonSerializer.Serialize(this, SetupJson.Readable.ApplicationSetup);

    /// <summary>What is wrong with it, or null. A file can have null in any place.</summary>
    internal string? Problem()
    {
        if (Format != FormatName) { return "This file is not a DAQiFi setup."; }
        if (Version > NewestVersion) { return "A newer DAQiFi app made this setup. Update the app to use it."; }
        if (Version < 1) { return "This setup has no version."; }
        if (Inputs is null || Math is null || Alarms is null || Wiring is null || Notes is null
            || Inputs.Contains(null!) || Math.Contains(null!) || Alarms.Contains(null!) || Wiring.Contains(null!))
        {
            return "A part of this setup is missing.";
        }

        if (new[] { Inputs.Count, Math.Count, Alarms.Count, Wiring.Count, Notes.Count }.Max() > MostRows)
        {
            return "This setup is too long.";
        }

        if (!IsText(Name, LongestName) || string.IsNullOrWhiteSpace(Name)) { return "This setup has no name that the app can use."; }
        if (!IsText(Summary, LongestText) || !Notes.All(n => IsText(n, LongestText))
            || !Wiring.All(w => IsText(w.From, LongestText) && IsText(w.To, LongestText)))
        {
            return "A text in this setup is too long, or has characters that the app cannot show.";
        }

        if (Rate is < 1 or > HighestRate) { return "This setup has no usable sample rate."; }
        if (Inputs.Count == 0) { return "This setup has no input."; }
        return Inputs.Select(ProblemOf).Concat(Alarms.Select(ProblemOf)).Concat(Math.Select(ProblemOf)).FirstOrDefault(p => p is not null);
    }

    private string? ProblemOf(SetupInput input)
    {
        if (input.Terminal is null || !Terminal().IsMatch(input.Terminal)) { return $"The app does not know the input \"{Short(input.Terminal)}\"."; }
        if (Inputs.Count(i => i.Terminal == input.Terminal) > 1) { return $"{input.Terminal} is in this setup two times."; }
        if (!IsText(input.Name, LongestLabel) || string.IsNullOrWhiteSpace(input.Name)) { return $"{input.Terminal} has no name that the app can use."; }
        if (!IsText(input.Unit, LongestUnit) || !IsText(input.Sensor, LongestText)) { return $"The unit or the sensor of {input.Terminal} is too long."; }
        if (input.Scale is null) { return null; }
        if (!input.IsAnalog) { return $"{input.Terminal} is digital, so it cannot have a scale."; }
        return AbstractChannel.TryReadScaleExpression(input.Scale, out _, out var error) ? null : $"The app cannot use the scale of {input.Terminal}: {error}";
    }

    private string? ProblemOf(SetupAlarm alarm)
    {
        if (Inputs.FirstOrDefault(i => i.Terminal == alarm.Input) is not { IsAnalog: true }) { return $"An alarm looks at \"{Short(alarm.Input)}\", which is not an analog input of this setup."; }
        if (!Enum.IsDefined(alarm.Kind)) { return $"An alarm of {alarm.Input} is not above and not below a level."; }
        return double.IsFinite(alarm.Level) && double.IsFinite(alarm.Back) && alarm.Back >= 0 && IsText(alarm.Reason, LongestText)
            ? null : $"An alarm of {alarm.Input} has a level that the app cannot use.";
    }

    private string? ProblemOf(SetupMath math)
    {
        if (!IsText(math.Name, MathChannelsViewModel.LongestName) || string.IsNullOrWhiteSpace(math.Name)) { return "A math channel has no name that the app can use."; }
        if (Math.Count(m => m.Name == math.Name) > 1 || Inputs.Any(i => i.Name == math.Name || i.Terminal == math.Name)) { return $"Two channels of this setup have the name {math.Name}."; }
        var error = "it is empty";
        return math.Formula is not null && TryReadFormula(math, out _, out error) ? null : $"The app cannot use the formula of {math.Name}: {error}";
    }

    /// <summary>Reads a formula. It can have the terminals, or the names that the setup gives them.</summary>
    internal bool TryReadFormula(SetupMath math, out IReadOnlyList<SetupInput> inputs, out string error)
    {
        inputs = [];
        var byName = new Dictionary<string, SetupInput>(StringComparer.Ordinal);
        // The same order as in the app: the name of the user goes before the one on the board.
        foreach (var input in Inputs) { byName.TryAdd(input.Name, input); }
        foreach (var input in Inputs) { byName.TryAdd(input.Terminal, input); }
        if (!MathExpression.TryRead(math.Formula.Trim(), byName.Keys, out var expression, out error)) { return false; }
        inputs = [.. expression!.Inputs.Select(name => byName[name]).Distinct()];
        return true;
    }

    /// <summary>A text that a profile can keep too: the XML of that file has no control characters.</summary>
    private static bool IsText(string? text, int longest)
    {
        if (text is null || text.Length > longest || text.Any(char.IsControl)) { return false; }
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

    private static string Short(string? text) => text is null ? string.Empty : new string([.. text.Where(c => !char.IsControl(c)).Take(20)]);

    [GeneratedRegex(@"\A(AI|DIO)(0|[1-9][0-9]?)\z")]
    private static partial Regex Terminal();
}

/// <summary>One input of the board.</summary>
public sealed record SetupInput
{
    /// <summary>The label on the board, such as AI0 or DIO3.</summary>
    public string Terminal { get; set; } = string.Empty;

    /// <summary>The name that the channel gets.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>What is connected to it, for the user.</summary>
    public string Sensor { get; set; } = string.Empty;

    /// <summary>The scale expression, or null for volts.</summary>
    public string? Scale { get; set; }

    public string Unit { get; set; } = string.Empty;

    /// <summary>Off at first, such as the third probe of a kit for one to eight.</summary>
    public bool IsExtra { get; set; }

    internal bool IsAnalog => Terminal.StartsWith("AI", StringComparison.Ordinal);

    internal int Index => int.Parse(Terminal.AsSpan(IsAnalog ? 2 : 3), CultureInfo.InvariantCulture);
}

/// <summary>A notice when the input goes past a level. It can do nothing else.</summary>
public sealed record SetupAlarm
{
    public string Input { get; set; } = string.Empty;

    public AlarmKind Kind { get; set; }

    public double Level { get; set; }

    /// <summary>How far the signal must come back before the alarm is over.</summary>
    public double Back { get; set; }

    /// <summary>What it tells the user.</summary>
    public string Reason { get; set; } = string.Empty;
}

/// <summary>A math channel. It is live only and not in a recording.</summary>
public sealed record SetupMath
{
    public string Name { get; set; } = string.Empty;

    public string Formula { get; set; } = string.Empty;
}

/// <summary>One line of the wiring.</summary>
public sealed record SetupWire
{
    public string From { get; set; } = string.Empty;

    public string To { get; set; } = string.Empty;
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true, AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ApplicationSetup))]
internal sealed partial class SetupJson : JsonSerializerContext
{
    /// <summary>Writes °C and + as they are, and not as codes. The file is no part of a web page.</summary>
    // Made on its first use: the order of static fields over the two files of this class is not defined.
    public static SetupJson Readable => field ??= new(new JsonSerializerOptions(Default!.Options!) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
}

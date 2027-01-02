using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Daqifi.Desktop.Assistant;

// What goes into the tools and what comes out. A name here is a promise to each assistant that uses it, and where a
// tool of the MCP server of daqifi-core does the same thing, it has the same name there. Each time in a recording is
// in seconds after its first sample.

internal sealed record NoArgs;

internal sealed record ListChannelsArgs
{
    [Description("Only the channels that are on.")]
    public bool OnlyOn { get; init; }
}

internal sealed record ChannelsArgs
{
    [Description("The ids of the channels. Leave it out for all that are on.")]
    public string[]? Channels { get; init; }
}

internal sealed record ListRecordingsArgs
{
    [Description("Only recordings with this text in the name.")]
    public string? Search { get; init; }

    [Description("The most recordings to give, 1 to 200. The newest come first.")]
    public int Most { get; init; } = 20;
}

internal sealed record RecordingArgs
{
    [Description("The id from list_recordings or run_test.")]
    public required int RecordingId { get; init; }
}

internal sealed record MeasureArgs
{
    [Description("The id from list_recordings or run_test.")]
    public required int RecordingId { get; init; }

    [Description("The ids of the channels. Leave it out for all.")]
    public string[]? Channels { get; init; }

    [Description("Start of the part, in seconds after the first sample.")]
    public double? FromSeconds { get; init; }

    [Description("End of the part, in seconds after the first sample.")]
    public double? ToSeconds { get; init; }
}

internal sealed record SamplesArgs
{
    [Description("The id from list_recordings or run_test.")]
    public required int RecordingId { get; init; }

    public required string Channel { get; init; }

    [Description("Start of the part, in seconds after the first sample.")]
    public double? FromSeconds { get; init; }

    [Description("End of the part, in seconds after the first sample.")]
    public double? ToSeconds { get; init; }

    [Description("The most points to give, 10 to 2000.")]
    public int MostPoints { get; init; } = 200;
}

internal sealed record SpectrumArgs
{
    [Description("The id from list_recordings or run_test.")]
    public required int RecordingId { get; init; }

    public required string Channel { get; init; }

    [Description("Start of the part, in seconds after the first sample.")]
    public double? FromSeconds { get; init; }

    [Description("End of the part, in seconds after the first sample.")]
    public double? ToSeconds { get; init; }
}

internal sealed record FindEventsArgs
{
    [Description("The id from list_recordings or run_test.")]
    public required int RecordingId { get; init; }

    public required string Channel { get; init; }

    [Description("Find each time that the value was above this. Give this or 'below'.")]
    public double? Above { get; init; }

    [Description("Find each time that the value was below this. Give this or 'above'.")]
    public double? Below { get; init; }

    [Description("How far the value must come back before an event ends, in the unit of the channel. Use it for a noisy signal.")]
    public double Hysteresis { get; init; }
}

internal sealed record LimitArg
{
    public required string Channel { get; init; }

    [Description("The lowest value that passes. Give 'low', 'high' or both.")]
    public double? Low { get; init; }

    [Description("The highest value that passes.")]
    public double? High { get; init; }
}

internal sealed record TestRecordingArgs
{
    [Description("The id from list_recordings or run_test.")]
    public required int RecordingId { get; init; }

    [Description("The name of the test, which the person sees in the app.")]
    public required string Name { get; init; }

    [Description("The limits that the person gave. Do not invent one.")]
    public required LimitArg[] Limits { get; init; }
}

internal sealed record SetChannelsArgs
{
    [Description("The ids of the inputs to turn on.")]
    public string[]? On { get; init; }

    [Description("The ids of the inputs to turn off.")]
    public string[]? Off { get; init; }
}

internal sealed record SampleRateArgs
{
    [Description("Samples in a second of each channel.")]
    public required int SampleRateHz { get; init; }

    [Description("The board. Leave it out for all boards.")]
    public string? Board { get; init; }
}

internal sealed record LabelArgs
{
    public required string Channel { get; init; }

    [Description("The new name, at most 60 characters.")]
    public required string Name { get; init; }
}

internal sealed record StartRecordingArgs
{
    [Description("The name of the recording, which the person sees in the app.")]
    public string? Name { get; init; }
}

internal sealed record MarkArgs
{
    [Description("What happens now. Leave it out for the next number.")]
    public string? Name { get; init; }
}

internal enum AppPage { LiveGraph, LoggedData, Channels, Devices, Profiles, Settings, Firmware, Network }

internal sealed record ShowPageArgs
{
    [Description("Firmware and network are pages where only the person can change something.")]
    public required AppPage Page { get; init; }

    [Description("The board for firmware and network, when there is more than one.")]
    public string? Board { get; init; }
}

internal sealed record AddAlarmArgs
{
    public required string Channel { get; init; }

    [Description("The alarm comes when the value is above this. Give this or 'below'.")]
    public double? Above { get; init; }

    [Description("The alarm comes when the value is below this. Give this or 'above'.")]
    public double? Below { get; init; }

    [Description("How far the value must come back before the alarm ends.")]
    public double Hysteresis { get; init; }
}

internal sealed record DeleteAlarmArgs
{
    [Description("The id from list_alarms.")]
    public required string AlarmId { get; init; }
}

internal enum OutputLevel { Low, High }

internal sealed record SetOutputArgs
{
    [Description("The id of a digital output.")]
    public required string Output { get; init; }

    public required OutputLevel Level { get; init; }

    [Description("The level that the output gets when the access of the assistant ends.")]
    public OutputLevel LevelAfter { get; init; } = OutputLevel.Low;
}

internal sealed record OutputStep
{
    [Description("When, in seconds after the first sample.")]
    public required double AtSeconds { get; init; }

    [Description("The id of a digital output.")]
    public required string Output { get; init; }

    public required OutputLevel Level { get; init; }
}

internal sealed record OutputAfter
{
    [Description("The id of a digital output.")]
    public required string Output { get; init; }

    public required OutputLevel Level { get; init; }
}

internal sealed record RunTestArgs
{
    [Description("The name of the test and of the recording, which the person sees in the app.")]
    public required string Name { get; init; }

    [Description("The ids of the inputs to record. One that is off is turned on. The ones that are on stay on.")]
    public required string[] Channels { get; init; }

    [Description("How long to record, 1 to 3600 seconds after the first sample.")]
    public required double DurationSeconds { get; init; }

    [Description("When to switch which output. Each level must hold for 1 second or longer. The person sees all steps in one question and can say no.")]
    public OutputStep[]? OutputSteps { get; init; }

    [Description("The level of each output after the test. It is low when you leave it out.")]
    public OutputAfter[]? LevelsAfter { get; init; }

    [Description("The limits that the person gave. Leave it out when they gave none, and do not invent one.")]
    public LimitArg[]? Limits { get; init; }
}

internal sealed record CheckActionArgs
{
    [Description("The id from the answer of the tool that started the action.")]
    public required string ActionId { get; init; }
}

internal enum AppState { Idle, Starting, LiveView, Recording, LoggingToSdCard }

internal sealed record BoardInfo
{
    public required string Board { get; init; }
    public required string Connection { get; init; }
    public bool IsDemo { get; init; }
    public string? Firmware { get; init; }
    public int SampleRateHz { get; init; }
    public int MaxSampleRateHz { get; init; }
}

internal sealed record AppStatus
{
    public string? AppVersion { get; init; }
    public AppState State { get; init; }
    /// <summary>How long it runs, as hours, minutes and seconds.</summary>
    public string? RunningFor { get; init; }
    public bool? IsRecordingOfAssistant { get; init; }
    public required string Page { get; init; }
    public required IReadOnlyList<BoardInfo> Boards { get; init; }
    public required IReadOnlyList<string> ChannelsOn { get; init; }
    public ActionStatus? Action { get; init; }
    public string? Hint { get; init; }
}

internal sealed record ChannelInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Board { get; init; }

    /// <summary>The pin, "AI0" or "DIO1".</summary>
    public required string Input { get; init; }
    public required string Kind { get; init; }
    public bool IsOn { get; init; }
    public string? Unit { get; init; }
    public OutputLevel? Level { get; init; }
}

internal sealed record ChannelList(IReadOnlyList<ChannelInfo> Channels);

internal sealed record ChannelValue(string Channel, double? Value, string? Unit);

internal sealed record ChannelValues(IReadOnlyList<ChannelValue> Values, string? Hint);

internal sealed record RecordingInfo
{
    public int RecordingId { get; init; }
    public required string Name { get; init; }
    public DateTime StartedAt { get; init; }
    public double? DurationSeconds { get; init; }
    public long? Samples { get; init; }
    /// <summary>No sample is missing, and the test that made the recording, if one did, ran to its end.</summary>
    public bool IsComplete { get; init; }

    /// <summary>What the app knows is missing, as a text.</summary>
    public string? Missing { get; init; }
}

internal sealed record RecordingList(IReadOnlyList<RecordingInfo> Recordings, int Total);

internal sealed record RecordedChannelInfo(string Channel, string Board, string? Unit);

internal sealed record MarkInfo(string Name, double AtSeconds);

internal sealed record RecordingDetails(RecordingInfo Recording, IReadOnlyList<RecordedChannelInfo> Channels, IReadOnlyList<MarkInfo> Marks);

internal sealed record Measured
{
    public required string Channel { get; init; }
    public string? Unit { get; init; }
    public long Samples { get; init; }
    public double? Minimum { get; init; }
    public double? Maximum { get; init; }
    public double? Mean { get; init; }
    public double? Rms { get; init; }
    public double? StandardDeviation { get; init; }
    public double? First { get; init; }
    public double? Last { get; init; }
}

internal sealed record MeasuredPart(RecordingInfo Recording, double? FromSeconds, double? ToSeconds, IReadOnlyList<Measured> Channels);

/// <param name="Value">The sample, or the mean of the part.</param>
/// <param name="Minimum">Null when the point is one sample.</param>
internal sealed record Point(double AtSeconds, double Value, double? Minimum, double? Maximum);

internal sealed record SampledPart(string Channel, string? Unit, long Samples, bool IsEachSample, IReadOnlyList<Point> Points);

internal sealed record EventInfo(double FromSeconds, double ToSeconds, double Extreme, bool IsOpen);

internal sealed record EventList(string Channel, string? Unit, int Count, double TotalSeconds, IReadOnlyList<EventInfo> Events, string? Hint);

internal sealed record PeakInfo(double FrequencyHz, double Amplitude);

internal sealed record SpectrumInfo(string Channel, string? Unit, double SampleRateHz, double ResolutionHz, IReadOnlyList<PeakInfo> Peaks, string? Hint);

internal sealed record LimitResult
{
    public required string Channel { get; init; }
    public string? Unit { get; init; }
    public double? Low { get; init; }
    public double? High { get; init; }
    public required string Verdict { get; init; }
    public double? Minimum { get; init; }
    public double? Maximum { get; init; }
    public double? FirstPastLimitAtSeconds { get; init; }
    public int TimesPastLimit { get; init; }
    public double SecondsPastLimit { get; init; }
    public string? Problem { get; init; }
}

internal sealed record TestResult(string Name, string Verdict, IReadOnlyList<LimitResult> Limits, string? Warning);

/// <param name="SentAtSeconds">When the app sent the command, on the clock of the test.</param>
/// <param name="IsConfirmed">The board said that the output has this level. If not, the app only sent the command.</param>
/// <param name="SeenAtSeconds">When the output got the level, on the clock of the recording. Null when it had it before, or when nobody knows.</param>
internal sealed record SwitchedOutput(string Output, OutputLevel Level, double SentAtSeconds, bool IsConfirmed, double? SeenAtSeconds = null);

internal sealed record TestRun
{
    public RecordingInfo? Recording { get; init; }
    public bool EndedEarly { get; init; }
    public string? WhyEarly { get; init; }
    public IReadOnlyList<SwitchedOutput> Outputs { get; init; } = [];
    public IReadOnlyList<string> PossiblyStillOn { get; init; } = [];
    public IReadOnlyList<Measured> Measured { get; init; } = [];
    public TestResult? Test { get; init; }
}

internal sealed record AlarmInfo(string AlarmId, string Channel, string Limit, string? Does, bool IsOn, bool IsActive, int TimesRaised);

internal sealed record AlarmList(IReadOnlyList<AlarmInfo> Alarms);

internal sealed record MarkResult(string Name);

internal enum ActionState { Done, Running, WaitingForUser, Declined, Stopped, Failed }

/// <summary>An action that can take longer than one call, or that the person must allow.</summary>
internal sealed record ActionStatus
{
    public required string ActionId { get; init; }
    public required string Action { get; init; }
    public ActionState State { get; init; }
    public required string Message { get; init; }
    public TestRun? Result { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, Converters = [
        typeof(SnakeCaseEnum<AppPage>), typeof(SnakeCaseEnum<OutputLevel>), typeof(SnakeCaseEnum<AppState>), typeof(SnakeCaseEnum<ActionState>)])]
[JsonSerializable(typeof(AssistantMessage))]
[JsonSerializable(typeof(AssistantSettings))]
[JsonSerializable(typeof(NoArgs))]
[JsonSerializable(typeof(ListChannelsArgs))]
[JsonSerializable(typeof(ChannelsArgs))]
[JsonSerializable(typeof(ListRecordingsArgs))]
[JsonSerializable(typeof(RecordingArgs))]
[JsonSerializable(typeof(MeasureArgs))]
[JsonSerializable(typeof(SamplesArgs))]
[JsonSerializable(typeof(SpectrumArgs))]
[JsonSerializable(typeof(FindEventsArgs))]
[JsonSerializable(typeof(TestRecordingArgs))]
[JsonSerializable(typeof(SetChannelsArgs))]
[JsonSerializable(typeof(SampleRateArgs))]
[JsonSerializable(typeof(LabelArgs))]
[JsonSerializable(typeof(StartRecordingArgs))]
[JsonSerializable(typeof(MarkArgs))]
[JsonSerializable(typeof(ShowPageArgs))]
[JsonSerializable(typeof(AddAlarmArgs))]
[JsonSerializable(typeof(DeleteAlarmArgs))]
[JsonSerializable(typeof(SetOutputArgs))]
[JsonSerializable(typeof(RunTestArgs))]
[JsonSerializable(typeof(CheckActionArgs))]
[JsonSerializable(typeof(AppStatus))]
[JsonSerializable(typeof(ChannelList))]
[JsonSerializable(typeof(ChannelValues))]
[JsonSerializable(typeof(RecordingList))]
[JsonSerializable(typeof(RecordingDetails))]
[JsonSerializable(typeof(MeasuredPart))]
[JsonSerializable(typeof(SampledPart))]
[JsonSerializable(typeof(EventList))]
[JsonSerializable(typeof(SpectrumInfo))]
[JsonSerializable(typeof(TestResult))]
[JsonSerializable(typeof(AlarmList))]
[JsonSerializable(typeof(MarkResult))]
[JsonSerializable(typeof(ActionStatus))]
internal sealed partial class AssistantJson : JsonSerializerContext;

internal sealed class SnakeCaseEnum<T>() : JsonStringEnumConverter<T>(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) where T : struct, Enum;

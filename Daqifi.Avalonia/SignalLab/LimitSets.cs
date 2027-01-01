using Daqifi.Desktop.Common;

namespace Daqifi.SignalLab;

/// <summary>The lowest and the highest value that a channel may have in a test. At least one of them is there.</summary>
/// <param name="DeviceSerial">The device that the limit was made on. It decides only when two devices have the channel.</param>
/// <param name="Unit">The unit of the two values. The limits of a signal in volts mean nothing for one in bar.</param>
public sealed record ChannelLimit(string Channel, string DeviceSerial, string Unit, double? Low, double? High);

/// <summary>A test that a recording can pass or fail: a name, and a limit for each channel.</summary>
public sealed record LimitSet(Guid Id, string Name, IReadOnlyList<ChannelLimit> Limits)
{
    /// <summary>The name, because a screen reader gets this text for the test that a closed list shows.</summary>
    public override string ToString() => Name;

    /// <summary>
    /// "Board 1" for the device of a limit, or an empty text when all the limits are for one device. Two devices have channels
    /// with the same names, and a report that hides the serial numbers must still say which of them failed.
    /// </summary>
    public string BoardOf(ChannelLimit limit)
    {
        var devices = Limits.Select(l => l.DeviceSerial).Distinct().ToList();
        return devices.Count > 1 ? $"Board {devices.IndexOf(limit.DeviceSerial) + 1}" : string.Empty;
    }

    /// <summary>The channel of a limit, with its board when there is more than one.</summary>
    public string NameOf(ChannelLimit limit) => BoardOf(limit) is { Length: > 0 } board ? $"{limit.Channel}, {board}" : limit.Channel;
}

/// <summary>The file of <see cref="LimitSetStore"/>.</summary>
public sealed record LimitSetFile
{
    public IReadOnlyList<LimitSet> Tests { get; init; } = [];
}

/// <summary>Keeps the tests of the user, in the order that they were made.</summary>
public sealed class LimitSetStore(string path)
{
    public const string FileName = "LimitTests.json";

    private readonly LabFile<LimitSetFile> _file = new(path, SignalLabJson.Default.LimitSetFile);

    public static LimitSetStore CreateDefault() => new(Path.Combine(AppDataPaths.DataDirectory, FileName));

    public IReadOnlyList<LimitSet> Load() => Valid(_file.Load());

    /// <summary>Adds the test, or writes over the one with the same <see cref="LimitSet.Id"/>. The others stay as they are in the file.</summary>
    public void Save(LimitSet test) => _file.Update(inFile =>
    {
        var tests = Valid(inFile);
        return new LimitSetFile { Tests = tests.Any(t => t.Id == test.Id) ? [.. tests.Select(t => t.Id == test.Id ? test : t)] : [.. tests, test] };
    });

    public void Delete(Guid id) => _file.Update(inFile => new LimitSetFile { Tests = [.. Valid(inFile).Where(t => t.Id != id)] });

    /// <summary>JSON can leave out what the types say is there.</summary>
    private static IReadOnlyList<LimitSet> Valid(LimitSetFile? file) =>
        [.. (file?.Tests ?? []).Where(t => t is { Name: not null, Limits: not null } && t.Limits.All(l => l is { Channel: not null, DeviceSerial: not null, Unit: not null }))];
}

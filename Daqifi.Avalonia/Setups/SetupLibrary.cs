using System.Text;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Helpers;

namespace Daqifi.Setups;

/// <summary>A setup in the list. <paramref name="Path"/> is null for one that comes with the app.</summary>
public sealed record SetupEntry(ApplicationSetup Setup, string? Path)
{
    public bool IsOwn => Path is not null;

    /// <summary>What a screen reader says for it.</summary>
    public override string ToString() => Setup.Name;
}

/// <summary>The setups that come with the app, and those of the user: one file for each in the data folder.</summary>
public sealed class SetupLibrary(string folder)
{
    public const string FolderName = "Setups";

    private const string ResourcePrefix = "Setups.";

    /// <summary>In the order of the list.</summary>
    private static readonly string[] BuiltInNames = ["freezer", "thermocouple", "water-flow", "vibration"];

    public static SetupLibrary CreateDefault() => new(Path.Combine(AppDataPaths.DataDirectory, FolderName));

    public static IReadOnlyList<SetupEntry> BuiltIn { get; } = [.. BuiltInNames.Select(ReadBuiltIn)];

    /// <summary>The setups of the user, by name. A file that cannot be read stays where it is and is not in the list.</summary>
    public IReadOnlyList<SetupEntry> Own()
    {
        var own = new List<SetupEntry>();
        try
        {
            if (!Directory.Exists(folder)) { return []; }
            foreach (var path in Directory.EnumerateFiles(folder, "*.json"))
            {
                if (ReadFile(path, out var problem) is { } setup) { own.Add(new SetupEntry(setup, path)); }
                else { AppLogger.Instance.Warning($"Left out the setup '{path}'. {problem}"); }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.Instance.Warning(ex, "Could not list the setups.");
        }

        return [.. own.OrderBy(e => e.Setup.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>Keeps a setup. Another one with that name stays: this one gets a number.</summary>
    public SetupEntry? Add(ApplicationSetup setup, out string problem)
    {
        problem = setup.Problem() ?? string.Empty;
        if (problem.Length > 0) { return null; }
        var taken = BuiltIn.Concat(Own()).Select(e => e.Setup.Name).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        var name = setup.Name;
        for (var n = 2; taken.Contains(setup.Name); n++) { setup = setup with { Name = $"{name[..Math.Min(name.Length, 54)]} ({n})" }; }
        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"{Guid.NewGuid():N}.json");
            AppDataFile.WriteAtomically(path, temporary => File.WriteAllText(temporary, setup.Write()));
            return new SetupEntry(setup, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.Instance.Warning(ex, "Could not save a setup.");
            problem = "The app could not save the setup. Check that the storage is not full.";
            return null;
        }
    }

    public bool Delete(SetupEntry entry)
    {
        try
        {
            if (entry.Path is { } path) { File.Delete(path); }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.Instance.Warning(ex, "Could not delete a setup.");
            return false;
        }
    }

    /// <summary>Reads a file that the user chose. It reads no more than a setup can have.</summary>
    public static async Task<(ApplicationSetup? Setup, string Problem)> ReadAsync(Stream stream)
    {
        var bytes = new byte[ApplicationSetup.LongestFile + 1];
        var length = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false);
        if (length == bytes.Length) { return (null, "This file is too large for a setup."); }
        using var reader = new StreamReader(new MemoryStream(bytes, 0, length), Encoding.UTF8);
        var setup = ApplicationSetup.Read(await reader.ReadToEndAsync(), out var problem);
        return (setup, problem);
    }

    /// <summary>The name of the file to share, without the characters that a system refuses.</summary>
    public static string FileNameOf(ApplicationSetup setup)
    {
        var name = new string([.. setup.Name.Select(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '(' or ')' ? c : '_')]).Trim();
        return name.Contains("setup", StringComparison.OrdinalIgnoreCase) ? $"{name}.json" : $"{name} setup.json";
    }

    private static ApplicationSetup? ReadFile(string path, out string problem)
    {
        problem = "It is too large.";
        return new FileInfo(path).Length > ApplicationSetup.LongestFile ? null : ApplicationSetup.Read(File.ReadAllText(path), out problem);
    }

    private static SetupEntry ReadBuiltIn(string name)
    {
        using var stream = typeof(SetupLibrary).Assembly.GetManifestResourceStream($"{ResourcePrefix}{name}.json")
            ?? throw new InvalidOperationException($"The app has no setup {name}.");
        using var reader = new StreamReader(stream);
        return new SetupEntry(ApplicationSetup.Read(reader.ReadToEnd(), out var problem) ?? throw new InvalidOperationException(problem), null);
    }
}

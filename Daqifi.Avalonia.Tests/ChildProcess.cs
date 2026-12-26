using System.Diagnostics;
using Xunit;

namespace Daqifi.Avalonia.Tests;

/// <summary>Runs a probe of <see cref="ChildProcessEntry"/> in a new process and returns its output lines.</summary>
internal static class ChildProcess
{
    public const string LeaveInstallFolder = "leave-install-folder";

    /// <summary>Records without an end into the database file of the next argument (<c>ChunkedRecordingWriteTests</c>).</summary>
    public const string RecordInChunks = "record-in-chunks";
    public const string ConvertRecording = "convert-recording";

    /// <param name="probe">The probe name, one of the constants here.</param>
    /// <param name="workingDirectory">The folder the child starts in.</param>
    /// <param name="environment">Variables to set in the child; a <c>null</c> value removes one.</param>
    public static string[] Run(string probe, string workingDirectory, IReadOnlyDictionary<string, string?> environment)
    {
        using var child = Start([probe], workingDirectory, environment);
        var error = child.StandardError.ReadToEndAsync();
        var output = child.StandardOutput.ReadToEnd();
        Assert.True(child.WaitForExit(60_000), "The child process did not exit.");
        Assert.True(child.ExitCode == 0, $"The child process exited with {child.ExitCode}: {error.Result}");
        return Lines(output);
    }

    /// <summary>
    /// Kills a probe that has no end, <paramref name="delay"/> after its first line. The process gets no
    /// signal that it can handle, as when the system ends the app.
    /// </summary>
    /// <returns>The lines that it wrote before.</returns>
    public static string[] RunAndKill(string[] probeAndArguments, string workingDirectory, TimeSpan delay)
    {
        using var child = Start(probeAndArguments, workingDirectory, new Dictionary<string, string?>());
        var error = child.StandardError.ReadToEndAsync();
        var first = child.StandardOutput.ReadLine();
        Assert.True(first is not null, first is null ? $"The child process wrote nothing: {error.Result}" : null);
        Thread.Sleep(delay);
        Assert.False(child.HasExited, "The child process ended before the kill.");
        child.Kill();
        var output = child.StandardOutput.ReadToEnd();
        Assert.True(child.WaitForExit(60_000), "The child process did not exit.");
        return [first!.Trim(), .. Lines(output)];
    }

    private static string[] Lines(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static Process Start(string[] arguments, string workingDirectory, IReadOnlyDictionary<string, string?> environment)
    {
        var assembly = typeof(ChildProcess).Assembly.Location;

        // `dotnet test` sets DOTNET_HOST_PATH to the dotnet that runs the tests.
        var startInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory,
        };
        startInfo.ArgumentList.Add("exec");
        startInfo.ArgumentList.Add(assembly);
        foreach (var argument in arguments) { startInfo.ArgumentList.Add(argument); }
        foreach (var (name, value) in environment)
        {
            if (value is null) { startInfo.Environment.Remove(name); }
            else { startInfo.Environment[name] = value; }
        }

        var child = Process.Start(startInfo);
        Assert.NotNull(child);
        return child;
    }
}

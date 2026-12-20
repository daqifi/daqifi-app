using System.Diagnostics;
using Xunit;

namespace Daqifi.Avalonia.Tests;

/// <summary>Runs a probe of <see cref="ChildProcessEntry"/> in a new process and returns its output lines.</summary>
internal static class ChildProcess
{
    public const string LeaveInstallFolder = "leave-install-folder";

    /// <param name="probe">The probe name, one of the constants here.</param>
    /// <param name="workingDirectory">The folder the child starts in.</param>
    /// <param name="environment">Variables to set in the child; a <c>null</c> value removes one.</param>
    public static string[] Run(string probe, string workingDirectory, IReadOnlyDictionary<string, string?> environment)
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
        startInfo.ArgumentList.Add(probe);
        foreach (var (name, value) in environment)
        {
            if (value is null) { startInfo.Environment.Remove(name); }
            else { startInfo.Environment[name] = value; }
        }

        using var child = Process.Start(startInfo);
        Assert.NotNull(child);
        var error = child.StandardError.ReadToEndAsync();
        var output = child.StandardOutput.ReadToEnd();
        Assert.True(child.WaitForExit(60_000), "The child process did not exit.");
        Assert.True(child.ExitCode == 0, $"The child process exited with {child.ExitCode}: {error.Result}");
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}

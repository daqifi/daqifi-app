using System.Security.Cryptography;
using System.Text;
using Daqifi.Desktop.Common;

namespace Daqifi.Desktop.Assistant;

/// <summary>
/// Where the app and the program of an assistant meet. It is a named pipe and not a network port, so no other
/// computer can reach it, and the system keeps other users of this computer out.
/// </summary>
public static class AssistantEndpoint
{
    /// <summary>The argument that starts the program for an assistant in place of the window.</summary>
    public const string Argument = "--assistant";

    /// <summary>
    /// The longest path of a socket that macOS takes, with its end (104). Linux takes four more.
    /// </summary>
    private const int LongestSocketPath = 103;

    /// <summary>The name of the pipe for the data of this app. Two apps with their own data have two.</summary>
    public static string NameFor(string dataDirectory)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(dataDirectory))))[..16];
        if (OperatingSystem.IsWindows()) { return $"daqifi-assistant-{hash}"; }

        // A full path. A plain name would be in TMPDIR, and an assistant starts its programs without that variable.
        var path = Path.Combine(dataDirectory, "assistant.sock");
        return Encoding.UTF8.GetByteCount(path) <= LongestSocketPath ? path : $"/tmp/daqifi-{hash}.sock";
    }

    public static string Default => NameFor(AppDataPaths.DataDirectory);

    /// <summary>The program that the assistant starts. An AppImage runs from a folder that is gone after it ends, so its own file counts.</summary>
    public static string Program =>
        Environment.GetEnvironmentVariable("APPIMAGE") is { Length: > 0 } image ? image : Environment.ProcessPath ?? "DAQiFi";

    /// <summary>The variables that the program needs to find the same data as this app. Empty for nearly everybody.</summary>
    public static IReadOnlyDictionary<string, string> Variables
    {
        get
        {
            var variables = new Dictionary<string, string>();
            if (Environment.GetEnvironmentVariable("DAQIFI_DATA_DIR") is { Length: > 0 }) { variables["DAQIFI_DATA_DIR"] = AppDataPaths.DataDirectory; }
            else if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } home) { variables["XDG_DATA_HOME"] = home; }
            return variables;
        }
    }
}

using System.Diagnostics;
using System.Text;
using Daqifi.Desktop.Assistant;
using Daqifi.Desktop.UpdateVersion;
using Xunit;

namespace Daqifi.Avalonia.Tests.Assistant;

/// <summary>
/// On Windows an update waited for "other copies of DAQiFi" while Claude was connected. The user saw no other copy: it was the
/// program that Claude started.
/// </summary>
public sealed class AssistantProcessTests
{
    private const int Self = 100;
    private const int Assistant = 7;
    private const int Window = 8;
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "Daqifi.App");

    private static RunningProcess Copy(int id, bool isReadable = true) =>
        new(id, "Daqifi.Avalonia.Desktop", isReadable ? Path.Combine(Root, "current", "Daqifi.Avalonia.Desktop.exe") : null);

    private static bool InUse(params RunningProcess[] processes) => InstallUsage.IsInUseElsewhere(
        processes, Self, Root, ["Daqifi.Avalonia.Desktop"], appliesForAllUsers: true, isAssistant: id => id == Assistant);

    [Fact]
    public void The_program_of_an_assistant_does_not_hold_up_an_update_and_a_window_does()
    {
        Assert.False(InUse(Copy(Self), Copy(Assistant)));
        Assert.True(InUse(Copy(Self), Copy(Assistant), Copy(Window)));
        Assert.True(InUse(Copy(Self), Copy(Assistant), Copy(Window, isReadable: false)));
    }

    /// <summary>Real processes: the system says how each one was started.</summary>
    [Theory]
    [InlineData("--assistant", true)]
    [InlineData("--other", false)]
    [InlineData("x--assistant", false)]
    [InlineData("one --assistant string", false)]
    public void Only_a_process_that_was_started_as_an_assistant_is_one(string argument, bool isAssistant)
    {
        // It waits for its input, and does not mind the argument.
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("powershell.exe", ["-NoProfile", "-Command", "[void][Console]::In.ReadLine() #", argument])
            : new ProcessStartInfo("sh", ["-c", "read line", "sh", argument]);
        start.RedirectStandardInput = true;
        using var process = Process.Start(start)!;
        try
        {
            Assert.Equal(isAssistant, AssistantProcess.Is(process.Id));
        }
        finally
        {
            process.Kill();
            process.WaitForExit();
        }

        Assert.False(AssistantProcess.Is(process.Id));
    }

    /// <summary>An answer of macOS, so that this is checked on each system.</summary>
    [Theory]
    [InlineData(2, "/App/D\0\0\0\0D\0--assistant\0HOME=/x\0", "--assistant")]
    [InlineData(2, "/App/D\0D\0one --assistant string\0", "one --assistant string")]
    [InlineData(3, "/App/D\0\0D\0\0--other\0", "|--other")]
    [InlineData(1, "/App/D\0\0D\0--assistant\0", "")] // the environment is no argument
    [InlineData(3, "/App/D\0D\0--assistant\0", null)] // cut off
    [InlineData(1, "/App/D", null)]
    public void The_answer_of_a_Mac_keeps_each_argument_whole(int count, string text, string? arguments)
    {
        byte[] answer = [.. BitConverter.GetBytes(count), .. Encoding.UTF8.GetBytes(text)];

        var found = AssistantProcess.ArgumentsInMacAnswer(answer);

        Assert.Equal(arguments, found is null ? null : string.Join('|', found));
    }

    /// <summary>Codex, #1913: a program that holds a marker with the id of a window must not take the window out of the check.</summary>
    [Fact]
    public void A_marker_of_another_program_does_not_make_a_window_an_assistant()
    {
        using var marker = new Mutex(false, $@"Global\DAQiFi-assistant-{Environment.ProcessId}");

        Assert.False(AssistantProcess.Is(Environment.ProcessId));
        Assert.False(AssistantProcess.Is(1)); // of another user, or not there
    }
}

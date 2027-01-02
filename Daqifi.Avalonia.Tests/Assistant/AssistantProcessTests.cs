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

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // of another user
    public void The_program_of_an_assistant_does_not_hold_up_an_update_and_a_window_does(bool isReadable)
    {
        Assert.False(InUse(Copy(Self), Copy(Assistant, isReadable)));
        Assert.True(InUse(Copy(Self), Copy(Assistant, isReadable), Copy(Window, isReadable)));
    }

    [Fact]
    public void A_process_is_an_assistant_as_long_as_it_says_so()
    {
        Assert.False(AssistantProcess.Is(Environment.ProcessId));

        using (AssistantProcess.Announce())
        {
            Assert.True(AssistantProcess.Is(Environment.ProcessId));
            Assert.False(AssistantProcess.Is(Environment.ProcessId + 1));
        }

        Assert.False(AssistantProcess.Is(Environment.ProcessId));
    }
}

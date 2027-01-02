using System.Text.Json;
using Daqifi.Desktop.Assistant;
using Xunit;

namespace Daqifi.Avalonia.Tests.Assistant;

/// <summary>What an assistant reads about the tools, before it calls one.</summary>
public sealed class AssistantToolListTests
{
    private static AssistantTool Tool(string name) => AssistantToolList.All.Single(t => t.Name == name);

    /// <summary>INV-AI-6: no tool writes firmware or network settings. A new tool belongs in the slice first.</summary>
    [Fact]
    public void These_are_all_the_tools()
    {
        Assert.Equal(
            [
                "add_alarm", "add_mark", "check_action", "connect_demo_board", "delete_alarm", "delete_recording", "find_recording_events", "get_app_status",
                "get_recording", "get_recording_samples", "get_recording_spectrum", "label_channel", "list_alarms", "list_channels", "list_recordings",
                "measure_recording", "read_channel_values", "run_test", "set_channels", "set_digital_output", "set_sample_rate", "show_connect_window", "show_page",
                "show_recording", "start_live_view", "start_recording", "stop_live_view", "stop_recording", "test_recording",
            ],
            AssistantToolList.All.Select(t => t.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_tool_that_can_ask_the_person_is_marked()
    {
        Assert.Equal(
            ["delete_alarm", "delete_recording", "label_channel", "run_test", "set_digital_output", "stop_recording"],
            AssistantToolList.All.Where(t => t.AsksPerson).Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(AssistantToolList.All, t => t is { AsksPerson: true, IsReadOnly: true });
    }

    /// <summary>Assistants refuse a tool whose schema is not an object.</summary>
    [Fact]
    public void Each_schema_is_an_object_that_takes_nothing_unknown() => Assert.All(AssistantToolList.All, tool =>
    {
        Assert.Equal("object", tool.InputSchema.GetProperty("type").GetString());
        Assert.False(tool.InputSchema.GetProperty("additionalProperties").GetBoolean());
        Assert.True(tool.InputSchema.TryGetProperty("properties", out _));
    });

    [Fact]
    public void A_test_needs_its_name_its_channels_and_its_time()
    {
        var required = Tool("run_test").InputSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString());
        Assert.Equal(["name", "channels", "durationSeconds"], required);
    }

    [Theory]
    [InlineData("""{"volts":3}""", "volts")]
    [InlineData("""{"name":"a","channels":["AI0"],"durationSeconds":"long"}""", "durationSeconds")]
    public async Task Wrong_arguments_get_the_names_of_the_right_ones(string arguments, string wrong)
    {
        // The arguments are read before the tools are used.
        var refusal = await Assert.ThrowsAsync<AssistantRefusal>(async () =>
            await Tool("run_test").Run(null!, JsonDocument.Parse(arguments).RootElement, default));

        Assert.Contains(wrong, refusal.Message);
        Assert.Contains("outputSteps", refusal.Message);
        Assert.DoesNotContain("Daqifi.Desktop", refusal.Message);
    }
}

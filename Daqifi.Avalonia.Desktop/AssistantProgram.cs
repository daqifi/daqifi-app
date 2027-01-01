using System.Text.Json;
using Daqifi.Desktop.Assistant;
using Daqifi.Desktop.Common;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Daqifi.Avalonia;

/// <summary>
/// What <c>--assistant</c> starts: the program that an AI assistant talks to over its standard input and output, in MCP.
/// It has no window and opens no data. Each call goes to the DAQiFi app that runs, which decides what is allowed.
/// </summary>
internal static class AssistantProgram
{
    public static async Task RunAsync()
    {
        McpServer? server = null;
        await using var link = AssistantLink.ToThisApp(() => server?.ClientInfo is { } client ? client.Title ?? client.Name : string.Empty);
        // Only protocol messages may go to the standard output. Nothing here writes to the console.
        await using var transport = new StdioServerTransport("DAQiFi");
        await using (server = McpServer.Create(transport, Options(link)))
        {
            await server.RunAsync().ConfigureAwait(false);
        }
    }

    private static McpServerOptions Options(AssistantLink link) => new()
    {
        ServerInfo = new Implementation { Name = "daqifi", Title = "DAQiFi", Version = AppVersion.Semantic ?? "0.0.0" },
        ServerInstructions = AssistantToolList.Instructions,
        Capabilities = new ServerCapabilities { Tools = new ToolsCapability() },
        Handlers = new McpServerHandlers
        {
            ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = [.. AssistantToolList.All.Select(ToTool)] }),
            CallToolHandler = async (request, cancellationToken) =>
            {
                var call = request.Params ?? throw new McpException("The call has no tool.");
                var arguments = JsonSerializer.SerializeToElement(call.Arguments ?? new Dictionary<string, JsonElement>(), McpJsonUtilities.DefaultOptions);
                var (value, error) = await link.CallAsync(call.Name, arguments, cancellationToken).ConfigureAwait(false);
                return error is null && value is { } result
                    ? new CallToolResult { Content = [new TextContentBlock { Text = result.GetRawText() }], StructuredContent = result }
                    : new CallToolResult { Content = [new TextContentBlock { Text = error ?? "DAQiFi gave no answer." }], IsError = true };
            },
        },
    };

    private static Tool ToTool(AssistantTool tool) => new()
    {
        Name = tool.Name,
        Title = tool.Title,
        Description = tool.Description,
        InputSchema = tool.InputSchema,
        Annotations = new ToolAnnotations { Title = tool.Title, ReadOnlyHint = tool.IsReadOnly, DestructiveHint = tool.AsksPerson, OpenWorldHint = false },
    };
}

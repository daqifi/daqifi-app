using System.Text.Json;
using Daqifi.Desktop.Assistant;
using Xunit;

namespace Daqifi.Avalonia.Tests.Assistant;

/// <summary>The connection between the program that an assistant starts and the app, over a real pipe.</summary>
public sealed class AssistantServerTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("dq-ai-").FullName;
    private readonly Host _host = new();
    private readonly RecordingAppLogger _logger = new();
    private readonly string _pipe;
    private AssistantServer? _server;

    public AssistantServerTests() => _pipe = AssistantEndpoint.NameFor(_directory);

    public void Dispose()
    {
        _server?.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private AssistantServer Start()
    {
        var server = new AssistantServer(_pipe, Path.Combine(_directory, "assistant.lock"), _host, _logger);
        server.Start();
        return _server = server;
    }

    /// <summary>A link that the app answers. A call gives up after 2 s, and on a busy computer the server can start later.</summary>
    private async Task<AssistantLink> LinkAsync(string name)
    {
        var link = Link(name);
        await Eventually.True(async () => (await Call(link, "echo")).Error is null);
        return link;
    }

    private AssistantLink Link(string name) => new(_pipe, () => name);

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    private static Task<(JsonElement? Value, string? Error)> Call(AssistantLink link, string tool, string arguments = "{}", CancellationToken stop = default) =>
        link.CallAsync(tool, Json(arguments), stop);

    [Fact]
    public async Task An_app_that_does_not_listen_gives_the_way_to_turn_it_on()
    {
        await using var link = Link("Claude");

        Assert.Equal((null, AssistantLink.NotRunning), await Call(link, "echo"));

        // The same program reaches the app as soon as the person turned it on.
        Start();
        await Eventually.True(async () => (await Call(link, "echo")).Error is null);
    }

    [Fact]
    public async Task A_call_gets_its_answer_and_the_app_knows_who_called()
    {
        Start();
        await using var link = await LinkAsync("Claude\nCode \u001b[31m");

        var (value, error) = await Call(link, "echo", """{"a":1}""");

        Assert.Null(error);
        Assert.Equal("""{"a":1}""", value!.Value.GetRawText());
        Assert.Equal("ClaudeCode [31m", Assert.Single(_host.Names)); // one line, for the bar of the window
    }

    [Fact]
    public async Task A_refusal_has_its_reason_and_an_error_has_no_details()
    {
        Start();
        await using var link = await LinkAsync("Claude");

        Assert.Equal((null, "Not now."), await Call(link, "refuse"));
        var (_, error) = await Call(link, "crash");

        Assert.DoesNotContain("secret", error);
        Assert.Contains("log", error);
        Assert.Single(_logger.Errors);
    }

    [Fact]
    public async Task Only_one_assistant_works_at_a_time()
    {
        Start();
        await using (var first = await LinkAsync("Claude"))
        {
            Assert.Null((await Call(first, "echo")).Error);
            await using var second = Link("Other");
            Assert.Contains("Claude", (await Call(second, "echo")).Error);
        }

        await Eventually.True(() => _host.Disconnects == 1);
        await using var next = Link("Other");
        await Eventually.True(async () => (await Call(next, "echo")).Error is null);
        Assert.Equal(["Claude", "Other"], _host.Names);
    }

    [Fact]
    public async Task The_end_of_the_access_ends_a_call_that_runs()
    {
        var server = Start();
        await using var link = await LinkAsync("Claude");
        var call = Call(link, "wait");
        await Eventually.True(() => _host.IsWaiting);

        server.Dispose();

        Assert.Contains("STOP", (await call).Error);
        await Eventually.True(() => _host is { Disconnects: 1, IsWaiting: false });
        Assert.NotNull((await Call(link, "echo")).Error);
    }

    [Fact]
    public async Task A_call_that_the_assistant_gives_up_ends_in_the_app_and_the_next_one_works()
    {
        Start();
        await using var link = await LinkAsync("Claude");
        using var stop = new CancellationTokenSource();
        var call = Call(link, "wait", stop: stop.Token);
        await Eventually.True(() => _host.IsWaiting);

        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        await Eventually.True(() => !_host.IsWaiting);
        Assert.Null((await Call(link, "echo")).Error);
    }

    [Fact]
    public async Task An_assistant_that_closes_during_a_call_leaves_the_place_to_the_next_one()
    {
        Start();
        var link = Link("Claude");
        var call = Call(link, "wait");
        await Eventually.True(() => _host.IsWaiting);

        await link.DisposeAsync();

        Assert.NotNull((await call).Error);
        await Eventually.True(() => _host is { Disconnects: 1, IsWaiting: false });
        await using var next = Link("Other");
        await Eventually.True(async () => (await Call(next, "echo")).Error is null);
    }

    [Fact]
    public async Task A_second_window_does_not_take_the_access_away()
    {
        Start();
        await using var link = await LinkAsync("Claude");
        var other = new Host();
        using var second = new AssistantServer(_pipe, Path.Combine(_directory, "assistant.lock"), other, _logger);

        second.Start();
        await Eventually.True(() => _logger.Warnings.Count > 0);

        Assert.Null((await Call(link, "echo")).Error);
        Assert.Empty(other.Names);
    }

    private sealed class Host : IAssistantHost
    {
        private readonly List<string> _names = [];
        private volatile bool _isWaiting;
        private int _disconnects;

        public IReadOnlyList<string> Names { get { lock (_names) { return [.. _names]; } } }
        public int Disconnects => Volatile.Read(ref _disconnects);
        public bool IsWaiting => _isWaiting;

        public void OnConnected(string name) { lock (_names) { _names.Add(name); } }

        public void OnDisconnected() => Interlocked.Increment(ref _disconnects);

        public async Task<JsonElement> CallAsync(string tool, JsonElement arguments, CancellationToken cancellationToken)
        {
            switch (tool)
            {
                case "refuse": throw new AssistantRefusal("Not now.");
                case "crash": throw new InvalidOperationException("secret");
                case "wait":
                    _isWaiting = true;
                    try { await Task.Delay(Timeout.Infinite, cancellationToken); }
                    finally { _isWaiting = false; }
                    break;
            }

            return arguments;
        }
    }
}

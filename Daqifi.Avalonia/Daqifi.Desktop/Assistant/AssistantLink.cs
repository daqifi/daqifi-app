using System.IO.Pipes;
using System.Text.Json;

namespace Daqifi.Desktop.Assistant;

/// <summary>
/// The assistant's side: it connects to the running app at the first call, and again after the app was closed.
/// It runs in the program that the assistant started, and never opens the window or the data of the app.
/// </summary>
public sealed class AssistantLink(string pipeName, Func<string> assistantName) : IAsyncDisposable
{
    public const string NotRunning =
        "DAQiFi does not answer. Ask the person to open the DAQiFi app and to turn on Settings > AI ASSISTANT. Then try again.";

    private readonly SemaphoreSlim _connecting = new(1, 1);
    private Connection? _connection;

    /// <summary>A link to the app that has the data of this user.</summary>
    public static AssistantLink ToThisApp(Func<string> assistantName) => new(AssistantEndpoint.Default, assistantName);

    /// <summary>Calls a tool in the app. The text says what went wrong when <c>IsError</c> is true.</summary>
    public async Task<(JsonElement? Value, string? Error)> CallAsync(string tool, JsonElement arguments, CancellationToken cancellationToken)
    {
        var (connection, refused) = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        return connection is null ? (null, refused) : await connection.CallAsync(tool, arguments, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(Connection? Connection, string? Refused)> ConnectAsync(CancellationToken cancellationToken)
    {
        await _connecting.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_connection is { IsOpen: true } open) { return (open, null); }
            if (_connection is { } old) { await old.DisposeAsync().ConfigureAwait(false); }
            _connection = null;
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.ConnectAsync(2000, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                return (null, NotRunning);
            }
            catch (UnauthorizedAccessException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                return (null, "DAQiFi runs as another user or as administrator. Ask the person to close it and to start it without administrator rights.");
            }

            var channel = new AssistantChannel(pipe);
            await channel.WriteAsync(new AssistantMessage { Kind = AssistantMessage.Hello, Name = assistantName() }, cancellationToken).ConfigureAwait(false);
            var answer = await channel.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (answer?.Kind != AssistantMessage.Welcome)
            {
                await channel.DisposeAsync().ConfigureAwait(false);
                return (null, answer?.Error ?? NotRunning);
            }

            return (_connection = new Connection(channel), null);
        }
        finally
        {
            _connecting.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is { } connection) { await connection.DisposeAsync().ConfigureAwait(false); }
    }

    private sealed class Connection : IAsyncDisposable
    {
        private const string Closed =
            "DAQiFi ended the connection: the person pressed STOP or closed the app. Tell them, and do not go on until they ask for it.";

        private readonly AssistantChannel _channel;
        private readonly Lock _gate = new();
        private readonly Dictionary<long, TaskCompletionSource<(JsonElement?, string?)>> _waiting = [];
        private long _lastId;

        public Connection(AssistantChannel channel)
        {
            _channel = channel;
            _ = Task.Run(ReadAllAsync);
        }

        public bool IsOpen { get; private set; } = true;

        public async Task<(JsonElement?, string?)> CallAsync(string tool, JsonElement arguments, CancellationToken cancellationToken)
        {
            var answer = new TaskCompletionSource<(JsonElement?, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
            long id;
            lock (_gate)
            {
                if (!IsOpen) { return (null, Closed); }
                id = ++_lastId;
                _waiting[id] = answer;
            }

            // Both can come after the connection ended. Then the reader has answered each waiting call.
            await _channel.WriteAsync(new AssistantMessage { Kind = AssistantMessage.Call, Id = id, Name = tool, Value = arguments.ValueKind == JsonValueKind.Undefined ? null : arguments }, CancellationToken.None).ConfigureAwait(false);
            using var registration = cancellationToken.Register(() =>
            {
                answer.TrySetCanceled(cancellationToken);
                _ = _channel.WriteAsync(new AssistantMessage { Kind = AssistantMessage.Cancel, Id = id }, CancellationToken.None);
            });
            try { return await answer.Task.ConfigureAwait(false); }
            finally { lock (_gate) { _waiting.Remove(id); } }
        }

        private async Task ReadAllAsync()
        {
            while (await _channel.ReadAsync(CancellationToken.None).ConfigureAwait(false) is { } message)
            {
                TaskCompletionSource<(JsonElement?, string?)>? answer = null;
                lock (_gate)
                {
                    if (message is { Kind: AssistantMessage.Result, Id: { } id }) { _waiting.TryGetValue(id, out answer); }
                }

                answer?.TrySetResult((message.Value, message.Error));
            }

            lock (_gate)
            {
                IsOpen = false;
                foreach (var answer in _waiting.Values) { answer.TrySetResult((null, Closed)); }
            }
        }

        public ValueTask DisposeAsync() => _channel.DisposeAsync();
    }
}

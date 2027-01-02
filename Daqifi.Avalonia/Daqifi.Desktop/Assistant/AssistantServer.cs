using System.IO.Pipes;
using System.Text.Json;
using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Desktop.Assistant;

/// <summary>What the app does for the assistant that is connected.</summary>
internal interface IAssistantHost
{
    /// <summary>An assistant is connected now. Not on the UI thread.</summary>
    void OnConnected(string name);

    /// <summary>It is gone. Not on the UI thread. Each call of it has ended or was cancelled.</summary>
    void OnDisconnected();

    Task<JsonElement> CallAsync(string tool, JsonElement arguments, CancellationToken cancellationToken);
}

/// <summary>The app's side: it waits for one assistant of this user on this computer, and gives its calls to the host.</summary>
internal sealed class AssistantServer(string pipeName, string lockPath, IAssistantHost host, IAppLogger logger) : IDisposable
{
    public const string AccessOff =
        "The person turned the access off. Ask them to turn on Settings > AI ASSISTANT in DAQiFi.";

    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(2);

    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private string? _connected;

    /// <summary>Waits for assistants until <see cref="Dispose"/>. Another window that has the access keeps it until it closes.</summary>
    public void Start() => _ = Task.Run(async () =>
    {
        try { await ListenAsync(_stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { /* The access is off. */ }
        catch (Exception ex) { logger.Error(ex, "The access for an AI assistant ended with an error."); }
    });

    private async Task ListenAsync(CancellationToken stop)
    {
        using var held = await HoldAsync(stop).ConfigureAwait(false);
        var isWarned = false;
        while (true)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!isWarned) { logger.Warning(ex, "No AI assistant can connect now. The app tries it again."); }
                isWarned = true;
                await Task.Delay(RetryInterval, stop).ConfigureAwait(false);
                continue;
            }

            try
            {
                await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                // A program that connects and goes at once, or one of another user.
                if (ex is IOException or UnauthorizedAccessException) { continue; }
                throw;
            }

            _ = Task.Run(() => ServeAsync(new AssistantChannel(pipe), stop), CancellationToken.None);
        }
    }

    /// <summary>A second window of the app would take the pipe of the first one away.</summary>
    private async Task<FileStream> HoldAsync(CancellationToken stop)
    {
        var isWarned = false;
        while (true)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!isWarned) { logger.Warning(ex, "Another DAQiFi window has the access for an AI assistant."); }
                isWarned = true;
                await Task.Delay(RetryInterval, stop).ConfigureAwait(false);
            }
        }
    }

    private async Task ServeAsync(AssistantChannel channel, CancellationToken stop)
    {
        await using var _ = channel.ConfigureAwait(false);
        var isConnected = false;
        // Ends the calls of this assistant, also when it is the one that went away.
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var calls = new Dictionary<long, (CancellationTokenSource Cancel, Task Work)>();
        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(stop);
            wait.CancelAfter(TimeSpan.FromSeconds(5));
            if (await channel.ReadAsync(wait.Token).ConfigureAwait(false) is not { Kind: AssistantMessage.Hello } hello) { return; }
            var name = Clean(hello.Name);
            lock (_gate)
            {
                if (_connected is null && !stop.IsCancellationRequested) { (_connected, isConnected) = (name, true); }
            }

            if (!isConnected)
            {
                await channel.WriteAsync(new AssistantMessage { Kind = AssistantMessage.Refused, Error = $"Another assistant is connected to DAQiFi: {_connected}. Only one can work at a time." }, stop).ConfigureAwait(false);
                return;
            }

            host.OnConnected(name);
            await channel.WriteAsync(new AssistantMessage { Kind = AssistantMessage.Welcome }, stop).ConfigureAwait(false);
            while (await channel.ReadAsync(stop).ConfigureAwait(false) is { } message)
            {
                foreach (var id in calls.Where(c => c.Value.Work.IsCompleted).Select(c => c.Key).ToList())
                {
                    calls.Remove(id, out var over);
                    over.Cancel.Dispose();
                }

                if (message is { Kind: AssistantMessage.Cancel, Id: { } cancelled } && calls.TryGetValue(cancelled, out var call)) { await call.Cancel.CancelAsync().ConfigureAwait(false); }
                if (message is not { Kind: AssistantMessage.Call, Id: { } called, Name: { } tool }) { continue; }
                var cancel = CancellationTokenSource.CreateLinkedTokenSource(ended.Token);
                calls[called] = (cancel, Task.Run(() => AnswerAsync(channel, called, tool, message.Value, cancel.Token), CancellationToken.None));
            }
        }
        catch (OperationCanceledException)
        {
            // The access is off, or no hello came.
        }
        finally
        {
            await ended.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(calls.Values.Select(c => c.Work)).ConfigureAwait(false);
            if (isConnected)
            {
                host.OnDisconnected();
                lock (_gate) { _connected = null; }
            }
        }
    }

    private async Task AnswerAsync(AssistantChannel channel, long id, string tool, JsonElement? arguments, CancellationToken cancellationToken)
    {
        var answer = new AssistantMessage { Kind = AssistantMessage.Result, Id = id };
        try
        {
            answer = answer with { Value = await host.CallAsync(tool, arguments ?? default, cancellationToken).ConfigureAwait(false) };
        }
        catch (AssistantRefusal refusal)
        {
            answer = answer with { Error = refusal.Message };
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            logger.Error(ex, $"The tool {tool} of the AI assistant failed.");
            answer = answer with { Error = "DAQiFi could not do this because of an error. The log of the app has the details." };
        }

        await channel.WriteAsync(answer, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>The name shows in the window, so it is short and has one line.</summary>
    private static string Clean(string? name)
    {
        var text = new string([.. (name ?? string.Empty).Where(c => !char.IsControl(c)).Take(40)]).Trim();
        return text.Length == 0 ? "An assistant" : text;
    }

    public void Dispose() => _stop.Cancel();
}

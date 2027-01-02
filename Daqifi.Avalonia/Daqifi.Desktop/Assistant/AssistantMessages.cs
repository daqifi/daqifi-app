using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Daqifi.Desktop.Assistant;

/// <summary>
/// One line of JSON between the running app and the small program that an AI assistant starts
/// (<c>DAQiFi --assistant</c>). The program sends "hello", "call" and "cancel". The app sends "welcome",
/// "refused" and "result". A field that is null is not in the line.
/// </summary>
internal sealed record AssistantMessage
{
    public const string Hello = "hello", Call = "call", Cancel = "cancel", Welcome = "welcome", Refused = "refused", Result = "result";

    public required string Kind { get; init; }

    /// <summary>The call that this line is about.</summary>
    public long? Id { get; init; }

    /// <summary>The name of the assistant in a hello, or of the tool in a call.</summary>
    public string? Name { get; init; }

    /// <summary>The arguments of the call, or what the tool found.</summary>
    public JsonElement? Value { get; init; }

    /// <summary>Why it was refused, in words for the assistant.</summary>
    public string? Error { get; init; }
}

/// <summary>Reads and writes <see cref="AssistantMessage"/> on a stream. Two writers can use it at one time.</summary>
internal sealed class AssistantChannel(Stream stream) : IAsyncDisposable
{
    private readonly StreamReader _reader = new(stream, new UTF8Encoding(false), false, 4096, leaveOpen: true);
    private readonly SemaphoreSlim _writing = new(1, 1);

    /// <summary>The next message, or null when the other side is gone or writes something else.</summary>
    public async Task<AssistantMessage?> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line
                ? JsonSerializer.Deserialize(line, AssistantJson.Default.AssistantMessage)
                : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>False when the other side is gone.</summary>
    public async Task<bool> WriteAsync(AssistantMessage message, CancellationToken cancellationToken)
    {
        // The JSON has no line break in it: the serializer escapes those in a text.
        var line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message, AssistantJson.Default.AssistantMessage) + "\n");
        await _writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(line, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return false;
        }
        finally
        {
            _writing.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await stream.DisposeAsync().ConfigureAwait(false); }
        catch (IOException) { /* The other side is gone. */ }
    }
}

/// <summary>A tool that did not do what the assistant asked for. The message tells the assistant why, and what it can do.</summary>
internal sealed class AssistantRefusal(string message) : Exception(message);

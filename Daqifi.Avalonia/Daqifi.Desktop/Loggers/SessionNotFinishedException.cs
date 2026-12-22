// Downstream addition — no upstream counterpart, so no `// @port:` marker.

namespace Daqifi.Desktop.Logger;

/// <summary>
/// Thrown by <see cref="SessionDataRepository.DeleteSession"/> when the recording has no saved end and
/// another window is open, which can still record into it. Nothing was deleted. An expected condition,
/// not a fault, so callers do not report it as an error.
/// </summary>
public sealed class SessionNotFinishedException : Exception
{
    public SessionNotFinishedException(int sessionId)
        : base($"Session {sessionId} is not finished and another window can still record it, so nothing was deleted.")
    {
    }
}

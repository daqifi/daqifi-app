namespace Daqifi.Desktop.Logger;

/// <summary>
/// The database takes no samples for some time, so they are only in memory. Without this the graph and the sample
/// count went on, and only the text log knew it: after a night, the recording was not there.
/// </summary>
/// <param name="Since">When the first write that failed began.</param>
/// <param name="Cause">The last failure.</param>
internal sealed record SavingFault(DateTime Since, Exception Cause)
{
    /// <summary>A lock of some seconds, for example by a virus scanner, ends by itself and needs no message.</summary>
    internal static readonly TimeSpan TellAfter = TimeSpan.FromSeconds(10);
}

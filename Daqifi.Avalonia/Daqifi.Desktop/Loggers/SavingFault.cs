using Daqifi.Desktop.ViewModels;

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

    /// <summary>What the user reads.</summary>
    /// <param name="onPhone">The text then names the phone, not a computer.</param>
    internal string Describe(bool onPhone)
    {
        var reason = SdCardFailureClassifier.ClassifyLocalStorageFault(Cause, onPhone)?.StatusMessage
            ?? (onPhone ? "The app could not write to its database on this phone." : "The app could not write to its database on this computer.");
        var check = onPhone
            ? "Make sure that the phone has free storage."
            : "Make sure that the disk has free space and is connected, and that no other program has the app's database open.";
        return $"Nothing has been saved since {Since:T}. {reason} ({Cause.Message.TrimEnd('.')}.) "
            + $"The samples since then are only in memory, and the app tries again. {check} Keep the app open until this is corrected.";
    }
}

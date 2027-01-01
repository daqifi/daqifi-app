using Daqifi.Desktop.Logger;

namespace Daqifi.Desktop.ViewModels;

/// <summary>What the user reads of a <see cref="SavingFault"/>, on the desktop and on the phone.</summary>
internal static class SavingFaultText
{
    /// <param name="onPhone">The text then names the phone, not a computer.</param>
    internal static string Describe(SavingFault fault, bool onPhone)
    {
        var reason = SdCardFailureClassifier.ClassifyLocalStorageFault(fault.Cause, onPhone)?.StatusMessage
            ?? (onPhone ? "The app could not write to its database on this phone." : "The app could not write to its database on this computer.");
        var check = onPhone
            ? "Make sure that the phone has free storage."
            : "Make sure that the disk has free space and is connected, and that no other program has the app's database open.";
        return $"Nothing has been saved since {fault.Since:T}. {reason} ({fault.Cause.Message.TrimEnd('.')}.) "
            + $"The samples since then are only in memory, and the app tries again. {check} Keep the app open until this is corrected.";
    }
}

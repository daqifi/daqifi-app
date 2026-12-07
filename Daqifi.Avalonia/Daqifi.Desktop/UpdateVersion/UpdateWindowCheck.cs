using Daqifi.Desktop.Common.Loggers;

namespace Daqifi.Desktop.UpdateVersion;

/// <summary>A window of this process, as the update's window check sees it (#769).</summary>
/// <param name="Type">The window's class name, for the log.</param>
/// <param name="Title">The window's title.</param>
/// <param name="IsMain">True for the main window. The restart is expected to close it.</param>
/// <param name="IsVisible">False for a window that is hidden but not closed.</param>
/// <param name="IsClosing">
/// True for a window that is closed or closing but is still in the app's window list. Avalonia
/// removes a window from that list only after its Closed event, and a dialog gives its answer in
/// that event. So the update's own question is still in the list when its OK arrives.
/// </param>
/// <param name="Owner">The class name of the window's owner, or <c>null</c>.</param>
internal sealed record OpenWindow(string Type, string? Title, bool IsMain, bool IsVisible, bool IsClosing, string? Owner)
{
    /// <summary>
    /// True when a restart would close this window under the user. The user cannot close a window
    /// that they cannot see, or that is already closing, so those windows do not hold the restart.
    /// </summary>
    public bool HoldsUpdate => !IsMain && IsVisible && !IsClosing;

    public override string ToString() =>
        $"{Type} \"{Title}\" (visible: {IsVisible}, closing: {IsClosing}, owner: {Owner ?? "none"})";
}

/// <summary>
/// Finds the window, other than the main window, that holds an app update's restart (#769). Each
/// change in the set of other windows goes to the log, with the windows that hold the restart and
/// the windows that do not, so a report of a held restart names the window.
/// </summary>
/// <param name="windows">The windows of this process now.</param>
/// <param name="logger">Where each change in the other windows is recorded.</param>
internal sealed class UpdateWindowCheck(Func<IReadOnlyList<OpenWindow>> windows, IAppLogger logger)
{
    // What was logged last, so that the update's watch, which looks every 2 s, logs a change once.
    private string? _logged;

    /// <summary>The first window that holds the restart, or <c>null</c> when none does.</summary>
    public OpenWindow? FindHolding()
    {
        var others = windows().Where(w => !w.IsMain).ToList();
        var holding = others.FirstOrDefault(w => w.HoldsUpdate);

        var described = others.Count == 0
            ? null
            : "App update window check: holding the restart: "
              + Describe(others.Where(w => w.HoldsUpdate))
              + "; ignored: " + Describe(others.Where(w => !w.HoldsUpdate));
        if (described != _logged)
        {
            _logged = described;
            if (described is not null) { logger.Information(described); }
        }

        return holding;
    }

    private static string Describe(IEnumerable<OpenWindow> windows)
    {
        var text = string.Join(", ", windows);
        return text.Length == 0 ? "none" : text;
    }
}

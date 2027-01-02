using Tmds.DBus.Protocol;

namespace Daqifi.Avalonia;

/// <summary>
/// Asks the Linux desktop not to suspend the computer. The desktop drops the request when the connection
/// that made it closes, so a crash of the app can't keep the computer awake.
/// </summary>
/// <remarks>
/// Only the one thread behind <see cref="Services.PlatformKeepAwake"/> calls this. A lock of
/// systemd (<c>systemd-inhibit</c>) is not enough: many versions of it ignore a lock of the same user.
/// </remarks>
internal sealed class LinuxSleep
{
    private const uint SUSPEND = 4;
    private const string APP = "DAQiFi";
    private const string REASON = "A device streams, or the app reads or writes data";
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(10);

    private DBusConnection? _request;

    /// <exception cref="InvalidOperationException">No desktop here takes the request.</exception>
    public void Set(bool keepAwake)
    {
        _request?.Dispose();
        _request = null;
        if (!keepAwake) { return; }

        var bus = new DBusConnection(DBusAddress.Session ?? throw new InvalidOperationException("There is no D-Bus session."));
        try
        {
            AskAsync(bus).WaitAsync(AnswerLimit).GetAwaiter().GetResult();
            _request = bus;
        }
        finally
        {
            if (_request is null) { bus.Dispose(); }
        }
    }

    private static async Task AskAsync(DBusConnection bus)
    {
        await bus.ConnectAsync().ConfigureAwait(false);
        try
        {
            await bus.CallMethodAsync(ToGnome(bus)).ConfigureAwait(false);
        }
        catch (DBusErrorReplyException gnome)
        {
            try
            {
                await bus.CallMethodAsync(ToOthers(bus)).ConfigureAwait(false);
            }
            catch (DBusErrorReplyException others)
            {
                throw new InvalidOperationException($"No desktop took the request: {gnome.Message} {others.Message}");
            }
        }
    }

    /// <summary>GNOME, Cinnamon and MATE.</summary>
    private static MessageBuffer ToGnome(DBusConnection bus)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader("org.gnome.SessionManager", "/org/gnome/SessionManager",
            "org.gnome.SessionManager", "Inhibit", "susu");
        writer.WriteString(APP);
        writer.WriteUInt32(0); // no window
        writer.WriteString(REASON);
        writer.WriteUInt32(SUSPEND);
        return writer.CreateMessage();
    }

    /// <summary>KDE Plasma and Xfce.</summary>
    private static MessageBuffer ToOthers(DBusConnection bus)
    {
        using var writer = bus.GetMessageWriter();
        writer.WriteMethodCallHeader("org.freedesktop.PowerManagement", "/org/freedesktop/PowerManagement/Inhibit",
            "org.freedesktop.PowerManagement.Inhibit", "Inhibit", "ss");
        writer.WriteString(APP);
        writer.WriteString(REASON);
        return writer.CreateMessage();
    }
}

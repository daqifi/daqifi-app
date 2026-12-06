namespace Daqifi.Desktop.Device.SerialDevice;

/// <summary>
/// Thrown when a USB connect stops because another program has the serial port open (#885).
/// </summary>
/// <remarks>
/// An <see cref="UnauthorizedAccessException"/>, because that is what the open itself throws on
/// Windows for the same condition, and the connect's failure logging already treats that as a
/// user condition rather than an app bug. The message is written for the user.
/// </remarks>
public sealed class SerialPortInUseException : UnauthorizedAccessException
{
    /// <summary>Creates the exception for <paramref name="portName"/> and the programs that hold it.</summary>
    public SerialPortInUseException(string portName, IReadOnlyList<string> holderNames)
        : base(Describe(holderNames))
    {
        PortName = portName;
        HolderNames = holderNames;
    }

    /// <summary>The port the app did not open.</summary>
    public string PortName { get; }

    /// <summary>The names of the programs that have the port open.</summary>
    public IReadOnlyList<string> HolderNames { get; }

    private static string Describe(IReadOnlyList<string> names) => names.Count switch
    {
        0 => "Another program has this port open. Close it, then connect again.",
        1 => $"{names[0]} has this port open. Close it, then connect again.",
        _ => $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]} have this port open. " +
             "Close them, then connect again.",
    };
}

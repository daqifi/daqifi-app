using System.Xml.Linq;
using Daqifi.Desktop.Common;
using Daqifi.Desktop.Common.Loggers;
using Daqifi.Desktop.Helpers;

namespace Daqifi.Desktop.Models;

/// <summary>
/// Remembers the IP address and the COM port that last connected from the connection dialog's
/// Manual WiFi and Manual USB tabs, so the next time the dialog opens — in this run or a later one —
/// the user does not have to type them again.
/// </summary>
/// <remarks>
/// A small XML file in the app's data directory, so <c>DAQIFI_DATA_DIR</c> moves it with everything
/// else. Kept out of <see cref="DaqifiSettings"/> on purpose: these are a convenience, not settings,
/// and nothing else reads them. Best effort: a file that cannot be read or written only costs the
/// pre-fill.
/// </remarks>
public sealed class ManualConnectionMemory(string path)
{
    private const string IpAddressElement = "IpAddress";
    private const string PortNameElement = "PortName";

    /// <summary>The file the app itself uses.</summary>
    public static ManualConnectionMemory Default { get; } =
        new(Path.Combine(AppDataPaths.DataDirectory, "ManualConnection.xml"));

    /// <summary>The last IP address or host name that connected, or <c>null</c>.</summary>
    public string? IpAddress => Read(IpAddressElement);

    /// <summary>The last COM port that connected, or <c>null</c>.</summary>
    public string? PortName => Read(PortNameElement);

    /// <summary>Records <paramref name="ipAddress"/> as the last manual WiFi entry that connected.</summary>
    public void RememberIpAddress(string ipAddress) => Write(IpAddressElement, ipAddress);

    /// <summary>Records <paramref name="portName"/> as the last manual USB entry that connected.</summary>
    public void RememberPortName(string portName) => Write(PortNameElement, portName);

    private string? Read(string element)
    {
        try
        {
            if (!File.Exists(path)) { return null; }
            var value = XDocument.Load(path).Root?.Element(element)?.Value;
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, $"Could not read the remembered manual connection from {path}.");
            return null;
        }
    }

    private void Write(string element, string value)
    {
        try
        {
            // Held across the read of the other entry and the write, so two copies of the app that
            // remember an address and a port at the same moment cannot each drop the other's value.
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var held = AppDataFile.HoldWriteLock(path);

            var root = new XElement("ManualConnection");
            foreach (var name in new[] { IpAddressElement, PortNameElement })
            {
                var entry = name == element ? value : Read(name);
                if (entry != null) { root.Add(new XElement(name, entry)); }
            }

            AppDataFile.WriteAtomically(path, temporaryPath => new XDocument(root).Save(temporaryPath));
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warning(ex, $"Could not remember the manual connection in {path}.");
        }
    }
}

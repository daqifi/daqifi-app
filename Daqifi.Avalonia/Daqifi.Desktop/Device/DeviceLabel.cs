namespace Daqifi.Desktop.Device;

/// <summary>
/// The label of a device in its two pieces: the name, and the part of the serial that tells the
/// device apart from another one with the same name. <see cref="DeviceLabels"/> makes them, so no
/// view has to find the serial in a text. <c>DeviceNameText</c> shows them, and can cut the name
/// but not the serial (#1429).
/// </summary>
/// <param name="Name">The friendly name, or the device type and the end of the serial.</param>
/// <param name="Serial">"(E898)", or the full serial in parentheses, or empty when the name is enough.</param>
/// <param name="ShortSerial">
/// The part of a full serial that differs, "(…0001…)", for a line that has no room for all of it.
/// Empty when <paramref name="Serial"/> is short, or when no such part is known.
/// </param>
public readonly record struct DeviceLabel(string Name, string Serial = "", string ShortSerial = "")
{
    /// <summary>The label as one text: "Kiln rig (E898)".</summary>
    public string Text => string.IsNullOrEmpty(Serial) ? Name : $"{Name} {Serial}";

    /// <summary>A label that is a name only.</summary>
    public static implicit operator DeviceLabel(string name) => new(name);

    /// <inheritdoc />
    public override string ToString() => Text;
}

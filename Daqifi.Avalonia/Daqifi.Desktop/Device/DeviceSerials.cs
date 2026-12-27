// Avalonia-only: no upstream counterpart, so no @port marker.

using System;
using System.Diagnostics.CodeAnalysis;
using Daqifi.Core.Device;

namespace Daqifi.Desktop.Device;

/// <summary>
/// The one rule for "do these two serial numbers name the same device?" (issue #339), and the one
/// rule for how a serial number is shown to the user (issue #493).
/// </summary>
/// <remarks>
/// <para>
/// The serial is the identity key for notification de-duplication, for matching a saved profile
/// entry to a connected board, and for deciding whether the device a drawer is open on is still
/// there. Before this helper each of those sites spelled the comparison out for itself, and they
/// disagreed: <c>FirmwareUpdateCoordinator</c> used <c>==</c> (ordinal) while the newer
/// <c>DaqifiViewModel</c> notification code used <see cref="StringComparison.OrdinalIgnoreCase"/>,
/// so the same question resolved differently depending on which file asked it. A bare
/// <c>OrdinalIgnoreCase</c> repeated at each site would be the same latent inconsistency, one
/// convention later; the point of a named helper is that the next site cannot drift.
/// </para>
/// <para>
/// <see cref="StringComparison.OrdinalIgnoreCase"/> is the rule because serials printed on hardware
/// labels are not reliably cased, and because case-folding can only ever collapse two serials that
/// differ in case alone — never two genuinely distinct devices, whose serials differ in some
/// character that is not a case variant of the other's. Erring that way is also the safe direction
/// here: a missed match shows the owner a duplicate notice, while a wrong match would hide one.
/// </para>
/// <para>
/// This decides the comparison only, not whether a serial identifies a device at all. Whether a
/// null or blank serial should take part is a separate question each caller already answers for
/// itself — a notification with no serial is the app-update notice, not an unidentified device —
/// so callers keep their own null/blank guards and this never introduces one.
/// </para>
/// <para>
/// Case is not the only axis a serial can vary on: one board's serial has a decimal rendering
/// (what Core's protobuf and discovery paths put in <c>IStreamingDevice.DeviceSerialNo</c>, and so
/// what every connected device, saved profile and live-logged session holds) and a hex rendering
/// (what <c>*IDN?</c>, the capability document and the header of an SD-card log report, and —
/// since #493 — what the app shows for a live device and a profile). The text alone cannot always tell
/// the two apart: a 16-digit hex serial made only of digits is also a valid decimal number, so
/// <c>0000000000000400</c> (stored serial <c>1024</c>) also reads as decimal <c>400</c>. Core's
/// <c>DeviceIdentity.Matches</c> resolves that by reading decimal first, which rejects board
/// <c>1024</c> and accepts board <c>400</c>. So the format comes from where the value came from,
/// never from its text, and <see cref="SameDevice"/> compares two stored serials and never reads
/// hex. The one place a person can put a hex serial copied off the screen is the profiles file, and
/// there the format comes from the element: <c>&lt;DeviceSerialHex&gt;</c> is read as hex only,
/// through Core's <see cref="DeviceIdentity.TryParseSerialHex"/>, and <c>&lt;DeviceSerialNo&gt;</c>
/// as decimal only (issue #553). Core's <see cref="DeviceIdentity.FormatSerialHex"/> writes the hex
/// form (daqifi-core#1104).
/// </para>
/// <para>
/// Logged Data uses the same display rule since issue #836. Core 2.0 stores the serial of an
/// SD-card import as the decimal a live session stores, and <see cref="ToDisplay"/> shows the padded
/// hex text that an import from before Core 2.0 stored unchanged. <c>LoggedDataSerialTextTests</c>
/// pins both.
/// </para>
/// <para>
/// This class does not change any stored value. The serial is part of the SQLite key for session
/// device metadata and is what saved profiles hold, so changing it would orphan existing data.
/// Only the rendering changes, through <see cref="ToDisplay"/>, at the point a serial is shown.
/// </para>
/// </remarks>
public static class DeviceSerials
{
    /// <summary>
    /// Width of the hex serial the firmware prints in the third <c>*IDN?</c> field
    /// (<c>"%016llX"</c>), which is also the width <see cref="DeviceIdentity.FormatSerialHex"/> writes.
    /// </summary>
    private const int HexWidth = 16;

    /// <summary>
    /// What an import stores for a log that states no serial, and for a CSV export of one device, which
    /// states none. It is a key: the rate of the session, and so the breaks at a gap, are found by it, and
    /// an empty serial has no rate. A person must not see it.
    /// </summary>
    internal const string NotStated = "Unknown";

    /// <summary>
    /// Whether a stored serial names one device. Two sessions with <see cref="NotStated"/> can be of two
    /// devices, and a label must not show it as a serial (#1431).
    /// </summary>
    public static bool NamesADevice([NotNullWhen(true)] string? serial) =>
        !string.IsNullOrWhiteSpace(serial) && !string.Equals(serial, NotStated, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether two STORED serial numbers name the same device.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every caller compares two values the app stored itself — a connected device's serial, a
    /// notification's, a saved profile entry's — and each one is the base-10 text of one
    /// <c>ulong</c>, which has exactly one spelling. So equal text is the whole test, and neither
    /// side is ever read as hex: hex text in a stored field (for example a serial copied off the
    /// screen into a profile's <c>&lt;DeviceSerialNo&gt;</c>) matches no board by serial, rather than
    /// the board its digits spell in decimal. The hex form goes in <c>&lt;DeviceSerialHex&gt;</c>,
    /// which the profiles reader turns into the stored decimal before any comparison (issue #553).
    /// </para>
    /// <para>
    /// Null-safe in both arguments — this is <see cref="string.Equals(string?, string?, StringComparison)"/>,
    /// the static overload, so neither side is dereferenced and two nulls compare equal exactly as
    /// <c>==</c> did. Callers that must not treat a missing serial as an identity guard for that
    /// themselves, as they did before.
    /// </para>
    /// </remarks>
    public static bool SameDevice(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The serial as the user sees it: the 16-digit upper-case hex form that <c>*IDN?</c> reports
    /// (issue #493).
    /// </summary>
    /// <remarks>
    /// A decimal serial as Core writes one — the form of every serial Core reads from a connected
    /// device — is converted by Core's <see cref="DeviceIdentity.FormatSerialHex"/>. Anything else (a
    /// USB descriptor string, a placeholder such as "Unknown", a test fixture) is returned unchanged.
    /// Null becomes the empty string, so a binding shows a blank cell rather than nothing at all.
    /// <para>
    /// One digit-only form is hex already: 16 characters with a leading zero, as the firmware writes
    /// an SD log's header serial (<c>"%016llX"</c>). A session imported before Core 2.0 stored that
    /// text (<c>0000000000000400</c>). Core writes a decimal serial with no leading zero, so this form
    /// is never a decimal serial, and it is shown in upper case and otherwise unchanged (issue #836
    /// review).
    /// </para>
    /// </remarks>
    /// <param name="serial">The stored serial, normally decimal.</param>
    /// <returns>The display form of <paramref name="serial"/>.</returns>
    public static string ToDisplay(string? serial) =>
        DeviceIdentity.FormatSerialHex(serial)
        ?? (serial is { Length: HexWidth } && serial[0] == '0' && serial.All(Uri.IsHexDigit)
            ? serial.ToUpperInvariant()
            : serial ?? string.Empty);
}

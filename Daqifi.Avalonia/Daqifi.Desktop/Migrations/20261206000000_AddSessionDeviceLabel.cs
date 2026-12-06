// Downstream addition (#836) — no upstream counterpart, so no `// @port:` marker.

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Daqifi.Desktop.Migrations;

/// <summary>
/// Adds <c>SessionDeviceMetadata.DeviceLabel</c>: the device's short label when the session started
/// (<see cref="Daqifi.Desktop.Logger.SessionDeviceMetadata.DeviceLabel"/>). Logged Data shows it, so
/// a WiFi recording or a renamed board keeps the name the live screens showed.
/// </summary>
/// <remarks>
/// Nullable and with no default: an existing session has no stored label, and Logged Data makes one
/// from the stored name and serial. An older build that writes this table does not know the column
/// and leaves it null, which reads the same way.
/// </remarks>
public partial class AddSessionDeviceLabel : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "DeviceLabel",
            table: "SessionDeviceMetadata",
            type: "TEXT",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "DeviceLabel",
            table: "SessionDeviceMetadata");
    }
}

// Downstream addition (#805) — no upstream counterpart, so no `// @port:` marker.

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Daqifi.Desktop.Migrations;

/// <summary>
/// Adds <c>SessionDeviceMetadata.Channels</c>: each recorded channel's name, input and scaling, as
/// JSON (<see cref="Daqifi.Desktop.Logger.SessionDeviceMetadata.Channels"/>). The CSV export reads
/// it to write <c>Light sensor [AI5] (V)</c> instead of only the name.
/// </summary>
/// <remarks>
/// Nullable and with no default: an existing session has no record of its inputs, and the export
/// labels its columns by name only. An older build that writes this table does not know the column
/// and leaves it null, which reads the same way.
/// </remarks>
public partial class AddSessionDeviceChannels : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Channels",
            table: "SessionDeviceMetadata",
            type: "TEXT",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "Channels",
            table: "SessionDeviceMetadata");
    }
}

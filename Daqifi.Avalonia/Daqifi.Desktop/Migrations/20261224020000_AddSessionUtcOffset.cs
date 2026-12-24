// Downstream addition — no upstream counterpart, so no `// @port:` marker.

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Daqifi.Desktop.Migrations;

/// <summary>
/// Adds <c>Sessions.UtcOffsetMinutes</c>: the difference between the clock of a recording and UTC
/// (<see cref="Daqifi.Desktop.Logger.LoggingSession.UtcOffsetMinutes"/>).
/// </summary>
/// <remarks>Nullable: the offset of an existing session is not known, and its exports stay as they were.</remarks>
public partial class AddSessionUtcOffset : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<int>(name: "UtcOffsetMinutes", table: "Sessions", type: "INTEGER", nullable: true);

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "UtcOffsetMinutes", table: "Sessions");
}

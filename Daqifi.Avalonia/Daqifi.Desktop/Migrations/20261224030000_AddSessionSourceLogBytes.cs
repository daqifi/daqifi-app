// Downstream addition (#1286) — no upstream counterpart, so no `// @port:` marker.

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Daqifi.Desktop.Migrations;

/// <summary>
/// Adds <c>Sessions.SourceLogBytes</c>: the size of the log that a session was imported from
/// (<see cref="Daqifi.Desktop.Logger.LoggingSession.SourceLogBytes"/>).
/// </summary>
/// <remarks>Nullable: the size of the log of an existing session is not known, and such a session marks no log as imported.</remarks>
public partial class AddSessionSourceLogBytes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<long>(name: "SourceLogBytes", table: "Sessions", type: "INTEGER", nullable: true);

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "SourceLogBytes", table: "Sessions");
}

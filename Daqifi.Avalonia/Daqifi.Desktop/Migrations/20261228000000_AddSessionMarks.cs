// Downstream addition — no upstream counterpart, so no `// @port:` marker.

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Daqifi.Desktop.Migrations;

/// <summary>
/// Adds <c>Sessions.Marks</c>: the moments that the user marked in a recording
/// (<see cref="Daqifi.Desktop.Logger.LoggingSession.Marks"/>).
/// </summary>
/// <remarks>Nullable, and one text for each session: an earlier version of the app does not ask for it, and a delete of a session needs nothing more.</remarks>
public partial class AddSessionMarks : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string>(name: "Marks", table: "Sessions", type: "TEXT", nullable: true);

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "Marks", table: "Sessions");
}

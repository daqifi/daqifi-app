// Downstream addition (#662) — no upstream counterpart, so no `// @port:` marker.

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Daqifi.Desktop.Migrations;

/// <summary>
/// Adds <c>Sessions.GapCount</c> and <c>Sessions.MissingSeconds</c>: the gaps in the data of a recording
/// (<see cref="Daqifi.Desktop.Logger.LoggingSession.GapCount"/>).
/// </summary>
/// <remarks>
/// Nullable and with no default: nobody counted the gaps of an existing session, and 0 would say that it has none.
/// An older build that writes this table does not know the columns and leaves them null.
/// </remarks>
public partial class AddSessionGaps : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(name: "GapCount", table: "Sessions", type: "INTEGER", nullable: true);
        migrationBuilder.AddColumn<double>(name: "MissingSeconds", table: "Sessions", type: "REAL", nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "GapCount", table: "Sessions");
        migrationBuilder.DropColumn(name: "MissingSeconds", table: "Sessions");
    }
}

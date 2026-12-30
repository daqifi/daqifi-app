using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Daqifi.Desktop.Migrations;

/// <summary>
/// Adds <c>Sessions.PartialSourceLogPath</c>: the log on an SD card that a session has only a part of
/// (<see cref="Daqifi.Desktop.Logger.LoggingSession.PartialSourceLogPath"/>).
/// </summary>
/// <remarks>Nullable: an earlier version of the app does not ask for it, and imports such a log again as before.</remarks>
public partial class AddSessionPartialSourceLogPath : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string>(name: "PartialSourceLogPath", table: "Sessions", type: "TEXT", nullable: true);

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "PartialSourceLogPath", table: "Sessions");
}

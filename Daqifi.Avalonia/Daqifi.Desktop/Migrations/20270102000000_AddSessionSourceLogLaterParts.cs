using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Daqifi.Desktop.Migrations;

/// <summary>
/// Adds <c>Sessions.SourceLogLaterParts</c>: the later logs of a split recording that one session holds
/// (<see cref="Daqifi.Desktop.Logger.LoggingSession.SourceLogLaterParts"/>).
/// </summary>
/// <remarks>Nullable: an earlier version of the app does not ask for it, and imports a later log on its own as before.</remarks>
public partial class AddSessionSourceLogLaterParts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string>(name: "SourceLogLaterParts", table: "Sessions", type: "TEXT", nullable: true);

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "SourceLogLaterParts", table: "Sessions");
}

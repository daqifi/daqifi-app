// Downstream addition (#1209) — no upstream counterpart, so no `// @port:` marker.

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Daqifi.Desktop.Migrations;

/// <summary>
/// Adds <c>Sessions.SourceDeviceSerial</c> and <c>Sessions.SourceLogPath</c>: the log on an SD card that a
/// session was imported from (<see cref="Daqifi.Desktop.Logger.LoggingSession.SourceLogPath"/>).
/// </summary>
/// <remarks>
/// Nullable: the log of an existing session is not known, and a session with no log is never replaced.
/// </remarks>
public partial class AddSessionSource : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "SourceDeviceSerial", table: "Sessions", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<string>(name: "SourceLogPath", table: "Sessions", type: "TEXT", nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "SourceDeviceSerial", table: "Sessions");
        migrationBuilder.DropColumn(name: "SourceLogPath", table: "Sessions");
    }
}

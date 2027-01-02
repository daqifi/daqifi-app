using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Daqifi.Desktop.Migrations;

/// <summary>
/// Adds <c>Sessions.TestEndedEarly</c>: why the test that made a recording ended before its time
/// (<see cref="Daqifi.Desktop.Logger.LoggingSession.TestEndedEarly"/>).
/// </summary>
/// <remarks>Nullable: an earlier version of the app does not ask for it, and has no tests that end early.</remarks>
public partial class AddSessionTestEndedEarly : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string>(name: "TestEndedEarly", table: "Sessions", type: "TEXT", nullable: true);

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "TestEndedEarly", table: "Sessions");
}

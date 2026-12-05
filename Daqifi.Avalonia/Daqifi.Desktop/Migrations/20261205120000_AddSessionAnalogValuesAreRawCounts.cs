// Downstream addition (#801) — no upstream counterpart, so no `// @port:` marker.

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Daqifi.Desktop.Migrations;

/// <summary>
/// Adds <c>Sessions.AnalogValuesAreRawCounts</c>: true when a session's analog values are raw ADC
/// counts, not volts (<see cref="Daqifi.Desktop.Logger.LoggingSession.AnalogValuesAreRawCounts"/>).
/// </summary>
/// <remarks>
/// Non-nullable with a zero default, so every row already in the database reads as volts, which is
/// what the app has always shown for it. Nothing recorded which earlier imports had no calibration,
/// so they are not found again here. A row that an older build inserts gets the default too. This is
/// an <c>ALTER TABLE ... ADD COLUMN</c>: EF does not rebuild the table, so the RecordingId trigger
/// stays.
/// </remarks>
public partial class AddSessionAnalogValuesAreRawCounts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "AnalogValuesAreRawCounts",
            table: "Sessions",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "AnalogValuesAreRawCounts",
            table: "Sessions");
    }
}

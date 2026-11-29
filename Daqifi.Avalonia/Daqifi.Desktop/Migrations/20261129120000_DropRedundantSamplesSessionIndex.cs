// Downstream addition — no upstream counterpart, so no `// @port:` marker. Upstream dropped the same
// index inside its own DropChannelTable migration (daqifi-desktop#691); DropChannelTable here left
// that part out on purpose (see its remarks).

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Daqifi.Desktop.Migrations;

/// <summary>
/// Drops <c>IX_Samples_LoggingSessionID</c>, the single-column index that
/// <see cref="InitialSQLiteMigration"/> created on <c>Samples.LoggingSessionID</c>.
/// </summary>
/// <remarks>
/// <para><b>Why it can go.</b> <see cref="AddSamplesSessionTimeIndex"/> added the composite index
/// <c>IX_Samples_LoggingSessionID_TimestampTicks</c>. Its first column is <c>LoggingSessionID</c>, so
/// SQLite can use it for every lookup by session that the single-column index served: the reads,
/// the counts, the deletes, and the foreign-key cascade from <c>Sessions</c>. The model has not
/// declared the single-column index since then (EF does not add a foreign-key index that another
/// index already covers), so a database made by <c>EnsureCreated()</c> never had it.</para>
/// <para><b>Why it should go.</b> SQLite updates every index on each insert. The logger writes
/// samples all the time, so this index costs time on each batch and space in the file, and no query
/// gets a benefit from it.</para>
/// <para><b>Shapes it has to survive.</b> <c>IF EXISTS</c>, so a database that does not have the
/// index (made by <c>EnsureCreated()</c> and then given a migration history by
/// <c>DatabaseMigrator</c>, or changed by hand) migrates without an error. A second run, after an
/// interrupted migration, does nothing for the same reason.</para>
/// </remarks>
public partial class DropRedundantSamplesSessionIndex : Migration
{
    /// <summary>The index this migration drops, as <see cref="InitialSQLiteMigration"/> named it.</summary>
    internal const string IndexName = "IX_Samples_LoggingSessionID";

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Raw SQL rather than migrationBuilder.DropIndex: DropIndex emits an unguarded DROP INDEX,
        // which fails on a database that does not have the index.
        migrationBuilder.Sql($"DROP INDEX IF EXISTS \"{IndexName}\";");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // The shape InitialSQLiteMigration made, so an older build finds the schema it expects.
        migrationBuilder.CreateIndex(
            name: IndexName,
            table: "Samples",
            column: "LoggingSessionID");
    }
}

using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Daqifi.Avalonia.Tests.Loggers;

/// <summary>
/// The newest migration describes the same model as the snapshot. The EF tools write the snapshot again from that
/// model when a later migration is removed, so a column that it leaves out is then lost from the snapshot.
/// </summary>
public sealed class NewestMigrationModelTests
{
    [Fact]
    public void The_newest_migration_has_the_columns_of_the_snapshot()
    {
        var options = new DbContextOptionsBuilder<LoggingContext>().UseSqlite("Data Source=:memory:").Options;
        using var context = new LoggingContext(options);
        var migrations = context.GetService<IMigrationsAssembly>();
        var newest = migrations.CreateMigration(migrations.Migrations.Last().Value, context.Database.ProviderName!);

        Assert.Equal(Columns(migrations.ModelSnapshot!.Model), Columns(newest.TargetModel));
    }

    private static string[] Columns(IModel model) =>
        [.. model.GetEntityTypes()
            .SelectMany(entity => entity.GetProperties(), (entity, property) =>
                $"{entity.Name}.{property.Name}: {property.ClrType}, {property.GetColumnType()}, nullable {property.IsNullable}")
            .Order(StringComparer.Ordinal)];
}

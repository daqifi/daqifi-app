using Daqifi.Desktop.Logger;
using Microsoft.EntityFrameworkCore;

namespace Daqifi.Avalonia.Tests;

/// <summary>
/// For a <see cref="LoggingManager"/> whose test must not reach the database: profiles are XML, and
/// a channel subscription is in memory. It throws, so that a change of that fails the test and does
/// not quietly open a SQLite file.
/// </summary>
internal sealed class UnusedContextFactory : IDbContextFactory<LoggingContext>
{
    public LoggingContext CreateDbContext() =>
        throw new InvalidOperationException("This test must not touch the database.");
}

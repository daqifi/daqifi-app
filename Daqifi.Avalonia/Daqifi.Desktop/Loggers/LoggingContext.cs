using Daqifi.Desktop.Channel;
using Microsoft.EntityFrameworkCore;

namespace Daqifi.Desktop.Logger;

public class LoggingContext : DbContext
{
    public LoggingContext(DbContextOptions<LoggingContext> options) : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<LoggingSession>(entity =>
        {
            // The migration's trigger gives a row inserted without RecordingId one of its own (#693
            // review). Declared so EF does not read values back from an insert that a trigger changes.
            entity.ToTable("Sessions", t => t.HasTrigger(Migrations.AddSessionRecordingId.IdentityTrigger));
            entity.HasMany(c => c.DataSamples).WithOne(p => p.LoggingSession).IsRequired().OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(c => c.DeviceMetadata)
                .WithOne(m => m.LoggingSession)
                .HasForeignKey(m => m.LoggingSessionID)
                .IsRequired()
                .OnDelete(DeleteBehavior.Cascade);
            entity.Property(ls => ls.Name).IsRequired();
            // Unique, so no two recordings share an identity. Null is allowed (and SQLite lets many
            // rows hold it) for a row written without the column (#693 review).
            entity.HasIndex(ls => ls.RecordingId).IsUnique().HasDatabaseName("IX_Sessions_RecordingId");
        });

        modelBuilder.Entity<SessionDeviceMetadata>(entity =>
        {
            entity.ToTable("SessionDeviceMetadata");
            entity.HasKey(m => new { m.LoggingSessionID, m.DeviceSerialNo });
            entity.Property(m => m.DeviceSerialNo).IsRequired();
            entity.Property(m => m.DeviceName).IsRequired();
            entity.Property(m => m.SamplingFrequencyHz);
        });

        modelBuilder.Entity<DataSample>(entity =>
        {
            entity.ToTable("Samples");
            entity.HasIndex(s => new { s.LoggingSessionID, s.TimestampTicks })
                .HasDatabaseName("IX_Samples_SessionTime");
        });

        base.OnModelCreating(modelBuilder);
    }

    // The three DbSet properties below are deliberately GET-ONLY (`=> Set<T>()`), not
    // `{ get; set; }`. That keeps DbContext construction free of runtime code generation, so
    // the iOS head no longer needs its OWN code interpreted to open a database (#102).
    // Do not "tidy" it back to auto-properties.
    //
    // Why: DbContext's constructor calls DbSetInitializer.InitializeSets, which asks
    // DbSetFinder for every DbSet<T> property on the context type. DbSetFinder builds a
    // ClrPropertySetter for each one — but ONLY when the property HAS a setter:
    //
    //     select new DbSetProperty(p.Name, ..., (p.SetMethod == null) ? null : factory.Create(p))
    //         — EF Core 10.0.10, DbSetFinder.FindSetsNonCached
    //
    // ClrPropertySetterFactory builds that setter with
    // Expression.Lambda<Action<LoggingContext, IReadOnlyList<int>, DbSet<T>>>(...).Compile().
    // Under aot-only mode the lambda itself falls back to the expression *interpreter*, which
    // is fine — but handing the interpreted body back as a strongly typed delegate needs a
    // thunk for that exact signature, and there is no precompiled one, so
    // DelegateHelpers.CreateObjectArrayDelegateRefEmit reaches for Reflection.Emit and the
    // runtime kills it:
    //
    //     System.ExecutionEngineException: Attempting to JIT compile method
    //     '(wrapper dynamic-method) void object:Thunk1_LoggingContext_IReadOnlyList`1_DbSet`1
    //      (...)' while running in aot-only mode
    //
    // That threw from DbContext's CONSTRUCTOR, so every single CreateDbContext() failed:
    // App.InitializeMobile logged "Mobile database migration failed" and no DAQiFiDatabase.db
    // was ever created, and the Logged Data pane showed "Couldn't load logged sessions."
    //
    // With no setter, DbSetFinder stores a null setter, DbSetInitializer skips the property,
    // and the Reflection.Emit path is never reached. Each access resolves through the
    // context's own set cache (DbContext.Set<T>() -> IDbSetCache.GetOrAddSet), so behaviour
    // and cost are unchanged: the same cached DbSet instance an initialised auto-property
    // would have held. DbSetFinder still *discovers* the properties, so the DbSet-name
    // conventions (table naming, model discovery) are unaffected. In a build where the
    // trimmer actually runs it also drops 20 IL2xxx warnings (1248 -> 1228, measured on the
    // iOS head with the interpreter off), since three generated setters stop being roots.
    //
    // The iOS head DOES still interpret EF Core's own assemblies — its queries need more than
    // this (see the MtouchInterpreter comment in Daqifi.Avalonia.iOS.csproj) — but this class
    // is ours, and it no longer contributes a reason for that. Verified by reproducing the
    // exception above on the iPhone 17 simulator with the interpreter off, then watching it
    // go away with only this change.

    public DbSet<LoggingSession> Sessions => Set<LoggingSession>();

    public DbSet<DataSample> Samples => Set<DataSample>();

    public DbSet<SessionDeviceMetadata> SessionDeviceMetadata => Set<SessionDeviceMetadata>();
}

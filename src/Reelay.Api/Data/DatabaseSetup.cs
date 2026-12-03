using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Reelay.Api.Configuration;
using Reelay.Core.Data;

namespace Reelay.Api.Data;

public static class DatabaseSetup
{
    private static readonly string MigrationsAssembly = typeof(DatabaseSetup).Assembly.GetName().Name!;

    public static void ConfigureSqlite(DbContextOptionsBuilder options, string connectionString) =>
        options.UseSqlite(connectionString, sqlite => sqlite.MigrationsAssembly(MigrationsAssembly));

    /// <summary>IDbContextFactory (singleton) plus a scoped ReelayDbContext, and the /health database check.</summary>
    public static IServiceCollection AddReelayDatabase(this IServiceCollection services, string connectionString)
    {
        services.AddDbContextFactory<ReelayDbContext>(o => ConfigureSqlite(o, connectionString));
        services.AddHealthChecks().AddCheck<DatabaseHealthCheck>("database");
        return services;
    }

    /// <summary>Applies migrations and switches to WAL; then the settings layer can read its table.</summary>
    public static async Task MigrateDatabaseAsync(this WebApplication app)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Reelay.Database");
        await using var db = await app.Services.GetRequiredService<IDbContextFactory<ReelayDbContext>>().CreateDbContextAsync();

        EnsureDatabaseDirectory(db);
        await ApplyMigrationsAsync(db, logger);
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");

        app.Configuration.ReloadDatabaseLayer();
        foreach (var error in app.Configuration.DatabaseLayerErrors())
            logger.LogWarning("Settings from the database: {Error}", error);
        foreach (var key in app.Configuration.IgnoredDatabaseOnlyKeys())
            logger.LogWarning("{Key} is set in config.ini or the environment and ignored; set it on the settings page", key);
    }

    private static void EnsureDatabaseDirectory(ReelayDbContext db)
    {
        if (db.Database.GetDbConnection() is SqliteConnection { DataSource: { Length: > 0 } file } && file != ":memory:")
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
    }

    private static async Task ApplyMigrationsAsync(ReelayDbContext db, ILogger logger)
    {
        var pending = (await db.Database.GetPendingMigrationsAsync()).ToList();
        if (pending.Count == 0)
            return;
        logger.LogInformation("Applying {Count} database migration(s): {Migrations}", pending.Count, string.Join(", ", pending));
        await db.Database.MigrateAsync();
    }
}

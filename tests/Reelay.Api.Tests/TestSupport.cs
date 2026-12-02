using Microsoft.EntityFrameworkCore;
using Reelay.Api.Data;
using Reelay.Core.Data;

namespace Reelay.Api.Tests;

/// <summary>A temp directory removed on dispose.</summary>
public sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "reelay-api-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

public sealed class TestDbContextFactory(string connectionString) : IDbContextFactory<ReelayDbContext>
{
    public ReelayDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<ReelayDbContext>();
        DatabaseSetup.ConfigureSqlite(options, connectionString);
        return new ReelayDbContext(options.Options);
    }

    public void Migrate()
    {
        using var db = CreateDbContext();
        db.Database.Migrate();
    }
}

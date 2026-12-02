using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Reelay.Core.Data;

namespace Reelay.Api.Data;

/// <summary>Lets "dotnet ef migrations add" create the context without starting the host.</summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<ReelayDbContext>
{
    public ReelayDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<ReelayDbContext>();
        DatabaseSetup.ConfigureSqlite(options, "Data Source=design-time.db");
        return new ReelayDbContext(options.Options);
    }
}

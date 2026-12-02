using Microsoft.EntityFrameworkCore;
using Reelay.Core.Data;
using Reelay.Core.Entities;
using Reelay.Core.Security;
using Reelay.Core.Services;

namespace Reelay.Api.Configuration;

/// <summary>The only code touching the Settings table. Encrypts secrets and reloads the database configuration layer.</summary>
public sealed class SettingsStore(
    IDbContextFactory<ReelayDbContext> dbFactory,
    ISecretProtector protector,
    IConfiguration configuration,
    TimeProvider time) : ISettingsStore
{
    public async Task<IReadOnlyDictionary<string, string?>> GetOverridesAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.Settings.AsNoTracking().ToListAsync(cancellationToken);
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
            result[row.Key] = Decrypt(row.Value);
        return result;
    }

    /// <summary>Rows with values still encrypted; for UpdatedAt/UpdatedBy.</summary>
    public async Task<IReadOnlyDictionary<string, Setting>> GetRowsAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.Settings.AsNoTracking().ToListAsync(cancellationToken);
        return rows.ToDictionary(r => r.Key, StringComparer.OrdinalIgnoreCase);
    }

    public async Task SetAsync(string key, string? value, bool isSecret, string? user, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == key, cancellationToken);
            if (row is null)
            {
                row = new Setting { Key = key };
                db.Settings.Add(row);
            }

            row.Value = isSecret && !string.IsNullOrEmpty(value) ? protector.Protect(value) : value;
            row.IsSecret = isSecret;
            row.UpdatedAt = time.GetUtcNow();
            row.UpdatedBy = user;
            await db.SaveChangesAsync(cancellationToken);
        }

        configuration.ReloadDatabaseLayer();
    }

    public async Task ResetAsync(string key, CancellationToken cancellationToken)
    {
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            await db.Settings.Where(s => s.Key == key).ExecuteDeleteAsync(cancellationToken);
        }

        configuration.ReloadDatabaseLayer();
    }

    private string? Decrypt(string? value)
    {
        if (value is null || !protector.IsProtected(value))
            return value;
        try
        {
            return protector.Unprotect(value);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or FormatException)
        {
            return null;
        }
    }
}

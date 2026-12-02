using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Reelay.Api.Options;
using Reelay.Api.Security;
using Reelay.Contracts;
using Reelay.Core.Data;
using Reelay.Core.Entities;

namespace Reelay.Api.Services;

public sealed class ApiKeyService(ReelayDbContext db, IOptions<AuthOptions> auth, TimeProvider time)
{
    private const int MaxNameLength = 100;

    public async Task<IReadOnlyList<ApiKeyDto>> ListAsync(CancellationToken cancellationToken)
    {
        var keys = await db.ApiKeys.AsNoTracking().ToListAsync(cancellationToken);
        return keys.OrderBy(k => k.CreatedAt).Select(ToDto).ToList();
    }

    /// <summary>The returned secret is never stored; only its hash is.</summary>
    public async Task<ServiceResult<CreatedApiKeyDto>> CreateAsync(CreateApiKeyDto request, CancellationToken cancellationToken)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength)
            return ServiceResult<CreatedApiKeyDto>.Invalid($"Name is required (max. {MaxNameLength} characters).");
        if (ApiKeyRoles.Normalize(request.Role, auth.Value) is not { } role)
            return ServiceResult<CreatedApiKeyDto>.Invalid("Role must be User or Admin.");

        var secret = ApiKeyHasher.Generate();
        var key = new ApiKey
        {
            Name = name,
            Role = role,
            Prefix = ApiKeyHasher.DisplayPrefix(secret),
            KeyHash = ApiKeyHasher.Hash(secret),
            CreatedAt = time.GetUtcNow(),
        };
        db.ApiKeys.Add(key);
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<CreatedApiKeyDto>.Ok(new CreatedApiKeyDto(ToDto(key), secret));
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken) =>
        await db.ApiKeys.Where(k => k.Id == id).ExecuteDeleteAsync(cancellationToken) > 0;

    private static ApiKeyDto ToDto(ApiKey key) => new(key.Id, key.Name, key.Prefix, key.Role, key.CreatedAt, key.LastUsedAt);
}

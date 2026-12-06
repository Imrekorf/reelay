using Microsoft.EntityFrameworkCore;
using Reelay.Contracts;
using Reelay.Core.Data;
using Reelay.Core.Entities;
using Reelay.Extensions.Repositories;

namespace Reelay.Extensions;

/// <summary>What the repositories offer and what is installed, with update and load state.</summary>
public sealed class ExtensionCatalog(ReelayDbContext db, IExtensionHostSync host)
{
    public async Task<IReadOnlyList<AvailableExtensionDto>> ListAvailableAsync(CancellationToken cancellationToken)
    {
        var installed = await InstalledByIdAsync(cancellationToken).ConfigureAwait(false);
        var repositories = await db.ExtensionRepositories.AsNoTracking().OrderBy(r => r.Name).ToListAsync(cancellationToken).ConfigureAwait(false);
        return repositories
            .SelectMany(r => RepositoryAccess.Index(r).Extensions.Select(offer => ToAvailable(r, offer, installed.GetValueOrDefault(offer.Id))))
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<InstalledExtensionDto>> ListInstalledAsync(CancellationToken cancellationToken)
    {
        var installed = await db.InstalledExtensions.AsNoTracking().Include(e => e.Repository).OrderBy(e => e.Name)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return installed.Select(ToInstalled).ToList();
    }

    public async Task<InstalledExtensionDto?> GetInstalledAsync(string id, CancellationToken cancellationToken) =>
        await db.InstalledExtensions.AsNoTracking().Include(e => e.Repository).FirstOrDefaultAsync(e => e.Id == id, cancellationToken).ConfigureAwait(false)
            is { } installed ? ToInstalled(installed) : null;

    private async Task<Dictionary<string, InstalledExtension>> InstalledByIdAsync(CancellationToken cancellationToken) =>
        await db.InstalledExtensions.AsNoTracking().ToDictionaryAsync(e => e.Id, StringComparer.OrdinalIgnoreCase, cancellationToken).ConfigureAwait(false);

    private static AvailableExtensionDto ToAvailable(ExtensionRepository repository, IndexedExtension offer, InstalledExtension? installed)
    {
        var fromHere = installed?.RepositoryId == repository.Id ? installed : null;
        return new AvailableExtensionDto(
            offer.Id,
            offer.Name,
            offer.Version,
            repository.Id,
            repository.Name,
            offer.Hosts,
            offer.Providers.Select(p => new ExtensionProviderDto(p.Key, p.DisplayName, p.Movies, p.Tv)).ToList(),
            offer.Nsfw,
            offer.Changelog,
            offer.IsCompatible,
            installed?.Version,
            fromHere is not null && offer.IsCompatible && IsNewer(offer.Version, fromHere.Version),
            fromHere is null ? [] : offer.Hosts.Except(fromHere.Hosts, StringComparer.OrdinalIgnoreCase).ToList());
    }

    private InstalledExtensionDto ToInstalled(InstalledExtension installed)
    {
        var latest = installed.Repository is { } repository
            ? RepositoryAccess.Index(repository).Extensions.FirstOrDefault(e => e.Id == installed.Id)?.Version
            : null;
        var state = host.Extensions.FirstOrDefault(s => s.Id == installed.Id && s.Version == installed.Version);
        var error = host.IsConfigured ? state is null ? "not loaded by the extension host yet" : state.Error : null;
        return new InstalledExtensionDto(
            installed.Id,
            installed.Name,
            installed.Version,
            installed.RepositoryId,
            installed.Hosts,
            installed.ProviderKeys,
            installed.InstalledAt,
            latest,
            host.IsConfigured && error is null,
            error,
            installed.AutoUpdate);
    }

    private static bool IsNewer(string version, string than) =>
        Version.TryParse(version, out var a) && Version.TryParse(than, out var b) && a > b;
}

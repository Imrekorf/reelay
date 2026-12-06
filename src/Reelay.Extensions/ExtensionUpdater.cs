using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reelay.Contracts;
using Reelay.Core.Data;
using Reelay.Extensions.Installing;
using Reelay.Extensions.Repositories;

namespace Reelay.Extensions;

/// <summary>
/// One update check: refreshes every repository, then installs the updates of extensions with auto-update on.
/// An update that adds hosts is left for the admin to approve; a failed refresh or install is logged and skipped.
/// </summary>
public sealed class ExtensionUpdater(
    ReelayDbContext db,
    ExtensionRepositoryService repositories,
    ExtensionCatalog catalog,
    ExtensionInstaller installer,
    ILogger<ExtensionUpdater> logger)
{
    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        await RefreshRepositoriesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var update in await AutoUpdatesAsync(cancellationToken).ConfigureAwait(false))
            await InstallAsync(update, cancellationToken).ConfigureAwait(false);
    }

    private async Task RefreshRepositoriesAsync(CancellationToken cancellationToken)
    {
        foreach (var repository in await repositories.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            var refreshed = await repositories.RefreshAsync(repository.Id, cancellationToken).ConfigureAwait(false);
            if (refreshed?.LastError is { } error)
                logger.LogWarning("Refreshing extension repository {Repository} failed: {Error}", repository.Name, error);
        }
    }

    private async Task<IReadOnlyList<AvailableExtensionDto>> AutoUpdatesAsync(CancellationToken cancellationToken)
    {
        var autoUpdate = await db.InstalledExtensions.AsNoTracking().Where(e => e.AutoUpdate).Select(e => e.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var updates = (await catalog.ListAvailableAsync(cancellationToken).ConfigureAwait(false))
            .Where(e => e.UpdateAvailable && autoUpdate.Contains(e.Id, StringComparer.OrdinalIgnoreCase))
            .ToList();
        foreach (var waiting in updates.Where(e => e.NewHosts.Count > 0))
            logger.LogInformation("{Name} {Version} may reach new hosts ({Hosts}); it waits for an admin to update it",
                waiting.Name, waiting.Version, string.Join(", ", waiting.NewHosts));
        return updates.Where(e => e.NewHosts.Count == 0).ToList();
    }

    private async Task InstallAsync(AvailableExtensionDto update, CancellationToken cancellationToken)
    {
        try
        {
            await installer.InstallAsync(update.Id, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Auto-updated {Name} from {Installed} to {Version}", update.Name, update.InstalledVersion, update.Version);
        }
        catch (ExtensionException ex)
        {
            db.ChangeTracker.Clear();
            logger.LogWarning("Auto-updating {Name} to {Version} failed: {Error}", update.Name, update.Version, ex.Message);
        }
    }
}

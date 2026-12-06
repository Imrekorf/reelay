using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reelay.Core.Data;
using Reelay.Core.Entities;
using Reelay.Extensions.Protocol;
using Reelay.Extensions.Repositories;
using Reelay.Providers.Abstractions;

namespace Reelay.Extensions.Installing;

/// <summary>
/// Installs, updates and uninstalls extensions: download → SHA-256 against the signed index and the package's own
/// signature → unpack into a staging folder → move to <c>{id}/{version}/</c> → record → hand to the extension
/// host → delete the previous version. Nothing reaches the extension host before every check passed.
/// </summary>
public sealed class ExtensionInstaller(
    ReelayDbContext db,
    RepositoryClient client,
    RepositoryAccess access,
    ExtensionFolders folders,
    IExtensionHostSync host,
    InstalledExtensions installedExtensions,
    ExtensionLock gate,
    TimeProvider time,
    ILogger<ExtensionInstaller> logger)
{
    private const string ManifestFile = "extension.json";

    /// <summary>Installs the latest version a repository offers, or updates to it; reinstalls a version whose files changed.</summary>
    /// <exception cref="ExtensionException">Not offered, incompatible, a provider key taken, or a failed download or check.</exception>
    public async Task InstallAsync(string id, CancellationToken cancellationToken)
    {
        using (await gate.AcquireAsync(cancellationToken).ConfigureAwait(false))
        {
            var installed = await db.InstalledExtensions.FindAsync([id], cancellationToken).ConfigureAwait(false);
            var (repository, offer) = await FindOfferAsync(id, installed?.RepositoryId, cancellationToken).ConfigureAwait(false);
            if (installed?.Version == offer.Version && IsIntact(installed))
                return;
            CheckInstallable(offer, installed);
            await CheckProviderKeysAsync(offer, cancellationToken).ConfigureAwait(false);

            var (assembly, contentHash) = await UnpackAsync(repository, offer, cancellationToken).ConfigureAwait(false);
            if (installed is null)
            {
                installed = new InstalledExtension { Id = offer.Id };
                db.InstalledExtensions.Add(installed);
            }
            Record(installed, repository, offer, assembly, contentHash);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            installedExtensions.Forget(offer.Id);
            logger.LogInformation("Installed extension {Id} {Version} from {Repository}", offer.Id, offer.Version, repository.Name);

            await host.SyncAsync(cancellationToken).ConfigureAwait(false);
            folders.DeleteVersions(offer.Id, keepVersion: offer.Version);
        }
    }

    public async Task<bool> UninstallAsync(string id, CancellationToken cancellationToken)
    {
        using (await gate.AcquireAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await db.InstalledExtensions.FindAsync([id], cancellationToken).ConfigureAwait(false) is not { } installed)
                return false;
            db.InstalledExtensions.Remove(installed);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Uninstalled extension {Id}", id);

            await host.SyncAsync(cancellationToken).ConfigureAwait(false);
            folders.DeleteVersions(id);
            return true;
        }
    }

    /// <returns>False when the extension is not installed.</returns>
    public async Task<bool> SetAutoUpdateAsync(string id, bool enabled, CancellationToken cancellationToken)
    {
        if (await db.InstalledExtensions.FindAsync([id], cancellationToken).ConfigureAwait(false) is not { } installed)
            return false;
        installed.AutoUpdate = enabled;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private bool IsIntact(InstalledExtension installed)
    {
        var folder = folders.Of(installed.Id, installed.Version);
        return Directory.Exists(folder) && ContentHash.Of(folder) == installed.ContentSha256;
    }

    /// <summary>The offer from the repository it was installed from; a new install needs exactly one repository offering it.</summary>
    private async Task<(ExtensionRepository Repository, IndexedExtension Offer)> FindOfferAsync(string id, Guid? repositoryId, CancellationToken cancellationToken)
    {
        var repositories = await db.ExtensionRepositories.AsNoTracking()
            .Where(r => repositoryId == null || r.Id == repositoryId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var offers = repositories
            .Select(r => (Repository: r, Offer: RepositoryAccess.Index(r).Extensions.FirstOrDefault(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase))))
            .Where(x => x.Offer is not null)
            .ToList();
        return offers switch
        {
            [] => throw new ExtensionException($"No repository offers the extension {id}."),
            [var single] => (single.Repository, single.Offer!),
            _ => throw new ExtensionException($"Several repositories offer {id}; remove one of them first."),
        };
    }

    private static void CheckInstallable(IndexedExtension offer, InstalledExtension? installed)
    {
        if (!offer.IsCompatible)
            throw new ExtensionException(
                $"{offer.Name} {offer.Version} needs provider contract {offer.Abi}; this Reelay has {ProviderAbi.Current.ToString(2)}. Update Reelay first.");
        if (installed is not null && Version.TryParse(installed.Version, out var current) && offer.ParsedVersion < current)
            throw new ExtensionException($"The repository offers {offer.Name} {offer.Version}, older than the installed {installed.Version}.");
    }

    private async Task CheckProviderKeysAsync(IndexedExtension offer, CancellationToken cancellationToken)
    {
        var others = await db.InstalledExtensions.AsNoTracking().Where(e => e.Id != offer.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var keys = offer.Providers.Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (others.FirstOrDefault(e => e.ProviderKeys.Any(keys.Contains)) is { } taken)
            throw new ExtensionException($"The extension {taken.Name} already brings a provider of {offer.Name}; uninstall it first.");
    }

    /// <returns>The entry assembly and content hash of the unpacked version folder.</returns>
    private async Task<(string Assembly, string ContentHash)> UnpackAsync(ExtensionRepository repository, IndexedExtension offer, CancellationToken cancellationToken)
    {
        var (package, signature) = await client.FetchPackageAsync(access.Source(repository), access.Token(repository), offer.Url, cancellationToken)
            .ConfigureAwait(false);
        if (Convert.ToHexStringLower(SHA256.HashData(package)) != offer.Sha256)
            throw new ExtensionException($"The package of {offer.Name} {offer.Version} does not match the signed index.");
        if (!RepositoryKeys.Verify(repository.PublicKeyPem, package, signature))
            throw new ExtensionException($"The package of {offer.Name} {offer.Version} is not signed with the repository's key.");

        var staging = Path.Combine(folders.Staging, Guid.NewGuid().ToString("N"));
        try
        {
            PackageExtractor.Extract(package, staging);
            var assembly = EntryAssembly(staging, offer);
            var target = folders.Of(offer.Id, offer.Version);
            if (Directory.Exists(target))
                Directory.Delete(target, recursive: true);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            Directory.Move(staging, target);
            return (assembly, ContentHash.Of(target));
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    private static string EntryAssembly(string folder, IndexedExtension offer)
    {
        var manifestPath = Path.Combine(folder, ManifestFile);
        if (!File.Exists(manifestPath))
            throw new ExtensionException($"The package of {offer.Name} has no {ManifestFile}.");
        PackageManifest manifest;
        try
        {
            manifest = IndexJson.ParseManifest(File.ReadAllBytes(manifestPath));
        }
        catch (InvalidDataException ex)
        {
            throw new ExtensionException($"The {ManifestFile} of {offer.Name} is unreadable: {ex.Message}", ex);
        }
        if (manifest.Id != offer.Id || manifest.Version != offer.Version)
            throw new ExtensionException($"The package of {offer.Name} holds {manifest.Id} {manifest.Version}, not {offer.Id} {offer.Version}.");
        if (!ExtensionNames.IsValidAssembly(manifest.Assembly) || !File.Exists(Path.Combine(folder, manifest.Assembly)))
            throw new ExtensionException($"The package of {offer.Name} does not contain its assembly {manifest.Assembly}.");
        return manifest.Assembly;
    }

    private void Record(InstalledExtension installed, ExtensionRepository repository, IndexedExtension offer, string assembly, string contentHash)
    {
        installed.RepositoryId = repository.Id;
        installed.Name = offer.Name;
        installed.Version = offer.Version;
        installed.Assembly = assembly;
        installed.PackageSha256 = offer.Sha256;
        installed.ContentSha256 = contentHash;
        installed.Hosts = offer.Hosts.ToList();
        installed.ProviderKeys = offer.Providers.Select(p => p.Key).ToList();
        installed.InstalledAt = time.GetUtcNow();
    }
}

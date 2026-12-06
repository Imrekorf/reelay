using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reelay.Core.Data;
using Reelay.Core.Entities;
using Reelay.Extensions.Installing;

namespace Reelay.Extensions;

/// <summary>An installed extension and why it can't be loaded, if it can't.</summary>
public sealed record DesiredExtension(InstalledExtension Installed, string? Error);

/// <summary>
/// The installed extensions from the database. Each version's folder is hashed once per process and compared
/// with the hash taken at install; a changed folder is not handed to the extension host.
/// </summary>
public sealed class InstalledExtensions(IServiceScopeFactory scopeFactory, ExtensionFolders folders)
{
    private readonly ConcurrentDictionary<(string Id, string Version, string Hash), string?> _verified = new();

    public async Task<IReadOnlyList<DesiredExtension>> LoadAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReelayDbContext>();
        var installed = await db.InstalledExtensions.AsNoTracking().OrderBy(e => e.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        return installed.Select(e => new DesiredExtension(e, _verified.GetOrAdd((e.Id, e.Version, e.ContentSha256), _ => Verify(e)))).ToList();
    }

    /// <summary>Checks the extension's folder again on the next load (after an install).</summary>
    public void Forget(string id)
    {
        foreach (var key in _verified.Keys.Where(k => k.Id == id))
            _verified.TryRemove(key, out _);
    }

    private string? Verify(InstalledExtension extension)
    {
        var folder = folders.Of(extension.Id, extension.Version);
        if (!Directory.Exists(folder))
            return "its files are missing; install it again";
        return ContentHash.Of(folder) == extension.ContentSha256 ? null : "its files changed after installing; install it again";
    }
}

using System.Text;
using Microsoft.EntityFrameworkCore;
using Reelay.Contracts;
using Reelay.Core.Data;
using Reelay.Core.Entities;

namespace Reelay.Extensions.Repositories;

/// <summary>
/// Adds, refreshes and removes extension repositories. Adding pins the repository's key once the admin confirmed
/// its id (preview first); every later index must be signed with the pinned key (or the successor the last index
/// announced), name it, and not go back in sequence.
/// </summary>
public sealed class ExtensionRepositoryService(
    ReelayDbContext db, RepositoryClient client, RepositoryAccess access, ExtensionLock gate, TimeProvider time)
{
    public async Task<ExtensionRepositoryPreviewDto> PreviewAsync(string url, string? accessToken, CancellationToken cancellationToken)
    {
        var (_, _, index, _) = await FetchNewAsync(url, accessToken, cancellationToken).ConfigureAwait(false);
        return new ExtensionRepositoryPreviewDto(url.Trim(), index.Name, index.KeyId, index.Extensions.Count);
    }

    /// <exception cref="ExtensionException">Unconfirmed or different key, already added, or a failed fetch or check.</exception>
    public async Task<ExtensionRepositoryDto> AddAsync(AddExtensionRepositoryDto add, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(add.KeyId))
            throw new ExtensionException("Confirm the repository's key: preview it first and send its key id.");

        using var _ = await gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        var (source, fetched, index, publicKeyPem) = await FetchNewAsync(add.Url, add.AccessToken, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(index.KeyId, add.KeyId.Trim(), StringComparison.Ordinal))
            throw new ExtensionException($"The repository is signed with key {index.KeyId}, not the confirmed {add.KeyId}.");
        var baseUrl = source.BaseUrl.ToString();
        if (await db.ExtensionRepositories.AnyAsync(r => r.BaseUrl == baseUrl, cancellationToken).ConfigureAwait(false))
            throw new ExtensionException("This repository is already added.");

        var repository = new ExtensionRepository
        {
            BaseUrl = baseUrl,
            SourceUrl = add.Url.Trim(),
            PublicKeyPem = publicKeyPem,
            KeyId = index.KeyId,
            AccessToken = access.ProtectToken(add.AccessToken),
            AddedAt = time.GetUtcNow(),
        };
        Accept(repository, fetched, index);
        db.ExtensionRepositories.Add(repository);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToDto(repository);
    }

    public async Task<IReadOnlyList<ExtensionRepositoryDto>> ListAsync(CancellationToken cancellationToken) =>
        (await db.ExtensionRepositories.AsNoTracking().OrderBy(r => r.Name).ToListAsync(cancellationToken).ConfigureAwait(false))
            .Select(ToDto).ToList();

    /// <summary>Fetches the index again; a refused index keeps the last good one and is reported in LastError.</summary>
    public async Task<ExtensionRepositoryDto?> RefreshAsync(Guid id, CancellationToken cancellationToken)
    {
        using var _ = await gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        if (await db.ExtensionRepositories.FindAsync([id], cancellationToken).ConfigureAwait(false) is not { } repository)
            return null;
        await TryRefreshAsync(repository, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToDto(repository);
    }

    /// <summary>Refreshes every repository, so the catalog shows the latest versions ("check for updates").</summary>
    public async Task<IReadOnlyList<ExtensionRepositoryDto>> RefreshAllAsync(CancellationToken cancellationToken)
    {
        using var _ = await gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        var all = await db.ExtensionRepositories.OrderBy(r => r.Name).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var repository in all)
            await TryRefreshAsync(repository, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return all.Select(ToDto).ToList();
    }

    private async Task TryRefreshAsync(ExtensionRepository repository, CancellationToken cancellationToken)
    {
        try
        {
            await RefreshAsync(repository, cancellationToken).ConfigureAwait(false);
        }
        catch (ExtensionException ex)
        {
            repository.LastError = ex.Message;
        }
    }

    /// <summary>Replaces (or with null/empty removes) the access token, e.g. when it expired.</summary>
    public async Task<ExtensionRepositoryDto?> SetAccessTokenAsync(Guid id, string? accessToken, CancellationToken cancellationToken)
    {
        if (await db.ExtensionRepositories.FindAsync([id], cancellationToken).ConfigureAwait(false) is not { } repository)
            return null;
        repository.AccessToken = access.ProtectToken(accessToken);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return await RefreshAsync(id, cancellationToken).ConfigureAwait(false);
    }

    /// <exception cref="ExtensionException">Extensions from it are still installed.</exception>
    public async Task<bool> RemoveAsync(Guid id, CancellationToken cancellationToken)
    {
        using var _ = await gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        if (await db.ExtensionRepositories.FindAsync([id], cancellationToken).ConfigureAwait(false) is not { } repository)
            return false;
        if (await db.InstalledExtensions.AnyAsync(e => e.RepositoryId == id, cancellationToken).ConfigureAwait(false))
            throw new ExtensionException("Uninstall the extensions from this repository first.");
        db.ExtensionRepositories.Remove(repository);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task RefreshAsync(ExtensionRepository repository, CancellationToken cancellationToken)
    {
        var source = access.Source(repository);
        var token = access.Token(repository);
        var fetched = await client.FetchIndexAsync(source, token, cancellationToken).ConfigureAwait(false);
        var publicKeyPem = await SigningKeyAsync(repository, source, token, fetched, cancellationToken).ConfigureAwait(false);
        var index = IndexVerifier.Verify(fetched, publicKeyPem);
        IndexVerifier.CheckSequence(index, repository.LastSequence);
        repository.PublicKeyPem = publicKeyPem;
        repository.KeyId = index.KeyId;
        Accept(repository, fetched, index);
    }

    /// <summary>The pinned key, or the announced successor once the index is signed with it (key rotation).</summary>
    private async Task<string> SigningKeyAsync(
        ExtensionRepository repository, RepositorySource source, string? token, FetchedIndex fetched, CancellationToken cancellationToken)
    {
        if (repository.NextKeyId is null || RepositoryKeys.Verify(repository.PublicKeyPem, fetched.Json, fetched.Signature))
            return repository.PublicKeyPem;
        var next = await client.FetchPublicKeyAsync(source, token, cancellationToken).ConfigureAwait(false);
        return IndexVerifier.KeyIdOf(next) == repository.NextKeyId ? next : repository.PublicKeyPem;
    }

    private async Task<(RepositorySource Source, FetchedIndex Fetched, RepositoryIndex Index, string PublicKeyPem)> FetchNewAsync(
        string url, string? accessToken, CancellationToken cancellationToken)
    {
        RepositorySource source;
        try
        {
            source = RepositorySource.Parse(url);
        }
        catch (FormatException ex)
        {
            throw new ExtensionException(ex.Message, ex);
        }
        var token = string.IsNullOrWhiteSpace(accessToken) ? null : accessToken.Trim();
        if (token is not null && !source.IsGitHub)
            throw new ExtensionException("An access token is only sent to GitHub; this is not a GitHub repository.");

        var publicKeyPem = await client.FetchPublicKeyAsync(source, token, cancellationToken).ConfigureAwait(false);
        var fetched = await client.FetchIndexAsync(source, token, cancellationToken).ConfigureAwait(false);
        return (source, fetched, IndexVerifier.Verify(fetched, publicKeyPem), publicKeyPem);
    }

    private void Accept(ExtensionRepository repository, FetchedIndex fetched, RepositoryIndex index)
    {
        repository.Name = index.Name;
        repository.LastSequence = index.Sequence;
        repository.NextKeyId = index.NextKey;
        repository.IndexJson = Encoding.UTF8.GetString(fetched.Json);
        repository.LastFetchedAt = time.GetUtcNow();
        repository.LastError = null;
    }

    private static ExtensionRepositoryDto ToDto(ExtensionRepository repository) => new(
        repository.Id,
        repository.SourceUrl,
        repository.Name,
        repository.KeyId,
        repository.AccessToken is not null,
        repository.LastSequence,
        RepositoryAccess.Index(repository).Extensions.Count,
        repository.LastFetchedAt,
        repository.LastError);
}

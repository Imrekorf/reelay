using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reelay.Contracts;
using Reelay.Core.Data;
using Reelay.Core.Engine.Selection;
using Reelay.Core.Infrastructure;
using Reelay.Core.Options;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Core.Providers;

/// <summary>
/// Search-time checks. Only enabled providers supporting the kind are asked (intersected with
/// <c>providerKeys</c> when given). Results update MediaSourceCache; full resolves are recorded as attempts
/// (JobId null) because they are real evidence about the provider.
/// </summary>
public sealed class SourceCheckService(
    ReelayDbContext db,
    IProviderRegistry registry,
    ProviderResolver resolver,
    IAttemptRecorder recorder,
    SourceCacheStore cache,
    IOptionsMonitor<SearchOptions> searchOptions,
    IOptionsMonitor<SelectionOptions> selectionOptions,
    StreamChooser chooser,
    TimeProvider time,
    ILogger<SourceCheckService> logger) : ISourceCheckService
{
    public async Task<IReadOnlyList<SourceAvailabilityDto>> CheckAvailabilityAsync(MediaRef media, IReadOnlyList<string>? providerKeys, CancellationToken cancellationToken)
    {
        var keys = await SelectKeysAsync(media.Kind, providerKeys, cancellationToken).ConfigureAwait(false);
        var timeout = TimeSpan.FromSeconds(Math.Max(1, searchOptions.CurrentValue.AvailabilityTimeoutSeconds));

        var results = await Task.WhenAll(keys.Select(async key =>
        {
            var provider = registry.Get(key)!;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            AvailabilityResult r;
            try
            {
                r = await provider.Provider.CheckAvailabilityAsync(media, registry.CreateContext(key), cts.Token).WaitAsync(cts.Token).ConfigureAwait(false)
                    ?? AvailabilityResult.Unknown("no answer");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                r = AvailabilityResult.Unknown($"timed out after {timeout.TotalSeconds:0}s");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "Availability check of {Provider} threw", key);
                r = AvailabilityResult.Unknown($"{ex.GetType().Name}: {ex.Message}");
            }
            return (Key: key, Result: r, At: time.GetUtcNow());
        })).ConfigureAwait(false);

        await cache.UpsertAsync(results
            .Where(x => x.Result.Availability != Availability.Unknown)
            .Select(x => new SourceCacheUpdate(x.Key, media, x.Result.Availability, null, null, x.Result.Detail, x.At))
            .ToList()).ConfigureAwait(false);

        // Merge with what a full resolve found earlier (height, subtitle languages).
        var cached = (await GetCachedEntriesAsync(media, cancellationToken).ConfigureAwait(false))
            .ToDictionary(c => c.ProviderKey, StringComparer.OrdinalIgnoreCase);
        return results.Select(x =>
        {
            var c = cached.GetValueOrDefault(x.Key);
            var sameAnswer = c is not null && c.Availability == x.Result.Availability;
            return new SourceAvailabilityDto(
                x.Key, registry.Get(x.Key)!.Provider.Descriptor.DisplayName, x.Result.Availability.ToString(),
                sameAnswer ? c!.Height : null,
                sameAnswer ? c!.SubtitleLanguages : [],
                x.Result.Detail, x.At);
        }).ToList();
    }

    public async Task<IReadOnlyList<SourceAvailabilityDto>> ResolveSourcesAsync(MediaRef media, IReadOnlyList<string>? providerKeys, CancellationToken cancellationToken)
    {
        var keys = await SelectKeysAsync(media.Kind, providerKeys, cancellationToken).ConfigureAwait(false);
        var o = selectionOptions.CurrentValue;
        var timeout = TimeSpan.FromSeconds(Math.Max(1, o.ResolveTimeoutSeconds));
        var results = await Task.WhenAll(keys.Select(k => resolver.ResolveAsync(k, media, timeout, cancellationToken))).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var now = time.GetUtcNow();
        foreach (var r in results)
        {
            var chosen = r.Result.Outcome == ResolveOutcome.Success ? chooser.Choose(r.Result.Streams, acceptLower: true) : null;
            await recorder.RecordAsync(ProviderResolver.ToAttempt(r, null, chosen, now)).ConfigureAwait(false);
        }
        await cache.UpsertAsync(results.Select(r => SourceCacheStore.FromResolve(r.ProviderKey, media, r.Result, now)).ToList()).ConfigureAwait(false);

        return results.Select(r =>
        {
            var update = SourceCacheStore.FromResolve(r.ProviderKey, media, r.Result, now);
            return new SourceAvailabilityDto(
                r.ProviderKey, registry.Get(r.ProviderKey)!.Provider.Descriptor.DisplayName, update.Availability.ToString(),
                update.Height, update.SubtitleLanguages ?? [], r.Result.Detail, now);
        }).ToList();
    }

    public async Task<IReadOnlyList<SourceAvailabilityDto>> GetCachedAsync(MediaKind kind, int tmdbId, CancellationToken cancellationToken)
    {
        var entries = await db.SourceCache.AsNoTracking()
            .Where(c => c.Kind == kind && c.TmdbId == tmdbId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return entries
            .Where(e => registry.Get(e.ProviderKey) is not null)
            .OrderByDescending(e => e.CheckedAt)
            .Select(e => new SourceAvailabilityDto(
                e.ProviderKey, registry.Get(e.ProviderKey)!.Provider.Descriptor.DisplayName, e.Availability.ToString(),
                e.Height, e.SubtitleLanguages, e.Detail, e.CheckedAt))
            .ToList();
    }

    private Task<List<Core.Entities.MediaSourceCacheEntry>> GetCachedEntriesAsync(MediaRef media, CancellationToken ct)
    {
        var season = media.Season ?? 0;
        var episode = media.Episode ?? 0;
        return db.SourceCache.AsNoTracking()
            .Where(c => c.Kind == media.Kind && c.TmdbId == media.TmdbId && c.Season == season && c.Episode == episode)
            .ToListAsync(ct);
    }

    private async Task<IReadOnlyList<string>> SelectKeysAsync(MediaKind kind, IReadOnlyList<string>? providerKeys, CancellationToken ct)
    {
        var enabled = await registry.GetEnabledKeysAsync(kind, ct).ConfigureAwait(false);
        if (providerKeys is null || providerKeys.Count == 0)
            return enabled;
        var wanted = providerKeys.Select(k => k.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return enabled.Where(wanted.Contains).ToList();
    }
}

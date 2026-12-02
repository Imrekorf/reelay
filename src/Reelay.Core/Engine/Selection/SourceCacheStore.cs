using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reelay.Core.Data;
using Reelay.Core.Entities;
using Reelay.Core.Infrastructure;
using Reelay.Providers.Abstractions;

namespace Reelay.Core.Engine.Selection;

public sealed record SourceCacheUpdate(
    string ProviderKey,
    MediaRef Media,
    Availability Availability,
    int? Height,
    IReadOnlyList<string>? SubtitleLanguages,
    string? Detail,
    DateTimeOffset CheckedAt);

/// <summary>Upserts <see cref="MediaSourceCacheEntry"/> rows (own scope; never throws).</summary>
public sealed class SourceCacheStore(IServiceScopeFactory scopeFactory, ILogger<SourceCacheStore> logger)
{
    private readonly SemaphoreSlim _lock = new(1, 1);

    public static SourceCacheUpdate FromResolve(string providerKey, MediaRef media, ResolveResult result, DateTimeOffset now) =>
        result.Outcome switch
        {
            ResolveOutcome.Success => new SourceCacheUpdate(providerKey, media, Availability.Available,
                result.Streams.Max(s => s.Height),
                result.Streams.SelectMany(s => s.Subtitles).Select(s => Languages.Normalize(s.Language)).Distinct().ToList(),
                null, now),
            ResolveOutcome.NotAvailable => new SourceCacheUpdate(providerKey, media, Availability.NotAvailable, null, [], result.Detail, now),
            _ => new SourceCacheUpdate(providerKey, media, Availability.Unknown, null, null, result.Detail, now),
        };

    public async Task UpsertAsync(IReadOnlyList<SourceCacheUpdate> updates, CancellationToken cancellationToken = default)
    {
        if (updates.Count == 0)
            return;
        await _lock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReelayDbContext>();
            foreach (var u in updates)
            {
                var season = u.Media.Season ?? 0;
                var episode = u.Media.Episode ?? 0;
                var entry = db.SourceCache.Local.FirstOrDefault(c => c.ProviderKey == u.ProviderKey && c.Kind == u.Media.Kind && c.TmdbId == u.Media.TmdbId && c.Season == season && c.Episode == episode)
                    ?? await db.SourceCache.FirstOrDefaultAsync(c => c.ProviderKey == u.ProviderKey && c.Kind == u.Media.Kind && c.TmdbId == u.Media.TmdbId && c.Season == season && c.Episode == episode, CancellationToken.None).ConfigureAwait(false);

                // An inconclusive answer (error/blocked) never overwrites a known one.
                if (u.Availability == Availability.Unknown && entry is not null && entry.Availability != Availability.Unknown)
                    continue;

                if (entry is null)
                {
                    entry = new MediaSourceCacheEntry
                    {
                        ProviderKey = u.ProviderKey, Kind = u.Media.Kind, TmdbId = u.Media.TmdbId, Season = season, Episode = episode,
                    };
                    db.SourceCache.Add(entry);
                }

                var sameAvailability = entry.Availability == u.Availability;
                entry.Availability = u.Availability;
                // A cheap availability check (SubtitleLanguages null) knows nothing about height/subtitles:
                // keep what an earlier resolve found unless the availability itself changed.
                if (u.SubtitleLanguages is not null || !sameAvailability)
                {
                    entry.Height = u.Height;
                    entry.SubtitleLanguages = [.. u.SubtitleLanguages ?? []];
                }
                entry.Detail = u.Detail is { Length: > 500 } d ? d[..500] : u.Detail;
                entry.CheckedAt = u.CheckedAt;
            }

            await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not update the media source cache");
        }
        finally
        {
            _lock.Release();
        }
    }
}

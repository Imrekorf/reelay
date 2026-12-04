using Reelay.Contracts;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Api.Services;

/// <summary>Media details enriched with provider availability, and on-demand source checks.</summary>
public sealed class MediaDetailsService(IMetadataService metadata, ISourceCheckService sources)
{
    private const string Available = nameof(Availability.Available);
    private const string NotAvailable = nameof(Availability.NotAvailable);

    /// <summary>
    /// Details; with <paramref name="includeSources"/> also the quick availability check (TV: S1E1 unless given) merged
    /// with cached resolves. Without it the answer only waits for TMDB. Null for an unknown title.
    /// </summary>
    public async Task<MediaDetailsDto?> GetAsync(
        MediaKind kind, int tmdbId, IReadOnlyList<string>? providers, int? season, int? episode, bool includeSources,
        CancellationToken cancellationToken)
    {
        if (await metadata.GetDetailsAsync(kind, tmdbId, cancellationToken) is not { } details)
            return null;
        if (!includeSources)
            return details;

        var merged = await MergedAvailabilityAsync(details, kind, providers, season, episode, cancellationToken);
        return details with { Sources = merged, SubtitleLanguages = SubtitleLanguagesOf(merged) };
    }

    /// <summary>The quick availability check alone (details come from the metadata cache); null for an unknown title.</summary>
    public async Task<IReadOnlyList<SourceAvailabilityDto>?> GetAvailabilityAsync(
        MediaKind kind, int tmdbId, IReadOnlyList<string>? providers, int? season, int? episode, CancellationToken cancellationToken) =>
        await metadata.GetDetailsAsync(kind, tmdbId, cancellationToken) is { } details
            ? await MergedAvailabilityAsync(details, kind, providers, season, episode, cancellationToken)
            : null;

    private async Task<IReadOnlyList<SourceAvailabilityDto>> MergedAvailabilityAsync(
        MediaDetailsDto details, MediaKind kind, IReadOnlyList<string>? providers, int? season, int? episode, CancellationToken cancellationToken)
    {
        var live = sources.CheckAvailabilityAsync(ToMediaRef(details, kind, season, episode), providers, cancellationToken);
        var cached = sources.GetCachedAsync(kind, details.TmdbId, cancellationToken);
        return MergeSources(await live, await cached, providers);
    }

    /// <summary>Full resolve on the selected providers; null for an unknown title.</summary>
    public async Task<IReadOnlyList<SourceAvailabilityDto>?> ResolveSourcesAsync(
        MediaKind kind, int tmdbId, IReadOnlyList<string>? providers, int? season, int? episode, CancellationToken cancellationToken)
    {
        if (await metadata.GetDetailsAsync(kind, tmdbId, cancellationToken) is not { } details)
            return null;
        return await sources.ResolveSourcesAsync(ToMediaRef(details, kind, season, episode), providers, cancellationToken);
    }

    private static MediaRef ToMediaRef(MediaDetailsDto details, MediaKind kind, int? season, int? episode)
    {
        var year = details.ReleaseDate?.Year;
        if (kind == MediaKind.Movie)
            return new MediaRef(kind, details.TmdbId, details.ImdbId, details.Title, year);

        if (season is null)
            (season, episode) = FirstEpisode(details, episode);
        return new MediaRef(kind, details.TmdbId, details.ImdbId, details.Title, year, season, episode ?? 1);
    }

    private static (int Season, int? Episode) FirstEpisode(MediaDetailsDto details, int? episode)
    {
        var first = details.Seasons.Where(s => s.Season > 0 && s.EpisodeCount > 0).MinBy(s => s.Season)
                    ?? details.Seasons.MinBy(s => s.Season);
        var firstEpisode = first?.Episodes.Where(e => e.Episode > 0).Select(e => (int?)e.Episode).Min();
        return (first?.Season ?? 1, episode ?? firstEpisode ?? 1);
    }

    /// <summary>Live answers win; cached resolves fill in height/subtitles and add providers not checked live.</summary>
    private static IReadOnlyList<SourceAvailabilityDto> MergeSources(
        IReadOnlyList<SourceAvailabilityDto> live, IReadOnlyList<SourceAvailabilityDto> cached, IReadOnlyList<string>? providers)
    {
        var latestCached = cached
            .Where(c => providers is null || providers.Contains(c.ProviderKey, StringComparer.OrdinalIgnoreCase))
            .GroupBy(c => c.ProviderKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.MaxBy(c => c.CheckedAt)!, StringComparer.OrdinalIgnoreCase);

        var merged = live
            .Select(source => latestCached.Remove(source.ProviderKey, out var known) ? Enrich(source, known) : source)
            .ToList();
        merged.AddRange(latestCached.Values.OrderBy(c => c.ProviderKey, StringComparer.OrdinalIgnoreCase));
        return merged;
    }

    private static SourceAvailabilityDto Enrich(SourceAvailabilityDto live, SourceAvailabilityDto known) =>
        known.Availability != Available || live.Availability == NotAvailable
            ? live
            : live with
            {
                Height = live.Height ?? known.Height,
                SubtitleLanguages = live.SubtitleLanguages.Count > 0 ? live.SubtitleLanguages : known.SubtitleLanguages,
            };

    private static IReadOnlyList<string> SubtitleLanguagesOf(IEnumerable<SourceAvailabilityDto> sources) =>
        sources.Where(s => s.Availability == Available)
            .SelectMany(s => s.SubtitleLanguages)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
}

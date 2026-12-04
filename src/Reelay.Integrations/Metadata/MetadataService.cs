using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reelay.Contracts;
using Reelay.Core.Infrastructure;
using Reelay.Core.Options;
using Reelay.Core.Services;
using Reelay.Integrations.Http;
using Reelay.Integrations.Omdb;
using Reelay.Integrations.Options;
using Reelay.Integrations.Tmdb;
using Reelay.Providers.Abstractions;

namespace Reelay.Integrations.Metadata;

/// <summary>
/// Search and details from TMDB; IMDb ids ("tt…", also inside an IMDb URL) go through TMDB /find and,
/// when TMDB has nothing, OMDb (title + year → TMDB search). Details are cached because search → details →
/// request hit the same data within minutes.
/// </summary>
public sealed partial class MetadataService(
    ITmdbClient tmdb,
    IOmdbClient omdb,
    IMemoryCache cache,
    IOptionsMonitor<TmdbOptions> tmdbOptions,
    IOptionsMonitor<SearchOptions> searchOptions,
    ILogger<MetadataService> logger,
    TimeProvider time) : IMetadataService
{
    public async Task<IReadOnlyList<SearchResultDto>> SearchAsync(string query, CancellationToken cancellationToken)
    {
        var text = query?.Trim() ?? string.Empty;
        if (text.Length == 0)
            return [];

        var max = Math.Max(1, searchOptions.CurrentValue.MaxResults);

        if (TryGetImdbId(text) is { } imdbId)
            return [.. (await SearchByImdbIdAsync(imdbId, cancellationToken)).Take(max)];

        var results = await tmdb.SearchMultiAsync(text, cancellationToken);
        return [.. results.Select(r => ToSearchResult(r, null)).OfType<SearchResultDto>().Take(max)];
    }

    private const int MaxDiscoverPage = 500; // TMDB's limit
    private const int MaxGenreFilter = 10;
    private const int MinVotesForRating = 200;

    public Task<IReadOnlyList<SearchResultDto>> GetTrendingAsync(CancellationToken cancellationToken) =>
        CachedAsync("trending", async ct =>
            (IReadOnlyList<SearchResultDto>)[.. (await tmdb.GetTrendingAsync("week", ct)).Select(r => ToSearchResult(r, null)).OfType<SearchResultDto>()],
            cancellationToken);

    public Task<IReadOnlyList<SearchResultDto>> GetPopularAsync(MediaKind kind, int page, CancellationToken cancellationToken)
    {
        page = Math.Clamp(page, 1, MaxDiscoverPage);
        return CachedAsync($"popular:{kind}:{page}", async ct =>
            ToResults(await tmdb.GetPopularAsync(TmdbType(kind), page, ct), kind), cancellationToken);
    }

    public Task<IReadOnlyList<GenreDto>> GetGenresAsync(MediaKind kind, CancellationToken cancellationToken) =>
        CachedAsync($"genres:{kind}", async ct =>
            (IReadOnlyList<GenreDto>)[.. (await tmdb.GetGenresAsync(TmdbType(kind), ct)).Select(g => new GenreDto(g.Id, g.Name))],
            cancellationToken);

    public Task<IReadOnlyList<SearchResultDto>> GetByGenreAsync(MediaKind kind, int genreId, int page, CancellationToken cancellationToken) =>
        GetByGenresAsync(kind, [genreId], DiscoverSortDto.PopularityDesc, null, null, page, cancellationToken);

    public Task<IReadOnlyList<SearchResultDto>> GetByGenresAsync(
        MediaKind kind, IReadOnlyList<int> genreIds, DiscoverSortDto sort, DateOnly? from, DateOnly? to, int page, CancellationToken cancellationToken)
    {
        // Sorted so the same selection always hits the same cache entry; capped so a request can't build a huge query.
        var ids = genreIds.Distinct().Order().Take(MaxGenreFilter).ToList();
        if (ids.Count == 0 && sort == DiscoverSortDto.PopularityDesc && from is null && to is null)
            return GetPopularAsync(kind, page, cancellationToken);

        page = Math.Clamp(page, 1, MaxDiscoverPage);
        var (sortBy, minVotes) = TmdbSort(kind, sort);
        return CachedAsync($"discover:{kind}:{string.Join(',', ids)}:{sortBy}:{from:yyyy-MM-dd}:{to:yyyy-MM-dd}:{page}", async ct =>
            ToResults(await tmdb.DiscoverAsync(TmdbType(kind), ids, sortBy, minVotes, from, to, page, ct), kind), cancellationToken);
    }

    /// <summary>
    /// TMDB names the date and title fields differently for movies and TV. Rating order needs a vote floor: without
    /// it the top is full of titles with a single 10/10 vote.
    /// </summary>
    internal static (string SortBy, int MinVotes) TmdbSort(MediaKind kind, DiscoverSortDto sort)
    {
        var movie = kind == MediaKind.Movie;
        return sort switch
        {
            DiscoverSortDto.PopularityAsc => ("popularity.asc", 0),
            DiscoverSortDto.ReleaseDateDesc => ((movie ? "primary_release_date" : "first_air_date") + ".desc", 0),
            DiscoverSortDto.ReleaseDateAsc => ((movie ? "primary_release_date" : "first_air_date") + ".asc", 0),
            DiscoverSortDto.RatingDesc => ("vote_average.desc", MinVotesForRating),
            DiscoverSortDto.RatingAsc => ("vote_average.asc", MinVotesForRating),
            DiscoverSortDto.TitleAsc => ((movie ? "title" : "name") + ".asc", 0),
            DiscoverSortDto.TitleDesc => ((movie ? "title" : "name") + ".desc", 0),
            _ => ("popularity.desc", 0),
        };
    }

    private static string TmdbType(MediaKind kind) => kind == MediaKind.Movie ? "movie" : "tv";

    private IReadOnlyList<SearchResultDto> ToResults(IEnumerable<TmdbSearchItem> items, MediaKind kind) =>
        [.. items.Select(i => ToSearchResult(i, null, kind == MediaKind.Movie ? MediaKindDto.Movie : MediaKindDto.Tv)).OfType<SearchResultDto>()];

    /// <summary>Browse lists change slowly and every visitor of the home page asks for the same ones.</summary>
    private async Task<T> CachedAsync<T>(string name, Func<CancellationToken, Task<T>> load, CancellationToken ct)
    {
        var o = tmdbOptions.CurrentValue;
        var key = $"reelay:tmdb:browse:{name}:{o.Language}";
        if (cache.TryGetValue(key, out T? cached) && cached is not null)
            return cached;

        var value = await load(ct);
        cache.Set(key, value, TimeSpan.FromMinutes(Math.Max(1, o.CacheMinutes)));
        return value;
    }

    /// <summary>"tt0133093", "https://www.imdb.com/title/tt0133093/" → "tt0133093"; anything else null.</summary>
    internal static string? TryGetImdbId(string query)
    {
        var text = query.Trim();
        if (text.Contains(' '))
            return null;
        var match = ImdbIdRegex().Match(text);
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
    }

    private async Task<IReadOnlyList<SearchResultDto>> SearchByImdbIdAsync(string imdbId, CancellationToken ct)
    {
        var found = tmdb.IsConfigured ? await FindOnTmdbAsync(imdbId, ct) : [];
        if (found.Count > 0 || !omdb.IsConfigured)
            return found;

        // TMDB doesn't link this IMDb id (happens for new or obscure titles): ask OMDb for title and year.
        return await FindViaOmdbAsync(imdbId, ct);
    }

    private async Task<List<SearchResultDto>> FindOnTmdbAsync(string imdbId, CancellationToken ct)
    {
        var find = await tmdb.FindByImdbIdAsync(imdbId, ct);
        if (find is null)
            return [];

        var found = new List<SearchResultDto>();
        found.AddRange(find.MovieResults.Select(m => ToSearchResult(m, imdbId, MediaKindDto.Movie)).OfType<SearchResultDto>());
        found.AddRange(find.TvResults.Select(t => ToSearchResult(t, imdbId, MediaKindDto.Tv)).OfType<SearchResultDto>());

        // An episode's IMDb id: offer the show.
        foreach (var showId in find.TvEpisodeResults.Select(e => e.ShowId).OfType<int>().Distinct())
        {
            if (found.Any(r => r.Kind == MediaKindDto.Tv && r.TmdbId == showId))
                continue;
            if (await GetDetailsAsync(MediaKind.Tv, showId, ct) is { } show)
                found.Add(new SearchResultDto(MediaKindDto.Tv, show.TmdbId, show.ImdbId, show.Title, show.Overview,
                    show.ReleaseDate, show.PosterUrl, show.Rating));
        }
        return found;
    }

    /// <summary>OMDb's title and year, searched on TMDB; empty when that finds nothing (no TMDB id = can't be requested).</summary>
    private async Task<IReadOnlyList<SearchResultDto>> FindViaOmdbAsync(string imdbId, CancellationToken ct)
    {
        OmdbTitle? title;
        try
        {
            title = await omdb.GetByImdbIdAsync(imdbId, ct);
        }
        catch (Exception ex) when (ex.IsNotCancelledBy(ct))
        {
            logger.LogWarning("OMDb lookup of {ImdbId} failed: {Reason}", imdbId, IntegrationHttp.Describe(ex));
            return [];
        }

        if (title is null)
            return [];
        if (title.Type == "episode" && title.SeriesImdbId is { } seriesId && seriesId != imdbId)
            return await SearchByImdbIdAsync(seriesId, ct);

        if (tmdb.IsConfigured)
        {
            var isTv = title.Type == "series";
            var candidates = isTv
                ? await tmdb.SearchTvAsync(title.Title, title.Year, ct)
                : await tmdb.SearchMovieAsync(title.Title, title.Year, ct);
            if (candidates.FirstOrDefault() is { } best && ToSearchResult(best, imdbId, isTv ? MediaKindDto.Tv : MediaKindDto.Movie) is { } result)
                return [result with { Rating = result.Rating ?? title.ImdbRating }];
        }

        logger.LogInformation("{ImdbId} ({Title}) is not on TMDB.", imdbId, title.Title);
        return [];
    }

    public async Task<MediaDetailsDto?> GetDetailsAsync(MediaKind kind, int tmdbId, CancellationToken cancellationToken)
    {
        var key = $"reelay:tmdb:details:{kind}:{tmdbId}:{tmdbOptions.CurrentValue.Language}";
        if (cache.TryGetValue(key, out MediaDetailsDto? cached) && cached is not null)
            return cached;

        var details = kind == MediaKind.Movie
            ? await GetMovieDetailsAsync(tmdbId, cancellationToken)
            : await GetTvDetailsAsync(tmdbId, cancellationToken);

        if (details is not null)
            cache.Set(key, details, TimeSpan.FromMinutes(Math.Max(1, tmdbOptions.CurrentValue.CacheMinutes)));

        return details;
    }

    private async Task<MediaDetailsDto?> GetMovieDetailsAsync(int id, CancellationToken ct)
    {
        var movie = await tmdb.GetMovieAsync(id, ct);
        if (movie is null)
            return null;

        return new MediaDetailsDto(
            MediaKindDto.Movie,
            movie.Id,
            NullIfEmpty(movie.ImdbId ?? movie.ExternalIds?.ImdbId),
            movie.Title ?? $"TMDB {id}",
            NullIfEmpty(movie.Overview),
            ParseDate(movie.ReleaseDate),
            ImageUrl(movie.PosterPath, poster: true),
            ImageUrl(movie.BackdropPath, poster: false),
            movie.Runtime is > 0 ? movie.Runtime : null,
            [.. movie.Genres.Select(g => g.Name)],
            Rating(movie.VoteAverage, movie.VoteCount),
            0,
            0,
            [],
            [],
            []);
    }

    private async Task<MediaDetailsDto?> GetTvDetailsAsync(int id, CancellationToken ct)
    {
        var tv = await tmdb.GetTvAsync(id, ct);
        if (tv is null)
            return null;

        var seasons = await LoadSeasonsAsync(tv, ct);
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var seasonDtos = seasons.Select(s => MapSeason(s, today)).ToList();

        // Specials (season 0) are listed, but not counted as part of the show.
        var regular = seasonDtos.Where(s => s.Season > 0).ToList();

        return new MediaDetailsDto(
            MediaKindDto.Tv,
            tv.Id,
            NullIfEmpty(tv.ExternalIds?.ImdbId),
            tv.Name ?? $"TMDB {id}",
            NullIfEmpty(tv.Overview),
            ParseDate(tv.FirstAirDate),
            ImageUrl(tv.PosterPath, poster: true),
            ImageUrl(tv.BackdropPath, poster: false),
            TypicalEpisodeRuntime(tv, seasons),
            [.. tv.Genres.Select(g => g.Name)],
            Rating(tv.VoteAverage, tv.VoteCount),
            regular.Count,
            regular.Sum(s => s.EpisodeCount),
            seasonDtos,
            [],
            []);
    }

    /// <summary>All seasons in parallel (bounded); a season that fails falls back to the summary without episodes.</summary>
    private async Task<IReadOnlyList<TmdbSeason>> LoadSeasonsAsync(TmdbTv tv, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(Math.Max(1, tmdbOptions.CurrentValue.MaxParallelRequests));

        var tasks = tv.Seasons.OrderBy(s => s.SeasonNumber).Select(async summary =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var season = await tmdb.GetSeasonAsync(tv.Id, summary.SeasonNumber, ct);
                if (season is not null)
                {
                    season.Name ??= summary.Name;
                    return season;
                }
            }
            catch (Exception ex) when (ex.IsNotCancelledBy(ct))
            {
                logger.LogWarning("TMDB season {Season} of {TvId} failed: {Reason}",
                    summary.SeasonNumber, tv.Id, IntegrationHttp.Describe(ex));
            }
            finally
            {
                gate.Release();
            }

            return new TmdbSeason { SeasonNumber = summary.SeasonNumber, Name = summary.Name };
        });

        return await Task.WhenAll(tasks);
    }

    private static SeasonDto MapSeason(TmdbSeason season, DateOnly today)
    {
        var episodes = season.Episodes
            .OrderBy(e => e.EpisodeNumber)
            .Select(e =>
            {
                var airDate = ParseDate(e.AirDate);
                return new EpisodeDto(season.SeasonNumber, e.EpisodeNumber, NullIfEmpty(e.Name), airDate,
                    e.Runtime is > 0 ? e.Runtime : null, airDate is { } d && d <= today);
            })
            .ToList();

        return new SeasonDto(season.SeasonNumber, season.Name, episodes.Count, episodes);
    }

    /// <summary>
    /// episode_run_time is mostly empty nowadays; the median of the episodes' runtimes is the robust answer,
    /// then the last aired episode.
    /// </summary>
    internal static int? TypicalEpisodeRuntime(TmdbTv tv, IEnumerable<TmdbSeason> seasons)
    {
        var declared = tv.EpisodeRunTime.Where(r => r > 0).ToList();
        if (declared.Count > 0)
            return Median(declared);

        var runtimes = seasons.Where(s => s.SeasonNumber > 0)
            .SelectMany(s => s.Episodes)
            .Select(e => e.Runtime ?? 0)
            .Where(r => r > 0)
            .ToList();
        if (runtimes.Count > 0)
            return Median(runtimes);

        return tv.LastEpisodeToAir?.Runtime is > 0 ? tv.LastEpisodeToAir.Runtime : null;
    }

    private static int Median(List<int> values)
    {
        values.Sort();
        return values[values.Count / 2];
    }

    /// <summary><paramref name="kind"/> for results without media_type (/find, typed searches); null when neither tells.</summary>
    private SearchResultDto? ToSearchResult(TmdbSearchItem item, string? imdbId, MediaKindDto? kind = null)
    {
        kind ??= item.MediaType switch
        {
            "movie" => MediaKindDto.Movie,
            "tv" => MediaKindDto.Tv,
            _ => null,
        };
        if (kind is null)
            return null;

        var title = kind == MediaKindDto.Movie ? item.Title : item.Name;
        return new SearchResultDto(
            kind.Value,
            item.Id,
            imdbId,
            title ?? item.Title ?? item.Name ?? $"TMDB {item.Id}",
            NullIfEmpty(item.Overview),
            ParseDate(kind == MediaKindDto.Movie ? item.ReleaseDate : item.FirstAirDate),
            ImageUrl(item.PosterPath, poster: true),
            Rating(item.VoteAverage, item.VoteCount));
    }

    private string? ImageUrl(string? path, bool poster)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var o = tmdbOptions.CurrentValue;
        var size = poster ? o.PosterSize : o.BackdropSize;
        return $"{o.ImageBaseUrl.TrimEnd('/')}/{(string.IsNullOrWhiteSpace(size) ? "original" : size.Trim('/'))}/{path.TrimStart('/')}";
    }

    private static double? Rating(double? average, int? count) =>
        average is > 0 && count is not 0 ? Math.Round(average.Value, 1) : null;

    /// <summary>TMDB sends empty strings for unknown dates.</summary>
    internal static DateOnly? ParseDate(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    [GeneratedRegex(@"(?:^|[/=])(tt\d{6,10})(?:$|[/?#&])", RegexOptions.IgnoreCase)]
    private static partial Regex ImdbIdRegex();
}

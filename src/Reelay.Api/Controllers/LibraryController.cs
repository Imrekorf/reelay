using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reelay.Api.Security;
using Reelay.Contracts;
using Reelay.Core.Services;
using Reelay.Integrations.Http;
using Reelay.Integrations.Jellyfin;
using Reelay.Providers.Abstractions;

namespace Reelay.Api.Controllers;

[Route("api/library")]
[Authorize(Policy = Policies.User)]
public sealed class LibraryController(IJellyfinClient jellyfin, IMetadataService metadata, ILogger<LibraryController> logger)
    : ReelayControllerBase
{
    /// <summary>Most ids one bulk call accepts (a page of results is 20 per kind).</summary>
    private const int MaxBulkIds = 100;

    /// <summary>
    /// Whether the title is already in Jellyfin. Series report Partial when only some aired episodes are there,
    /// with the episodes Jellyfin has per season.
    /// </summary>
    [HttpGet("{kind}/{tmdbId:int}")]
    [ProducesResponseType<LibraryStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status502BadGateway, "application/problem+json")]
    public async Task<ActionResult<LibraryStatusDto>> Get(string kind, int tmdbId, CancellationToken cancellationToken)
    {
        if (!TryParseKind(kind, out var mediaKind))
            return InvalidRequest($"Unknown media kind '{kind}' (movie or tv).");
        if (!jellyfin.IsConfigured)
            return Ok(Disabled);
        if (await LoadAsync(cancellationToken) is not { } library)
            return Unavailable();

        return Ok(await StatusAsync(library, mediaKind, tmdbId, cancellationToken));
    }

    /// <summary>
    /// Library state of many titles of one kind at once (for result grids): <c>?ids=1,2,3</c> (max 100).
    /// Returns TMDB id → state; ids that aren't in Jellyfin are included as NotInLibrary.
    /// </summary>
    [HttpGet("{kind}/status")]
    [ProducesResponseType<IReadOnlyDictionary<int, LibraryStateDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status502BadGateway, "application/problem+json")]
    public async Task<ActionResult<IReadOnlyDictionary<int, LibraryStateDto>>> GetMany(
        string kind, [FromQuery] string? ids, CancellationToken cancellationToken)
    {
        if (!TryParseKind(kind, out var mediaKind))
            return InvalidRequest($"Unknown media kind '{kind}' (movie or tv).");

        var wanted = new List<int>();
        foreach (var part in (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, out var id) || id <= 0)
                return InvalidRequest($"'{part}' is not a valid TMDB id.");
            if (!wanted.Contains(id))
                wanted.Add(id);
        }
        if (wanted.Count == 0)
            return InvalidRequest("ids is required (comma separated TMDB ids).");
        if (wanted.Count > MaxBulkIds)
            return InvalidRequest($"At most {MaxBulkIds} ids per call.");

        var result = new Dictionary<int, LibraryStateDto>();
        if (!jellyfin.IsConfigured)
        {
            foreach (var id in wanted)
                result[id] = LibraryStateDto.NotInLibrary;
            return Ok(result);
        }
        if (await LoadAsync(cancellationToken) is not { } library)
            return Unavailable();

        // Only titles that are in the library need the TMDB episode count to tell Partial from Available.
        var statuses = await Task.WhenAll(wanted.Select(async id =>
            (id, status: await StatusAsync(library, mediaKind, id, cancellationToken))));
        foreach (var (id, status) in statuses)
            result[id] = status.State;
        return Ok(result);
    }

    private static readonly LibraryStatusDto Disabled = new(false, LibraryStateDto.NotInLibrary, 0, 0, []);

    private ObjectResult Unavailable() =>
        Problem(title: "Jellyfin unavailable", detail: "Could not read the Jellyfin library.", statusCode: StatusCodes.Status502BadGateway);

    /// <summary>The library snapshot, or null (logged) when Jellyfin can't be read.</summary>
    private async Task<JellyfinLibrary?> LoadAsync(CancellationToken ct)
    {
        try
        {
            return await jellyfin.GetLibraryAsync(ct);
        }
        catch (Exception ex) when (ex is IntegrationException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Could not read the Jellyfin library: {Reason}", ex.Message);
            return null;
        }
    }

    private async Task<LibraryStatusDto> StatusAsync(JellyfinLibrary library, MediaKind kind, int tmdbId, CancellationToken ct)
    {
        if (kind == MediaKind.Movie)
        {
            var has = library.Movies.Contains(tmdbId);
            return new LibraryStatusDto(true, has ? LibraryStateDto.Available : LibraryStateDto.NotInLibrary, has ? 1 : 0, 0, [],
                has ? PlayUrl(library.MovieItemIds, tmdbId) : null);
        }

        if (!library.Series.TryGetValue(tmdbId, out var episodes) || episodes.Count == 0)
            return new LibraryStatusDto(true, LibraryStateDto.NotInLibrary, 0, 0, []);

        var seasons = episodes
            .GroupBy(e => e.Season)
            .OrderBy(g => g.Key)
            .Select(g => new LibrarySeasonDto(g.Key, [.. g.Select(e => e.Episode).Order()]))
            .ToList();

        // Compare with what TMDB says has aired (specials aside); extra files Jellyfin knows don't count towards it.
        MediaDetailsDto? details = null;
        try
        {
            details = await metadata.GetDetailsAsync(kind, tmdbId, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // One failing TMDB lookup shouldn't hide the rest; without totals the series just shows as Partial.
            logger.LogWarning("Could not read TMDB details of {TmdbId} for the library check: {Reason}", tmdbId, ex.Message);
        }

        var aired = details is null
            ? null
            : details.Seasons.Where(s => s.Season > 0).SelectMany(s => s.Episodes).Where(e => e.Aired)
                .Select(e => (e.Season, e.Episode)).ToHashSet();

        var have = aired is null ? episodes.Count(e => e.Season > 0) : aired.Count(episodes.Contains);
        var total = aired?.Count ?? 0;
        var state = have == 0 ? LibraryStateDto.NotInLibrary
            : aired is not null && have >= total ? LibraryStateDto.Available
            : LibraryStateDto.Partial;

        return new LibraryStatusDto(true, state, have, total, seasons,
            state == LibraryStateDto.NotInLibrary ? null : PlayUrl(library.SeriesItemIds, tmdbId));
    }

    private string? PlayUrl(IReadOnlyDictionary<int, string> itemIds, int tmdbId) =>
        itemIds.TryGetValue(tmdbId, out var itemId) ? jellyfin.GetWebUrl(itemId) : null;

    private static bool TryParseKind(string value, out MediaKind kind)
    {
        kind = value.ToLowerInvariant() switch
        {
            "movie" or "movies" => MediaKind.Movie,
            "tv" or "show" or "shows" or "series" => MediaKind.Tv,
            _ => 0,
        };
        return kind != 0;
    }
}

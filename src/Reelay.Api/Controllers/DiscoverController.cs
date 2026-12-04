using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reelay.Api.Security;
using Reelay.Contracts;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Api.Controllers;

/// <summary>Browse lists for the home page: trending, popular and genres (TMDB).</summary>
[Route("api/discover")]
[Authorize(Policy = Policies.User)]
public sealed class DiscoverController(IMetadataService metadata) : ReelayControllerBase
{
    [HttpGet("trending")]
    [ProducesResponseType<IReadOnlyList<SearchResultDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<SearchResultDto>>> Trending(CancellationToken cancellationToken) =>
        Ok(await metadata.GetTrendingAsync(cancellationToken));

    [HttpGet("{kind}/popular")]
    [ProducesResponseType<IReadOnlyList<SearchResultDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    public async Task<ActionResult<IReadOnlyList<SearchResultDto>>> Popular(
        string kind, [FromQuery] int page, CancellationToken cancellationToken) =>
        TryParseKind(kind, out var mediaKind)
            ? Ok(await metadata.GetPopularAsync(mediaKind, Math.Max(1, page), cancellationToken))
            : UnknownKind(kind);

    [HttpGet("{kind}/genres")]
    [ProducesResponseType<IReadOnlyList<GenreDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    public async Task<ActionResult<IReadOnlyList<GenreDto>>> Genres(string kind, CancellationToken cancellationToken) =>
        TryParseKind(kind, out var mediaKind)
            ? Ok(await metadata.GetGenresAsync(mediaKind, cancellationToken))
            : UnknownKind(kind);

    [HttpGet("{kind}/genres/{genreId:int}")]
    [ProducesResponseType<IReadOnlyList<SearchResultDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    public async Task<ActionResult<IReadOnlyList<SearchResultDto>>> ByGenre(
        string kind, int genreId, [FromQuery] int page, CancellationToken cancellationToken) =>
        TryParseKind(kind, out var mediaKind)
            ? Ok(await metadata.GetByGenreAsync(mediaKind, genreId, Math.Max(1, page), cancellationToken))
            : UnknownKind(kind);

    /// <summary>
    /// Titles that have ALL the comma separated <paramref name="genres"/> (TMDB ids); none = any title.
    /// <paramref name="sort"/> defaults to popularity (descending). <paramref name="from"/>/<paramref name="to"/>
    /// (yyyy-MM-dd, inclusive) bound the release date (movies) or first air date (series).
    /// </summary>
    [HttpGet("{kind}/browse")]
    [ProducesResponseType<IReadOnlyList<SearchResultDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    public async Task<ActionResult<IReadOnlyList<SearchResultDto>>> Browse(
        string kind, [FromQuery] string? genres, [FromQuery] int page, CancellationToken cancellationToken,
        [FromQuery] DiscoverSortDto sort = DiscoverSortDto.PopularityDesc, [FromQuery] DateOnly? from = null, [FromQuery] DateOnly? to = null)
    {
        if (!TryParseKind(kind, out var mediaKind))
            return UnknownKind(kind);
        if (!Enum.IsDefined(sort))
            return InvalidRequest($"Unknown sort '{sort}'.");
        if (from is not null && to is not null && from > to)
            return InvalidRequest("'from' must not be after 'to'.");

        var ids = new List<int>();
        foreach (var part in (genres ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, out var id) || id <= 0)
                return InvalidRequest($"Invalid genre id '{part}'.");
            ids.Add(id);
        }

        return Ok(await metadata.GetByGenresAsync(mediaKind, ids, sort, from, to, Math.Max(1, page), cancellationToken));
    }

    private ObjectResult UnknownKind(string kind) => InvalidRequest($"Unknown media kind '{kind}' (movie or tv).");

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

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reelay.Api.Security;
using Reelay.Api.Services;
using Reelay.Contracts;
using Reelay.Providers.Abstractions;

namespace Reelay.Api.Controllers;

[Route("api/media/{kind}/{tmdbId:int}")]
[Authorize(Policy = Policies.User)]
public sealed class MediaController(MediaDetailsService media) : ReelayControllerBase
{
    /// <summary>Details with seasons/episodes and provider availability (comma separated <paramref name="providers"/> filter).</summary>
    [HttpGet]
    [ProducesResponseType<MediaDetailsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MediaDetailsDto>> Get(
        string kind, int tmdbId, [FromQuery] string? providers, [FromQuery] int? season, [FromQuery] int? episode,
        CancellationToken cancellationToken, [FromQuery] bool sources = true) =>
        TryParseKind(kind, out var mediaKind)
            ? OkOrNotFound(await media.GetAsync(mediaKind, tmdbId, ParseProviders(providers), season, episode, sources, cancellationToken))
            : UnknownKind(kind);

    /// <summary>
    /// Quick availability per provider (cached resolves merged in). Slower than the details, so a UI can show
    /// <c>GET …?sources=false</c> first and ask for this afterwards.
    /// </summary>
    [HttpGet("availability")]
    [ProducesResponseType<IReadOnlyList<SourceAvailabilityDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<SourceAvailabilityDto>>> Availability(
        string kind, int tmdbId, [FromQuery] string? providers, [FromQuery] int? season, [FromQuery] int? episode,
        CancellationToken cancellationToken) =>
        TryParseKind(kind, out var mediaKind)
            ? OkOrNotFound(await media.GetAvailabilityAsync(mediaKind, tmdbId, ParseProviders(providers), season, episode, cancellationToken))
            : UnknownKind(kind);

    /// <summary>Full resolve on the selected providers ("Check sources"); results are cached.</summary>
    [HttpGet("sources")]
    [ProducesResponseType<IReadOnlyList<SourceAvailabilityDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<SourceAvailabilityDto>>> Sources(
        string kind, int tmdbId, [FromQuery] int? season, [FromQuery] int? episode, [FromQuery] string? providers,
        CancellationToken cancellationToken) =>
        TryParseKind(kind, out var mediaKind)
            ? OkOrNotFound(await media.ResolveSourcesAsync(mediaKind, tmdbId, ParseProviders(providers), season, episode, cancellationToken))
            : UnknownKind(kind);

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

    private static IReadOnlyList<string>? ParseProviders(string? providers)
    {
        var keys = (providers ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(k => k.ToLowerInvariant())
            .Distinct()
            .ToList();
        return keys.Count == 0 ? null : keys;
    }
}

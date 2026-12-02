using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reelay.Api.Security;
using Reelay.Contracts;
using Reelay.Core.Services;

namespace Reelay.Api.Controllers;

[Route("api/search")]
[Authorize(Policy = Policies.User)]
public sealed class SearchController(IMetadataService metadata) : ReelayControllerBase
{
    /// <summary>Title search (movies and TV) or IMDb id lookup ("tt1234567").</summary>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<SearchResultDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    public async Task<ActionResult<IReadOnlyList<SearchResultDto>>> Search([FromQuery] string? query, CancellationToken cancellationToken) =>
        string.IsNullOrWhiteSpace(query)
            ? InvalidRequest("query is required.")
            : Ok(await metadata.SearchAsync(query.Trim(), cancellationToken));
}

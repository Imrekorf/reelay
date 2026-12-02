using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Reelay.Api.Options;
using Reelay.Api.Security;
using Reelay.Contracts;
using Reelay.Core.Services;

namespace Reelay.Api.Controllers;

[Route("api/requests")]
[Authorize(Policy = Policies.User)]
public sealed class RequestsController(IRequestService requests, IOptions<ApiOptions> apiOptions) : ReelayControllerBase
{
    private const int DefaultPageSize = 25;
    private const int MaxPageSize = 100;

    /// <summary>Requests, newest first; optional status filter ("Active", "Failed"…). Page size 1–100.</summary>
    [HttpGet]
    [ProducesResponseType<PagedResult<RequestSummaryDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    public async Task<ActionResult<PagedResult<RequestSummaryDto>>> List(
        [FromQuery] string? status, [FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken cancellationToken)
    {
        if (!TryParseStatus(status, out var statusFilter))
            return InvalidRequest($"Unknown status '{status}' ({string.Join(", ", Enum.GetNames<RequestStatusDto>())}).");

        var size = Math.Clamp(pageSize ?? DefaultPageSize, 1, MaxPageSize);
        return Ok(await requests.ListAsync(statusFilter, Math.Max(1, page ?? 1), size, cancellationToken));
    }

    /// <summary>A request with its jobs (movie or episodes) and provider attempts.</summary>
    [HttpGet("{id:guid}")]
    [ProducesResponseType<RequestDetailsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RequestDetailsDto>> Get(Guid id, CancellationToken cancellationToken) =>
        OkOrNotFound(await requests.GetAsync(id, cancellationToken));

    /// <summary>Queues a movie, or the selected seasons/episodes of a show (all aired episodes when none are given).</summary>
    [HttpPost]
    [ProducesResponseType<RequestDetailsDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    public async Task<ActionResult<RequestDetailsDto>> Create([FromBody] CreateRequestDto request, CancellationToken cancellationToken)
    {
        var details = await requests.CreateAsync(request, HttpContext.RequestSource(apiOptions.Value), User.CallerName(), cancellationToken);
        return CreatedAtAction(nameof(Get), new { id = details.Summary.Id }, details);
    }

    /// <summary>Cancels the unfinished jobs; running downloads are stopped.</summary>
    [HttpPost("{id:guid}/cancel")]
    [ProducesResponseType<RequestDetailsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RequestDetailsDto>> Cancel(Guid id, CancellationToken cancellationToken) =>
        await requests.CancelAsync(id, cancellationToken) ? await Get(id, cancellationToken) : NotFound();

    /// <summary>Queues the failed and cancelled jobs again.</summary>
    [HttpPost("{id:guid}/retry")]
    [ProducesResponseType<RequestDetailsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RequestDetailsDto>> Retry(Guid id, CancellationToken cancellationToken) =>
        await requests.RetryAsync(id, cancellationToken) ? await Get(id, cancellationToken) : NotFound();

    /// <summary>Stops its downloads and deletes the request and its jobs; imported files and provider attempts stay.</summary>
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [Authorize(Policy = Policies.Admin)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken) =>
        await requests.DeleteAsync(id, cancellationToken) ? NoContent() : NotFound();

    private static bool TryParseStatus(string? value, out RequestStatusDto? status)
    {
        status = null;
        if (string.IsNullOrWhiteSpace(value))
            return true;
        if (!Enum.TryParse<RequestStatusDto>(value, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            return false;
        status = parsed;
        return true;
    }
}

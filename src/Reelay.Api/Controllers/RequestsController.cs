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

    [HttpGet]
    public async Task<ActionResult<PagedResult<RequestSummaryDto>>> List(
        [FromQuery] string? status, [FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken cancellationToken)
    {
        if (!TryParseStatus(status, out var statusFilter))
            return InvalidRequest($"Unknown status '{status}' ({string.Join(", ", Enum.GetNames<RequestStatusDto>())}).");

        var size = Math.Clamp(pageSize ?? DefaultPageSize, 1, MaxPageSize);
        return Ok(await requests.ListAsync(statusFilter, Math.Max(1, page ?? 1), size, cancellationToken));
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<RequestDetailsDto>> Get(Guid id, CancellationToken cancellationToken) =>
        OkOrNotFound(await requests.GetAsync(id, cancellationToken));

    [HttpPost]
    public async Task<ActionResult<RequestDetailsDto>> Create([FromBody] CreateRequestDto request, CancellationToken cancellationToken)
    {
        var details = await requests.CreateAsync(request, HttpContext.RequestSource(apiOptions.Value), User.CallerName(), cancellationToken);
        return CreatedAtAction(nameof(Get), new { id = details.Summary.Id }, details);
    }

    [HttpPost("{id:guid}/cancel")]
    public async Task<ActionResult<RequestDetailsDto>> Cancel(Guid id, CancellationToken cancellationToken) =>
        await requests.CancelAsync(id, cancellationToken) ? await Get(id, cancellationToken) : NotFound();

    [HttpPost("{id:guid}/retry")]
    public async Task<ActionResult<RequestDetailsDto>> Retry(Guid id, CancellationToken cancellationToken) =>
        await requests.RetryAsync(id, cancellationToken) ? await Get(id, cancellationToken) : NotFound();

    [HttpDelete("{id:guid}")]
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

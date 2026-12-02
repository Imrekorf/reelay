using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reelay.Api.Security;
using Reelay.Api.Services;
using Reelay.Contracts;

namespace Reelay.Api.Controllers;

[Route("api/apikeys")]
[Authorize(Policy = Policies.Admin)]
public sealed class ApiKeysController(ApiKeyService apiKeys) : ReelayControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<ApiKeyDto>>> List(CancellationToken cancellationToken) =>
        Ok(await apiKeys.ListAsync(cancellationToken));

    /// <summary>Role User or Admin. The response is the only time the full key is shown.</summary>
    [HttpPost]
    public async Task<ActionResult<CreatedApiKeyDto>> Create([FromBody] CreateApiKeyDto request, CancellationToken cancellationToken)
    {
        var result = await apiKeys.CreateAsync(request, cancellationToken);
        return result.Value is { } created
            ? Created($"/api/apikeys/{created.Key.Id}", created)
            : FromResult(result);
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken) =>
        await apiKeys.DeleteAsync(id, cancellationToken) ? NoContent() : NotFound();
}

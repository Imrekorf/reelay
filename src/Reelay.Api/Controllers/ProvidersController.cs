using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reelay.Api.Security;
using Reelay.Contracts;
using Reelay.Core.Services;

namespace Reelay.Api.Controllers;

[Route("api/providers")]
[Authorize(Policy = Policies.User)]
public sealed class ProvidersController(IProviderCatalog catalog) : ReelayControllerBase
{
    /// <summary>All providers with their score, statistics and settings.</summary>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<ProviderDto>>> List(CancellationToken cancellationToken) =>
        Ok(await catalog.ListAsync(cancellationToken));

    /// <summary>One provider by key ("vidlink").</summary>
    [HttpGet("{key}")]
    [ProducesResponseType<ProviderDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ProviderDto>> Get(string key, CancellationToken cancellationToken) =>
        OkOrNotFound(await catalog.GetAsync(key, cancellationToken));

    /// <summary>Enable/disable and change settings (a null setting value resets it to the default).</summary>
    [HttpPut("{key}")]
    [ProducesResponseType<ProviderDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [Authorize(Policy = Policies.Admin)]
    public async Task<ActionResult<ProviderDto>> Update(string key, [FromBody] UpdateProviderDto update, CancellationToken cancellationToken) =>
        OkOrNotFound(await catalog.UpdateAsync(key, update, User.CallerName(), cancellationToken));
}

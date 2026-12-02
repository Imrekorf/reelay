using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reelay.Api.Security;
using Reelay.Core.Services;

namespace Reelay.Api.Controllers;

[Route("api/integrations")]
[Authorize(Policy = Policies.Admin)]
public sealed class IntegrationsController(IIntegrationHealth health) : ReelayControllerBase
{
    /// <summary>Connectivity of TMDB, OMDb, Radarr, Sonarr, Jellyfin, Bazarr and the download tools.</summary>
    [HttpGet("health")]
    public async Task<ActionResult<IReadOnlyList<IntegrationStatus>>> Health(CancellationToken cancellationToken) =>
        Ok(await health.CheckAsync(cancellationToken));
}

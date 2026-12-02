using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Reelay.Api.Options;
using Reelay.Api.Security;
using Reelay.Contracts;

namespace Reelay.Api.Controllers;

[Route("api/me")]
[Authorize(Policy = Policies.User)]
public sealed class MeController(IOptions<AuthOptions> auth) : ReelayControllerBase
{
    /// <summary>The caller's name and roles, and whether they are an admin.</summary>
    [HttpGet]
    public ActionResult<WhoAmIDto> Get()
    {
        var roles = User.FindAll(ClaimTypes.Role).Select(c => c.Value).Distinct(StringComparer.Ordinal).Order().ToList();
        return Ok(new WhoAmIDto(User.CallerName(), roles, User.IsInRole(auth.Value.AdminRole)));
    }
}

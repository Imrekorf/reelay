using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Reelay.Api.Security;
using Reelay.Contracts;
using Reelay.Extensions;
using Reelay.Extensions.Installing;
using Reelay.Extensions.Repositories;

namespace Reelay.Api.Controllers;

/// <summary>Extension repositories and installed extensions (docs/extensions.md).</summary>
[Route("api/extensions")]
[Authorize(Policy = Policies.Admin)]
[ExtensionErrors]
[ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
public sealed class ExtensionsController(ExtensionRepositoryService repositories, ExtensionInstaller installer, ExtensionCatalog catalog)
    : ReelayControllerBase
{
    [HttpGet("repositories")]
    public async Task<ActionResult<IReadOnlyList<ExtensionRepositoryDto>>> ListRepositories(CancellationToken cancellationToken) =>
        Ok(await repositories.ListAsync(cancellationToken));

    /// <summary>Fetches and checks a repository without adding it; show its key id for the admin to confirm.</summary>
    [HttpPost("repositories/preview")]
    public async Task<ActionResult<ExtensionRepositoryPreviewDto>> PreviewRepository([FromBody] AddExtensionRepositoryDto request, CancellationToken cancellationToken) =>
        Ok(await repositories.PreviewAsync(request.Url, request.AccessToken, cancellationToken));

    /// <summary>Adds the repository and pins its key; KeyId must be the one the preview showed.</summary>
    [HttpPost("repositories")]
    [ProducesResponseType<ExtensionRepositoryDto>(StatusCodes.Status201Created)]
    public async Task<ActionResult<ExtensionRepositoryDto>> AddRepository([FromBody] AddExtensionRepositoryDto request, CancellationToken cancellationToken)
    {
        var added = await repositories.AddAsync(request, cancellationToken);
        return Created($"/api/extensions/repositories/{added.Id}", added);
    }

    /// <summary>Fetches the index again. A refused index keeps the last good one; see LastError.</summary>
    [HttpPost("repositories/{id:guid}/refresh")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ExtensionRepositoryDto>> RefreshRepository(Guid id, CancellationToken cancellationToken) =>
        OkOrNotFound(await repositories.RefreshAsync(id, cancellationToken));

    /// <summary>Replaces the access token of a private repository (null or empty removes it).</summary>
    [HttpPut("repositories/{id:guid}/token")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ExtensionRepositoryDto>> SetAccessToken(Guid id, [FromBody] SetAccessTokenDto request, CancellationToken cancellationToken) =>
        OkOrNotFound(await repositories.SetAccessTokenAsync(id, request.AccessToken, cancellationToken));

    /// <summary>Removes a repository whose extensions are all uninstalled.</summary>
    [HttpDelete("repositories/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RemoveRepository(Guid id, CancellationToken cancellationToken) =>
        await repositories.RemoveAsync(id, cancellationToken) ? NoContent() : NotFound();

    /// <summary>Every extension the repositories offer, with installed version, update and compatibility flags.</summary>
    [HttpGet("available")]
    public async Task<ActionResult<IReadOnlyList<AvailableExtensionDto>>> ListAvailable(CancellationToken cancellationToken) =>
        Ok(await catalog.ListAvailableAsync(cancellationToken));

    [HttpGet("installed")]
    public async Task<ActionResult<IReadOnlyList<InstalledExtensionDto>>> ListInstalled(CancellationToken cancellationToken) =>
        Ok(await catalog.ListInstalledAsync(cancellationToken));

    /// <summary>Installs the latest compatible version; its providers then appear on the providers page.</summary>
    [HttpPost("{id}/install")]
    public async Task<ActionResult<InstalledExtensionDto>> Install(string id, CancellationToken cancellationToken)
    {
        await installer.InstallAsync(id, cancellationToken);
        return OkOrNotFound(await catalog.GetInstalledAsync(id, cancellationToken));
    }

    /// <summary>Updates an installed extension to the latest version its repository offers.</summary>
    [HttpPost("{id}/update")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<InstalledExtensionDto>> Update(string id, CancellationToken cancellationToken)
    {
        if (await catalog.GetInstalledAsync(id, cancellationToken) is null)
            return NotFound();
        return await Install(id, cancellationToken);
    }

    /// <summary>Whether the update service installs new versions of this extension (those adding hosts still wait).</summary>
    [HttpPut("{id}/auto-update")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<InstalledExtensionDto>> SetAutoUpdate(string id, [FromBody] SetAutoUpdateDto request, CancellationToken cancellationToken) =>
        await installer.SetAutoUpdateAsync(id, request.Enabled, cancellationToken)
            ? OkOrNotFound(await catalog.GetInstalledAsync(id, cancellationToken))
            : NotFound();

    /// <summary>Removes the extension and its providers (their settings and history stay).</summary>
    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Uninstall(string id, CancellationToken cancellationToken) =>
        await installer.UninstallAsync(id, cancellationToken) ? NoContent() : NotFound();

    /// <summary>Turns <see cref="ExtensionException"/> into 400 with its message.</summary>
    private sealed class ExtensionErrorsAttribute : ExceptionFilterAttribute
    {
        public override void OnException(ExceptionContext context)
        {
            if (context.Exception is not ExtensionException ex)
                return;
            context.Result = new ObjectResult(new ProblemDetails { Title = "Invalid request", Detail = ex.Message, Status = StatusCodes.Status400BadRequest })
            {
                StatusCode = StatusCodes.Status400BadRequest,
            };
            context.ExceptionHandled = true;
        }
    }
}

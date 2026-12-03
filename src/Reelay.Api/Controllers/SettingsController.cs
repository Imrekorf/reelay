using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reelay.Api.Security;
using Reelay.Api.Services;
using Reelay.Contracts;

namespace Reelay.Api.Controllers;

[Route("api/settings")]
[Authorize(Policy = Policies.Admin)]
public sealed class SettingsController(SettingsService settings) : ReelayControllerBase
{
    /// <summary>Every setting with its effective value (secrets masked) and the layer it comes from.</summary>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<SettingDto>>> List(CancellationToken cancellationToken) =>
        Ok(await settings.ListAsync(cancellationToken));

    /// <summary>One setting by key ("Downloader:ConcurrentFragments").</summary>
    [HttpGet("{key}")]
    [ProducesResponseType<SettingDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SettingDto>> Get(string key, CancellationToken cancellationToken) =>
        OkOrNotFound(await settings.GetAsync(key, cancellationToken));

    /// <summary>One setting with its secret value unmasked. Read-only (bootstrap) settings can't be revealed.</summary>
    [HttpGet("{key}/reveal")]
    [ProducesResponseType<SettingDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SettingDto>> Reveal(string key, CancellationToken cancellationToken) =>
        FromResult(await settings.RevealAsync(key, cancellationToken));

    /// <summary>Saves a database override, which wins over config.ini and env. Lists are comma separated.</summary>
    [HttpPut("{key}")]
    [ProducesResponseType<SettingDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SettingDto>> Update(string key, [FromBody] UpdateSettingDto update, CancellationToken cancellationToken) =>
        FromResult(await settings.UpdateAsync(key, update.Value, User.CallerName(), cancellationToken));

    /// <summary>Removes the override: the config.ini/env/default value applies again.</summary>
    [HttpDelete("{key}")]
    [ProducesResponseType<SettingDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SettingDto>> Reset(string key, CancellationToken cancellationToken) =>
        FromResult(await settings.ResetAsync(key, cancellationToken));
}

using Microsoft.AspNetCore.Mvc;
using Reelay.Api.Services;

namespace Reelay.Api.Controllers;

[ApiController]
[Produces("application/json")]
public abstract class ReelayControllerBase : ControllerBase
{
    protected ObjectResult InvalidRequest(string detail) =>
        Problem(title: "Invalid request", detail: detail, statusCode: StatusCodes.Status400BadRequest);

    protected ActionResult<T> OkOrNotFound<T>(T? value) => value is null ? NotFound() : Ok(value);

    protected ActionResult<T> FromResult<T>(ServiceResult<T> result) => result.Status switch
    {
        ServiceStatus.Ok => Ok(result.Value),
        ServiceStatus.NotFound => NotFound(),
        _ => InvalidRequest(result.Error!),
    };
}

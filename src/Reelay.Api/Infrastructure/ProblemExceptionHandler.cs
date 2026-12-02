using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Reelay.Core.Services;
using Reelay.Integrations.Http;

namespace Reelay.Api.Infrastructure;

/// <summary>Turns exceptions into ProblemDetails; unexpected ones show their message only in Development.</summary>
public sealed class ProblemExceptionHandler(
    IProblemDetailsService problemDetails,
    IHostEnvironment environment,
    ILogger<ProblemExceptionHandler> logger) : IExceptionHandler
{
    private const int ClientClosedRequest = 499;

    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        var problem = ToProblem(exception, context.RequestAborted.IsCancellationRequested);
        Log(context, exception, problem.Status!.Value);

        context.Response.StatusCode = problem.Status.Value;
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext { HttpContext = context, Exception = exception, ProblemDetails = problem });
    }

    private ProblemDetails ToProblem(Exception exception, bool clientGone) => exception switch
    {
        RequestValidationException e => Problem(StatusCodes.Status400BadRequest, "Invalid request", e.Message),
        BadHttpRequestException e => Problem(e.StatusCode, "Bad request", e.Message),
        // No status: the integration is not configured or not reachable.
        IntegrationException { Status: null } e => Problem(StatusCodes.Status503ServiceUnavailable, "Integration unavailable", e.Message),
        IntegrationException e => Problem(StatusCodes.Status502BadGateway, "Integration error", e.Message),
        OperationCanceledException when clientGone => Problem(ClientClosedRequest, "Client closed request", null),
        _ => Problem(StatusCodes.Status500InternalServerError, "Internal server error", environment.IsDevelopment() ? exception.Message : null),
    };

    private static ProblemDetails Problem(int status, string title, string? detail) => new() { Status = status, Title = title, Detail = detail };

    private void Log(HttpContext context, Exception exception, int status)
    {
        if (status == StatusCodes.Status500InternalServerError)
            logger.LogError(exception, "Unhandled error on {Method} {Path}", context.Request.Method, context.Request.Path);
        else if (status >= 500)
            logger.LogWarning("{Method} {Path}: {Message}", context.Request.Method, context.Request.Path, exception.Message);
    }
}

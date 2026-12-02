using System.Net;

namespace Reelay.Client;

/// <summary>A non-success response from the Reelay API, built from its ProblemDetails body when present.</summary>
public sealed class ReelayApiException(int status, string title, string? detail, IReadOnlyDictionary<string, string[]>? errors = null)
    : Exception(detail is null ? title : $"{title}: {detail}")
{
    public int Status { get; } = status;
    public string Title { get; } = title;
    public string? Detail { get; } = detail;

    /// <summary>Validation errors (ValidationProblemDetails), keyed by field.</summary>
    public IReadOnlyDictionary<string, string[]> Errors { get; } = errors ?? new Dictionary<string, string[]>();

    public bool IsUnauthorized => Status == (int)HttpStatusCode.Unauthorized;
    public bool IsForbidden => Status == (int)HttpStatusCode.Forbidden;
    public bool IsNotFound => Status == (int)HttpStatusCode.NotFound;

    /// <summary>Best human-readable text: detail, else validation errors, else title.</summary>
    public string UserMessage =>
        !string.IsNullOrWhiteSpace(Detail) ? Detail!
        : Errors.Count > 0 ? string.Join(" ", Errors.SelectMany(e => e.Value))
        : Title;
}

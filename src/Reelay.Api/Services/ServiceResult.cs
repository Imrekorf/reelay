namespace Reelay.Api.Services;

public enum ServiceStatus { Ok, NotFound, Invalid }

/// <summary>Outcome of an API service call; controllers turn it into a response.</summary>
public sealed record ServiceResult<T>(ServiceStatus Status, T? Value = default, string? Error = null)
{
    public static ServiceResult<T> Ok(T value) => new(ServiceStatus.Ok, value);
    public static ServiceResult<T> NotFound() => new(ServiceStatus.NotFound);
    public static ServiceResult<T> Invalid(string error) => new(ServiceStatus.Invalid, Error: error);

    /// <summary>The same failure for another result type.</summary>
    public ServiceResult<TOther> Failure<TOther>() => new(Status, Error: Error);
}

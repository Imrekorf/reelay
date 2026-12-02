namespace Reelay.Core.Infrastructure;

public static class ExceptionExtensions
{
    /// <summary>For catch filters: true for any failure, false when the caller's own token cancelled the work.</summary>
    public static bool IsNotCancelledBy(this Exception ex, CancellationToken ct) =>
        ex is not OperationCanceledException || !ct.IsCancellationRequested;
}

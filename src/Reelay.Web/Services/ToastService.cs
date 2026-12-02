using Reelay.Client;

namespace Reelay.Web.Services;

public enum ToastKind { Info, Success, Error }

public sealed record Toast(Guid Id, ToastKind Kind, string Title, string? Message);

/// <summary>Per-circuit toast notifications.</summary>
public sealed class ToastService
{
    private readonly List<Toast> toasts = [];
    private readonly Lock sync = new();

    public event Action? Changed;

    public IReadOnlyList<Toast> Current
    {
        get { lock (sync) return toasts.ToList(); }
    }

    public void Success(string title, string? message = null) => Show(ToastKind.Success, title, message);
    public void Info(string title, string? message = null) => Show(ToastKind.Info, title, message);
    public void Error(string title, string? message = null) => Show(ToastKind.Error, title, message);

    public void Error(Exception ex, string? title = null) => Show(ToastKind.Error, title ?? TitleOf(ex), MessageOf(ex));

    public void Dismiss(Guid id)
    {
        lock (sync) toasts.RemoveAll(t => t.Id == id);
        Changed?.Invoke();
    }

    private void Show(ToastKind kind, string title, string? message)
    {
        var toast = new Toast(Guid.NewGuid(), kind, title, message);
        lock (sync)
        {
            toasts.Add(toast);
            if (toasts.Count > 5) toasts.RemoveAt(0);
        }
        Changed?.Invoke();
        _ = DismissLaterAsync(toast.Id, kind == ToastKind.Error ? 8000 : 4000);
    }

    private async Task DismissLaterAsync(Guid id, int ms)
    {
        await Task.Delay(ms);
        Dismiss(id);
    }

    public static string TitleOf(Exception ex) => ex is ReelayApiException api ? api.Title : "Something went wrong";

    public static string MessageOf(Exception ex) => ex is ReelayApiException api ? api.UserMessage : ex.Message;
}

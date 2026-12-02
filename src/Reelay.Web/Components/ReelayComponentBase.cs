using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Options;
using Reelay.Client;
using Reelay.Web.Options;
using Reelay.Web.Services;

namespace Reelay.Web.Components;

/// <summary>Base for pages that talk to the API: error capture, cancellation on dispose, polling.</summary>
public abstract class ReelayComponentBase : ComponentBase, IDisposable
{
    private readonly CancellationTokenSource disposed = new();

    [Inject] protected ReelayApiClient Api { get; set; } = default!;
    [Inject] protected ToastService Toasts { get; set; } = default!;
    [Inject] protected NavigationManager Nav { get; set; } = default!;
    [Inject] protected IOptions<WebOptions> WebOptions { get; set; } = default!;
    [Inject] protected IOptions<AppOptions> AppOptions { get; set; } = default!;

    protected CancellationToken Aborted => disposed.Token;

    /// <summary>Runs an API call; on failure stores the error (for inline display) and returns default.</summary>
    protected async Task<T?> TryAsync<T>(Func<CancellationToken, Task<T>> call, Action<Exception>? onError = null)
    {
        try
        {
            return await call(Aborted);
        }
        catch (OperationCanceledException) when (Aborted.IsCancellationRequested)
        {
            return default;
        }
        catch (Exception ex)
        {
            (onError ?? (e => Toasts.Error(e)))(ex);
            return default;
        }
    }

    /// <summary>Runs an action (POST/PUT/DELETE) and shows a toast on failure. Returns success.</summary>
    protected async Task<bool> TryAsync(Func<CancellationToken, Task> call, string? successMessage = null)
    {
        var ok = await TryAsync(async ct => { await call(ct); return true; });
        if (ok && successMessage is not null) Toasts.Success(successMessage);
        return ok;
    }

    /// <summary>
    /// Polls until the component is disposed (the circuit is gone or the user navigated away).
    /// <paramref name="tick"/> returns true while something is active (fast interval), false when idle.
    /// </summary>
    protected void StartPolling(Func<CancellationToken, Task<bool>> tick, bool initiallyActive)
    {
        var options = WebOptions.Value;
        _ = Task.Run(async () =>
        {
            var active = initiallyActive;
            while (!Aborted.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, active ? options.ActivePollSeconds : options.IdlePollSeconds)), Aborted);
                    active = await InvokeAsyncResult(() => tick(Aborted));
                    await InvokeAsync(StateHasChanged);
                }
                catch (OperationCanceledException) when (Aborted.IsCancellationRequested)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch
                {
                    // A failed tick is shown by the page; keep polling slowly.
                    active = false;
                }
            }
        });
    }

    private async Task<bool> InvokeAsyncResult(Func<Task<bool>> work)
    {
        var result = false;
        await InvokeAsync(async () => result = await work());
        return result;
    }

    protected string PageTitle(string title) => $"{title} · {AppOptions.Value.Name}";

    protected void SignInAgain() =>
        Nav.NavigateTo($"account/login?returnUrl={Uri.EscapeDataString("/" + Nav.ToBaseRelativePath(Nav.Uri))}", forceLoad: true);

    public virtual void Dispose()
    {
        if (!disposed.IsCancellationRequested) disposed.Cancel();
        GC.SuppressFinalize(this);
    }
}

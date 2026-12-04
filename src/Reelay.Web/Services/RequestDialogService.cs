using Reelay.Contracts;

namespace Reelay.Web.Services;

/// <summary>Per-circuit state of the "Request" pop-up: any poster opens it, the host in the layout shows it.</summary>
public sealed class RequestDialogService
{
    public SearchResultDto? Current { get; private set; }

    public event Action? Changed;

    public void Open(SearchResultDto item)
    {
        Current = item;
        Changed?.Invoke();
    }

    public void Close()
    {
        if (Current is null) return;
        Current = null;
        Changed?.Invoke();
    }
}

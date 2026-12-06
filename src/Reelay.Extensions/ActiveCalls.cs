using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Reelay.Extensions;

/// <summary>
/// Provider calls running in the extension host, by random id. The gateway serves HTTP only for a running call,
/// and knows which provider it is for.
/// </summary>
public sealed class ActiveCalls
{
    private readonly ConcurrentDictionary<string, string> _providerByCall = new();

    public Call Begin(string providerKey)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        _providerByCall[id] = providerKey;
        return new Call(this, id);
    }

    public string? ProviderOf(string callId) => _providerByCall.GetValueOrDefault(callId);

    public sealed class Call(ActiveCalls owner, string id) : IDisposable
    {
        public string Id => id;

        public void Dispose() => owner._providerByCall.TryRemove(id, out _);
    }
}

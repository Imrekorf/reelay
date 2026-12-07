using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Reelay.Extensions;

/// <summary>
/// Provider calls running in the extension host, by random id. The gateway serves HTTP only for a running call,
/// and only to the hosts that call may reach.
/// </summary>
public sealed class ActiveCalls
{
    private readonly ConcurrentDictionary<string, Call> _calls = new();

    /// <param name="allowedHosts">Null = any public host (sideloaded providers).</param>
    public Call Begin(string providerKey, HostAllowlist? allowedHosts = null)
    {
        var call = new Call(this, Convert.ToHexString(RandomNumberGenerator.GetBytes(16)), providerKey, allowedHosts);
        _calls[call.Id] = call;
        return call;
    }

    public Call? Get(string callId) => _calls.GetValueOrDefault(callId);

    public sealed class Call(ActiveCalls owner, string id, string providerKey, HostAllowlist? allowedHosts) : IDisposable
    {
        public string Id => id;

        public string ProviderKey => providerKey;

        public bool Allows(string host) => allowedHosts?.Allows(host) ?? true;

        public void Dispose() => owner._calls.TryRemove(id, out _);
    }
}

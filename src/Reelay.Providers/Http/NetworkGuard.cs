using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace Reelay.Providers.Http;

/// <summary>
/// Keeps provider traffic off the local network (loopback, private, link-local, CGNAT, multicast, reserved), so
/// a provider can't reach the router, Jellyfin or Keycloak. Checked on the resolved addresses of every
/// connection, which covers redirects and DNS rebinding. <see cref="ProviderHttpOptions.AllowPrivateNetworks"/>
/// turns it off.
/// </summary>
public sealed class NetworkGuard(IOptionsMonitor<ProviderHttpOptions> options)
{
    private static readonly IPNetwork[] NonPublicNetworks =
    [
        .. new[]
        {
            "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12",
            "192.0.0.0/24", "192.0.2.0/24", "192.168.0.0/16", "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24",
            "224.0.0.0/4", "240.0.0.0/4",
            "::/128", "::1/128", "100::/64", "2001:db8::/32", "2002::/16", "fc00::/7", "fe80::/10", "fec0::/10", "ff00::/8",
        }.Select(IPNetwork.Parse),
    ];

    private static readonly IPNetwork Nat64 = IPNetwork.Parse("64:ff9b::/96");

    private bool AllowsPrivateNetworks => options.CurrentValue.AllowPrivateNetworks;

    public static string BlockedMessage(string host) =>
        $"{host} is on the local network; blocked (Http:AllowPrivateNetworks)";

    public static bool IsPublic(IPAddress address)
    {
        var effective = EmbeddedIPv4(address) ?? address;
        return !NonPublicNetworks.Any(network => network.Contains(effective));
    }

    /// <summary>Addresses of <paramref name="host"/> the rule allows; may be empty. Throws <see cref="SocketException"/> when the name doesn't resolve.</summary>
    public async Task<IPAddress[]> AllowedAddressesAsync(string host, CancellationToken cancellationToken)
    {
        var addresses = await ResolveAsync(host, cancellationToken);
        return AllowsPrivateNetworks ? addresses : addresses.Where(IsPublic).ToArray();
    }

    /// <summary>Whether every address of <paramref name="host"/> is allowed. A name that doesn't resolve passes: there is nothing to reach.</summary>
    public async Task<bool> IsPublicHostAsync(string host, CancellationToken cancellationToken)
    {
        if (AllowsPrivateNetworks)
            return true;
        try
        {
            return (await ResolveAsync(host, cancellationToken)).All(IsPublic);
        }
        catch (SocketException)
        {
            return true;
        }
    }

    /// <summary><see cref="SocketsHttpHandler.ConnectCallback"/> that only connects to allowed addresses.</summary>
    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var (host, port) = (context.DnsEndPoint.Host, context.DnsEndPoint.Port);
        var addresses = await AllowedAddressesAsync(host, cancellationToken);
        if (addresses.Length == 0)
            throw new HttpRequestException(HttpRequestError.ConnectionError, BlockedMessage(host));

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
    {
        var name = host.Trim('[', ']');
        return IPAddress.TryParse(name, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(name, cancellationToken);
    }

    // IPv4-mapped (::ffff:a.b.c.d) and NAT64 (64:ff9b::a.b.c.d) addresses reach the embedded IPv4 address.
    private static IPAddress? EmbeddedIPv4(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            return address.MapToIPv4();
        return Nat64.Contains(address) ? new IPAddress(address.GetAddressBytes()[12..]) : null;
    }
}

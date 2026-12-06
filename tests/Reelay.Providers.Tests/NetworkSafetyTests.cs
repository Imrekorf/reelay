using System.Net;
using Reelay.Providers.Abstractions;
using Reelay.Providers.Http;

namespace Reelay.Providers.Tests;

public class NetworkGuardTests
{
    private static NetworkGuard Guard(bool allowPrivate = false) =>
        new(new StaticOptionsMonitor<ProviderHttpOptions>(new ProviderHttpOptions { AllowPrivateNetworks = allowPrivate }));

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.20.0.5")]
    [InlineData("192.168.1.1")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.251")]
    [InlineData("::1")]
    [InlineData("fd00::1")]
    [InlineData("fe80::1")]
    [InlineData("::ffff:192.168.1.1")]
    [InlineData("64:ff9b::a00:1")]
    public void Local_addresses_are_not_public(string address) =>
        Assert.False(NetworkGuard.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData("1.1.1.1")]
    [InlineData("93.184.215.14")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("::ffff:1.1.1.1")]
    public void Internet_addresses_are_public(string address) =>
        Assert.True(NetworkGuard.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("[::1]")]
    [InlineData("localhost")]
    public async Task Local_hosts_are_refused(string host)
    {
        Assert.False(await Guard().IsPublicHostAsync(host, CancellationToken.None));
        Assert.Empty(await Guard().AllowedAddressesAsync(host, CancellationToken.None));
    }

    [Fact]
    public async Task Allowing_private_networks_lets_local_hosts_through()
    {
        Assert.True(await Guard(allowPrivate: true).IsPublicHostAsync("127.0.0.1", CancellationToken.None));
        Assert.NotEmpty(await Guard(allowPrivate: true).AllowedAddressesAsync("localhost", CancellationToken.None));
    }

    [Fact]
    public async Task Unresolvable_host_passes_the_host_check() =>
        Assert.True(await Guard().IsPublicHostAsync("does-not-exist.invalid", CancellationToken.None));

    [Fact]
    public async Task Http_connections_to_the_local_network_are_refused()
    {
        using var client = new HttpClient(new SocketsHttpHandler { ConnectCallback = Guard().ConnectAsync });
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("http://127.0.0.1:9/"));
        Assert.Contains("local network", error.ToString());
    }
}

public class ProviderAbiTests
{
    [Theory]
    [InlineData("1.0", true)]
    [InlineData("0.9", false)]
    [InlineData("2.0", false)]
    public void Same_major_and_no_newer_minor_is_compatible(string version, bool compatible) =>
        Assert.Equal(compatible, ProviderAbi.IsCompatible(Version.Parse(version)));

    [Fact]
    public void Newer_minor_is_incompatible() =>
        Assert.False(ProviderAbi.IsCompatible(new Version(ProviderAbi.Current.Major, ProviderAbi.Current.Minor + 1)));

    [Fact]
    public void Built_against_reads_the_referenced_contract_version()
    {
        Assert.Equal(ProviderAbi.Current, ProviderAbi.BuiltAgainst(typeof(EmbedProviderBase).Assembly));
        Assert.Null(ProviderAbi.BuiltAgainst(typeof(object).Assembly));
    }
}

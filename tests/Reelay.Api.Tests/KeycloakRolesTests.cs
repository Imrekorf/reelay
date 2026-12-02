using System.Security.Claims;
using Microsoft.Extensions.Options;
using Reelay.Api.Options;
using Reelay.Api.Security;

namespace Reelay.Api.Tests;

public sealed class KeycloakRolesTests
{
    private static readonly Claim[] Claims =
    [
        new("preferred_username", "alice"),
        new("realm_access", """{"roles":["offline_access","reelay-user"]}""", "JSON"),
        new("resource_access", """{"reelay":{"roles":["reelay-admin"]},"account":{"roles":["manage-account"]}}""", "JSON"),
    ];

    [Fact]
    public void Extracts_realm_roles_and_roles_of_the_configured_client_only()
    {
        var roles = KeycloakRolesTransformation.ExtractRoles(Claims, "reelay");
        Assert.Equal(["offline_access", "reelay-user", "reelay-admin"], roles);
    }

    [Fact]
    public void Without_client_all_client_roles_are_taken()
    {
        var roles = KeycloakRolesTransformation.ExtractRoles(Claims, null);
        Assert.Contains("manage-account", roles);
    }

    [Fact]
    public void Malformed_claims_are_ignored()
    {
        var roles = KeycloakRolesTransformation.ExtractRoles(
            [new Claim("realm_access", "not json"), new Claim("resource_access", """{"reelay":{"roles":"x"}}""")], "reelay");
        Assert.Empty(roles);
    }

    [Fact]
    public async Task Transformation_adds_role_claims_once()
    {
        var monitor = new StaticMonitor<AuthOptions>(new AuthOptions { ClientId = "reelay" });
        var transformation = new KeycloakRolesTransformation(monitor);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(Claims, "Bearer", "preferred_username", ClaimTypes.Role));

        await transformation.TransformAsync(principal);
        await transformation.TransformAsync(principal);

        Assert.True(principal.IsInRole("reelay-user"));
        Assert.True(principal.IsInRole("reelay-admin"));
        Assert.False(principal.IsInRole("manage-account"));
        Assert.Single(principal.FindAll(ClaimTypes.Role), c => c.Value == "reelay-admin");
    }
}

internal sealed class StaticMonitor<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue => value;
    public T Get(string? name) => value;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
}

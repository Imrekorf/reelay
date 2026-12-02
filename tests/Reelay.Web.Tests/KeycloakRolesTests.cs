using System.Buffers.Text;
using System.Text;
using Reelay.Web.Auth;

namespace Reelay.Web.Tests;

public class KeycloakRolesTests
{
    private static string Jwt(string payloadJson) =>
        $"{Base64Url.EncodeToString(Encoding.UTF8.GetBytes("""{"alg":"RS256"}"""))}." +
        $"{Base64Url.EncodeToString(Encoding.UTF8.GetBytes(payloadJson))}.sig";

    [Fact]
    public void Reads_realm_and_own_client_roles()
    {
        var jwt = Jwt("""
            {"realm_access":{"roles":["reelay-user","offline_access"]},
             "resource_access":{"reelay":{"roles":["reelay-admin"]},"other":{"roles":["nope"]}}}
            """);

        var roles = KeycloakRoles.FromJwt(jwt, ["reelay"]);

        Assert.Equal(["offline_access", "reelay-admin", "reelay-user"], roles.Order());
    }

    [Fact]
    public void Reads_roles_of_every_configured_client_and_flat_roles_claim()
    {
        var jwt = Jwt("""{"resource_access":{"web":{"roles":["a"]},"api":{"roles":["b"]}},"roles":["c"]}""");

        Assert.Equal(["a", "b", "c"], KeycloakRoles.FromJwt(jwt, ["web", "api"]).Order());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("opaque-token")]
    [InlineData("a.!!!notbase64!!!.c")]
    public void Unreadable_tokens_give_no_roles(string? token) =>
        Assert.Empty(KeycloakRoles.FromJwt(token, ["reelay"]));

    [Fact]
    public void Ignores_unexpected_shapes() =>
        Assert.Empty(KeycloakRoles.FromJwt(Jwt("""{"realm_access":"x","resource_access":{"reelay":[1]}}"""), ["reelay"]));
}

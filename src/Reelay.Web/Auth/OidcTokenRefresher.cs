using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;

namespace Reelay.Web.Auth;

public sealed record TokenSet(string AccessToken, string? RefreshToken, string? IdToken, DateTimeOffset ExpiresAt)
{
    public bool ExpiresWithin(TimeSpan window) => ExpiresAt - DateTimeOffset.UtcNow <= window;

    /// <summary>Reads the tokens the OIDC handler saved into the cookie ticket (SaveTokens).</summary>
    public static TokenSet? FromProperties(AuthenticationProperties? properties)
    {
        if (properties is null) return null;
        var access = properties.GetTokenValue("access_token");
        if (string.IsNullOrEmpty(access)) return null;

        var expiresAt = DateTimeOffset.TryParse(properties.GetTokenValue("expires_at"), CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var e) ? e : DateTimeOffset.UtcNow.AddMinutes(1);
        return new TokenSet(access, properties.GetTokenValue("refresh_token"), properties.GetTokenValue("id_token"), expiresAt);
    }

    /// <summary>Writes the tokens back into the cookie ticket, keeping the same names the OIDC handler uses.</summary>
    public void StoreIn(AuthenticationProperties properties)
    {
        var tokens = new List<AuthenticationToken>
        {
            new() { Name = "access_token", Value = AccessToken },
            new() { Name = "token_type", Value = "Bearer" },
            new() { Name = "expires_at", Value = ExpiresAt.ToString("o", CultureInfo.InvariantCulture) },
        };
        if (!string.IsNullOrEmpty(RefreshToken)) tokens.Add(new() { Name = "refresh_token", Value = RefreshToken });
        if (!string.IsNullOrEmpty(IdToken)) tokens.Add(new() { Name = "id_token", Value = IdToken });
        properties.StoreTokens(tokens);
    }
}

/// <summary>Exchanges a refresh token at the provider's token endpoint (from the OIDC discovery document).</summary>
public sealed class OidcTokenRefresher(IOptionsMonitor<OpenIdConnectOptions> oidcOptions, ILogger<OidcTokenRefresher> logger)
{
    public async Task<TokenSet?> RefreshAsync(TokenSet current, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(current.RefreshToken)) return null;

        var options = oidcOptions.Get(OpenIdConnectDefaults.AuthenticationScheme);
        try
        {
            var configuration = options.ConfigurationManager is null
                ? options.Configuration
                : await options.ConfigurationManager.GetConfigurationAsync(ct);
            var endpoint = configuration?.TokenEndpoint;
            if (string.IsNullOrEmpty(endpoint))
            {
                logger.LogWarning("OIDC discovery document has no token endpoint; cannot refresh");
                return null;
            }

            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = current.RefreshToken,
                ["client_id"] = options.ClientId!,
            };
            if (!string.IsNullOrEmpty(options.ClientSecret)) form["client_secret"] = options.ClientSecret;

            using var response = await options.Backchannel.PostAsync(endpoint, new FormUrlEncodedContent(form), ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogInformation("Token refresh rejected ({Status}): {Body}", (int)response.StatusCode, Truncate(body));
                return null;
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var access = root.TryGetProperty("access_token", out var a) ? a.GetString() : null;
            if (string.IsNullOrEmpty(access)) return null;

            var expiresIn = root.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var seconds) ? seconds : 300;
            return new TokenSet(
                access,
                root.TryGetProperty("refresh_token", out var r) ? r.GetString() ?? current.RefreshToken : current.RefreshToken,
                root.TryGetProperty("id_token", out var i) ? i.GetString() ?? current.IdToken : current.IdToken,
                DateTimeOffset.UtcNow.AddSeconds(expiresIn));
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Token refresh failed");
            return null;
        }
    }

    private static string Truncate(string s) => s.Length > 300 ? s[..300] : s;
}

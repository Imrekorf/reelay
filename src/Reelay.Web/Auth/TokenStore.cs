using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;
using Reelay.Web.Options;

namespace Reelay.Web.Auth;

/// <summary>
/// Per-circuit (scoped) holder of the signed-in user's tokens. Filled from the authentication cookie when the
/// circuit's connection comes up (never from components), refreshed in memory before the access token expires.
/// The cookie itself is refreshed independently on normal HTTP requests (see <see cref="AuthSetup"/>).
/// </summary>
public sealed class TokenStore(
    IHttpContextAccessor httpContextAccessor,
    OidcTokenRefresher refresher,
    IOptions<OidcOptions> options,
    ILogger<TokenStore> logger)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private TokenSet? tokens;
    private bool captured;

    public async Task CaptureFromHttpContextAsync()
    {
        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext is null) return;

        TokenSet? fromCookie;
        try
        {
            var result = await httpContext.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            fromCookie = result.Succeeded ? TokenSet.FromProperties(result.Properties) : null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read the authentication cookie for this circuit");
            return;
        }
        finally
        {
            captured = true;
        }
        if (fromCookie is null) return;

        await gate.WaitAsync();
        try
        {
            if (tokens is null || fromCookie.ExpiresAt > tokens.ExpiresAt) tokens = fromCookie;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<string?> GetAccessTokenAsync(CancellationToken ct = default)
    {
        if (!captured) await CaptureFromHttpContextAsync();

        var skew = TimeSpan.FromSeconds(Math.Max(5, options.Value.RefreshBeforeExpirySeconds));
        var current = tokens;
        if (current is null || !current.ExpiresWithin(skew)) return current?.AccessToken;

        await gate.WaitAsync(ct);
        try
        {
            if (tokens is null) return null;
            if (!tokens.ExpiresWithin(skew)) return tokens.AccessToken;

            var refreshed = await refresher.RefreshAsync(tokens, ct);
            if (refreshed is not null)
            {
                tokens = refreshed;
                return refreshed.AccessToken;
            }

            logger.LogInformation("Access token could not be refreshed; the user has to sign in again");
            var stillValid = tokens.ExpiresAt > DateTimeOffset.UtcNow ? tokens.AccessToken : null;
            if (stillValid is null) tokens = null; // API calls now get 401 → the UI offers "Sign in again".
            return stillValid;
        }
        finally
        {
            gate.Release();
        }
    }
}

using System.Net;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Reelay.Client;
using Reelay.Web;
using Reelay.Web.Auth;
using Reelay.Web.Components;
using Reelay.Web.Options;
using Reelay.Web.Services;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddReelayConfiguration();

var config = builder.Configuration;
builder.Services.Configure<AppOptions>(config.GetSection(AppOptions.Section));
builder.Services.Configure<WebOptions>(config.GetSection(WebOptions.Section));
builder.Services.Configure<OidcOptions>(config.GetSection(OidcOptions.Section));
builder.Services.Configure<AuthRoleOptions>(config.GetSection(AuthRoleOptions.Section));

var app_ = config.GetSection(AppOptions.Section).Get<AppOptions>() ?? new AppOptions();
var web = config.GetSection(WebOptions.Section).Get<WebOptions>() ?? new WebOptions();
if (string.IsNullOrWhiteSpace(web.ApiBaseUrl))
    throw new InvalidOperationException("Web:ApiBaseUrl must be configured (config.ini [Web] ApiBaseUrl or env Web__ApiBaseUrl).");

// Data protection keys on disk so auth cookies survive restarts/redeploys.
var keyDirectory = Path.GetFullPath(string.IsNullOrWhiteSpace(web.DataProtectionPath)
    ? Path.Combine(app_.DataDirectory, "web-keys")
    : web.DataProtectionPath);
Directory.CreateDirectory(keyDirectory);
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(keyDirectory))
    .SetApplicationName("Reelay.Web");

builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
    var proxies = (web.KnownProxies ?? "").Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries);
    if (proxies.Length == 0)
    {
        // Runs in a container behind nginx; the proxy address isn't known up front.
        o.KnownIPNetworks.Clear();
        o.KnownProxies.Clear();
    }
    else
    {
        foreach (var proxy in proxies)
            if (IPAddress.TryParse(proxy, out var ip)) o.KnownProxies.Add(ip);
    }
});

builder.Services.AddHttpContextAccessor();
builder.Services.AddReelayAuthentication(config);

builder.Services.AddReelayClient(o =>
{
    o.BaseUrl = web.ApiBaseUrl;
    o.ClientName = "web";
    o.MessageHandlerFactory = sp => sp.GetRequiredService<AccessTokenHandler>();
});

builder.Services.AddScoped<ToastService>();
builder.Services.AddScoped<RequestDialogService>();
builder.Services.AddScoped<LibraryBadgeService>();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var app = builder.Build();

if (web.UseForwardedHeaders) app.UseForwardedHeaders();
if (!string.IsNullOrWhiteSpace(web.PathBase)) app.UsePathBase(web.PathBase);

if (!app.Environment.IsDevelopment())
    app.UseExceptionHandler("/error", createScopeForErrors: true);

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);

app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapStaticAssets().AllowAnonymous();
app.MapAccountEndpoints();
app.MapGet("/healthz", () => Results.Ok("ok")).AllowAnonymous();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

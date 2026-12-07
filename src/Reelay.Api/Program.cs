using Reelay.Api.Configuration;
using Reelay.Api.Data;
using Reelay.Api.Hosting;
using Reelay.Api.Security;
using Reelay.Core;
using Reelay.Core.Services;
using Reelay.Extensions;
using Reelay.Integrations;
using Reelay.Providers;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddReelayConsole();
var bootstrap = builder.Configuration.AddReelayConfiguration(builder.Environment.ContentRootPath);

builder.Services
    .AddReelaySettings(bootstrap)
    .AddReelayDatabase(bootstrap.ConnectionString)
    .AddReelayCore(builder.Configuration)
    .AddReelayProviders(builder.Configuration)
    .AddSingleton<IPublicNetworkGuard, DownloadNetworkGuard>()
    .AddReelayExtensions(builder.Configuration, Path.Combine(bootstrap.DataDirectory, "extensions"))
    .AddReelayIntegrations(builder.Configuration)
    .AddReelayAuth(builder.Configuration)
    .AddReelayHttp(builder.Configuration)
    .AddReelayOpenApi(builder.Configuration);

var app = builder.Build();
app.UseReelayHttp();
await app.MigrateDatabaseAsync();
app.LogStartupState();
await app.RunAsync();

public partial class Program;

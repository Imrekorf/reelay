using System.Net.Http.Headers;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;
using Reelay.Api.Security;
using Reelay.Core.Data;
using Reelay.Core.Entities;
using Reelay.Core.Services;

namespace Reelay.Api.Tests;

/// <summary>The real host on a temp data directory, with fakes for the engine/integration seams.</summary>
public sealed class ApiFactory : WebApplicationFactory<Program>
{
    public const string Issuer = "https://keycloak.test/realms/test";
    public static readonly SymmetricSecurityKey SigningKey = new(Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray());

    private readonly TempDirectory _dir = new();

    public IMetadataService Metadata { get; } = Substitute.For<IMetadataService>();
    public IRequestService Requests { get; } = Substitute.For<IRequestService>();
    public ISourceCheckService Sources { get; } = Substitute.For<ISourceCheckService>();
    public IProviderCatalog Providers { get; } = Substitute.For<IProviderCatalog>();
    public IIntegrationHealth Health { get; } = Substitute.For<IIntegrationHealth>();

    public string DataDirectory => _dir.Path;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("App:DataDirectory", _dir.Path);
        builder.UseSetting("Auth:Enabled", "true");
        builder.UseSetting("Auth:ClientId", "reelay");
        builder.UseSetting("Api:EnableDocs", "true");

        builder.ConfigureTestServices(services =>
        {
            // No background work in API tests.
            foreach (var hosted in services.Where(d => d.ServiceType == typeof(IHostedService)
                                                       && (d.ImplementationType ?? d.ImplementationInstance?.GetType())?.Assembly.GetName().Name?.StartsWith("Reelay.") == true).ToList())
                services.Remove(hosted);

            services.RemoveAll<IMetadataService>().AddSingleton(Metadata);
            services.RemoveAll<IRequestService>().AddSingleton(Requests);
            services.RemoveAll<ISourceCheckService>().AddSingleton(Sources);
            services.RemoveAll<IProviderCatalog>().AddSingleton(Providers);
            services.RemoveAll<IIntegrationHealth>().AddSingleton(Health);

            // Tokens signed by the test instead of Keycloak.
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
            {
                o.Authority = null;
                o.MetadataAddress = null!;
                o.ConfigurationManager = null;
                o.RequireHttpsMetadata = false;
                o.TokenValidationParameters.ValidIssuer = Issuer;
                o.TokenValidationParameters.IssuerSigningKey = SigningKey;
                o.TokenValidationParameters.ValidateAudience = false;
            });
        });
    }

    public async Task<string> CreateApiKeyAsync(string role, string name = "test")
    {
        var secret = ApiKeyHasher.Generate();
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReelayDbContext>();
        db.ApiKeys.Add(new ApiKey
        {
            Name = name,
            Role = role,
            Prefix = ApiKeyHasher.DisplayPrefix(secret),
            KeyHash = ApiKeyHasher.Hash(secret),
        });
        await db.SaveChangesAsync();
        return secret;
    }

    public HttpClient ClientWithKey(string key)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", key);
        return client;
    }

    public HttpClient ClientWithToken(string user, string[] realmRoles, string[]? clientRoles = null)
    {
        var claims = new Dictionary<string, object>
        {
            ["preferred_username"] = user,
            ["sub"] = Guid.NewGuid().ToString(),
            ["realm_access"] = new Dictionary<string, object> { ["roles"] = realmRoles },
        };
        if (clientRoles is not null)
            claims["resource_access"] = new Dictionary<string, object> { ["reelay"] = new Dictionary<string, object> { ["roles"] = clientRoles } };

        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Claims = claims,
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256),
        });
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
            _dir.Dispose();
    }
}

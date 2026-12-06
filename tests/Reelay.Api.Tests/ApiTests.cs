using System.Net;
using Microsoft.AspNetCore.Hosting;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reelay.Api.Configuration;
using Reelay.Contracts;
using Reelay.Core.Data;
using Reelay.Core.Entities;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Api.Tests;

public sealed class ApiTests : IClassFixture<ApiFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private readonly ApiFactory _factory;

    public ApiTests(ApiFactory factory)
    {
        _factory = factory;
        factory.Metadata.SearchAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns([new SearchResultDto(MediaKindDto.Movie, 603, "tt0133093", "The Matrix", null, new DateOnly(1999, 3, 31), null, 8.2)]);
    }

    [Fact]
    public async Task Uses_the_configured_data_directory()
    {
        var bootstrap = _factory.Services.GetRequiredService<ReelayBootstrap>();
        Assert.Equal(_factory.DataDirectory, bootstrap.DataDirectory);
        Assert.True(File.Exists(Path.Combine(_factory.DataDirectory, "reelay.db")));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Health_is_anonymous()
    {
        var response = await _factory.CreateClient().GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task OpenApi_document_is_served()
    {
        var response = await _factory.CreateClient().GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("/api/requests", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Anonymous_and_invalid_key_are_rejected()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.CreateClient().GetAsync("/api/search?query=matrix")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.ClientWithKey("rly_wrong").GetAsync("/api/search?query=matrix")).StatusCode);
    }

    [Fact]
    public async Task User_key_can_search_but_not_manage_settings()
    {
        var client = _factory.ClientWithKey(await _factory.CreateApiKeyAsync("User"));

        var search = await client.GetFromJsonAsync<List<SearchResultDto>>("/api/search?query=matrix", Json);
        Assert.Equal(603, Assert.Single(search!).TmdbId);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/settings")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/apikeys")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"/api/requests/{Guid.NewGuid()}")).StatusCode);

        var me = await client.GetFromJsonAsync<WhoAmIDto>("/api/me", Json);
        Assert.Equal("test", me!.Name);
        Assert.False(me.IsAdmin);
    }

    [Fact]
    public async Task Admin_key_manages_settings_and_records_last_use()
    {
        var client = _factory.ClientWithKey(await _factory.CreateApiKeyAsync("Admin", "admin-key"));

        var settings = await client.GetFromJsonAsync<List<SettingDto>>("/api/settings", Json);
        Assert.Contains(settings!, s => s.Key == "Selection:MinHeight" && s.Value == "720" && s.Source == "Default");
        Assert.Contains(settings!, s => s.Key == "Security:EncryptionKey" && s.IsSecret && s.IsReadOnly);
        Assert.Contains(settings!, s => s.Key == "Tmdb:ApiKey" && s.IsSecret && !s.IsReadOnly);

        var bad = await client.PutAsJsonAsync("/api/settings/Selection:MinHeight", new UpdateSettingDto("tall"), Json);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal("application/problem+json", bad.Content.Headers.ContentType?.MediaType);

        var readOnly = await client.PutAsJsonAsync("/api/settings/Auth:Enabled", new UpdateSettingDto("false"), Json);
        Assert.Equal(HttpStatusCode.BadRequest, readOnly.StatusCode);

        var saved = await (await client.PutAsJsonAsync("/api/settings/Selection:MinHeight", new UpdateSettingDto("1080"), Json))
            .Content.ReadFromJsonAsync<SettingDto>(Json);
        Assert.Equal(("1080", "Database", "admin-key"), (saved!.Value, saved.Source, saved.UpdatedBy));

        var reset = await (await client.DeleteAsync("/api/settings/Selection:MinHeight")).Content.ReadFromJsonAsync<SettingDto>(Json);
        Assert.Equal(("720", "Default"), (reset!.Value, reset.Source));

        using var scope = _factory.Services.CreateScope();
        var key = await scope.ServiceProvider.GetRequiredService<ReelayDbContext>().ApiKeys.SingleAsync(k => k.Name == "admin-key");
        Assert.NotNull(key.LastUsedAt);
    }

    [Fact]
    public async Task Admin_reveals_editable_secret_but_not_bootstrap_secret()
    {
        var admin = _factory.ClientWithKey(await _factory.CreateApiKeyAsync("Admin"));
        await admin.PutAsJsonAsync("/api/settings/Omdb:ApiKey", new UpdateSettingDto("secret-value"), Json);

        var masked = await admin.GetFromJsonAsync<SettingDto>("/api/settings/Omdb:ApiKey", Json);
        Assert.NotEqual("secret-value", masked!.Value);

        var revealed = await admin.GetFromJsonAsync<SettingDto>("/api/settings/Omdb:ApiKey/reveal", Json);
        Assert.Equal("secret-value", revealed!.Value);

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/settings/Security:EncryptionKey/reveal")).StatusCode);

        var user = _factory.ClientWithKey(await _factory.CreateApiKeyAsync("User"));
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync("/api/settings/Omdb:ApiKey/reveal")).StatusCode);

        await admin.DeleteAsync("/api/settings/Omdb:ApiKey");
    }

    [Fact]
    public async Task Admin_creates_api_key_shown_once_and_usable()
    {
        var admin = _factory.ClientWithKey(await _factory.CreateApiKeyAsync("Admin"));
        var response = await admin.PostAsJsonAsync("/api/apikeys", new CreateApiKeyDto("automation", "reelay-user"), Json);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<CreatedApiKeyDto>(Json);
        Assert.Equal("User", created!.Key.Role);
        Assert.StartsWith(created.Key.Prefix, created.Secret);

        var list = await admin.GetFromJsonAsync<List<ApiKeyDto>>("/api/apikeys", Json);
        Assert.Contains(list!, k => k.Id == created.Key.Id);
        Assert.Equal(HttpStatusCode.OK, (await _factory.ClientWithKey(created.Secret).GetAsync("/api/me")).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.PostAsJsonAsync("/api/apikeys", new CreateApiKeyDto("x", "root"), Json)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/apikeys/{created.Key.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.ClientWithKey(created.Secret).GetAsync("/api/me")).StatusCode);
    }

    [Fact]
    public async Task Request_validation_error_maps_to_400_problem()
    {
        _factory.Requests.CreateAsync(Arg.Is<CreateRequestDto>(r => r.TmdbId == 1), Arg.Any<RequestSource>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new RequestValidationException("Unknown provider 'nope'."));
        var client = _factory.ClientWithKey(await _factory.CreateApiKeyAsync("User"));

        var response = await client.PostAsJsonAsync("/api/requests", new CreateRequestDto(MediaKindDto.Movie, 1, PreferredProviderKey: "nope"), Json);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Unknown provider 'nope'.", problem.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Extensions_are_admin_only_and_report_problems_as_400()
    {
        var user = _factory.ClientWithKey(await _factory.CreateApiKeyAsync("User"));
        var admin = _factory.ClientWithKey(await _factory.CreateApiKeyAsync("Admin"));

        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync("/api/extensions/repositories")).StatusCode);
        Assert.Empty((await admin.GetFromJsonAsync<List<ExtensionRepositoryDto>>("/api/extensions/repositories", Json))!);
        Assert.Empty((await admin.GetFromJsonAsync<List<InstalledExtensionDto>>("/api/extensions/installed", Json))!);

        var preview = await admin.PostAsJsonAsync("/api/extensions/repositories/preview", new AddExtensionRepositoryDto("http://github.com/a/b"), Json);
        var install = await admin.PostAsync("/api/extensions/nope/install", null);

        Assert.Equal(HttpStatusCode.BadRequest, preview.StatusCode);
        Assert.Contains("https", (await preview.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, install.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync("/api/extensions/nope/update", null)).StatusCode);
    }

    [Fact]
    public async Task Web_client_reaches_every_extension_endpoint()
    {
        var api = new Reelay.Client.ReelayApiClient(_factory.ClientWithKey(await _factory.CreateApiKeyAsync("Admin")));
        var repository = Guid.NewGuid();

        Assert.Empty(await api.GetExtensionRepositoriesAsync());
        Assert.Empty(await api.GetAvailableExtensionsAsync());
        Assert.Empty(await api.GetInstalledExtensionsAsync());
        var statuses = new[]
        {
            await StatusOf(api.PreviewExtensionRepositoryAsync(new AddExtensionRepositoryDto("http://github.com/a/b"))),
            await StatusOf(api.AddExtensionRepositoryAsync(new AddExtensionRepositoryDto("https://github.com/a/b"))),
            await StatusOf(api.RefreshExtensionRepositoryAsync(repository)),
            await StatusOf(api.SetExtensionRepositoryTokenAsync(repository, "token")),
            await StatusOf(api.RemoveExtensionRepositoryAsync(repository)),
            await StatusOf(api.InstallExtensionAsync("nope")),
            await StatusOf(api.UpdateExtensionAsync("nope")),
            await StatusOf(api.SetExtensionAutoUpdateAsync("nope", false)),
            await StatusOf(api.UninstallExtensionAsync("nope")),
        };

        // Problems the services report (400) or unknown ids (404): never 405, i.e. every route exists.
        Assert.All(statuses, s => Assert.Contains(s, new[] { 400, 404 }));
    }

    private static async Task<int> StatusOf(Task call)
    {
        var ex = await Assert.ThrowsAsync<Reelay.Client.ReelayApiException>(() => call);
        return ex.Status;
    }

    [Fact]
    public async Task Request_source_is_web_only_with_the_client_header()
    {
        var details = new RequestDetailsDto(
            new RequestSummaryDto(Guid.NewGuid(), MediaKindDto.Movie, 2, "X", 2000, null, RequestStatusDto.Pending, 0, 1, 0, 0, null, null,
                RequestSourceDto.Api, "test", DateTimeOffset.UtcNow, null),
            [], [], []);
        _factory.Requests.CreateAsync(Arg.Is<CreateRequestDto>(r => r.TmdbId == 2), Arg.Any<RequestSource>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(details);
        var client = _factory.ClientWithKey(await _factory.CreateApiKeyAsync("User", "seerr"));

        var api = await client.PostAsJsonAsync("/api/requests", new CreateRequestDto(MediaKindDto.Movie, 2), Json);
        Assert.Equal(HttpStatusCode.Created, api.StatusCode);
        client.DefaultRequestHeaders.Add("X-Reelay-Client", "web");
        await client.PostAsJsonAsync("/api/requests", new CreateRequestDto(MediaKindDto.Movie, 2), Json);

        await _factory.Requests.Received(1).CreateAsync(Arg.Is<CreateRequestDto>(r => r.TmdbId == 2), RequestSource.Api, "seerr", Arg.Any<CancellationToken>());
        await _factory.Requests.Received(1).CreateAsync(Arg.Is<CreateRequestDto>(r => r.TmdbId == 2), RequestSource.Web, "seerr", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Paging_is_clamped()
    {
        _factory.Requests.ListAsync(Arg.Any<RequestStatusDto?>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => new PagedResult<RequestSummaryDto>([], call.ArgAt<int>(1), call.ArgAt<int>(2), 0));
        var client = _factory.ClientWithKey(await _factory.CreateApiKeyAsync("User"));

        var result = await client.GetFromJsonAsync<PagedResult<RequestSummaryDto>>("/api/requests?page=0&pageSize=1000&status=failed", Json);
        Assert.Equal((1, 100), (result!.Page, result.PageSize));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/requests?status=bogus")).StatusCode);
    }

    [Fact]
    public async Task Media_details_merge_live_and_cached_sources()
    {
        var details = new MediaDetailsDto(MediaKindDto.Movie, 603, "tt0133093", "The Matrix", null, new DateOnly(1999, 3, 31), null, null, 136,
            [], 8.2, 0, 0, [], [], []);
        _factory.Metadata.GetDetailsAsync(MediaKind.Movie, 603, Arg.Any<CancellationToken>()).Returns(details);
        var now = DateTimeOffset.UtcNow;
        _factory.Sources.CheckAvailabilityAsync(Arg.Any<MediaRef>(), Arg.Any<IReadOnlyList<string>?>(), Arg.Any<CancellationToken>())
            .Returns([new SourceAvailabilityDto("a", "A", "Available", null, [], null, now)]);
        _factory.Sources.GetCachedAsync(MediaKind.Movie, 603, Arg.Any<CancellationToken>())
            .Returns([
                new SourceAvailabilityDto("a", "A", "Available", 1080, ["en", "de"], null, now.AddHours(-1)),
                new SourceAvailabilityDto("b", "B", "Available", 720, ["fr"], null, now.AddHours(-1)),
                new SourceAvailabilityDto("c", "C", "Available", 720, ["nl"], null, now.AddHours(-1)),
            ]);
        var client = _factory.ClientWithKey(await _factory.CreateApiKeyAsync("User"));

        var result = await client.GetFromJsonAsync<MediaDetailsDto>("/api/media/Movie/603?providers=a,b", Json);

        Assert.Equal(["a", "b"], result!.Sources.Select(s => s.ProviderKey));
        Assert.Equal(1080, result.Sources[0].Height);
        Assert.Equal(["de", "en", "fr"], result.SubtitleLanguages);
        await _factory.Sources.Received().CheckAvailabilityAsync(
            Arg.Is<MediaRef>(m => m.TmdbId == 603 && m.Year == 1999),
            Arg.Is<IReadOnlyList<string>?>(k => k != null && k.SequenceEqual(new[] { "a", "b" })),
            Arg.Any<CancellationToken>());

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/media/book/1")).StatusCode);
    }

    [Fact]
    public async Task Keycloak_token_roles_drive_the_policies()
    {
        var user = _factory.ClientWithToken("alice", ["reelay-user", "offline_access"]);
        Assert.Equal(HttpStatusCode.OK, (await user.GetAsync("/api/search?query=matrix")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync("/api/settings")).StatusCode);

        var admin = _factory.ClientWithToken("bob", ["offline_access"], clientRoles: ["reelay-admin"]);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/settings")).StatusCode);
        var me = await admin.GetFromJsonAsync<WhoAmIDto>("/api/me", Json);
        Assert.Equal("bob", me!.Name);
        Assert.True(me.IsAdmin);

        var nobody = _factory.ClientWithToken("eve", ["offline_access"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await nobody.GetAsync("/api/search?query=matrix")).StatusCode);
    }
}

public sealed class AuthDisabledTests : IDisposable
{
    private readonly ApiFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Everyone_is_dev_admin()
    {
        using var factory = _factory.WithWebHostBuilder(b => b.UseSetting("Auth:Enabled", "false"));
        var me = await factory.CreateClient().GetFromJsonAsync<WhoAmIDto>("/api/me");
        Assert.Equal("dev", me!.Name);
        Assert.True(me.IsAdmin);
    }

    [Fact]
    public async Task Example_config_binds_and_is_reported_as_config_file()
    {
        var example = Path.GetFullPath(Path.Combine(SourceDirectory(), "..", "..", "config.example.ini"));
        Assert.True(File.Exists(example), example);
        using var factory = _factory.WithWebHostBuilder(b => b
            .UseSetting("Auth:Enabled", "false")
            .UseSetting("REELAY_CONFIG", example));
        var client = factory.CreateClient();

        var settings = await client.GetFromJsonAsync<List<SettingDto>>("/api/settings");
        var minHeight = settings!.Single(s => s.Key == "Selection:MinHeight");
        Assert.Equal(("720", "ConfigFile"), (minHeight.Value, minHeight.Source));
        Assert.Equal("en", settings!.Single(s => s.Key == "Downloader:SubtitleLanguages").Value);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);

        // Every catalog key with a default is documented in the example, except the settings-page-only API keys.
        var ini = File.ReadAllText(example);
        var missing = settings!
            .Where(s => s.Key.Count(c => c == ':') == 1)
            .Where(s => !(s.IsSecret && !s.IsReadOnly))
            .Where(s => !ini.Contains($"[{s.Key.Split(':')[0]}]") || !System.Text.RegularExpressions.Regex.IsMatch(ini, $@"(?m)^{s.Key.Split(':')[1]}\s*="))
            .Select(s => s.Key)
            .ToList();
        Assert.Empty(missing);
    }

    private static string SourceDirectory([System.Runtime.CompilerServices.CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
}

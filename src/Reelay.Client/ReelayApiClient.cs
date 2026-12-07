using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Reelay.Contracts;

namespace Reelay.Client;

/// <summary>Typed client for the Reelay REST API. One method per endpoint; errors throw <see cref="ReelayApiException"/>.</summary>
public sealed class ReelayApiClient(HttpClient http)
{
    public static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    // ---------- search / media ----------

    public Task<IReadOnlyList<SearchResultDto>> SearchAsync(string query, CancellationToken ct = default) =>
        GetAsync<IReadOnlyList<SearchResultDto>>($"api/search{Query(("query", query))}", ct);

    // ---------- discover ----------

    public Task<IReadOnlyList<SearchResultDto>> GetTrendingAsync(CancellationToken ct = default) =>
        GetAsync<IReadOnlyList<SearchResultDto>>("api/discover/trending", ct);

    public Task<IReadOnlyList<SearchResultDto>> GetPopularAsync(MediaKindDto kind, int page = 1, CancellationToken ct = default) =>
        GetAsync<IReadOnlyList<SearchResultDto>>($"api/discover/{KindSegment(kind)}/popular{Query(("page", page.ToString()))}", ct);

    public Task<IReadOnlyList<GenreDto>> GetGenresAsync(MediaKindDto kind, CancellationToken ct = default) =>
        GetAsync<IReadOnlyList<GenreDto>>($"api/discover/{KindSegment(kind)}/genres", ct);

    public Task<IReadOnlyList<SearchResultDto>> GetByGenreAsync(MediaKindDto kind, int genreId, int page = 1, CancellationToken ct = default) =>
        GetAsync<IReadOnlyList<SearchResultDto>>($"api/discover/{KindSegment(kind)}/genres/{genreId}{Query(("page", page.ToString()))}", ct);

    /// <summary>Titles that have ALL the genres (none = any), in the given order (default: most popular first).</summary>
    public Task<IReadOnlyList<SearchResultDto>> GetFilteredAsync(
        MediaKindDto kind, IEnumerable<int> genreIds, int page = 1, DiscoverSortDto sort = DiscoverSortDto.PopularityDesc,
        DateOnly? from = null, DateOnly? to = null, CancellationToken ct = default)
    {
        var ids = string.Join(',', genreIds);
        return GetAsync<IReadOnlyList<SearchResultDto>>(
            $"api/discover/{KindSegment(kind)}/browse" +
            Query(("genres", ids.Length > 0 ? ids : null), ("page", page.ToString()), ("sort", sort.ToString()),
                ("from", from?.ToString("yyyy-MM-dd")), ("to", to?.ToString("yyyy-MM-dd"))), ct);
    }

    public Task<MediaDetailsDto> GetMediaAsync(MediaKindDto kind, int tmdbId, IEnumerable<string>? providers = null, CancellationToken ct = default) =>
        GetAsync<MediaDetailsDto>($"api/media/{KindSegment(kind)}/{tmdbId}{Query(("providers", Csv(providers)))}", ct);

    /// <summary>Details only (no provider checks), so it answers as fast as TMDB does. Pair with <see cref="GetAvailabilityAsync"/>.</summary>
    public Task<MediaDetailsDto> GetMediaDetailsAsync(MediaKindDto kind, int tmdbId, CancellationToken ct = default) =>
        GetAsync<MediaDetailsDto>($"api/media/{KindSegment(kind)}/{tmdbId}?sources=false", ct);

    /// <summary>Quick availability per provider; slower than the details.</summary>
    public Task<IReadOnlyList<SourceAvailabilityDto>> GetAvailabilityAsync(
        MediaKindDto kind, int tmdbId, int? season = null, int? episode = null,
        IEnumerable<string>? providers = null, CancellationToken ct = default) =>
        GetAsync<IReadOnlyList<SourceAvailabilityDto>>(
            $"api/media/{KindSegment(kind)}/{tmdbId}/availability" +
            Query(("season", season?.ToString()), ("episode", episode?.ToString()), ("providers", Csv(providers))), ct);

    /// <summary>Full resolve on the selected providers ("Check sources").</summary>
    public Task<IReadOnlyList<SourceAvailabilityDto>> GetSourcesAsync(
        MediaKindDto kind, int tmdbId, int? season = null, int? episode = null,
        IEnumerable<string>? providers = null, CancellationToken ct = default) =>
        GetAsync<IReadOnlyList<SourceAvailabilityDto>>(
            $"api/media/{KindSegment(kind)}/{tmdbId}/sources" +
            Query(("season", season?.ToString()), ("episode", episode?.ToString()), ("providers", Csv(providers))), ct);

    // ---------- library ----------

    /// <summary>Whether (and for series: how much of) a title is already in Jellyfin.</summary>
    public Task<LibraryStatusDto> GetLibraryStatusAsync(MediaKindDto kind, int tmdbId, CancellationToken ct = default) =>
        GetAsync<LibraryStatusDto>($"api/library/{KindSegment(kind)}/{tmdbId}", ct);

    /// <summary>Library state of many titles of one kind at once (max 100): TMDB id → state.</summary>
    public Task<IReadOnlyDictionary<int, LibraryStateDto>> GetLibraryStatesAsync(
        MediaKindDto kind, IEnumerable<int> tmdbIds, CancellationToken ct = default) =>
        GetAsync<IReadOnlyDictionary<int, LibraryStateDto>>(
            $"api/library/{KindSegment(kind)}/status{Query(("ids", string.Join(',', tmdbIds)))}", ct);

    // ---------- requests ----------

    public Task<PagedResult<RequestSummaryDto>> GetRequestsAsync(
        RequestStatusDto? status = null, int page = 1, int pageSize = 25, CancellationToken ct = default) =>
        GetAsync<PagedResult<RequestSummaryDto>>(
            $"api/requests{Query(("status", status?.ToString()), ("page", page.ToString()), ("pageSize", pageSize.ToString()))}", ct);

    public Task<RequestDetailsDto> GetRequestAsync(Guid id, CancellationToken ct = default) =>
        GetAsync<RequestDetailsDto>($"api/requests/{id}", ct);

    /// <summary>
    /// Creates a request and returns its id. Accepts a <see cref="RequestDetailsDto"/> or
    /// <see cref="RequestSummaryDto"/> response body, or falls back to the Location header.
    /// </summary>
    public async Task<Guid> CreateRequestAsync(CreateRequestDto request, CancellationToken ct = default)
    {
        using var response = await http.PostAsJsonAsync("api/requests", request, JsonOptions, ct);
        await EnsureSuccessAsync(response, ct);

        var body = await response.Content.ReadAsStringAsync(ct);
        if (!string.IsNullOrWhiteSpace(body))
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (TryGetProperty(root, "summary", out var summary) && TryGetGuid(summary, "id", out var id)) return id;
                if (TryGetGuid(root, "id", out id)) return id;
            }
        }

        var location = response.Headers.Location?.OriginalString;
        if (location is not null && Guid.TryParse(location.TrimEnd('/').Split('/')[^1], out var fromLocation))
            return fromLocation;

        throw new ReelayApiException((int)response.StatusCode, "Unexpected response", "The API did not return the id of the new request.");
    }

    public Task CancelRequestAsync(Guid id, CancellationToken ct = default) => SendAsync(HttpMethod.Post, $"api/requests/{id}/cancel", null, ct);

    public Task RetryRequestAsync(Guid id, CancellationToken ct = default) => SendAsync(HttpMethod.Post, $"api/requests/{id}/retry", null, ct);

    /// <summary>Jobs waiting for confirmation (all, or <paramref name="jobId"/>) replace the library's file, or keep it.</summary>
    public Task ResolveExistingAsync(Guid id, bool replace, Guid? jobId = null, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, $"api/requests/{id}/{(replace ? "replace" : "keep")}-existing{Query(("jobId", jobId?.ToString()))}", null, ct);

    public Task DeleteRequestAsync(Guid id, CancellationToken ct = default) => SendAsync(HttpMethod.Delete, $"api/requests/{id}", null, ct);

    // ---------- providers ----------

    public Task<IReadOnlyList<ProviderDto>> GetProvidersAsync(CancellationToken ct = default) =>
        GetAsync<IReadOnlyList<ProviderDto>>("api/providers", ct);

    /// <summary>Returns the updated provider when the API sends it back, else null.</summary>
    public Task<ProviderDto?> UpdateProviderAsync(string key, UpdateProviderDto update, CancellationToken ct = default) =>
        SendForOptionalAsync<ProviderDto>(HttpMethod.Put, $"api/providers/{Uri.EscapeDataString(key)}", update, ct);

    // ---------- extensions ----------

    public Task<IReadOnlyList<ExtensionRepositoryDto>> GetExtensionRepositoriesAsync(CancellationToken ct = default) =>
        GetAsync<IReadOnlyList<ExtensionRepositoryDto>>("api/extensions/repositories", ct);

    /// <summary>Fetches and verifies the repository without adding it: shows the key to confirm.</summary>
    public Task<ExtensionRepositoryPreviewDto> PreviewExtensionRepositoryAsync(AddExtensionRepositoryDto request, CancellationToken ct = default) =>
        SendForAsync<ExtensionRepositoryPreviewDto>(HttpMethod.Post, "api/extensions/repositories/preview", request, ct);

    public Task<ExtensionRepositoryDto> AddExtensionRepositoryAsync(AddExtensionRepositoryDto request, CancellationToken ct = default) =>
        SendForAsync<ExtensionRepositoryDto>(HttpMethod.Post, "api/extensions/repositories", request, ct);

    public Task<IReadOnlyList<ExtensionRepositoryDto>> RefreshExtensionRepositoriesAsync(CancellationToken ct = default) =>
        SendForAsync<IReadOnlyList<ExtensionRepositoryDto>>(HttpMethod.Post, "api/extensions/repositories/refresh", null, ct);

    public Task<ExtensionRepositoryDto> RefreshExtensionRepositoryAsync(Guid id, CancellationToken ct = default) =>
        SendForAsync<ExtensionRepositoryDto>(HttpMethod.Post, $"api/extensions/repositories/{id}/refresh", null, ct);

    /// <summary>Null or empty removes the token.</summary>
    public Task<ExtensionRepositoryDto> SetExtensionRepositoryTokenAsync(Guid id, string? accessToken, CancellationToken ct = default) =>
        SendForAsync<ExtensionRepositoryDto>(HttpMethod.Put, $"api/extensions/repositories/{id}/token", new SetAccessTokenDto(accessToken), ct);

    public Task RemoveExtensionRepositoryAsync(Guid id, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"api/extensions/repositories/{id}", null, ct);

    public Task<IReadOnlyList<AvailableExtensionDto>> GetAvailableExtensionsAsync(CancellationToken ct = default) =>
        GetAsync<IReadOnlyList<AvailableExtensionDto>>("api/extensions/available", ct);

    public Task<IReadOnlyList<InstalledExtensionDto>> GetInstalledExtensionsAsync(CancellationToken ct = default) =>
        GetAsync<IReadOnlyList<InstalledExtensionDto>>("api/extensions/installed", ct);

    public Task<InstalledExtensionDto> InstallExtensionAsync(string id, CancellationToken ct = default) =>
        SendForAsync<InstalledExtensionDto>(HttpMethod.Post, $"api/extensions/{Uri.EscapeDataString(id)}/install", null, ct);

    public Task<InstalledExtensionDto> UpdateExtensionAsync(string id, CancellationToken ct = default) =>
        SendForAsync<InstalledExtensionDto>(HttpMethod.Post, $"api/extensions/{Uri.EscapeDataString(id)}/update", null, ct);

    public Task UninstallExtensionAsync(string id, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"api/extensions/{Uri.EscapeDataString(id)}", null, ct);

    // ---------- settings ----------

    public Task<IReadOnlyList<SettingDto>> GetSettingsAsync(CancellationToken ct = default) =>
        GetAsync<IReadOnlyList<SettingDto>>("api/settings", ct);

    public Task<SettingDto> GetSettingAsync(string key, CancellationToken ct = default) =>
        GetAsync<SettingDto>($"api/settings/{Uri.EscapeDataString(key)}", ct);

    /// <summary>The setting with its secret value unmasked (admin only).</summary>
    public Task<SettingDto> RevealSettingAsync(string key, CancellationToken ct = default) =>
        GetAsync<SettingDto>($"api/settings/{Uri.EscapeDataString(key)}/reveal", ct);

    public Task<SettingDto?> UpdateSettingAsync(string key, string? value, CancellationToken ct = default) =>
        SendForOptionalAsync<SettingDto>(HttpMethod.Put, $"api/settings/{Uri.EscapeDataString(key)}", new UpdateSettingDto(value), ct);

    /// <summary>Removes the database override; the ini/env/default value applies again.</summary>
    public Task ResetSettingAsync(string key, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"api/settings/{Uri.EscapeDataString(key)}", null, ct);

    // ---------- api keys ----------

    public Task<IReadOnlyList<ApiKeyDto>> GetApiKeysAsync(CancellationToken ct = default) =>
        GetAsync<IReadOnlyList<ApiKeyDto>>("api/apikeys", ct);

    public Task<CreatedApiKeyDto> CreateApiKeyAsync(CreateApiKeyDto request, CancellationToken ct = default) =>
        SendForAsync<CreatedApiKeyDto>(HttpMethod.Post, "api/apikeys", request, ct);

    public Task DeleteApiKeyAsync(Guid id, CancellationToken ct = default) => SendAsync(HttpMethod.Delete, $"api/apikeys/{id}", null, ct);

    // ---------- misc ----------

    public Task<WhoAmIDto> GetMeAsync(CancellationToken ct = default) => GetAsync<WhoAmIDto>("api/me", ct);

    public Task<IReadOnlyList<IntegrationStatusDto>> GetIntegrationsHealthAsync(CancellationToken ct = default) =>
        GetAsync<IReadOnlyList<IntegrationStatusDto>>("api/integrations/health", ct);

    /// <summary>Unauthenticated liveness probe (<c>GET /health</c>).</summary>
    public async Task<bool> IsHealthyAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await http.GetAsync("health", ct);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    // ---------- plumbing ----------

    private async Task<T> GetAsync<T>(string url, CancellationToken ct)
    {
        using var response = await SendRawAsync(new HttpRequestMessage(HttpMethod.Get, url), ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct)
               ?? throw new ReelayApiException((int)response.StatusCode, "Empty response", $"GET {url} returned no content.");
    }

    private async Task SendAsync(HttpMethod method, string url, object? body, CancellationToken ct)
    {
        using var response = await SendRawAsync(CreateRequest(method, url, body), ct);
        await EnsureSuccessAsync(response, ct);
    }

    private async Task<T?> SendForOptionalAsync<T>(HttpMethod method, string url, object? body, CancellationToken ct) where T : class
    {
        using var response = await SendRawAsync(CreateRequest(method, url, body), ct);
        await EnsureSuccessAsync(response, ct);
        if (response.StatusCode == HttpStatusCode.NoContent || response.Content.Headers.ContentLength == 0) return null;

        var text = await response.Content.ReadAsStringAsync(ct);
        return string.IsNullOrWhiteSpace(text) ? null : JsonSerializer.Deserialize<T>(text, JsonOptions);
    }

    private async Task<T> SendForAsync<T>(HttpMethod method, string url, object? body, CancellationToken ct) where T : class =>
        await SendForOptionalAsync<T>(method, url, body, ct)
        ?? throw new ReelayApiException(500, "Unexpected response", $"{method} {url} returned no content.");

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, object? body)
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: JsonOptions);
        return request;
    }

    private async Task<HttpResponseMessage> SendRawAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new ReelayApiException(503, "API unreachable", ex.Message);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ReelayApiException(504, "API timeout", ex.Message);
        }
        finally
        {
            request.Dispose();
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;

        var status = (int)response.StatusCode;
        var problem = ParseProblem(await response.Content.ReadAsStringAsync(ct));
        var detail = problem.Detail ?? status switch
        {
            401 => "Your session has expired. Please sign in again.",
            403 => "You are not allowed to do this.",
            _ => null,
        };
        throw new ReelayApiException(status, problem.Title ?? response.ReasonPhrase ?? response.StatusCode.ToString(), detail, problem.Errors);
    }

    private sealed record Problem(string? Title, string? Detail, Dictionary<string, string[]>? Errors);

    /// <summary>ProblemDetails (with validation errors), a JSON string, or plain text.</summary>
    private static Problem ParseProblem(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return new Problem(null, null, null);
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            return root.ValueKind switch
            {
                JsonValueKind.Object => new Problem(
                    TryGetString(root, "title", out var title) ? title : null,
                    TryGetString(root, "detail", out var detail) ? detail : null,
                    TryGetProperty(root, "errors", out var errors) && errors.ValueKind == JsonValueKind.Object ? ReadErrors(errors) : null),
                JsonValueKind.String => new Problem(null, root.GetString(), null),
                _ => new Problem(null, null, null),
            };
        }
        catch (JsonException)
        {
            return new Problem(null, body.Length > 500 ? body[..500] : body, null);
        }
    }

    private static Dictionary<string, string[]> ReadErrors(JsonElement errors) =>
        errors.EnumerateObject().ToDictionary(
            p => p.Name,
            p => p.Value.ValueKind == JsonValueKind.Array ? p.Value.EnumerateArray().Select(v => v.ToString()).ToArray() : [p.Value.ToString()]);

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static bool TryGetString(JsonElement element, string name, out string value)
    {
        value = "";
        if (!TryGetProperty(element, name, out var prop) || prop.ValueKind != JsonValueKind.String) return false;
        value = prop.GetString() ?? "";
        return value.Length > 0;
    }

    private static bool TryGetGuid(JsonElement element, string name, out Guid value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Object && TryGetString(element, name, out var s) && Guid.TryParse(s, out value);
    }

    private static string KindSegment(MediaKindDto kind) => kind.ToString().ToLowerInvariant();

    private static string? Csv(IEnumerable<string>? values)
    {
        var list = values?.Where(v => !string.IsNullOrWhiteSpace(v)).ToList();
        return list is { Count: > 0 } ? string.Join(',', list) : null;
    }

    private static string Query(params (string Name, string? Value)[] parameters)
    {
        var sb = new StringBuilder();
        foreach (var (name, value) in parameters)
        {
            if (string.IsNullOrEmpty(value)) continue;
            sb.Append(sb.Length == 0 ? '?' : '&').Append(name).Append('=').Append(Uri.EscapeDataString(value));
        }
        return sb.ToString();
    }
}

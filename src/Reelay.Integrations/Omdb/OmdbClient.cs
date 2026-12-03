using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Reelay.Integrations.Http;
using Reelay.Integrations.Options;

namespace Reelay.Integrations.Omdb;

/// <summary>OMDb answer for an IMDb id (only the fields Reelay uses).</summary>
public sealed record OmdbTitle(
    string ImdbId,
    string Title,
    int? Year,
    // "movie", "series", "episode"
    string Type,
    string? Plot,
    string? PosterUrl,
    double? ImdbRating,
    // Episodes: IMDb id of the series.
    string? SeriesImdbId);

public interface IOmdbClient
{
    bool IsConfigured { get; }

    /// <summary>Null when OMDb doesn't know the id.</summary>
    Task<OmdbTitle?> GetByImdbIdAsync(string imdbId, CancellationToken ct);
}

public sealed class OmdbClient(IHttpClientFactory httpFactory, IOptionsMonitor<OmdbOptions> options) : IOmdbClient
{
    public bool IsConfigured => options.CurrentValue.IsConfigured;

    public async Task<OmdbTitle?> GetByImdbIdAsync(string imdbId, CancellationToken ct)
    {
        var o = options.CurrentValue;
        if (!o.IsConfigured)
            throw new IntegrationException("OMDb is not configured (Omdb:ApiKey).");

        var uri = IntegrationHttp.Combine(o.BaseUrl, IntegrationHttp.BuildQuery(("i", imdbId), ("apikey", o.Key)));
        using var response = await httpFactory.CreateClient(IntegrationClients.Omdb).GetAsync(uri, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new IntegrationException("API key rejected", response.StatusCode);
        await IntegrationHttp.EnsureSuccessAsync(response, "OMDb", ct);

        var raw = await JsonSerializer.DeserializeAsync<Raw>(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (raw is null || !string.Equals(raw.Response, "True", StringComparison.OrdinalIgnoreCase))
        {
            // OMDb answers 200 with Response=False for unknown ids and for a wrong key.
            if (raw?.Error is { } error && error.Contains("API key", StringComparison.OrdinalIgnoreCase))
                throw new IntegrationException($"OMDb: {error}");
            return null;
        }

        return new OmdbTitle(
            raw.ImdbId ?? imdbId,
            raw.Title ?? imdbId,
            ParseYear(raw.Year),
            raw.Type ?? "movie",
            NotApplicable(raw.Plot),
            NotApplicable(raw.Poster),
            double.TryParse(raw.ImdbRating, NumberStyles.Float, CultureInfo.InvariantCulture, out var rating) ? rating : null,
            NotApplicable(raw.SeriesId));
    }

    /// <summary>"2019", "2019–2023", "2019–".</summary>
    private static int? ParseYear(string? value) =>
        value is { Length: >= 4 } && int.TryParse(value.AsSpan(0, 4), CultureInfo.InvariantCulture, out var year) ? year : null;

    private static string? NotApplicable(string? value) =>
        string.IsNullOrWhiteSpace(value) || value == "N/A" ? null : value;

    private sealed class Raw
    {
        public string? Title { get; set; }
        public string? Year { get; set; }
        public string? Type { get; set; }
        public string? Plot { get; set; }
        public string? Poster { get; set; }
        [JsonPropertyName("imdbRating")] public string? ImdbRating { get; set; }
        [JsonPropertyName("imdbID")] public string? ImdbId { get; set; }
        [JsonPropertyName("seriesID")] public string? SeriesId { get; set; }
        public string? Response { get; set; }
        public string? Error { get; set; }
    }
}

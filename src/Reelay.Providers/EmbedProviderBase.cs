using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reelay.Providers.Abstractions;
using Reelay.Providers.Support;

namespace Reelay.Providers;

/// <summary>
/// Base for embed-style providers addressed by TMDB/IMDb id. A subclass passes its key, name, default base URL
/// and extra settings, and implements <see cref="ResolveCoreAsync"/>. Helpers: <see cref="MediaUrls"/>,
/// <see cref="Json"/>, <see cref="HlsProbe"/>.
/// </summary>
public abstract class EmbedProviderBase : IMediaProvider
{
    public const string BaseUrlSetting = "BaseUrl";

    private static readonly TimeSpan AvailabilityTimeout = TimeSpan.FromSeconds(8);

    private readonly Dictionary<string, string?> _defaults;

    protected EmbedProviderBase(
        string key,
        string displayName,
        string defaultBaseUrl,
        IEnumerable<ProviderSettingDefinition>? extraSettings = null,
        bool supportsMovies = true,
        bool supportsTv = true)
    {
        IReadOnlyList<ProviderSettingDefinition> settings =
        [
            new(BaseUrlSetting, $"Base URL of {displayName}. Change it when the site moves to a new domain.", defaultBaseUrl),
            .. extraSettings ?? [],
        ];
        Descriptor = new ProviderDescriptor
        {
            Key = key,
            DisplayName = displayName,
            SupportsMovies = supportsMovies,
            SupportsTv = supportsTv,
            Settings = settings,
        };
        _defaults = settings.ToDictionary(s => s.Name, s => s.DefaultValue, StringComparer.OrdinalIgnoreCase);
    }

    public ProviderDescriptor Descriptor { get; }

    /// <summary>Player page path relative to <c>BaseUrl</c> (placeholders: <see cref="MediaUrls.FillTemplate"/>).</summary>
    protected virtual string MovieTemplate => "movie/{tmdb}";

    protected virtual string TvTemplate => "tv/{tmdb}/{season}/{episode}";

    public async Task<ResolveResult> ResolveAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken)
    {
        if (Unsupported(media) is { } reason)
            return reason;

        try
        {
            return await ResolveCoreAsync(media, context, cancellationToken);
        }
        catch (Exception ex) when (IsUnexpectedAnswer(ex))
        {
            context.Logger.LogDebug(ex, "{Provider}: unexpected answer for {Media}", Descriptor.Key, media);
            return ResolveResult.Fail(ResolveOutcome.Error, $"unexpected answer: {ex.Message}");
        }
    }

    /// <summary>Default: one GET of the player page. Override when the page always answers 200.</summary>
    public virtual async Task<AvailabilityResult> CheckAvailabilityAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken)
    {
        if (!Descriptor.Supports(media.Kind))
            return AvailabilityResult.No;
        var response = await context.Http.SendAsync(
            new ProviderHttpRequest { Url = PageUrl(media, context), Destination = "document", Timeout = AvailabilityTimeout },
            cancellationToken);
        return ToAvailability(response);
    }

    protected abstract Task<ResolveResult> ResolveCoreAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken);

    /// <summary>The context value of a setting, else its declared default.</summary>
    protected string? Setting(ProviderContext context, string name) =>
        context.Get(name) ?? (_defaults.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null);

    protected string RequireSetting(ProviderContext context, string name) =>
        Setting(context, name) ?? throw new InvalidOperationException($"Provider setting '{name}' is not set.");

    protected string BaseUrl(ProviderContext context) => RequireSetting(context, BaseUrlSetting).TrimEnd('/');

    protected string MediaPath(MediaRef media) => MediaUrls.MediaPath(media, MovieTemplate, TvTemplate);

    protected Uri PageUrl(MediaRef media, ProviderContext context) => MediaUrls.Combine(BaseUrl(context), MediaPath(media));

    /// <summary>GET a JSON/XHR endpoint as the player page would.</summary>
    protected static Task<ProviderHttpResponse> GetApiAsync(
        ProviderContext context, Uri url, Uri? referer, CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? headers = null) =>
        context.Http.SendAsync(new ProviderHttpRequest { Url = url, Referer = referer, Headers = headers }, cancellationToken);

    /// <summary>GET a page (<c>document</c> or <c>iframe</c>).</summary>
    protected static Task<ProviderHttpResponse> GetPageAsync(
        ProviderContext context, Uri url, Uri? referer, string destination, CancellationToken cancellationToken) =>
        context.Http.SendAsync(new ProviderHttpRequest { Url = url, Referer = referer, Destination = destination }, cancellationToken);

    /// <summary>Referer, Origin and User-Agent for a CDN that checks the embedding site.</summary>
    protected static Dictionary<string, string> SiteHeaders(ProviderContext context, string siteBaseUrl)
    {
        var origin = new Uri(siteBaseUrl).GetLeftPart(UriPartial.Authority);
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"] = origin + "/",
            ["Origin"] = origin,
            ["User-Agent"] = context.Http.UserAgent,
        };
    }

    /// <summary>Result for a response the provider can't continue with.</summary>
    protected static ResolveResult Failure(ProviderHttpResponse response, string step) =>
        response.FailureOutcome == ResolveOutcome.NotAvailable
            ? ResolveResult.NotFound($"{step}: {response.Describe()}")
            : ResolveResult.Fail(response.FailureOutcome, $"{step}: {response.Describe()}");

    protected static ResolveResult FoundOrFailed(IReadOnlyList<ResolvedStream> working, int listed) =>
        working.Count > 0
            ? ResolveResult.Found(working)
            : ResolveResult.Fail(ResolveOutcome.Error, $"{listed} stream(s) listed, none answered");

    protected static AvailabilityResult ToAvailability(ProviderHttpResponse response)
    {
        if (response.IsSuccess)
            return AvailabilityResult.Yes;
        return response.FailureOutcome == ResolveOutcome.NotAvailable
            ? AvailabilityResult.No
            : AvailabilityResult.Unknown(response.Describe());
    }

    protected static AvailabilityResult ToAvailability(ResolveResult result) => result.Outcome switch
    {
        ResolveOutcome.Success => AvailabilityResult.Yes,
        ResolveOutcome.NotAvailable => AvailabilityResult.No,
        _ => AvailabilityResult.Unknown(result.Detail ?? result.Outcome.ToString()),
    };

    private ResolveResult? Unsupported(MediaRef media)
    {
        if (!Descriptor.Supports(media.Kind))
            return ResolveResult.NotFound($"{Descriptor.DisplayName} has no {media.Kind}");
        if (media.Kind == MediaKind.Tv && (media.Season is null || media.Episode is null))
            return ResolveResult.Fail(ResolveOutcome.Error, "season and episode are required for TV");
        return null;
    }

    // A changed site API shows up as parse/decrypt failures; report them as Error instead of crashing the job.
    private static bool IsUnexpectedAnswer(Exception ex) =>
        ex is JsonException or FormatException or InvalidOperationException or CryptographicException
            or KeyNotFoundException or UriFormatException or ArgumentException;
}

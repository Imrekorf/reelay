using System.Net;
using Google.Protobuf.Collections;
using Abs = Reelay.Providers.Abstractions;

namespace Reelay.Extensions.Protocol;

/// <summary>
/// Conversions between the provider contract and its wire form. Incoming values are untrusted: unknown enum
/// values map to safe defaults, unreadable URLs are dropped and nothing throws for bad input.
/// </summary>
public static class ProtocolMapping
{
    public static ProviderInfo ToInfo(this Abs.ProviderDescriptor descriptor) => new()
    {
        Key = descriptor.Key ?? string.Empty,
        DisplayName = descriptor.DisplayName ?? string.Empty,
        SupportsMovies = descriptor.SupportsMovies,
        SupportsTv = descriptor.SupportsTv,
        EnabledByDefault = descriptor.EnabledByDefault,
        Settings = { (descriptor.Settings ?? []).Where(s => s is not null).Select(ToSetting) },
    };

    public static Abs.ProviderDescriptor ToDescriptor(this ProviderInfo info) => new()
    {
        Key = info.Key,
        DisplayName = info.DisplayName,
        SupportsMovies = info.SupportsMovies,
        SupportsTv = info.SupportsTv,
        EnabledByDefault = info.EnabledByDefault,
        Settings = info.Settings
            .Select(s => new Abs.ProviderSettingDefinition(s.Name, s.Description, s.HasDefaultValue ? s.DefaultValue : null, s.IsSecret))
            .ToList(),
    };

    public static MediaInfo ToInfo(this Abs.MediaRef media)
    {
        var info = new MediaInfo
        {
            Kind = media.Kind == Abs.MediaKind.Tv ? MediaKind.Tv : MediaKind.Movie,
            TmdbId = media.TmdbId,
            Title = media.Title ?? string.Empty,
        };
        if (media.ImdbId is not null)
            info.ImdbId = media.ImdbId;
        if (media.Year is { } year)
            info.Year = year;
        if (media.Season is { } season)
            info.Season = season;
        if (media.Episode is { } episode)
            info.Episode = episode;
        return info;
    }

    public static Abs.MediaRef ToMediaRef(this MediaInfo info) => new(
        info.Kind == MediaKind.Tv ? Abs.MediaKind.Tv : Abs.MediaKind.Movie,
        info.TmdbId,
        info.HasImdbId ? info.ImdbId : null,
        info.Title,
        info.HasYear ? info.Year : null,
        info.HasSeason ? info.Season : null,
        info.HasEpisode ? info.Episode : null);

    public static AvailabilityReply ToReply(this Abs.AvailabilityResult result)
    {
        var reply = new AvailabilityReply
        {
            Availability = result.Availability switch
            {
                Abs.Availability.Available => Availability.Available,
                Abs.Availability.NotAvailable => Availability.NotAvailable,
                _ => Availability.Unknown,
            },
        };
        if (result.Detail is not null)
            reply.Detail = result.Detail;
        return reply;
    }

    public static Abs.AvailabilityResult ToResult(this AvailabilityReply reply) => new(
        reply.Availability switch
        {
            Availability.Available => Abs.Availability.Available,
            Availability.NotAvailable => Abs.Availability.NotAvailable,
            _ => Abs.Availability.Unknown,
        },
        reply.HasDetail ? reply.Detail : null);

    public static ResolveReply ToReply(this Abs.ResolveResult result)
    {
        var reply = new ResolveReply
        {
            Outcome = result.Outcome switch
            {
                Abs.ResolveOutcome.Success => Outcome.Success,
                Abs.ResolveOutcome.NotAvailable => Outcome.NotAvailable,
                Abs.ResolveOutcome.Blocked => Outcome.Blocked,
                Abs.ResolveOutcome.Unreachable => Outcome.Unreachable,
                _ => Outcome.Error,
            },
            Streams = { (result.Streams ?? []).Where(s => s is not null).Select(ToInfo) },
        };
        if (result.Detail is not null)
            reply.Detail = result.Detail;
        return reply;
    }

    public static Abs.ResolveResult ToResult(this ResolveReply reply)
    {
        var outcome = reply.Outcome switch
        {
            Outcome.Success => Abs.ResolveOutcome.Success,
            Outcome.NotAvailable => Abs.ResolveOutcome.NotAvailable,
            Outcome.Blocked => Abs.ResolveOutcome.Blocked,
            Outcome.Unreachable => Abs.ResolveOutcome.Unreachable,
            _ => Abs.ResolveOutcome.Error,
        };
        var streams = reply.Streams.Select(ToStream).OfType<Abs.ResolvedStream>().ToList();
        if (outcome == Abs.ResolveOutcome.Success && streams.Count == 0 && reply.Streams.Count > 0)
            return Abs.ResolveResult.Fail(Abs.ResolveOutcome.Error, "stream URLs could not be read");
        return new Abs.ResolveResult(outcome, streams, reply.HasDetail ? reply.Detail : null);
    }

    public static GatewayRequest ToGatewayRequest(this Abs.ProviderHttpRequest request, string callId)
    {
        var gateway = new GatewayRequest
        {
            CallId = callId,
            Url = UrlText(request.Url),
            Method = request.Method?.Method ?? HttpMethod.Get.Method,
            Destination = request.Destination ?? string.Empty,
            ForceImpersonation = request.ForceImpersonation,
        };
        AddAll(gateway.Headers, request.Headers);
        if (request.Referer is not null)
            gateway.Referer = UrlText(request.Referer);
        if (request.Body is not null)
            gateway.Body = request.Body;
        if (request.ContentType is not null)
            gateway.ContentType = request.ContentType;
        if (request.Timeout is { } timeout)
            gateway.TimeoutMs = (long)timeout.TotalMilliseconds;
        return gateway;
    }

    /// <summary>Null when the URL isn't absolute http(s) or the method can't be read.</summary>
    public static Abs.ProviderHttpRequest? ToProviderRequest(this GatewayRequest gateway)
    {
        if (!Uri.TryCreate(gateway.Url, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || ParseMethod(gateway.Method) is not { } method)
            return null;
        return new Abs.ProviderHttpRequest
        {
            Url = url,
            Method = method,
            Referer = gateway.HasReferer && Uri.TryCreate(gateway.Referer, UriKind.Absolute, out var referer) ? referer : null,
            Headers = gateway.Headers.Count == 0 ? null : ToHeaders(gateway.Headers),
            Body = gateway.HasBody ? gateway.Body : null,
            ContentType = gateway.HasContentType ? gateway.ContentType : null,
            Destination = gateway.Destination,
            ForceImpersonation = gateway.ForceImpersonation,
            Timeout = gateway.HasTimeoutMs && gateway.TimeoutMs > 0 ? TimeSpan.FromMilliseconds(Math.Min(gateway.TimeoutMs, int.MaxValue)) : null,
        };
    }

    public static GatewayReply ToGatewayReply(this Abs.ProviderHttpResponse response)
    {
        var reply = new GatewayReply
        {
            StatusCode = (int)response.StatusCode,
            Body = response.Body ?? string.Empty,
            Impersonated = response.Impersonated,
            LooksBlocked = response.LooksBlocked,
        };
        AddAll(reply.Headers, response.Headers);
        if (response.FinalUrl is not null)
            reply.FinalUrl = UrlText(response.FinalUrl);
        if (response.Error is not null)
            reply.Error = response.Error;
        return reply;
    }

    public static Abs.ProviderHttpResponse ToProviderResponse(this GatewayReply reply) => new()
    {
        StatusCode = (HttpStatusCode)reply.StatusCode,
        Body = reply.Body,
        Headers = ToHeaders(reply.Headers),
        FinalUrl = reply.HasFinalUrl && Uri.TryCreate(reply.FinalUrl, UriKind.Absolute, out var url) ? url : null,
        Impersonated = reply.Impersonated,
        Error = reply.HasError ? reply.Error : null,
        LooksBlocked = reply.LooksBlocked,
    };

    private static ProviderSetting ToSetting(Abs.ProviderSettingDefinition setting)
    {
        var wire = new ProviderSetting { Name = setting.Name ?? string.Empty, Description = setting.Description ?? string.Empty, IsSecret = setting.IsSecret };
        if (setting.DefaultValue is not null)
            wire.DefaultValue = setting.DefaultValue;
        return wire;
    }

    private static StreamInfo ToInfo(Abs.ResolvedStream stream)
    {
        var info = new StreamInfo
        {
            Url = UrlText(stream.Url),
            Format = stream.Format switch
            {
                Abs.StreamFormat.Hls => StreamFormat.Hls,
                Abs.StreamFormat.Mp4 => StreamFormat.Mp4,
                Abs.StreamFormat.Dash => StreamFormat.Dash,
                _ => StreamFormat.Unspecified,
            },
            DisguisedSegments = stream.DisguisedSegments,
            Subtitles = { (stream.Subtitles ?? []).Where(t => t is not null).Select(ToInfo) },
        };
        AddAll(info.Headers, stream.Headers);
        if (stream.Impersonate is not null)
            info.Impersonate = stream.Impersonate;
        if (stream.Height is { } height)
            info.Height = height;
        if (stream.AudioLanguage is not null)
            info.AudioLanguage = stream.AudioLanguage;
        if (stream.ExpiresAt is { } expires)
            info.ExpiresAtUnixMs = expires.ToUnixTimeMilliseconds();
        if (stream.Label is not null)
            info.Label = stream.Label;
        return info;
    }

    private static SubtitleInfo ToInfo(Abs.SubtitleTrack track) => new()
    {
        Language = track.Language ?? string.Empty,
        Label = track.Label ?? string.Empty,
        Url = UrlText(track.Url),
        Format = track.Format ?? string.Empty,
    };

    private static Abs.ResolvedStream? ToStream(StreamInfo info)
    {
        if (!Uri.TryCreate(info.Url, UriKind.Absolute, out var url))
            return null;
        return new Abs.ResolvedStream
        {
            Url = url,
            Format = info.Format switch
            {
                StreamFormat.Hls => Abs.StreamFormat.Hls,
                StreamFormat.Mp4 => Abs.StreamFormat.Mp4,
                StreamFormat.Dash => Abs.StreamFormat.Dash,
                _ => (Abs.StreamFormat)(-1), // undefined: the stream sanitizer drops it
            },
            Headers = ToHeaders(info.Headers),
            Impersonate = info.HasImpersonate ? info.Impersonate : null,
            DisguisedSegments = info.DisguisedSegments,
            Height = info.HasHeight ? info.Height : null,
            Subtitles = info.Subtitles
                .Select(t => Uri.TryCreate(t.Url, UriKind.Absolute, out var subtitleUrl) ? new Abs.SubtitleTrack(t.Language, t.Label, subtitleUrl, t.Format) : null)
                .OfType<Abs.SubtitleTrack>()
                .ToList(),
            AudioLanguage = info.HasAudioLanguage ? info.AudioLanguage : null,
            ExpiresAt = info.HasExpiresAtUnixMs ? FromUnixMilliseconds(info.ExpiresAtUnixMs) : null,
            Label = info.HasLabel ? info.Label : null,
        };
    }

    private static string UrlText(Uri? url) => url switch
    {
        null => string.Empty,
        { IsAbsoluteUri: true } => url.AbsoluteUri,
        _ => url.OriginalString,
    };

    private static HttpMethod? ParseMethod(string method)
    {
        try
        {
            return string.IsNullOrEmpty(method) ? null : new HttpMethod(method);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static DateTimeOffset? FromUnixMilliseconds(long milliseconds) =>
        milliseconds >= DateTimeOffset.MinValue.ToUnixTimeMilliseconds() && milliseconds <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds)
            : null;

    // Case-insensitive; on a case-only duplicate the last one wins instead of throwing.
    private static Dictionary<string, string> ToHeaders(MapField<string, string> wire)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in wire)
            headers[name] = value;
        return headers;
    }

    private static void AddAll(MapField<string, string> wire, IReadOnlyDictionary<string, string>? headers)
    {
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            if (name is not null && value is not null)
                wire[name] = value;
        }
    }
}

using Reelay.Providers.Abstractions;

namespace Reelay.Extensions.TestExtension;

/// <summary>Asks {BaseUrl}/stream/{tmdb} for the stream URL; with the title "escape" it tries another host first.</summary>
public sealed class PingProvider : IMediaProvider
{
    public const string Key = "ping";
    public const string DefaultBaseUrl = "https://ping.example";

    public ProviderDescriptor Descriptor { get; } = new()
    {
        Key = Key,
        DisplayName = "Ping",
        SupportsTv = false,
        Settings = [new ProviderSettingDefinition("BaseUrl", "Base URL", DefaultBaseUrl)],
    };

    public Task<AvailabilityResult> CheckAvailabilityAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken) =>
        Task.FromResult(AvailabilityResult.Yes);

    public async Task<ResolveResult> ResolveAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken)
    {
        if (media.Title == "escape")
        {
            var escape = await context.Http.SendAsync(new ProviderHttpRequest { Url = new Uri("https://elsewhere.example/") }, cancellationToken);
            if (!escape.IsSuccess)
                return ResolveResult.Fail(ResolveOutcome.Blocked, escape.Error ?? "refused");
        }

        var response = await context.Http.SendAsync(new ProviderHttpRequest { Url = new Uri($"{context.BaseUrl}/stream/{media.TmdbId}") }, cancellationToken);
        return response.IsSuccess
            ? ResolveResult.Found(new ResolvedStream { Url = new Uri(response.Body), Height = 1080 })
            : ResolveResult.Fail(response.FailureOutcome, response.Describe());
    }
}

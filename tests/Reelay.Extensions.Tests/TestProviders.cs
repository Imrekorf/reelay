using Reelay.Providers.Abstractions;

namespace Reelay.Extensions.Tests;

internal abstract class TestProvider(string key) : IMediaProvider
{
    public ProviderDescriptor Descriptor { get; } = new()
    {
        Key = key,
        DisplayName = key.ToUpperInvariant(),
        SupportsTv = false,
        Settings =
        [
            new ProviderSettingDefinition("BaseUrl", "Base URL", $"https://{key}.example"),
            new ProviderSettingDefinition("Token", "Token", null, IsSecret: true),
        ],
    };

    public virtual Task<AvailabilityResult> CheckAvailabilityAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken) =>
        Task.FromResult(AvailabilityResult.Yes);

    public abstract Task<ResolveResult> ResolveAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken);
}

/// <summary>Asks {BaseUrl}/api/{tmdb} for the stream URL, through the gateway.</summary>
internal sealed class EchoProvider() : TestProvider("echo")
{
    public override async Task<ResolveResult> ResolveAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken)
    {
        var response = await context.Http.SendAsync(new ProviderHttpRequest
        {
            Url = new Uri($"{context.BaseUrl}/api/{media.TmdbId}"),
            Headers = new Dictionary<string, string> { ["X-Token"] = context.Require("Token") },
        }, cancellationToken);
        if (!response.IsSuccess)
            return ResolveResult.Fail(response.FailureOutcome, response.Describe());

        return ResolveResult.Found(new ResolvedStream
        {
            Url = new Uri(response.Body),
            Headers = new Dictionary<string, string> { ["User-Agent"] = context.Http.UserAgent },
            Impersonate = context.Http.ImpersonationTarget,
            Height = 1080,
            ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(2_000_000_000),
            Subtitles = [new SubtitleTrack("en", "English", new Uri("https://subs.example/en.vtt"), "vtt")],
            Label = media.Title,
        });
    }
}

internal sealed class ThrowingProvider() : TestProvider("throws")
{
    public override Task<ResolveResult> ResolveAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("boom");
}

/// <summary>Waits until cancelled and records that it saw the cancellation.</summary>
internal sealed class SlowProvider() : TestProvider("slow")
{
    public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override async Task<ResolveResult> ResolveAsync(MediaRef media, ProviderContext context, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            Cancelled.TrySetResult();
            throw;
        }
        return ResolveResult.NotFound();
    }
}

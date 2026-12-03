using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reelay.Providers.Abstractions;
using Xunit.Abstractions;

namespace Reelay.Providers.Tests;

/// <summary>Fact that only runs when <c>REELAY_LIVE_TESTS=1</c>.</summary>
public sealed class LiveTheoryAttribute : TheoryAttribute
{
    public LiveTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("REELAY_LIVE_TESTS") != "1")
            Skip = "Live provider test; set REELAY_LIVE_TESTS=1 to run.";
    }
}

/// <summary>
/// Hits the real providers: resolves a known title and fetches the playlist once (no segments).
/// Run with <c>REELAY_LIVE_TESTS=1 dotnet test --filter Category=Live</c>.
/// </summary>
[Trait("Category", "Live")]
public class LiveProviderTests(ITestOutputHelper output)
{
    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (var key in new[] { "vixsrc", "vidrock", "moviesapi", "vidlink", "vidnest" })
            foreach (var media in new[] { "movie", "tv", "recent" })
                data.Add(key, media);
        return data;
    }

    [LiveTheory]
    [MemberData(nameof(Cases))]
    public async Task Resolves_a_known_title(string key, string media)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddReelayProviders(new ConfigurationBuilder().Build());
        await using var sp = services.BuildServiceProvider();
        var provider = sp.GetServices<IMediaProvider>().Single(p => p.Descriptor.Key == key);
        var http = sp.GetRequiredService<IProviderHttp>();
        var context = new ProviderContext { Settings = new Dictionary<string, string?>(), Http = http, Logger = NullLogger.Instance };
        var item = media switch
        {
            "movie" => Media.FightClub,
            "tv" => Media.GameOfThronesS1E1,
            _ => Media.AvatarFireAndAsh,
        };

        var watch = Stopwatch.StartNew();
        var result = await provider.ResolveAsync(item, context, CancellationToken.None);
        var elapsed = watch.Elapsed;
        output.WriteLine($"{key} {item}: {result.Outcome} in {elapsed.TotalMilliseconds:0} ms {result.Detail}");
        foreach (var s in result.Streams)
            output.WriteLine($"  {s.Format} {s.Height}p {s.Label} subs={s.Subtitles.Count} disguised={s.DisguisedSegments} {s.Url}");

        if (result.Outcome == ResolveOutcome.NotAvailable)
            return; // the catalogue changes; NotAvailable is a valid answer

        Assert.Equal(ResolveOutcome.Success, result.Outcome);
        var best = result.Streams[0];
        var check = await http.SendAsync(new ProviderHttpRequest
        {
            Url = best.Url,
            Headers = best.Headers.ToDictionary(h => h.Key, h => h.Value),
            Method = best.Format == StreamFormat.Hls ? HttpMethod.Get : HttpMethod.Head,
        }, CancellationToken.None);
        Assert.True(check.IsSuccess, check.Describe());
        if (best.Format == StreamFormat.Hls)
            Assert.StartsWith("#EXTM3U", check.Body.TrimStart());
    }
}

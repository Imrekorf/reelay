using Reelay.Core.Engine.Selection;
using Reelay.Core.Options;
using Reelay.Providers.Abstractions;

namespace Reelay.Engine.Tests;

public sealed class StreamChooserTests
{
    private static StreamChooser Chooser(bool acceptLower = true, params string[] audio) => new(
        new StaticMonitor<SelectionOptions>(new SelectionOptions { MinHeight = 720, AcceptLowerQuality = acceptLower }),
        new StaticMonitor<DownloaderOptions>(new DownloaderOptions { PreferredAudioLanguages = [.. audio] }));

    private static ResolvedStream Stream(string label, int? height = null, string? audio = null) =>
        new() { Url = new Uri($"https://cdn.test/{label}.m3u8"), Height = height, AudioLanguage = audio, Label = label };

    private static string[] Labels(IEnumerable<ResolvedStream> streams) => streams.Select(s => s.Label!).ToArray();

    [Fact]
    public void Good_streams_keep_provider_order_and_lower_ones_follow_tallest_first()
    {
        var streams = new[] { Stream("a480", 480), Stream("b1080", 1080), Stream("c", null), Stream("d360", 360), Stream("e720", 720) };

        Assert.Equal(["b1080", "c", "e720", "a480", "d360"], Labels(Chooser().Order(streams)));
    }

    [Fact]
    public void Lower_streams_are_dropped_unless_accepted()
    {
        var streams = new[] { Stream("low", 480), Stream("hd", 1080) };

        Assert.Equal(["hd"], Labels(Chooser(acceptLower: false).Order(streams)));
        Assert.Equal(["hd", "low"], Labels(Chooser(acceptLower: false).Order(streams, acceptLower: true)));
    }

    [Fact]
    public void Preferred_audio_wins_within_a_tier_then_unknown_then_other_languages()
    {
        var streams = new[]
        {
            Stream("it", 1080, "it"), Stream("unknown", 1080), Stream("en", 1080, "en"), Stream("de", 1080, "de"),
            Stream("low-en", 480, "en"), Stream("low-it", 720 - 1, "it"),
        };

        Assert.Equal(["de", "en", "unknown", "it", "low-en", "low-it"], Labels(Chooser(true, "de", "EN").Order(streams)));
    }

    [Fact]
    public void Choose_returns_null_when_nothing_qualifies() =>
        Assert.Null(Chooser(acceptLower: false).Choose([Stream("low", 480)]));
}

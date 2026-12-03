using Reelay.Core.Engine.Selection;
using Reelay.Core.Entities;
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
        Assert.Equal(["hd", "low"], Labels(Chooser(acceptLower: false).Order(streams, new QualityRequirement(720, AcceptLower: true))));
    }

    [Fact]
    public void A_requests_own_minimum_is_strict_and_overrides_the_configured_one()
    {
        var chooser = Chooser(acceptLower: true);
        var streams = new[] { Stream("sd", 480), Stream("hd", 720), Stream("fhd", 1080) };

        var strict = chooser.For(new MediaRequest { MinHeight = 1080 });
        Assert.Equal(new QualityRequirement(1080, AcceptLower: false), strict);
        Assert.Equal(["fhd"], Labels(chooser.Order(streams, strict)));
        Assert.Equal(chooser.Configured, chooser.For(new MediaRequest()));
        Assert.Equal(["hd", "fhd", "sd"], Labels(chooser.Order(streams, chooser.For(new MediaRequest()))));
    }

    [Theory]
    [InlineData(480, false, true)]
    [InlineData(480, true, false)]
    [InlineData(1080, false, false)]
    [InlineData(null, false, false)]
    public void Only_known_heights_below_a_strict_minimum_are_rejected(int? height, bool acceptLower, bool rejected) =>
        Assert.Equal(rejected, new QualityRequirement(720, acceptLower).Rejects(height));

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

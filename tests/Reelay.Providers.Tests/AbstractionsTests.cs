using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reelay.Providers.Abstractions;

namespace Reelay.Providers.Tests;

public class LanguageCodeTests
{
    [Theory]
    [InlineData("English", "en")]
    [InlineData("eng", "en")]
    [InlineData("ger", "de")]
    [InlineData("gre", "el")]
    [InlineData("Español", "es")]
    [InlineData("اَلْعَرَبِيَّةُ", "ar")]
    [InlineData("বাংলা", "bn")]
    [InlineData("pt-BR", "pt")]
    [InlineData("English (SDH)", "en")]
    [InlineData("Filipino", "tl")]
    [InlineData("Und", "und")]
    [InlineData(null, "und")]
    public void Languages_normalise_to_iso_639_1(string? label, string expected) => Assert.Equal(expected, LanguageCodes.Normalize(label));

    [Theory]
    [InlineData("English", "en")]
    [InlineData("en-US", "en")]
    [InlineData("dut", "nl")]
    [InlineData("nld", "nl")]
    [InlineData("Original audio", null)]
    [InlineData("not a language at all", null)]
    [InlineData(null, null)]
    public void Audio_labels_map_to_iso_code_or_null(string? label, string? expected) => Assert.Equal(expected, LanguageCodes.ToIsoCode(label));

    [Fact]
    public void Language_lists_split_normalise_and_dedupe() =>
        Assert.Equal(["en", "de", "nl"], LanguageCodes.NormalizeList(["eng, de", "en", "dut"]));
}

public class RegistrationTests
{
    [Fact]
    public void Registers_the_http_layer_and_no_providers()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddReelayProviders(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Http:TimeoutSeconds"] = "7" }).Build());
        using var provider = services.BuildServiceProvider();

        Assert.Empty(provider.GetServices<IMediaProvider>());
        Assert.IsType<Http.ProviderHttp>(provider.GetRequiredService<IProviderHttp>());
        Assert.Same(provider.GetRequiredService<IProviderHttp>(), provider.GetRequiredService<Http.IHostLimitedHttp>());
        Assert.Equal(7, provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Http.ProviderHttpOptions>>().Value.TimeoutSeconds);
    }
}

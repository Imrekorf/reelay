using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Engine.Tests;

public sealed class ProviderRegistryTests
{
    [Fact]
    public async Task Extension_providers_are_swapped_in_and_built_ins_win_duplicate_keys()
    {
        var builtIn = FakeProvider.Ok("a");
        await using var host = new TestHost([builtIn]);
        var registry = host.Get<IProviderRegistry>();

        registry.ReplaceExtensionProviders([FakeProvider.Ok("b"), FakeProvider.Ok("a")]);

        Assert.Equal(["a", "b"], registry.All.Select(p => p.Key));
        Assert.Same(builtIn, registry.Get("a")!.Provider);
        Assert.True(registry.Get("b")!.IsPlugin);
        Assert.Contains("b", await registry.GetEnabledKeysAsync(MediaKind.Movie, CancellationToken.None));
        Assert.True(await host.WithDbAsync(db => Task.FromResult(db.ProviderStates.Any(s => s.Key == "b"))));

        registry.ReplaceExtensionProviders([]);

        Assert.Null(registry.Get("b"));
        Assert.Equal(["a"], await registry.GetEnabledKeysAsync(MediaKind.Movie, CancellationToken.None));
    }
}

using Microsoft.Extensions.DependencyInjection;
using Reelay.Contracts;
using Reelay.Core.Engine.Selection;
using Reelay.Core.Entities;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Engine.Tests;

public class SelectionPlannerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly ProviderStatsDto NoStats = new(0, 0, 0, 0, null, null, null, null, null);

    private static Dictionary<string, ProviderScore> Scores(params (string Key, double Score, bool Cooldown)[] s) =>
        s.ToDictionary(x => x.Key, x => new ProviderScore(x.Key, x.Score, x.Score, 0.5, 0.5, x.Cooldown ? Now.AddMinutes(10) : null, NoStats));

    private static IReadOnlyList<string> Plan(MediaRequest r, string[] enabled, (string, double, bool)[] scores, string[]? exclude = null, string[]? notAvailable = null) =>
        SelectionPlanner.Plan(r, enabled, (exclude ?? []).ToHashSet(), Scores(scores), (notAvailable ?? []).ToHashSet(), Now);

    private static readonly (string, double, bool)[] Default = [("a", 0.5, false), ("b", 0.7, false), ("c", 0.6, false), ("d", 0.9, false)];

    [Fact]
    public void Auto_orders_by_score()
    {
        Assert.Equal(["d", "b", "c", "a"], Plan(new MediaRequest(), ["a", "b", "c", "d"], Default));
    }

    [Fact]
    public void Sticky_then_preferred_then_auto()
    {
        var r = new MediaRequest { StickyProviderKey = "a", PreferredProviderKey = "c" };
        Assert.Equal(["a", "c", "d", "b"], Plan(r, ["a", "b", "c", "d"], Default));
    }

    [Fact]
    public void Allowed_filter_applies_to_auto_but_not_to_explicit_preferred()
    {
        var r = new MediaRequest { PreferredProviderKey = "a", AllowedProviderKeys = ["b", "c"] };
        Assert.Equal(["a", "b", "c"], Plan(r, ["a", "b", "c", "d"], Default));
    }

    [Fact]
    public void Disabled_unsupported_and_excluded_are_removed_even_when_sticky()
    {
        var r = new MediaRequest { StickyProviderKey = "x", PreferredProviderKey = "b" };
        // "x" is not in the enabled list (disabled or not supporting the kind)
        Assert.Equal(["d", "c", "a"], Plan(r, ["a", "b", "c", "d"], Default, exclude: ["b"]));
    }

    [Fact]
    public void Cooldown_moves_to_end_of_auto_but_sticky_keeps_its_place()
    {
        (string, double, bool)[] scores = [("a", 0.5, false), ("b", 0.7, false), ("c", 0.6, false), ("d", 0.9, true)];
        Assert.Equal(["b", "c", "a", "d"], Plan(new MediaRequest(), ["a", "b", "c", "d"], scores));
        Assert.Equal(["d", "b", "c", "a"], Plan(new MediaRequest { StickyProviderKey = "d" }, ["a", "b", "c", "d"], scores));
    }

    [Fact]
    public void Cached_not_available_goes_last_after_cooldown_and_demotes_preferred()
    {
        (string, double, bool)[] scores = [("a", 0.5, false), ("b", 0.7, true), ("c", 0.6, false), ("d", 0.9, false)];
        var r = new MediaRequest { PreferredProviderKey = "d" };
        Assert.Equal(["c", "a", "b", "d"], Plan(r, ["a", "b", "c", "d"], scores, notAvailable: ["d"]));
    }

    [Fact]
    public void Ties_fall_back_to_priority_order_of_enabled_list()
    {
        (string, double, bool)[] scores = [("a", 0.5, false), ("b", 0.5, false), ("c", 0.5, false)];
        Assert.Equal(["c", "a", "b"], Plan(new MediaRequest(), ["c", "a", "b"], scores));
    }

    [Fact]
    public async Task PlanAsync_reads_enabled_state_kind_support_priority_and_fresh_cache()
    {
        var movieOnly = new FakeProvider("m", (_, _, _) => Task.FromResult(ResolveResult.NotFound()), movies: true, tv: false);
        await using var host = new TestHost([FakeProvider.Ok("a"), FakeProvider.Ok("b"), FakeProvider.Ok("c"), movieOnly]);
        var request = await host.AddRequestAsync(MediaKind.Tv);
        var job = request.Jobs[0];

        await host.Get<IProviderRegistry>().GetEnabledKeysAsync(MediaKind.Tv, default); // creates state rows
        await host.WithDbAsync(async db =>
        {
            (await db.ProviderStates.FindAsync("a"))!.Priority = 5;
            (await db.ProviderStates.FindAsync("c"))!.IsEnabled = false;
            db.SourceCache.Add(new MediaSourceCacheEntry { ProviderKey = "b", Kind = MediaKind.Tv, TmdbId = 100, Season = 1, Episode = 1, Availability = Availability.NotAvailable, CheckedAt = host.Time.GetUtcNow().AddHours(-1) });
            await db.SaveChangesAsync();
        });

        IReadOnlyList<string> plan;
        using (var scope = host.Services.CreateScope())
            plan = await scope.ServiceProvider.GetRequiredService<ISelectionPlanner>().PlanAsync(job, new HashSet<string>(), default);
        Assert.Equal(["a", "b"], plan);

        // the cache entry goes stale after Selection:SourceCacheHours (24)
        host.Time.Advance(TimeSpan.FromHours(24));
        await host.WithDbAsync(async db => { (await db.ProviderStates.FindAsync("a"))!.Priority = 0; (await db.ProviderStates.FindAsync("b"))!.Priority = -1; await db.SaveChangesAsync(); });
        using (var scope = host.Services.CreateScope())
            plan = await scope.ServiceProvider.GetRequiredService<ISelectionPlanner>().PlanAsync(job, new HashSet<string>(), default);
        Assert.Equal(["b", "a"], plan);
    }
}

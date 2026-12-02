using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Reelay.Core.Data;
using Reelay.Core.Entities;
using Reelay.Core.Options;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Core.Engine.Selection;

/// <summary>
/// Candidate order for a job (docs/design.md "Request flow and the fast path"):
/// <list type="number">
/// <item>request.StickyProviderKey (delivered the previous episode),</item>
/// <item>request.PreferredProviderKey (user's choice; may be outside AllowedProviderKeys — explicit wins),</item>
/// <item>auto: enabled ∩ AllowedProviderKeys (empty = all), by score descending; providers in cooldown after
///   those; providers with a fresh cached NotAvailable for this exact media last.</item>
/// </list>
/// Always removed: disabled, unknown, not supporting the media kind, and <c>exclude</c>. Sticky/preferred
/// keep their place while in cooldown (explicit beats statistics) but drop into the auto order when the
/// cache says this exact media is not available there. Ties: ProviderState.Priority, then key.
/// </summary>
public sealed class SelectionPlanner(
    ReelayDbContext db,
    IProviderRegistry registry,
    IProviderScorer scorer,
    IOptionsMonitor<SelectionOptions> options,
    TimeProvider time) : ISelectionPlanner
{
    public async Task<IReadOnlyList<string>> PlanAsync(DownloadJob job, IReadOnlySet<string> exclude, CancellationToken cancellationToken)
    {
        var request = job.Request ?? await db.Requests.AsNoTracking().FirstAsync(r => r.Id == job.RequestId, cancellationToken).ConfigureAwait(false);
        var enabled = await registry.GetEnabledKeysAsync(request.Kind, cancellationToken).ConfigureAwait(false);
        var scores = await scorer.GetScoresAsync(cancellationToken).ConfigureAwait(false);

        var now = time.GetUtcNow();
        var freshFrom = now.AddHours(-Math.Max(0, options.CurrentValue.SourceCacheHours));
        var season = job.Season ?? 0;
        var episode = job.Episode ?? 0;
        var notAvailable = await db.SourceCache.AsNoTracking()
            .Where(c => c.Kind == request.Kind && c.TmdbId == request.TmdbId && c.Season == season && c.Episode == episode
                        && c.Availability == Availability.NotAvailable && c.CheckedAt >= freshFrom)
            .Select(c => c.ProviderKey)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return Plan(request, enabled, exclude, scores, notAvailable.ToHashSet(StringComparer.OrdinalIgnoreCase), now);
    }

    /// <param name="enabledInPriorityOrder">Enabled keys supporting the kind, ordered by Priority then key.</param>
    public static IReadOnlyList<string> Plan(
        MediaRequest request,
        IReadOnlyList<string> enabledInPriorityOrder,
        IReadOnlySet<string> exclude,
        IReadOnlyDictionary<string, ProviderScore> scores,
        IReadOnlySet<string> cachedNotAvailable,
        DateTimeOffset now)
    {
        var enabled = enabledInPriorityOrder.ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Usable(string? key) => key is not null && enabled.Contains(key) && !exclude.Contains(key);

        var plan = new List<string>();
        foreach (var explicitKey in new[] { request.StickyProviderKey, request.PreferredProviderKey })
        {
            if (Usable(explicitKey) && !cachedNotAvailable.Contains(explicitKey!) && !plan.Contains(explicitKey!, StringComparer.OrdinalIgnoreCase))
                plan.Add(Canonical(enabledInPriorityOrder, explicitKey!));
        }

        var allowed = request.AllowedProviderKeys.Count == 0
            ? null
            : request.AllowedProviderKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var auto = enabledInPriorityOrder
            .Select((key, index) => (Key: key, Index: index))
            .Where(x => Usable(x.Key) && !plan.Contains(x.Key, StringComparer.OrdinalIgnoreCase))
            .Where(x => allowed is null || allowed.Contains(x.Key)
                        // An explicit key demoted for a cached NotAvailable stays in the list even if outside "allowed".
                        || (cachedNotAvailable.Contains(x.Key) && IsExplicit(request, x.Key)))
            .Select(x =>
            {
                var score = scores.GetValueOrDefault(x.Key);
                var group = cachedNotAvailable.Contains(x.Key) ? 2 : score?.InCooldown(now) == true ? 1 : 0;
                return (x.Key, x.Index, Group: group, Score: score?.Score ?? Scoring.ProviderScorer.DefaultScore);
            })
            .OrderBy(x => x.Group)
            .ThenByDescending(x => x.Score)
            .ThenBy(x => x.Index)
            .Select(x => x.Key);

        plan.AddRange(auto);
        return plan;
    }

    private static bool IsExplicit(MediaRequest request, string key) =>
        string.Equals(request.StickyProviderKey, key, StringComparison.OrdinalIgnoreCase)
        || string.Equals(request.PreferredProviderKey, key, StringComparison.OrdinalIgnoreCase);

    private static string Canonical(IReadOnlyList<string> keys, string key) =>
        keys.First(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
}

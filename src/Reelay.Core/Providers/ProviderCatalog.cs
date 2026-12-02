using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Reelay.Contracts;
using Reelay.Core.Data;
using Reelay.Core.Entities;
using Reelay.Core.Options;
using Reelay.Core.Services;

namespace Reelay.Core.Providers;

/// <summary>
/// Provider list for the API. Settings are read from IConfiguration (<c>Providers:{key}:{name}</c>, so
/// ini/env/DB all apply) and written through <see cref="ISettingsStore"/> (secret per
/// ProviderSettingDefinition.IsSecret). Secret values are returned masked; sending the mask back leaves the
/// value unchanged.
/// </summary>
public sealed class ProviderCatalog(
    ReelayDbContext db,
    IProviderRegistry registry,
    IProviderScorer scorer,
    ISettingsStore settingsStore,
    IConfiguration configuration,
    TimeProvider time) : IProviderCatalog
{
    public const string SecretMask = "••••";

    public async Task<IReadOnlyList<ProviderDto>> ListAsync(CancellationToken cancellationToken)
    {
        if (registry is ProviderRegistry concrete)
            await concrete.EnsureStatesAsync(cancellationToken).ConfigureAwait(false);
        var states = await db.ProviderStates.AsNoTracking().ToDictionaryAsync(s => s.Key, StringComparer.OrdinalIgnoreCase, cancellationToken).ConfigureAwait(false);
        var scores = await scorer.GetScoresAsync(cancellationToken).ConfigureAwait(false);
        var overrides = await settingsStore.GetOverridesAsync(cancellationToken).ConfigureAwait(false);
        return registry.All
            .Select(p => (Provider: p, State: states.GetValueOrDefault(p.Key)))
            .OrderBy(x => x.State?.Priority ?? 0).ThenBy(x => x.Provider.Key, StringComparer.Ordinal)
            .Select(x => ToDto(x.Provider, x.State, scores.GetValueOrDefault(x.Provider.Key), overrides))
            .ToList();
    }

    public async Task<ProviderDto?> GetAsync(string key, CancellationToken cancellationToken)
    {
        var provider = registry.Get(key);
        if (provider is null)
            return null;
        var state = await db.ProviderStates.AsNoTracking().FirstOrDefaultAsync(s => s.Key == provider.Key, cancellationToken).ConfigureAwait(false);
        var scores = await scorer.GetScoresAsync(cancellationToken).ConfigureAwait(false);
        var overrides = await settingsStore.GetOverridesAsync(cancellationToken).ConfigureAwait(false);
        return ToDto(provider, state, scores.GetValueOrDefault(provider.Key), overrides);
    }

    /// <exception cref="RequestValidationException">Unknown setting name.</exception>
    public async Task<ProviderDto?> UpdateAsync(string key, UpdateProviderDto update, string? user, CancellationToken cancellationToken)
    {
        var provider = registry.Get(key);
        if (provider is null)
            return null;
        var descriptor = provider.Provider.Descriptor;

        if (update.Settings is { Count: > 0 })
        {
            var definitions = descriptor.Settings.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var name in update.Settings.Keys.Where(n => !definitions.ContainsKey(n)))
                throw new RequestValidationException($"Provider '{provider.Key}' has no setting '{name}'.");

            foreach (var (name, value) in update.Settings)
            {
                var definition = definitions[name];
                var settingKey = $"{ProvidersOptions.Section}:{provider.Key}:{definition.Name}";
                if (value is null)
                    await settingsStore.ResetAsync(settingKey, cancellationToken).ConfigureAwait(false);
                else if (definition.IsSecret && value == SecretMask)
                    continue;
                else
                    await settingsStore.SetAsync(settingKey, value, definition.IsSecret, user, cancellationToken).ConfigureAwait(false);
            }
        }

        if (update.IsEnabled is { } enabled)
        {
            var state = await db.ProviderStates.FirstOrDefaultAsync(s => s.Key == provider.Key, cancellationToken).ConfigureAwait(false);
            if (state is null)
            {
                state = new ProviderState { Key = provider.Key, FirstSeenAt = time.GetUtcNow() };
                db.ProviderStates.Add(state);
            }
            state.IsEnabled = enabled;
            if (enabled)
            {
                // Re-enabling is an explicit "try it again".
                state.CooldownUntil = null;
                state.ConsecutiveFailures = 0;
            }
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            scorer.Invalidate();
        }

        return await GetAsync(provider.Key, cancellationToken).ConfigureAwait(false);
    }

    private ProviderDto ToDto(RegisteredProvider provider, ProviderState? state, ProviderScore? score, IReadOnlyDictionary<string, string?> overrides)
    {
        var d = provider.Provider.Descriptor;
        var effective = ProviderRegistry.GetEffectiveSettings(d, configuration);
        var settings = d.Settings.Select(s =>
        {
            var value = effective.GetValueOrDefault(s.Name);
            var settingKey = $"{ProvidersOptions.Section}:{d.Key}:{s.Name}";
            var overridden = overrides.Keys.Any(k => string.Equals(k, settingKey, StringComparison.OrdinalIgnoreCase));
            return new ProviderSettingDto(
                s.Name, s.Description,
                s.IsSecret && !string.IsNullOrEmpty(value) ? SecretMask : value,
                s.IsSecret && !string.IsNullOrEmpty(s.DefaultValue) ? SecretMask : s.DefaultValue,
                s.IsSecret, overridden);
        }).ToList();

        var stats = score?.Stats ?? new ProviderStatsDto(0, 0, 0, 0, null, null, null, null, null);
        return new ProviderDto(
            d.Key, d.DisplayName,
            state?.IsEnabled ?? d.EnabledByDefault,
            d.SupportsMovies, d.SupportsTv,
            score?.Score ?? Engine.Scoring.ProviderScorer.DefaultScore,
            score?.Reliability ?? 0.5, score?.Speed ?? 0.5, score?.Availability ?? 0.5,
            state?.CooldownUntil is { } until && until > time.GetUtcNow() ? until : null,
            provider.IsPlugin,
            stats,
            settings);
    }
}

using Reelay.Api.Configuration;
using Reelay.Contracts;
using Reelay.Core.Entities;

namespace Reelay.Api.Services;

/// <summary>The settings page: effective values with their source, database overrides and resets.</summary>
public sealed class SettingsService(SettingsCatalog catalog, SettingsStore store, IConfiguration configuration)
{
    public const string Mask = "••••••";

    public async Task<IReadOnlyList<SettingDto>> ListAsync(CancellationToken cancellationToken)
    {
        var rows = await store.GetRowsAsync(cancellationToken);
        return catalog.All.Select(s => ToDto(s, rows.GetValueOrDefault(s.Key))).ToList();
    }

    public async Task<SettingDto?> GetAsync(string key, CancellationToken cancellationToken) =>
        catalog.Find(key) is { } setting ? await ToDtoAsync(setting, cancellationToken) : null;

    public async Task<ServiceResult<SettingDto>> UpdateAsync(string key, string? value, string? user, CancellationToken cancellationToken)
    {
        var found = FindEditable(key);
        if (found.Value is not { } setting)
            return found.Failure<SettingDto>();

        // The UI sends the mask back for an unchanged secret.
        if (!(setting.IsSecret && value == Mask))
        {
            if (!SettingValues.TryNormalize(setting, value, out var normalized, out var error))
                return ServiceResult<SettingDto>.Invalid(error!);
            await store.SetAsync(setting.Key, normalized, setting.IsSecret, user, cancellationToken);
        }

        return ServiceResult<SettingDto>.Ok(await ToDtoAsync(setting, cancellationToken));
    }

    /// <summary>The unmasked value of an editable setting; read-only (bootstrap) secrets stay hidden.</summary>
    public async Task<ServiceResult<SettingDto>> RevealAsync(string key, CancellationToken cancellationToken)
    {
        var found = FindEditable(key);
        if (found.Value is not { } setting)
            return found.Failure<SettingDto>();
        return ServiceResult<SettingDto>.Ok(await ToDtoAsync(setting, cancellationToken, reveal: true));
    }

    public async Task<ServiceResult<SettingDto>> ResetAsync(string key, CancellationToken cancellationToken)
    {
        var found = FindEditable(key);
        if (found.Value is not { } setting)
            return found.Failure<SettingDto>();
        await store.ResetAsync(setting.Key, cancellationToken);
        return ServiceResult<SettingDto>.Ok(await ToDtoAsync(setting, cancellationToken));
    }

    private ServiceResult<SettingDescriptor> FindEditable(string key) => catalog.Find(key) switch
    {
        null => ServiceResult<SettingDescriptor>.NotFound(),
        { IsReadOnly: true } setting => ServiceResult<SettingDescriptor>.Invalid(
            $"{setting.Key} is read at startup; set it in config.ini or the environment."),
        var setting => ServiceResult<SettingDescriptor>.Ok(setting),
    };

    private async Task<SettingDto> ToDtoAsync(SettingDescriptor setting, CancellationToken cancellationToken, bool reveal = false)
    {
        var rows = await store.GetRowsAsync(cancellationToken);
        return ToDto(setting, rows.GetValueOrDefault(setting.Key), reveal);
    }

    private SettingDto ToDto(SettingDescriptor setting, Setting? row, bool reveal = false)
    {
        var value = EffectiveValue(setting);
        var source = configuration.SourceOf(setting.Key, setting.IsList);
        var fromDatabase = source == ConfigurationLayers.Database;
        return new SettingDto(
            setting.Key,
            reveal ? value : Masked(setting, value),
            setting.IsSecret,
            source,
            setting.Description,
            fromDatabase ? row?.UpdatedAt : null,
            fromDatabase ? row?.UpdatedBy : null,
            setting.IsReadOnly);
    }

    private string? EffectiveValue(SettingDescriptor setting) => setting.IsList
        ? ListValues.Read(configuration, setting.Key) is { } items ? string.Join(',', items) : setting.DefaultValue
        : configuration[setting.Key] ?? setting.DefaultValue;

    private static string? Masked(SettingDescriptor setting, string? value) =>
        setting.IsSecret && !string.IsNullOrEmpty(value) ? Mask : value;
}

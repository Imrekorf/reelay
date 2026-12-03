namespace Reelay.Api.Configuration;

/// <summary>
/// One bindable option property. <see cref="Key"/> is "Section:Property" ("Section:Property:Sub" when nested);
/// read-only settings are bootstrap settings that only come from defaults, config.ini or the environment.
/// </summary>
public sealed record SettingDescriptor(
    string Key,
    Type Type,
    bool IsSecret,
    bool IsList,
    bool IsReadOnly,
    string? Description,
    string? DefaultValue)
{
    public Type? OptionsType { get; init; }

    /// <summary>Secrets such as API keys come only from the settings page, never from config.ini or the environment.</summary>
    public bool IsDatabaseOnly => IsSecret && !IsReadOnly;

    /// <summary>Property names from the option class down to this property.</summary>
    public IReadOnlyList<string> PropertyPath { get; init; } = [];
}

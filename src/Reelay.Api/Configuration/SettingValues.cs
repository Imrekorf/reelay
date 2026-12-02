namespace Reelay.Api.Configuration;

/// <summary>Validates a value entered on the settings page against the setting's type.</summary>
public static class SettingValues
{
    /// <summary>Normalised text to store (lists comma separated, invariant culture), or an error message.</summary>
    public static bool TryNormalize(SettingDescriptor setting, string? value, out string? normalized, out string? error)
    {
        normalized = value?.Trim();
        error = null;
        if (string.IsNullOrEmpty(normalized))
            return AcceptEmpty(setting, out normalized, out error);
        return setting.IsList
            ? TryNormalizeList(setting, normalized, out normalized, out error)
            : TryNormalizeScalar(setting, normalized, out normalized, out error);
    }

    private static bool AcceptEmpty(SettingDescriptor setting, out string? normalized, out string? error)
    {
        normalized = setting.IsList ? string.Empty : null;
        error = setting.IsList || SettingTypes.AcceptsEmpty(setting.Type)
            ? null
            : $"{setting.Key} requires a value of type {SettingTypes.FriendlyName(setting.Type)}.";
        return error is null;
    }

    private static bool TryNormalizeList(SettingDescriptor setting, string text, out string? normalized, out string? error)
    {
        var element = SettingTypes.ScalarElementType(setting.Type)!;
        var items = ListValues.Split(text);
        var invalid = items.FirstOrDefault(item => !SettingTypes.TryConvert(element, item, out _));
        normalized = string.Join(',', items);
        error = invalid is null ? null : Invalid(invalid, element, setting);
        return error is null;
    }

    private static bool TryNormalizeScalar(SettingDescriptor setting, string text, out string? normalized, out string? error)
    {
        var valid = SettingTypes.TryConvert(setting.Type, text, out var converted);
        normalized = valid ? SettingTypes.Format(converted) ?? text : text;
        error = valid ? null : Invalid(text, setting.Type, setting);
        return valid;
    }

    private static string Invalid(string value, Type type, SettingDescriptor setting) =>
        $"'{value}' is not a valid {SettingTypes.FriendlyName(type)} for {setting.Key}.";
}

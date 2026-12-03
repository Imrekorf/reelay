namespace Reelay.Integrations.Options;

internal static class OptionText
{
    /// <summary>A configured value without surrounding whitespace; null when blank.</summary>
    public static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

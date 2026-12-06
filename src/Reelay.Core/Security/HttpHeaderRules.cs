using System.Text.RegularExpressions;

namespace Reelay.Core.Security;

/// <summary>RFC 9110 syntax checks for header names and values from untrusted provider code (no header injection).</summary>
public static partial class HttpHeaderRules
{
    public const int MaxHeaders = 32;
    public const int MaxValueLength = 4096;

    public static bool IsToken(string? value) => value is not null && Token().IsMatch(value);

    // Control characters (CR/LF would start a new header) except tab.
    public static bool IsValidValue(string? value) =>
        value is not null && value.Length <= MaxValueLength && !value.Any(c => char.IsControl(c) && c != '\t');

    /// <summary>What is wrong with <paramref name="headers"/>, or null.</summary>
    public static string? Problem(IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null)
            return null;
        if (headers.Count > MaxHeaders)
            return $"more than {MaxHeaders} headers";
        foreach (var (name, value) in headers)
        {
            if (!IsToken(name))
                return "invalid header name";
            if (!IsValidValue(value))
                return $"invalid value for header {name}";
        }
        return null;
    }

    [GeneratedRegex(@"^[!#$%&'*+\-.^_`|~0-9A-Za-z]+$")]
    private static partial Regex Token();
}

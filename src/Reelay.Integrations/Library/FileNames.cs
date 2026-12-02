using System.Text;
using System.Text.RegularExpressions;

namespace Reelay.Integrations.Library;

public static partial class FileNames
{
    private const int MaxNameLength = 200;

    // Not Path.GetInvalidFileNameChars(): that set is tiny on Linux and the library may be shared with Windows.
    private static readonly char[] InvalidChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// A title made safe as a file/folder name on any OS: ':' becomes " - " ("Dune: Part Two" → "Dune - Part Two"),
    /// other invalid and control characters are removed, whitespace collapsed, trailing dots/spaces trimmed,
    /// length capped and reserved device names prefixed with '_'.
    /// </summary>
    public static string Sanitize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "Unknown";

        var text = ColonRegex().Replace(raw, " - ");
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.IsControl(c) || Array.IndexOf(InvalidChars, c) >= 0)
                continue;
            sb.Append(c);
        }

        var safe = SpacesRegex().Replace(sb.ToString(), " ").Trim().TrimEnd('.', ' ').TrimStart('.', ' ');
        if (safe.Length > MaxNameLength)
            safe = safe[..MaxNameLength].TrimEnd('.', ' ');
        if (safe.Length == 0)
            return "Unknown";

        return ReservedNames.Contains(safe) ? "_" + safe : safe;
    }

    [GeneratedRegex(@"\s*:\s*")]
    private static partial Regex ColonRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpacesRegex();
}

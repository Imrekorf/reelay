using System.Text.RegularExpressions;

namespace Reelay.Extensions;

/// <summary>
/// The hosts an extension's providers may reach: <c>example.com</c> (that host), <c>*.example.com</c> (its
/// subdomains) or <c>*</c> (any public host). Same rules as the publisher in reelay-extensions.
/// </summary>
public sealed partial class HostAllowlist(IEnumerable<string> patterns)
{
    public const string AnyHost = "*";

    private readonly IReadOnlyList<string> _patterns = patterns.ToList();

    public static bool IsValid(string pattern) =>
        pattern == AnyHost || HostName().IsMatch(pattern.StartsWith("*.", StringComparison.Ordinal) ? pattern[2..] : pattern);

    public bool Allows(string host) =>
        _patterns.Any(pattern => pattern == AnyHost
            || host.Equals(pattern, StringComparison.OrdinalIgnoreCase)
            || (pattern.StartsWith("*.", StringComparison.Ordinal) && host.EndsWith(pattern[1..], StringComparison.OrdinalIgnoreCase)));

    /// <summary>Adds the hosts of the values that are http(s) URLs: URL settings the admin changed.</summary>
    public HostAllowlist WithUrlHostsOf(IEnumerable<string?> values) =>
        new(_patterns.Concat(values.Select(v => Uri.TryCreate(v, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri.Host : null)
            .OfType<string>()));

    [GeneratedRegex(@"^(?=.{1,253}$)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}$")]
    private static partial Regex HostName();
}

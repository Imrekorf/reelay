using System.Text.RegularExpressions;

namespace Reelay.Extensions.Protocol;

/// <summary>
/// Extension ids, versions and assembly names become folder and file names on both sides of the channel, so
/// they are restricted to plain names (no separators, no "..").
/// </summary>
public static partial class ExtensionNames
{
    public static bool IsValidId(string? id) => id is not null && Name().IsMatch(id);

    public static bool IsValidVersion(string? version) => version is not null && Name().IsMatch(version) && !version.Contains("..");

    public static bool IsValidAssembly(string? assembly) =>
        assembly is not null && Name().IsMatch(assembly) && !assembly.Contains("..") && assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);

    public static bool IsValid(this ExtensionRef extension) =>
        IsValidId(extension.Id) && IsValidVersion(extension.Version) && IsValidAssembly(extension.Assembly);

    /// <summary><c>{root}/{id}/{version}</c>; callers validate the names first.</summary>
    public static string Folder(string root, string id, string version) => Path.Combine(root, id, version);

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$")]
    private static partial Regex Name();
}

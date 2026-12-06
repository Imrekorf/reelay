using System.Text.Json;
using System.Text.RegularExpressions;
using Reelay.Extensions.Protocol;
using Reelay.Providers.Abstractions;

namespace Reelay.Extensions.Repositories;

/// <summary><c>index.json</c> of an extension repository, as the reelay-extensions publisher writes it.</summary>
public sealed record RepositoryIndex(
    int FormatVersion,
    string Name,
    string KeyId,
    long Sequence,
    DateTimeOffset GeneratedAt,
    string? NextKey,
    IReadOnlyList<IndexedExtension> Extensions)
{
    public const int CurrentFormat = 1;
}

public sealed record IndexedExtension(
    string Id,
    string Name,
    string Version,
    string Abi,
    IReadOnlyList<string> Hosts,
    IReadOnlyList<IndexedProvider> Providers,
    string Url,
    string Sha256,
    string? Icon,
    bool Nsfw,
    string? Changelog)
{
    public bool IsCompatible => System.Version.TryParse(Abi, out var abi) && ProviderAbi.IsCompatible(abi);

    public Version ParsedVersion => System.Version.Parse(Version);
}

public sealed record IndexedProvider(string Key, string DisplayName, bool Movies, bool Tv);

/// <summary><c>extension.json</c> inside a package.</summary>
public sealed record PackageManifest(string Id, string Version, string Assembly);

/// <summary>Reads index and package JSON; everything in it is checked before use, the signature notwithstanding.</summary>
public static partial class IndexJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <exception cref="InvalidDataException">Unreadable or invalid.</exception>
    public static RepositoryIndex ParseIndex(byte[] json)
    {
        var index = Deserialize<RepositoryIndex>(json);
        if (Problem(index) is { } problem)
            throw new InvalidDataException($"invalid index.json: {problem}");
        return index;
    }

    /// <exception cref="InvalidDataException">Unreadable.</exception>
    public static PackageManifest ParseManifest(byte[] json) => Deserialize<PackageManifest>(json);

    public static string? Problem(RepositoryIndex index)
    {
        if (index.FormatVersion != RepositoryIndex.CurrentFormat)
            return $"format {index.FormatVersion} (this Reelay reads format {RepositoryIndex.CurrentFormat}; a newer Reelay may be needed)";
        if (string.IsNullOrWhiteSpace(index.Name) || index.Name.Length > 200)
            return "missing or too long name";
        if (index.Extensions is null)
            return "no extension list";
        if (index.Extensions.GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } duplicate)
            return $"extension {duplicate.Key} is listed twice";
        if (index.Extensions.SelectMany(e => e.Providers ?? []).GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } key)
            return $"provider {key.Key} is in several extensions";
        return index.Extensions.Select(e => Problem(e) is { } p ? $"{e.Id}: {p}" : null).FirstOrDefault(p => p is not null);
    }

    private static string? Problem(IndexedExtension extension) =>
        !ExtensionNames.IsValidId(extension.Id) ? "invalid id"
        : string.IsNullOrWhiteSpace(extension.Name) || extension.Name.Length > 200 ? "missing or too long name"
        : !ExtensionNames.IsValidVersion(extension.Version) || !Version.TryParse(extension.Version, out _) ? "invalid version"
        : !Version.TryParse(extension.Abi, out _) ? "invalid abi"
        : extension.Hosts is not { Count: > 0 } || !extension.Hosts.All(HostAllowlist.IsValid) ? "invalid hosts"
        : extension.Providers is not { Count: > 0 } || !extension.Providers.All(p => ExtensionNames.IsValidId(p.Key) && !string.IsNullOrWhiteSpace(p.DisplayName)) ? "invalid providers"
        : !IsRelativePath(extension.Url) ? "invalid package url"
        : extension.Sha256 is null || !Sha256Hex().IsMatch(extension.Sha256) ? "invalid sha256"
        : null;

    /// <summary>A path inside the repository: plain segments, no scheme, no "." or "..".</summary>
    public static bool IsRelativePath(string? path) =>
        path is not null && RelativePath().IsMatch(path) && path.Split('/').All(segment => segment is not ("." or ".."));

    private static T Deserialize<T>(byte[] json)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, Options) ?? throw new InvalidDataException("empty JSON");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"unreadable JSON: {ex.Message}", ex);
        }
    }

    [GeneratedRegex("^[A-Za-z0-9._-]+(/[A-Za-z0-9._-]+)*$")]
    private static partial Regex RelativePath();

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256Hex();
}

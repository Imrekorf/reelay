namespace Reelay.Integrations.Library;

/// <summary>
/// Translates library paths between Reelay and another service (Radarr/Sonarr via Import:ArrRootPath,
/// Jellyfin via Jellyfin:LibraryRootPath) that mounts the same library under a different root.
/// The other side usually runs in a Linux container, so mapped paths always use forward slashes.
/// </summary>
public static class PathMapper
{
    /// <summary>
    /// <paramref name="localPath"/> as the other service sees it. Empty <paramref name="remoteRoot"/> = same
    /// mount: only the separators of a POSIX-style path are fixed (on Windows, Path.Combine("/media", ".x")
    /// gives "/media\.x", which Sonarr rejects as "not a valid *nix path").
    /// </summary>
    public static string ToRemote(string localPath, string libraryRoot, string? remoteRoot)
    {
        if (string.IsNullOrWhiteSpace(remoteRoot))
        {
            if (localPath.StartsWith('/') || localPath.StartsWith('\\'))
                return localPath.Replace('\\', '/');
            return Path.IsPathRooted(localPath) ? localPath : Path.GetFullPath(localPath);
        }

        var relative = Path.GetRelativePath(libraryRoot, localPath).Replace('\\', '/');
        return relative == "."
            ? remoteRoot.TrimEnd('/', '\\')
            : remoteRoot.TrimEnd('/', '\\') + "/" + relative;
    }

    /// <summary>Like <see cref="ToRemote"/> for a folder that must be below the library root; null when it isn't.</summary>
    public static string? ToRemoteBelowRoot(string localFolder, string libraryRoot, string? remoteRoot) =>
        IsBelow(localFolder, libraryRoot) ? ToRemote(localFolder, libraryRoot, remoteRoot) : null;

    /// <summary>The reverse of <see cref="ToRemote"/>; null when the path is outside the shared library.</summary>
    public static string? ToLocal(string? remotePath, string libraryRoot, string? remoteRoot)
    {
        if (string.IsNullOrWhiteSpace(remotePath))
            return null;
        if (string.IsNullOrWhiteSpace(remoteRoot))
            return remotePath;

        var root = remoteRoot.Replace('\\', '/').TrimEnd('/');
        var normalized = remotePath.Replace('\\', '/');
        if (normalized.Equals(root, StringComparison.OrdinalIgnoreCase))
            return libraryRoot;
        if (!normalized.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
            return null;

        var relative = normalized[(root.Length + 1)..].Replace('/', Path.DirectorySeparatorChar);
        return Path.Combine(libraryRoot, relative);
    }

    private static bool IsBelow(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return !(Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith("../") || relative.StartsWith("..\\"));
    }
}

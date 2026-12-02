using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reelay.Core.Options;
using Reelay.Providers.Abstractions;

namespace Reelay.Core.Engine.Download;

/// <summary>
/// Picks the <see cref="TransferMode"/> for a stream: impersonation needs yt-dlp's native downloader
/// (curl_cffi), and a missing aria2c binary falls back to native with a single warning.
/// </summary>
public sealed class TransferModeSelector(ILogger<TransferModeSelector> logger)
{
    private readonly ConcurrentDictionary<string, bool> _available = new(StringComparer.Ordinal);

    public TransferMode Select(ResolvedStream stream, DownloaderOptions options)
    {
        var external = options.ExternalDownloader?.Trim();
        if (string.IsNullOrEmpty(external) || !string.IsNullOrWhiteSpace(stream.Impersonate))
            return TransferMode.Native;
        if (!string.Equals(external, "aria2c", StringComparison.OrdinalIgnoreCase))
            return TransferMode.External;
        return IsAvailable(options.Aria2cPath) ? TransferMode.Aria2c : TransferMode.Native;
    }

    private bool IsAvailable(string path) => _available.GetOrAdd(path, p =>
    {
        var found = ExecutableExists(p);
        if (!found)
            logger.LogWarning("aria2c not found at '{Path}'; downloading with yt-dlp's native downloader", p);
        return found;
    });

    public static bool ExecutableExists(string pathOrName)
    {
        if (string.IsNullOrWhiteSpace(pathOrName))
            return false;
        if (Path.IsPathRooted(pathOrName) || pathOrName.Contains(Path.DirectorySeparatorChar))
            return File.Exists(pathOrName);
        var extensions = OperatingSystem.IsWindows() ? new[] { ".exe", "" } : [""];
        return (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(dir => extensions.Select(ext => Path.Combine(dir, pathOrName + ext)))
            .Any(File.Exists);
    }
}

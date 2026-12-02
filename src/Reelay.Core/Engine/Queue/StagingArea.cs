using Microsoft.Extensions.Options;
using Reelay.Core.Options;
using Reelay.Core.Services;

namespace Reelay.Core.Engine.Queue;

/// <summary>Per-job folder under Library:StagingFolder; files are named after the job id, the importer names them.</summary>
public sealed class StagingArea(IOptionsMonitor<LibraryOptions> library)
{
    public string Root
    {
        get
        {
            var o = library.CurrentValue;
            return Path.GetFullPath(Path.Combine(o.RootPath, o.StagingFolder));
        }
    }

    public string DirectoryFor(Guid jobId) => Path.Combine(Root, jobId.ToString("N"));

    public static string FileNameFor(Guid jobId) => jobId.ToString("N");

    public bool Contains(Guid jobId, string path) =>
        Path.GetFullPath(path).StartsWith(DirectoryFor(jobId) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    /// <summary>Subtitles saved next to a staged video as "{name}.{lang}.srt".</summary>
    public static IReadOnlyList<SubtitleFile> FindSubtitles(string videoPath)
    {
        var directory = Path.GetDirectoryName(videoPath)!;
        var name = Path.GetFileNameWithoutExtension(videoPath);
        return Directory.EnumerateFiles(directory, name + ".*.srt")
            .Select(f => new SubtitleFile(f, Path.GetFileNameWithoutExtension(f)[(name.Length + 1)..]))
            .ToList();
    }

    public void Clean(Guid jobId)
    {
        try
        {
            var directory = DirectoryFor(jobId);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

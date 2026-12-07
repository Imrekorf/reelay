namespace Reelay.Integrations.Library;

internal static class FileMover
{
    /// <summary>
    /// Moves a file; an existing target is replaced only with <paramref name="overwrite"/>. Across devices (staging on another volume) it copies to a
    /// temporary name next to the target, renames it into place and deletes the source, so the library never
    /// shows a half-written file.
    /// </summary>
    /// <exception cref="IOException">The target exists and may not be overwritten.</exception>
    public static void Move(string source, string target, bool overwrite = true)
    {
        if (!overwrite && File.Exists(target))
            throw new IOException($"{target} already exists.");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target))!);
        try
        {
            File.Move(source, target, overwrite: true);
        }
        catch (IOException) when (File.Exists(source))
        {
            var temp = target + ".reelay-partial";
            try
            {
                File.Copy(source, temp, overwrite: true);
                File.Move(temp, target, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            File.Delete(source);
        }
    }

    public static void TryDeleteEmptyFolder(string? folder)
    {
        try
        {
            if (folder is not null && Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                Directory.Delete(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort.
        }
    }
}

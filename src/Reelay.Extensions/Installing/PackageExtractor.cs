using System.IO.Compression;
using Reelay.Extensions.Repositories;

namespace Reelay.Extensions.Installing;

/// <summary>
/// Unpacks a verified package. Entries must stay inside the target folder (zip slip), and the number of entries
/// and the unpacked size are capped (zip bombs). Files are written 0644 and folders 0755, so the extension host's
/// user can read them and nobody else can write them.
/// </summary>
public static class PackageExtractor
{
    private const int MaxEntries = 2000;
    private const long MaxUnpackedBytes = 256L * 1024 * 1024;

    private const UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const UnixFileMode FolderMode = FileMode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    /// <exception cref="ExtensionException">Not a zip, an entry outside the folder, or too large.</exception>
    public static void Extract(byte[] package, string targetDirectory)
    {
        var root = Path.GetFullPath(targetDirectory) + Path.DirectorySeparatorChar;
        try
        {
            using var zip = new ZipArchive(new MemoryStream(package), ZipArchiveMode.Read);
            if (zip.Entries.Count > MaxEntries)
                throw new ExtensionException($"the package has more than {MaxEntries} files");

            CreateFolder(root);
            long unpacked = 0;
            foreach (var entry in zip.Entries)
            {
                var path = Path.GetFullPath(Path.Combine(root, entry.FullName));
                if (!path.StartsWith(root, StringComparison.Ordinal))
                    throw new ExtensionException($"package entry {entry.FullName} points outside its folder");
                if (entry.FullName.EndsWith('/'))
                {
                    CreateFolder(path);
                    continue;
                }

                unpacked += entry.Length;
                if (unpacked > MaxUnpackedBytes)
                    throw new ExtensionException($"the package unpacks to more than {MaxUnpackedBytes} bytes");
                CreateFolder(Path.GetDirectoryName(path)!);
                WriteFile(entry, path);
            }
        }
        catch (InvalidDataException ex)
        {
            throw new ExtensionException($"the package is not a valid zip: {ex.Message}", ex);
        }
    }

    private static void WriteFile(ZipArchiveEntry entry, string path)
    {
        using (var source = entry.Open())
        using (var target = File.Create(path))
        {
            // The header's length is not trusted: copy at most what it declared.
            CopyAtMost(source, target, entry.Length, entry.FullName);
        }
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, FileMode);
    }

    private static void CopyAtMost(Stream source, Stream target, long limit, string name)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = source.Read(buffer)) > 0)
        {
            total += read;
            if (total > limit)
                throw new ExtensionException($"package entry {name} is larger than it declares");
            target.Write(buffer, 0, read);
        }
    }

    private static void CreateFolder(string path)
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(path);
        else
            Directory.CreateDirectory(path, FolderMode);
    }
}

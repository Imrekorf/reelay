using System.Security.Cryptography;
using System.Text;

namespace Reelay.Extensions.Installing;

/// <summary>Hash of an unpacked extension folder: every file's relative path and content, in ordinal order.</summary>
public static class ContentHash
{
    public static string Of(string directory)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                     .Select(f => (Full: f, Relative: Path.GetRelativePath(directory, f).Replace('\\', '/')))
                     .OrderBy(f => f.Relative, StringComparer.Ordinal))
        {
            using var stream = File.OpenRead(file.Full);
            hash.AppendData(Encoding.UTF8.GetBytes($"{file.Relative}\n{Convert.ToHexStringLower(SHA256.HashData(stream))}\n"));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}

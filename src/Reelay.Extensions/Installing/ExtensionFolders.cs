using Reelay.Extensions.Protocol;

namespace Reelay.Extensions.Installing;

/// <summary>The extensions directory: <c>{id}/{version}/</c> per installed version, <c>.staging/</c> while unpacking.</summary>
public sealed class ExtensionFolders(string root)
{
    public string Root { get; } = Path.GetFullPath(root);

    public string Staging => Path.Combine(Root, ".staging");

    public string Of(string id, string version) => ExtensionNames.Folder(Root, id, version);

    /// <summary>Removes every version folder of <paramref name="id"/> but <paramref name="keepVersion"/> (null = all).</summary>
    public void DeleteVersions(string id, string? keepVersion = null)
    {
        var folder = Path.Combine(Root, id);
        if (!Directory.Exists(folder))
            return;
        foreach (var version in Directory.EnumerateDirectories(folder).Where(v => Path.GetFileName(v) != keepVersion))
            Directory.Delete(version, recursive: true);
        if (keepVersion is null)
            Directory.Delete(folder, recursive: true);
    }
}

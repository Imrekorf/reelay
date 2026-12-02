namespace Reelay.Providers.Http;

internal static class Executable
{
    /// <summary>Full path of a program given as a path or a name on PATH; null when not found.</summary>
    public static string? Find(string nameOrPath)
    {
        if (Path.IsPathRooted(nameOrPath) || nameOrPath.Contains(Path.DirectorySeparatorChar))
            return File.Exists(nameOrPath) ? Path.GetFullPath(nameOrPath) : null;

        string[] extensions = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat", ""] : [""];
        var directories = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        return directories
            .SelectMany(dir => extensions.Select(ext => Path.Combine(dir, nameOrPath + ext)))
            .FirstOrDefault(File.Exists);
    }
}

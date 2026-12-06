using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reelay.Providers.Abstractions;

namespace Reelay.Core.Providers;

/// <summary>
/// Loads provider plugins: every <c>*.dll</c> directly in the plugin directory and every sub-folder
/// (its <c>{folder}.dll</c> if present, else all its dlls) get their own <see cref="AssemblyLoadContext"/>.
/// The abstractions, Microsoft.Extensions.* and framework assemblies are shared with the host so the
/// plugin's <see cref="IMediaProvider"/> is the host's type.
/// </summary>
public static class PluginLoader
{
    public static IReadOnlyList<IMediaProvider> Load(string? directory, IServiceProvider services, ILogger logger)
    {
        var result = new List<IMediaProvider>();
        if (string.IsNullOrWhiteSpace(directory))
            return result;
        var root = Path.GetFullPath(directory);
        if (!Directory.Exists(root))
        {
            logger.LogWarning("Provider plugin directory {Directory} does not exist", root);
            return result;
        }

        var units = new List<(string Name, string BaseDir, IReadOnlyList<string> Assemblies)>();
        foreach (var dll in Directory.EnumerateFiles(root, "*.dll").Order(StringComparer.Ordinal))
            units.Add((Path.GetFileNameWithoutExtension(dll), root, [dll]));
        foreach (var dir in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(dir);
            var main = Path.Combine(dir, name + ".dll");
            IReadOnlyList<string> dlls = File.Exists(main)
                ? [main]
                : Directory.EnumerateFiles(dir, "*.dll").Where(f => !IsShared(Path.GetFileNameWithoutExtension(f))).Order(StringComparer.Ordinal).ToList();
            if (dlls.Count > 0)
                units.Add((name, dir, dlls));
        }

        foreach (var (name, baseDir, assemblies) in units)
        {
            try
            {
                var context = new PluginLoadContext(name, assemblies[0], baseDir);
                foreach (var path in assemblies)
                {
                    var assembly = context.LoadFromAssemblyPath(path);
                    if (!IsCompatible(assembly, path, logger))
                        continue;
                    foreach (var type in GetLoadableTypes(assembly, logger))
                    {
                        if (type is not { IsClass: true, IsAbstract: false } || !typeof(IMediaProvider).IsAssignableFrom(type))
                            continue;
                        try
                        {
                            result.Add((IMediaProvider)ActivatorUtilities.CreateInstance(services, type));
                            logger.LogInformation("Loaded provider plugin {Type} from {Path}", type.FullName, path);
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(ex, "Could not create provider {Type} from {Path}", type.FullName, path);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not load provider plugin {Name}", name);
            }
        }

        return result;
    }

    private static bool IsCompatible(Assembly assembly, string path, ILogger logger)
    {
        if (ProviderAbi.BuiltAgainst(assembly) is not { } abi || ProviderAbi.IsCompatible(abi))
            return true;
        logger.LogError("Provider plugin {Path} needs provider contract {Abi}; this Reelay has {Current}. Update the plugin or Reelay",
            path, abi.ToString(2), ProviderAbi.Current.ToString(2));
        return false;
    }

    internal static bool IsShared(string assemblyName) =>
        assemblyName == typeof(IMediaProvider).Assembly.GetName().Name
        || assemblyName.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal)
        || assemblyName.StartsWith("System.", StringComparison.Ordinal)
        || assemblyName is "System" or "mscorlib" or "netstandard" or "Microsoft.CSharp";

    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly, ILogger logger)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            logger.LogWarning("Some types of {Assembly} could not be loaded: {Message}", assembly.FullName, ex.LoaderExceptions.FirstOrDefault()?.Message);
            return ex.Types.Where(t => t is not null)!;
        }
    }

    private sealed class PluginLoadContext(string name, string mainAssemblyPath, string baseDirectory)
        : AssemblyLoadContext("ReelayPlugin:" + name, isCollectible: false)
    {
        private readonly AssemblyDependencyResolver _resolver = new(mainAssemblyPath);

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (assemblyName.Name is null || IsShared(assemblyName.Name))
                return null; // default context

            var path = _resolver.ResolveAssemblyToPath(assemblyName);
            if (path is null)
            {
                var local = Path.Combine(baseDirectory, assemblyName.Name + ".dll");
                if (File.Exists(local))
                    path = local;
            }

            return path is null ? null : LoadFromAssemblyPath(path);
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return path is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(path);
        }
    }
}

using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reelay.Providers.Abstractions;

namespace Reelay.ExtensionHost;

/// <summary>
/// Loads provider plugins: every <c>*.dll</c> directly in the plugin directory and every sub-folder
/// (its <c>{folder}.dll</c> if present, else all its dlls) get their own <see cref="AssemblyLoadContext"/>.
/// The abstractions, Microsoft.Extensions.* and framework assemblies are shared with the host so the
/// plugin's <see cref="IMediaProvider"/> is the host's type. Installed extensions load one at a time
/// (<see cref="LoadExtension"/>) into collectible contexts, so a new version can replace the old one.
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
                var context = new PluginLoadContext(name, assemblies[0], baseDir, isCollectible: false);
                foreach (var path in assemblies)
                {
                    var assembly = context.LoadFromAssemblyPath(path);
                    if (Incompatibility(assembly) is { } problem)
                    {
                        logger.LogError("Provider plugin {Path}: {Problem}", path, problem);
                        continue;
                    }
                    result.AddRange(CreateProviders(assembly, services, logger, path));
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not load provider plugin {Name}", name);
            }
        }

        return result;
    }

    /// <summary>
    /// Loads an installed extension into its own collectible context: <paramref name="assemblyPath"/> and its
    /// dependencies from the same folder. Unload it with <see cref="LoadedExtension.Unload"/> once replaced.
    /// </summary>
    /// <exception cref="InvalidDataException">An incompatible contract, a provider that can't be created, or no provider at all.</exception>
    public static LoadedExtension LoadExtension(string name, string assemblyPath, IServiceProvider services, ILogger logger)
    {
        var context = new PluginLoadContext(name, assemblyPath, Path.GetDirectoryName(assemblyPath)!, isCollectible: true);
        try
        {
            var assembly = context.LoadFromAssemblyPath(assemblyPath);
            if (Incompatibility(assembly) is { } problem)
                throw new InvalidDataException(problem);
            var providers = CreateProviders(assembly, services, logger, assemblyPath, throwOnError: true);
            return providers.Count > 0 ? new LoadedExtension(context, providers) : throw new InvalidDataException("contains no provider");
        }
        catch
        {
            context.Unload();
            throw;
        }
    }

    private static List<IMediaProvider> CreateProviders(Assembly assembly, IServiceProvider services, ILogger logger, string path, bool throwOnError = false)
    {
        var providers = new List<IMediaProvider>();
        foreach (var type in GetLoadableTypes(assembly, logger))
        {
            if (type is not { IsClass: true, IsAbstract: false } || !typeof(IMediaProvider).IsAssignableFrom(type))
                continue;
            try
            {
                providers.Add((IMediaProvider)ActivatorUtilities.CreateInstance(services, type));
                logger.LogInformation("Loaded provider {Type} from {Path}", type.FullName, path);
            }
            catch (Exception ex) when (!throwOnError)
            {
                logger.LogError(ex, "Could not create provider {Type} from {Path}", type.FullName, path);
            }
            catch (Exception ex)
            {
                throw new InvalidDataException($"could not create provider {type.FullName}: {ex.GetBaseException().Message}", ex);
            }
        }
        return providers;
    }

    private static string? Incompatibility(Assembly assembly) =>
        ProviderAbi.BuiltAgainst(assembly) is not { } abi || ProviderAbi.IsCompatible(abi)
            ? null
            : $"needs provider contract {abi.ToString(2)}; this Reelay has {ProviderAbi.Current.ToString(2)}. Update the extension or Reelay";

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

    private sealed class PluginLoadContext(string name, string mainAssemblyPath, string baseDirectory, bool isCollectible)
        : AssemblyLoadContext("ReelayPlugin:" + name, isCollectible)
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

/// <summary>An extension's providers and the collectible context they live in.</summary>
public sealed class LoadedExtension(AssemblyLoadContext context, IReadOnlyList<IMediaProvider> providers)
{
    public IReadOnlyList<IMediaProvider> Providers => providers;

    /// <summary>The context goes once nothing refers to its providers any more (calls in progress finish first).</summary>
    public void Unload() => context.Unload();
}

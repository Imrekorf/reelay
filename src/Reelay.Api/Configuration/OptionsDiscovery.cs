using System.Collections;
using System.Reflection;

namespace Reelay.Api.Configuration;

/// <summary>Finds option classes (a <c>const string Section</c> or <c>SectionName</c>) and turns their properties into settings.</summary>
public static class OptionsDiscovery
{
    private const int MaxNesting = 2;
    private static readonly string[] SectionFieldNames = ["Section", "SectionName"];

    public static IEnumerable<SettingDescriptor> DiscoverSettings(IEnumerable<Assembly> assemblies) =>
        assemblies.Distinct()
            .SelectMany(LoadableTypes)
            .Select(type => (Type: type, Section: SectionOf(type)))
            .Where(x => x.Section is not null)
            .SelectMany(x => Describe(x.Type, x.Type, [], TryCreate(x.Type), x.Section!, depth: 0));

    /// <summary>The API assembly, every Reelay.* assembly it references (transitively) and loaded ones (plugins).</summary>
    public static IEnumerable<Assembly> ReelayAssemblies()
    {
        var seen = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<Assembly>(AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic && IsReelay(a.GetName())));
        pending.Enqueue(typeof(OptionsDiscovery).Assembly);

        while (pending.TryDequeue(out var assembly))
        {
            if (!seen.TryAdd(assembly.GetName().Name!, assembly))
                continue;
            foreach (var reference in assembly.GetReferencedAssemblies().Where(r => IsReelay(r) && !seen.ContainsKey(r.Name!)))
                if (TryLoad(reference) is { } loaded)
                    pending.Enqueue(loaded);
        }

        return seen.Values;
    }

    private static IEnumerable<SettingDescriptor> Describe(
        Type optionsType, Type type, IReadOnlyList<string> parentPath, object? instance, string prefix, int depth)
    {
        var docs = XmlDocumentation.For(type.Assembly);
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0))
        {
            var key = $"{prefix}:{property.Name}";
            IReadOnlyList<string> path = [.. parentPath, property.Name];
            var defaultValue = SafeGet(property, instance);

            if (IsSetting(property, out var isList))
            {
                yield return new SettingDescriptor(
                    key, property.PropertyType, SecretNames.LooksSecret(property.Name), isList, SettingsCatalog.IsBootstrapKey(key),
                    docs.Summary(property), SettingTypes.Format(defaultValue))
                {
                    OptionsType = optionsType,
                    PropertyPath = path,
                };
            }
            else if (depth < MaxNesting && IsNestedOptions(property.PropertyType))
            {
                foreach (var nested in Describe(optionsType, property.PropertyType, path, defaultValue, key, depth + 1))
                    yield return nested;
            }
        }
    }

    private static bool IsSetting(PropertyInfo property, out bool isList)
    {
        isList = SettingTypes.ScalarElementType(property.PropertyType) is not null;
        var settable = property.SetMethod is { IsPublic: true };
        return isList || (settable && SettingTypes.IsScalar(property.PropertyType));
    }

    private static bool IsNestedOptions(Type type) =>
        type.IsClass && type != typeof(string) && !typeof(IEnumerable).IsAssignableFrom(type) && type.GetConstructor(Type.EmptyTypes) is not null;

    private static string? SectionOf(Type type)
    {
        if (!type.IsClass || type.IsAbstract || type.IsGenericTypeDefinition)
            return null;
        var field = SectionFieldNames
            .Select(name => type.GetField(name, BindingFlags.Public | BindingFlags.Static))
            .FirstOrDefault(f => f is { IsLiteral: true } && f.FieldType == typeof(string));
        return field?.GetRawConstantValue() is string { Length: > 0 } section ? section : null;
    }

    private static IEnumerable<Type> LoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.OfType<Type>();
        }
    }

    private static object? TryCreate(Type type)
    {
        try
        {
            return type.GetConstructor(Type.EmptyTypes) is null ? null : Activator.CreateInstance(type);
        }
        catch (TargetInvocationException)
        {
            return null; // defaults unknown
        }
    }

    private static object? SafeGet(PropertyInfo property, object? instance)
    {
        try
        {
            return instance is null ? null : property.GetValue(instance);
        }
        catch (TargetInvocationException)
        {
            return null;
        }
    }

    private static Assembly? TryLoad(AssemblyName name)
    {
        try
        {
            return Assembly.Load(name);
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            return null; // referenced but not deployed
        }
    }

    private static bool IsReelay(AssemblyName name) =>
        name.Name is { } n && n.StartsWith("Reelay.", StringComparison.Ordinal) && !n.EndsWith(".Tests", StringComparison.Ordinal);
}

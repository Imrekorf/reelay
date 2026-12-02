using System.Collections;
using System.Reflection;
using Microsoft.Extensions.Options;

namespace Reelay.Api.Configuration;

/// <summary>
/// List settings are written comma separated ("en, de") in config.ini, env and the settings page. The binder only
/// understands indexed keys and merges them across layers, so lists are resolved here instead: the highest layer
/// that sets the key replaces the whole list.
/// </summary>
public static class ListValues
{
    public static IReadOnlyList<string> Split(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>The list from the highest layer that sets <paramref name="key"/>; null when no layer does.</summary>
    public static IReadOnlyList<string>? Read(IConfiguration configuration, string key)
    {
        if (configuration.HighestProviderOf(key, includeChildren: true) is not { } provider)
            return null;
        if (provider.TryGet(key, out var scalar) && scalar is not null)
            return Split(scalar);

        return provider.GetChildKeys([], key)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(index => int.TryParse(index, out var i) ? i : int.MaxValue)
            .Select(index => provider.TryGet($"{key}:{index}", out var item) ? item?.Trim() : null)
            .OfType<string>()
            .Where(item => item.Length > 0)
            .ToList();
    }

    /// <summary>Post-configures every option class that has list properties.</summary>
    public static IServiceCollection AddListOptionsSupport(this IServiceCollection services, SettingsCatalog catalog)
    {
        foreach (var group in catalog.All.Where(s => s.IsList && s.OptionsType is not null).GroupBy(s => s.OptionsType!))
        {
            var settings = group.ToList();
            services.AddSingleton(
                typeof(IPostConfigureOptions<>).MakeGenericType(group.Key),
                sp => Activator.CreateInstance(typeof(ListPostConfigure<>).MakeGenericType(group.Key), sp.GetRequiredService<IConfiguration>(), settings)!);
        }

        return services;
    }

    private sealed class ListPostConfigure<T>(IConfiguration configuration, IReadOnlyList<SettingDescriptor> settings) : IPostConfigureOptions<T>
        where T : class
    {
        public void PostConfigure(string? name, T options)
        {
            foreach (var setting in settings)
            {
                if (Read(configuration, setting.Key) is { } items)
                    Assign(options, setting.PropertyPath, items);
            }
        }
    }

    private static void Assign(object options, IReadOnlyList<string> path, IReadOnlyList<string> items)
    {
        var owner = path.SkipLast(1).Aggregate<string, object?>(options, (current, name) => current is null ? null : PropertyOf(current, name)?.GetValue(current));
        if (owner is null || PropertyOf(owner, path[^1]) is not { } property)
            return;

        var value = CreateCollection(property.PropertyType, items);
        if (property.SetMethod is { IsPublic: true })
            property.SetValue(owner, value);
        else if (property.GetValue(owner) is IList { IsReadOnly: false, IsFixedSize: false } existing)
            Refill(existing, value);
    }

    private static PropertyInfo? PropertyOf(object owner, string name) =>
        owner.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);

    /// <summary>Array, List or HashSet of the property's element type; invalid items are skipped.</summary>
    private static object? CreateCollection(Type type, IReadOnlyList<string> items)
    {
        var element = SettingTypes.ScalarElementType(type)!;
        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(element))!;
        foreach (var item in items)
            if (SettingTypes.TryConvert(element, item, out var converted))
                list.Add(converted);

        if (type.IsArray)
        {
            var array = Array.CreateInstance(element, list.Count);
            list.CopyTo(array, 0);
            return array;
        }

        if (type.IsInstanceOfType(list))
            return list;
        var set = typeof(HashSet<>).MakeGenericType(element);
        return type.IsAssignableFrom(set) ? Activator.CreateInstance(set, list) : null;
    }

    private static void Refill(IList target, object? source)
    {
        target.Clear();
        foreach (var item in source as IEnumerable ?? Array.Empty<object>())
            target.Add(item);
    }
}

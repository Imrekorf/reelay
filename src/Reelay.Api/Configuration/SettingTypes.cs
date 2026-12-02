using System.Collections;
using System.ComponentModel;
using System.Globalization;

namespace Reelay.Api.Configuration;

/// <summary>Which property types are settings, and conversion between them and configuration text.</summary>
public static class SettingTypes
{
    private static readonly HashSet<Type> CollectionDefinitions =
    [
        typeof(List<>), typeof(IList<>), typeof(IReadOnlyList<>), typeof(IEnumerable<>), typeof(ICollection<>),
        typeof(IReadOnlyCollection<>), typeof(HashSet<>), typeof(ISet<>),
    ];

    public static bool IsScalar(Type type)
    {
        var t = Unwrap(type);
        return t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal) || t == typeof(TimeSpan)
               || t == typeof(Uri) || t == typeof(Guid) || t == typeof(DateTimeOffset) || t == typeof(DateTime);
    }

    /// <summary>Element type of a collection of scalars; null for anything else.</summary>
    public static Type? ScalarElementType(Type type)
    {
        var element = type.IsArray ? type.GetElementType()
            : type.IsGenericType && CollectionDefinitions.Contains(type.GetGenericTypeDefinition()) ? type.GetGenericArguments()[0]
            : null;
        return element is not null && IsScalar(element) ? element : null;
    }

    public static bool AcceptsEmpty(Type type) =>
        type == typeof(string) || type == typeof(Uri) || Nullable.GetUnderlyingType(type) is not null;

    public static bool TryConvert(Type type, string text, out object? value)
    {
        value = null;
        var target = Unwrap(type);
        try
        {
            if (target.IsEnum)
                return Enum.TryParse(target, text, ignoreCase: true, out value) && Enum.IsDefined(target, value!);
            if (target == typeof(Uri))
            {
                value = Uri.TryCreate(text, UriKind.RelativeOrAbsolute, out var uri) ? uri : null;
                return value is not null;
            }

            value = TypeDescriptor.GetConverter(target).ConvertFromInvariantString(text);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or NotSupportedException or ArgumentException or OverflowException
                                       || ex.InnerException is FormatException or OverflowException)
        {
            return false;
        }
    }

    public static string? Format(object? value) => value switch
    {
        null => null,
        string s => s,
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        IEnumerable e => string.Join(',', e.Cast<object?>().Select(Format)),
        _ => value.ToString(),
    };

    public static string FriendlyName(Type type)
    {
        var t = Unwrap(type);
        if (t.IsEnum)
            return $"{t.Name} ({string.Join(", ", Enum.GetNames(t))})";
        return t.Name switch
        {
            "Int32" or "Int64" => "integer",
            "Double" or "Single" or "Decimal" => "number",
            "Boolean" => "boolean (true/false)",
            "TimeSpan" => "time span (hh:mm:ss)",
            _ => t.Name,
        };
    }

    private static Type Unwrap(Type type) => Nullable.GetUnderlyingType(type) ?? type;
}

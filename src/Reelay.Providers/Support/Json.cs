using System.Text.Json;
using System.Text.Json.Nodes;

namespace Reelay.Providers.Support;

/// <summary>Lenient JSON reading for provider answers.</summary>
public static class Json
{
    /// <summary>Parsed JSON, or null when the body is not JSON (e.g. an HTML error page).</summary>
    public static JsonNode? TryParse(string body)
    {
        var trimmed = body.AsSpan().TrimStart();
        if (trimmed.IsEmpty || (trimmed[0] != '{' && trimmed[0] != '['))
            return null;
        try
        {
            return JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A property as text; null when missing, null or blank.</summary>
    public static string? String(JsonNode? node, string property)
    {
        if (node is not JsonObject obj || !obj.TryGetPropertyValue(property, out var value) || value is null)
            return null;
        var text = value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    /// <summary>A property as an absolute URL, or null.</summary>
    public static Uri? Url(JsonNode? node, string property) =>
        Uri.TryCreate(String(node, property), UriKind.Absolute, out var url) ? url : null;

    /// <summary>String-valued properties of an object as a case-insensitive dictionary.</summary>
    public static Dictionary<string, string> StringMap(JsonObject? obj)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in obj ?? [])
        {
            if (value?.GetValueKind() == JsonValueKind.String)
                result[name] = value.GetValue<string>();
        }
        return result;
    }
}

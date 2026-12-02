using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Reelay.Api.Configuration;

/// <summary>Property summaries from an assembly's XML documentation file, when the project generates one.</summary>
public sealed partial class XmlDocumentation
{
    private static readonly Dictionary<Assembly, XmlDocumentation> Cache = [];
    private readonly Dictionary<string, string> _summaries;

    private XmlDocumentation(Dictionary<string, string> summaries) => _summaries = summaries;

    public static XmlDocumentation For(Assembly assembly)
    {
        lock (Cache)
        {
            if (!Cache.TryGetValue(assembly, out var docs))
                Cache[assembly] = docs = new XmlDocumentation(ReadSummaries(assembly));
            return docs;
        }
    }

    public string? Summary(PropertyInfo property) =>
        _summaries.GetValueOrDefault($"P:{property.DeclaringType!.FullName!.Replace('+', '.')}.{property.Name}");

    private static Dictionary<string, string> ReadSummaries(Assembly assembly)
    {
        var summaries = new Dictionary<string, string>(StringComparer.Ordinal);
        var path = string.IsNullOrEmpty(assembly.Location) ? null : Path.ChangeExtension(assembly.Location, ".xml");
        if (path is null || !File.Exists(path))
            return summaries;

        try
        {
            foreach (var member in XDocument.Load(path).Descendants("member"))
            {
                if (member.Attribute("name")?.Value is { } name && member.Element("summary") is { } summary)
                    summaries[name] = PlainText(summary);
            }
        }
        catch (System.Xml.XmlException)
        {
            // descriptions are optional
        }

        return summaries;
    }

    private static string PlainText(XElement summary)
    {
        var parts = summary.Nodes().Select(node => node switch
        {
            XText text => text.Value,
            XElement { Name.LocalName: "see" } see => see.Attribute("cref")?.Value.Split('.').Last() ?? see.Attribute("langword")?.Value,
            XElement element => element.Value,
            _ => null,
        });
        return WhiteSpace().Replace(string.Concat(parts), " ").Trim();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();
}

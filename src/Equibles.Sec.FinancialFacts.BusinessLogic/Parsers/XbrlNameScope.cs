using System.Text.RegularExpressions;
using System.Xml;
using AngleSharp.Dom;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

/// <summary>
/// Resolves the qualified names of an inline XBRL document by the declarations in scope where each is written, as XML
/// does. The HTML parser drops two things that decide a name: it lower-cases prefixes, and it folds the roots of joined
/// documents into one. A prefix either of them makes ambiguous names nothing here.
/// </summary>
internal sealed partial class XbrlNameScope
{
    private const string Declaration = "xmlns:";

    // Prefixes in lower case, as the parsed document holds them, to the one spelling the source declares.
    private readonly Dictionary<string, string> _spelling = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ambiguous = new(StringComparer.Ordinal);

    public XbrlNameScope(string source)
    {
        for (
            var at = source.IndexOf(Declaration, StringComparison.OrdinalIgnoreCase);
            at >= 0;
            at = source.IndexOf(Declaration, at + 1, StringComparison.OrdinalIgnoreCase)
        )
        {
            var start = at + Declaration.Length;
            var end = start;
            while (end < source.Length && source[end] != '=' && !char.IsWhiteSpace(source[end]))
                end++;
            var prefix = source[start..end];
            var key = prefix.ToLowerInvariant();
            if (!_spelling.TryAdd(key, prefix) && _spelling[key] != prefix)
                _ambiguous.Add(key);
        }

        var bound = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match root in Root().Matches(source))
        {
            foreach (Match declared in RootDeclaration().Matches(root.Value))
            {
                var key = declared.Groups["prefix"].Value.ToLowerInvariant();
                var uri = declared.Groups["uri"].Value.Trim();
                if (!bound.TryAdd(key, uri) && bound[key] != uri)
                    _ambiguous.Add(key);
            }
        }
    }

    /// <summary>The name a QName written at <paramref name="at"/> stands for, or null when it is not a valid, declared one.</summary>
    public XbrlName? Read(IElement at, string qname)
    {
        var parts = (qname ?? "").Trim().Split(':');
        if (parts.Length != 2 || !parts.All(IsNcName))
            return null;
        var key = parts[0].ToLowerInvariant();
        if (_spelling.GetValueOrDefault(key) != parts[0])
            return null;
        return Resolve(at, key) is { } uri ? new XbrlName(uri, parts[1]) : null;
    }

    /// <summary>The namespace an element belongs to; its local name survives only in lower case.</summary>
    public string NamespaceOf(IElement element)
    {
        var colon = element.LocalName.IndexOf(':');
        return colon < 0
            ? Nearest(element, "xmlns")
            : Resolve(element, element.LocalName[..colon].ToLowerInvariant());
    }

    /// <summary>An element's name without its prefix, in lower case.</summary>
    public static string LocalOf(IElement element)
    {
        var name = element.LocalName;
        var colon = name.IndexOf(':');
        return (colon < 0 ? name : name[(colon + 1)..]).ToLowerInvariant();
    }

    private string Resolve(IElement at, string key) =>
        _ambiguous.Contains(key) ? null : Nearest(at, Declaration + key);

    // The nearest declaration wins, and an empty one takes the name out of scope.
    private static string Nearest(IElement at, string attribute)
    {
        for (var current = at; current != null; current = current.ParentElement)
        {
            var value = current.GetAttribute(attribute);
            if (value != null)
                return value.Trim() is { Length: > 0 } uri ? uri : null;
        }
        return null;
    }

    private static bool IsNcName(string name) =>
        name.Length > 0
        && XmlConvert.IsStartNCNameChar(name[0])
        && name.All(XmlConvert.IsNCNameChar);

    [GeneratedRegex("<html\\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Root();

    [GeneratedRegex(
        "\\sxmlns:(?<prefix>[^\\s=]+)\\s*=\\s*(?:\"(?<uri>[^\"]*)\"|'(?<uri>[^']*)')",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex RootDeclaration();
}

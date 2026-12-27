using System.Text;
using System.Xml;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Gives each namespace of a report its own prefix where two prefixes differ only by letter case. XML tells
/// <c>ref</c> from <c>REF</c>, but an HTML parser lowercases attribute names and keeps the first declaration, and the
/// stored tag of a filer's own concept lowercases its prefix, so one of the two namespaces would take the other's facts.
/// Only a report refused for such a clash is rewritten; every other one is read as it was filed.
/// </summary>
public static class EsefCaseOnlyPrefixes
{
    private const string Instance = "http://www.xbrl.org/2003/instance";
    private const string Dimensions = "http://xbrl.org/2006/xbrldi";
    private const string SchemaInstance = "http://www.w3.org/2001/XMLSchema-instance";
    private const string XmlnsPrefix = "xmlns";
    private const long MaximumCharacters = 300L * 1024 * 1024;

    /// <summary>The report with the clashing prefixes renamed, or null when no two prefixes differ only by case.</summary>
    public static string Separate(string html)
    {
        XmlReader Open() => XmlReader.Create(new StringReader(html), Settings());
        if (Renames(Open) is not { } renames)
            return null;
        using var output = new StringWriter();
        return Write(Open, output, renames) ? output.ToString() : null;
    }

    /// <inheritdoc cref="Separate(string)" />
    public static byte[] Separate(byte[] source)
    {
        XmlReader Open() => XmlReader.Create(new MemoryStream(source, writable: false), Settings());
        if (Renames(Open) is not { } renames)
            return null;
        using var output = new MemoryStream();
        using (var text = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true))
        {
            if (!Write(Open, text, renames))
                return null;
        }
        return output.ToArray();
    }

    private static XmlReaderSettings Settings() =>
        new()
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            MaxCharactersInDocument = MaximumCharacters,
            IgnoreComments = true,
        };

    // Null when nothing clashes or the report cannot be read: the refusal the caller holds then stands.
    private static Dictionary<string, string> Renames(Func<XmlReader> open)
    {
        // In order of declaration. A prefix bound twice in one spelling keeps both namespaces here,
        // is renamed as one, and is still refused afterwards.
        var bindings = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var tags = new Dictionary<string, int>(StringComparer.Ordinal);
        try
        {
            using var reader = open();
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element)
                    Record(reader, bindings, tags);
            }
        }
        catch (XmlException)
        {
            return null;
        }

        var clashes = bindings
            .GroupBy(binding => binding.Key, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.SelectMany(binding => binding.Value).Distinct().Count() > 1)
            .Where(group => group.Count() > 1)
            .ToList();
        if (clashes.Count == 0)
            return null;

        var taken = bindings.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var clash in clashes)
        {
            // A name the parser knows stays with its own namespace. Otherwise the spelling the
            // figures use stays, because it becomes the stored tag of the filer's own concepts.
            var kept = clash
                .OrderByDescending(binding => binding.Value.All(ns => Owns(binding.Key, ns)))
                .ThenByDescending(binding => tags.GetValueOrDefault(binding.Key))
                .First()
                .Key;
            foreach (var prefix in clash.Select(binding => binding.Key).Where(p => p != kept))
            {
                var number = 2;
                while (!taken.Add(prefix + number))
                {
                    number++;
                }
                renames[prefix] = prefix + number;
            }
        }
        return renames;
    }

    private static void Record(
        XmlReader reader,
        Dictionary<string, HashSet<string>> bindings,
        Dictionary<string, int> tags
    )
    {
        var inline = IsInline(reader.NamespaceURI);
        while (reader.MoveToNextAttribute())
        {
            if (reader.Prefix == XmlnsPrefix)
            {
                if (!bindings.TryGetValue(reader.LocalName, out var namespaces))
                    bindings[reader.LocalName] = namespaces = new(StringComparer.Ordinal);
                namespaces.Add(reader.Value);
            }
            else if (inline && reader.Prefix.Length == 0 && reader.LocalName == "name")
            {
                var prefix = PrefixOf(reader.Value);
                tags[prefix] = tags.GetValueOrDefault(prefix) + 1;
            }
        }
        reader.MoveToElement();
    }

    private static bool Owns(string prefix, string ns) =>
        prefix.ToLowerInvariant() switch
        {
            "ix" => IsInline(ns),
            "xbrli" => ns == Instance,
            "xbrldi" => ns == Dimensions,
            "iso4217" => ns == "http://www.xbrl.org/2003/iso4217",
            "xsi" => ns == SchemaInstance,
            "ifrs-full" => IsHostedBy(ns, "xbrl.ifrs.org"),
            "us-gaap" or "srt" => IsHostedBy(ns, "fasb.org"),
            "dei" or "invest" => IsHostedBy(ns, "xbrl.sec.gov"),
            _ => false,
        };

    private static bool IsHostedBy(string ns, string host) =>
        Uri.TryCreate(ns, UriKind.Absolute, out var address)
        && address.Host.Equals(host, StringComparison.OrdinalIgnoreCase);

    private static bool IsInline(string ns) =>
        ns is "http://www.xbrl.org/2013/inlineXBRL" or "http://www.xbrl.org/2008/inlineXBRL";

    // False when a tagged name is interrupted by markup, which no reader of these reports accepts.
    private static bool Write(
        Func<XmlReader> open,
        TextWriter output,
        Dictionary<string, string> renames
    )
    {
        using var reader = open();
        // Carriage returns stay references, or the reader of this copy would see other text.
        using var writer = XmlWriter.Create(
            output,
            new XmlWriterSettings
            {
                OmitXmlDeclaration = true,
                NewLineHandling = NewLineHandling.Entitize,
            }
        );
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element)
                WriteOtherNode(reader, writer);
            else if (!WriteElement(reader, writer, renames))
                return false;
        }
        return true;
    }

    private static void WriteOtherNode(XmlReader reader, XmlWriter writer)
    {
        switch (reader.NodeType)
        {
            case XmlNodeType.EndElement:
                writer.WriteFullEndElement();
                break;
            case XmlNodeType.Text:
            case XmlNodeType.CDATA:
                writer.WriteString(reader.Value);
                break;
            case XmlNodeType.SignificantWhitespace:
            case XmlNodeType.Whitespace:
                writer.WriteWhitespace(reader.Value);
                break;
            case XmlNodeType.ProcessingInstruction:
                writer.WriteProcessingInstruction(reader.Name, reader.Value);
                break;
        }
    }

    private static bool WriteElement(
        XmlReader reader,
        XmlWriter writer,
        Dictionary<string, string> renames
    )
    {
        var inline = IsInline(reader.NamespaceURI);
        var dimension =
            reader.NamespaceURI == Dimensions && Is(reader, "explicitMember", "typedMember");
        var namedText =
            (reader.NamespaceURI == Instance && Is(reader, "measure"))
            || (reader.NamespaceURI == Dimensions && Is(reader, "explicitMember"));
        var empty = reader.IsEmptyElement;
        writer.WriteStartElement(
            Renamed(reader.Prefix, renames),
            reader.LocalName,
            reader.NamespaceURI
        );
        while (reader.MoveToNextAttribute())
        {
            if (reader.Prefix == XmlnsPrefix)
            {
                writer.WriteAttributeString(
                    XmlnsPrefix,
                    Renamed(reader.LocalName, renames),
                    reader.NamespaceURI,
                    reader.Value
                );
            }
            else
            {
                var named =
                    reader.Prefix.Length == 0
                    && (
                        (inline && reader.LocalName is "name" or "format")
                        || (dimension && reader.LocalName == "dimension")
                    );
                var typed = reader.NamespaceURI == SchemaInstance && reader.LocalName == "type";
                writer.WriteAttributeString(
                    Renamed(reader.Prefix, renames),
                    reader.LocalName,
                    reader.NamespaceURI,
                    named || typed ? RenamedName(reader.Value, renames) : reader.Value
                );
            }
        }
        reader.MoveToElement();
        if (empty)
        {
            writer.WriteEndElement();
        }
        else if (namedText)
        {
            var name = reader.ReadString();
            if (reader.NodeType != XmlNodeType.EndElement)
                return false;
            writer.WriteString(RenamedName(name, renames));
            writer.WriteFullEndElement();
        }
        return true;
    }

    // The HTML parser finds these elements whatever the case of their name.
    private static bool Is(XmlReader reader, params ReadOnlySpan<string> names)
    {
        foreach (var name in names)
        {
            if (reader.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string PrefixOf(string name)
    {
        var trimmed = name.Trim();
        var colon = trimmed.IndexOf(':');
        return colon < 0 ? "" : trimmed[..colon];
    }

    private static string Renamed(string prefix, Dictionary<string, string> renames) =>
        renames.GetValueOrDefault(prefix, prefix);

    private static string RenamedName(string name, Dictionary<string, string> renames)
    {
        var prefix = PrefixOf(name);
        return renames.TryGetValue(prefix, out var renamed)
            ? renamed + name.Trim()[prefix.Length..]
            : name;
    }
}

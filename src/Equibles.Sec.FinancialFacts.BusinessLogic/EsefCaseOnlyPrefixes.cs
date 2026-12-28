using System.Text;
using System.Xml;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Gives each namespace of a report its own prefix where two prefixes differ only by letter case. XML tells
/// <c>ref</c> from <c>REF</c>, but an HTML parser lowercases attribute names and keeps the first declaration, and the
/// stored tag of a filer's own concept lowercases its prefix, so one of the two namespaces would take the other's facts.
/// Only a report refused for such a clash is rewritten; every other one is read as it was filed. A new prefix is one the
/// report names nowhere, so a name that resolved to nothing still does.
/// </summary>
public static class EsefCaseOnlyPrefixes
{
    private const string Instance = "http://www.xbrl.org/2003/instance";
    private const string Dimensions = "http://xbrl.org/2006/xbrldi";
    private const string SchemaInstance = "http://www.w3.org/2001/XMLSchema-instance";
    private const string XmlnsPrefix = "xmlns";
    private const long MaximumCharacters = 300L * 1024 * 1024;

    /// <summary>
    /// The report with the clashing prefixes renamed. Null when no two prefixes differ only by case, or when they cannot be
    /// told apart, which <paramref name="refusal"/> then says.
    /// </summary>
    public static string Separate(string html, out EsefRefusal refusal) =>
        Separate(html, new EsefRewriteBudget(html.Length), out refusal);

    internal static string Separate(string html, EsefRewriteBudget budget, out EsefRefusal refusal)
    {
        using var output = new StringWriter();
        return TryWrite(
            () => XmlReader.Create(new StringReader(html), Settings()),
            output,
            budget,
            out refusal
        )
            ? output.ToString()
            : null;
    }

    /// <inheritdoc cref="Separate(string, out EsefRefusal)" />
    public static byte[] Separate(byte[] source, out EsefRefusal refusal)
    {
        using var output = new MemoryStream();
        using (var text = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true))
        {
            if (
                !TryWrite(
                    () => XmlReader.Create(new MemoryStream(source, writable: false), Settings()),
                    text,
                    new EsefRewriteBudget(source.Length),
                    out refusal
                )
            )
                return null;
        }
        return output.ToArray();
    }

    private static bool TryWrite(
        Func<XmlReader> open,
        TextWriter output,
        EsefRewriteBudget budget,
        out EsefRefusal refusal
    )
    {
        try
        {
            if (Names.Read(open, budget) is not { } names)
            {
                refusal = null;
                return false;
            }
            if (Renames(names, budget, out refusal) is not { } renames)
                return false;
            using var bounded = new EsefBudgetedWriter(output, budget);
            return Write(open, bounded, renames);
        }
        catch (InvalidDataException) when (budget.Refusal != null)
        {
            refusal = budget.Refusal;
            return false;
        }
    }

    private static XmlReaderSettings Settings() =>
        new()
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            MaxCharactersInDocument = MaximumCharacters,
            IgnoreComments = true,
        };

    /// <summary>Every prefix a report declares or uses in a name.</summary>
    private sealed class Names
    {
        // In order of declaration, each spelling with the namespaces it is bound to.
        public Dictionary<string, HashSet<string>> Bindings { get; } = new(StringComparer.Ordinal);

        // How many inline elements are tagged under each prefix.
        public Dictionary<string, int> Tags { get; } = new(StringComparer.Ordinal);

        // Every prefix some name uses, declared or not.
        public HashSet<string> Used { get; } = new(StringComparer.Ordinal);

        // Null when the report is not XML or markup interrupts a name: the refusal the caller holds then stands.
        public static Names Read(Func<XmlReader> open, EsefRewriteBudget budget)
        {
            var names = new Names();
            try
            {
                using var reader = open();
                while (reader.Read())
                {
                    if (reader.NodeType == XmlNodeType.Element && !names.Add(reader, budget))
                        return null;
                }
            }
            catch (XmlException)
            {
                return null;
            }
            return names;
        }

        private bool Add(XmlReader reader, EsefRewriteBudget budget)
        {
            var element = new NamedElement(reader);
            while (reader.MoveToNextAttribute())
            {
                if (reader.Prefix == XmlnsPrefix)
                    Declare(reader.LocalName, reader.Value, budget);
                else if (element.NamesAttribute(reader))
                    Use(PrefixOf(reader.Value), budget);
                if (element.TagsAttribute(reader))
                {
                    var prefix = PrefixOf(reader.Value);
                    Tags[prefix] = Tags.GetValueOrDefault(prefix) + 1;
                }
            }
            reader.MoveToElement();
            if (!element.NamesText || reader.IsEmptyElement)
                return true;
            Use(PrefixOf(reader.ReadString()), budget);
            return reader.NodeType == XmlNodeType.EndElement;
        }

        private void Declare(string prefix, string ns, EsefRewriteBudget budget)
        {
            budget.Declare();
            if (!Bindings.TryGetValue(prefix, out var namespaces))
                Bindings[prefix] = namespaces = new(StringComparer.Ordinal);
            if (namespaces.Add(ns))
                budget.Keep();
        }

        private void Use(string prefix, EsefRewriteBudget budget)
        {
            if (Used.Add(prefix))
                budget.Keep();
        }
    }

    /// <summary>Where an element holds qualified names. The HTML parser ignores the case of what it looks for.</summary>
    private readonly struct NamedElement
    {
        private readonly bool _inline;
        private readonly bool _dimension;

        public NamedElement(XmlReader reader)
        {
            _inline =
                reader.NamespaceURI
                    is "http://www.xbrl.org/2013/inlineXBRL"
                        or "http://www.xbrl.org/2008/inlineXBRL";
            var member = reader.NamespaceURI == Dimensions;
            _dimension = member && (Is(reader, "explicitMember") || Is(reader, "typedMember"));
            NamesText =
                (member && Is(reader, "explicitMember"))
                || (reader.NamespaceURI == Instance && Is(reader, "measure"));
        }

        /// <summary>Whether the text of the element is a qualified name.</summary>
        public bool NamesText { get; }

        /// <summary>Whether the attribute the reader stands on names the concept of a fact.</summary>
        public bool TagsAttribute(XmlReader reader) =>
            _inline && reader.Prefix.Length == 0 && Is(reader, "name");

        /// <summary>Whether the value of the attribute the reader stands on is a qualified name.</summary>
        public bool NamesAttribute(XmlReader reader) =>
            TagsAttribute(reader)
            || (_inline && reader.Prefix.Length == 0 && Is(reader, "format"))
            || (_dimension && reader.Prefix.Length == 0 && Is(reader, "dimension"))
            || (reader.NamespaceURI == SchemaInstance && Is(reader, "type"));

        private static bool Is(XmlReader reader, string name) =>
            reader.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    // One new name for each spelling, so what a spelling did not resolve to it still does not.
    private static Dictionary<string, string> Renames(
        Names names,
        EsefRewriteBudget budget,
        out EsefRefusal refusal
    )
    {
        refusal = null;
        var clashes = names
            .Bindings.GroupBy(binding => binding.Key, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Where(group => group.SelectMany(binding => binding.Value).Distinct().Skip(1).Any())
            .Select(group => group.ToList())
            .ToList();
        if (clashes.Count == 0)
            return null;

        foreach (var _ in clashes.SelectMany(clash => clash))
        {
            budget.Clash();
        }

        var taken = names
            .Bindings.Keys.Concat(names.Used)
            .Concat(StandardXbrlPrefixes.Names)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var clash in clashes)
        {
            if (Keeper(clash, names, out refusal) is not { } kept)
                return null;
            // The parser compares a standard prefix in its own spelling.
            if (
                StandardXbrlPrefixes.Names.FirstOrDefault(name => IsSpelling(name, kept)) is { } own
            )
                renames[kept] = own;

            var number = 2;
            foreach (var prefix in clash.Select(binding => binding.Key).Where(key => key != kept))
            {
                string candidate;
                do
                {
                    budget.Try();
                    candidate = prefix + number++;
                } while (!taken.Add(candidate));
                renames[prefix] = candidate;
            }
        }
        return renames;
    }

    // The spelling that keeps its name, or null with the reason none can.
    private static string Keeper(
        List<KeyValuePair<string, HashSet<string>>> clash,
        Names names,
        out EsefRefusal refusal
    )
    {
        refusal = null;
        var rebound = clash.Find(binding => binding.Value.Count > 1).Key;
        if (rebound != null)
        {
            refusal = EsefRefusal.ReboundPrefix(rebound);
            return null;
        }
        // The spelling the figures use stays, because it becomes the stored tag of the filer's own concepts.
        if (!StandardXbrlPrefixes.IsStandard(clash[0].Key))
            return clash.MaxBy(binding => names.Tags.GetValueOrDefault(binding.Key)).Key;

        var owners = clash
            .Where(binding => StandardXbrlPrefixes.Owns(binding.Key, binding.Value.Single()))
            .Select(binding => binding.Key)
            .ToList();
        var own = StandardXbrlPrefixes.Names.First(name => IsSpelling(name, clash[0].Key));
        if (owners.Count != 1)
            refusal = EsefRefusal.AmbiguousStandard(own);
        // The owner takes the parser's spelling, which must not give a name that resolved to nothing a namespace.
        else if (names.Used.Contains(own) && !names.Bindings.ContainsKey(own))
            refusal = EsefRefusal.UndeclaredPrefix(own);
        return refusal == null ? owners[0] : null;
    }

    private static bool IsSpelling(string name, string prefix) =>
        name.Equals(prefix, StringComparison.OrdinalIgnoreCase);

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
        var element = new NamedElement(reader);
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
                writer.WriteAttributeString(
                    Renamed(reader.Prefix, renames),
                    reader.LocalName,
                    reader.NamespaceURI,
                    element.NamesAttribute(reader)
                        ? RenamedName(reader.Value, renames)
                        : reader.Value
                );
            }
        }
        reader.MoveToElement();
        if (empty)
        {
            writer.WriteEndElement();
        }
        else if (element.NamesText)
        {
            var name = reader.ReadString();
            if (reader.NodeType != XmlNodeType.EndElement)
                return false;
            writer.WriteString(RenamedName(name, renames));
            writer.WriteFullEndElement();
        }
        return true;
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

using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

internal static class EsefDeclaredReportingPeriod
{
    private const string Instance = "http://www.xbrl.org/2003/instance";
    private const string DanishGeneral = "http://xbrl.dcca.dk/gsd";
    private const string StartField = "ReportingPeriodStartDate";
    private const string EndField = "ReportingPeriodEndDate";

    // A date is short, and layout programs split one across two or three elements.
    private const int MaximumTextLength = 300;
    private const int MaximumContinuations = 4;

    // Report-level dates can use a qualified cover context. They constrain annual admission;
    // they never establish consolidated financial evidence or replace the numeric proof.
    internal static bool AllowsAnnual(string html, string issuerLei, DateOnly periodEnd)
    {
        var contexts = new Dictionary<string, string>(StringComparer.Ordinal);
        var declarations = new List<Passage>();
        var continuations = new Dictionary<string, Passage>(StringComparer.Ordinal);
        try
        {
            Read(html, contexts, declarations, continuations);
        }
        catch (XmlException)
        {
            return false;
        }

        var dates = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        foreach (var declaration in declarations)
        {
            if (
                declaration.Context == null
                || !contexts.TryGetValue(declaration.Context, out var owner)
                || owner == null
            )
                return false;
            if (!string.Equals(owner, issuerLei, StringComparison.OrdinalIgnoreCase))
                continue;
            if (
                FullText(declaration, continuations) is not { } text
                || EsefDeclaredDate.Read(text, declaration.Format) is not { } date
                || (dates.TryGetValue(declaration.Field, out var previous) && previous != date)
            )
                return false;
            dates[declaration.Field] = date;
        }
        if (dates.Count == 0)
            return true;
        return dates.TryGetValue(StartField, out var start)
            && dates.TryGetValue(EndField, out var end)
            && end == periodEnd
            && EsefReportYear.IsFullYear(start, end);
    }

    private static void Read(
        string html,
        Dictionary<string, string> contexts,
        List<Passage> declarations,
        Dictionary<string, Passage> continuations
    )
    {
        using var input = new StringReader(html.TrimStart('\uFEFF'));
        using var reader = XmlReader.Create(
            input,
            new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore,
                XmlResolver = null,
                MaxCharactersInDocument = 300 * 1024 * 1024,
            }
        );
        // The passages the reader is inside: a continuation can hold a whole page, the fields included.
        var open = new List<Passage>();
        while (reader.Read())
        {
            switch (reader.NodeType)
            {
                case XmlNodeType.EndElement:
                    open.RemoveAll(passage => passage.Depth == reader.Depth);
                    break;
                case XmlNodeType.Text
                or XmlNodeType.CDATA
                or XmlNodeType.Whitespace
                or XmlNodeType.SignificantWhitespace:
                    foreach (var passage in open)
                        passage.Add(reader.Value);
                    break;
                case XmlNodeType.Element
                    when reader.NamespaceURI == Instance && reader.LocalName == "context":
                    ReadContext(reader, contexts);
                    break;
                case XmlNodeType.Element
                    when reader.NamespaceURI
                        is "http://www.xbrl.org/2013/inlineXBRL"
                            or "http://www.xbrl.org/2008/inlineXBRL":
                    var started = reader.LocalName switch
                    {
                        "nonNumeric" => Declaration(reader),
                        "continuation" => new Passage(reader),
                        _ => null,
                    };
                    if (started == null)
                        break;
                    if (started.Field != null)
                        declarations.Add(started);
                    // Two continuations of one id leave the text undecided.
                    else if (
                        reader.GetAttribute("id") is { } id
                        && !continuations.TryAdd(id, started)
                    )
                        continuations[id] = null;
                    if (!reader.IsEmptyElement)
                        open.Add(started);
                    break;
            }
        }
    }

    private static Passage Declaration(XmlReader reader)
    {
        var name = reader.GetAttribute("name")?.Split(':');
        if (
            name?.Length != 2
            || reader.LookupNamespace(name[0]) != DanishGeneral
            || name[1] is not (StartField or EndField)
        )
            return null;
        var format = reader.GetAttribute("format")?.Split(':');
        return new Passage(reader)
        {
            Field = name[1],
            Context = reader.GetAttribute("contextRef"),
            // The registry is known by its namespace; reports bind its editions to different prefixes.
            Format = format?[^1],
            Unreadable =
                reader.GetAttribute("nil", "http://www.w3.org/2001/XMLSchema-instance")
                    is "true"
                        or "1"
                || format != null
                    && (
                        format.Length != 2
                        || reader
                            .LookupNamespace(format[0])
                            ?.StartsWith(
                                EsefDeclaredDate.RegistryNamespace,
                                StringComparison.Ordinal
                            ) != true
                    ),
        };
    }

    // The standard's own chain: each part names the next one. Null when a part is missing, too long or repeated.
    private static string FullText(Passage declaration, Dictionary<string, Passage> continuations)
    {
        var text = new StringBuilder();
        var part = declaration;
        for (var followed = 0; followed <= MaximumContinuations; followed++)
        {
            if (part.Unreadable)
                return null;
            text.Append(part.Text);
            if (part.ContinuedAt == null)
                return text.ToString();
            if (!continuations.TryGetValue(part.ContinuedAt, out part) || part == null)
                return null;
        }
        return null;
    }

    private static void ReadContext(XmlReader reader, Dictionary<string, string> contexts)
    {
        using var subtree = reader.ReadSubtree();
        var context = XElement.Load(subtree);
        var id = (string)context.Attribute("id");
        if (string.IsNullOrEmpty(id))
            return;
        var identifiers = context
            .Elements(XName.Get("entity", Instance))
            .SelectMany(entity => entity.Elements(XName.Get("identifier", Instance)))
            .ToList();
        var owner =
            identifiers.Count == 1
            && (string)identifiers[0].Attribute("scheme") == "http://standards.iso.org/iso/17442"
                ? identifiers[0].Value.Trim()
                : null;
        contexts[id] = contexts.ContainsKey(id) || string.IsNullOrWhiteSpace(owner) ? null : owner;
    }

    private sealed class Passage(XmlReader reader)
    {
        private readonly StringBuilder text = new();

        public string Field { get; init; }
        public string Context { get; init; }
        public string Format { get; init; }
        public int Depth { get; } = reader.Depth;
        public string ContinuedAt { get; } = reader.GetAttribute("continuedAt");
        public bool Unreadable { get; set; }
        public string Text => text.ToString();

        // Text past the length of any date is not kept: a report can continue whole chapters this way.
        public void Add(string value)
        {
            if (Unreadable)
                return;
            if (text.Length + value.Length <= MaximumTextLength)
            {
                text.Append(value);
                return;
            }
            Unreadable = true;
            text.Clear();
        }
    }
}

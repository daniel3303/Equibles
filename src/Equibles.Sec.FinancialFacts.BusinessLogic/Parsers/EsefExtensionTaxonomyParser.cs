using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

/// <summary>
/// Reads the filer's own taxonomy files of an ESEF report package (its schemas, label, definition, presentation and calculation
/// linkbases), keyed by their path inside the package. A locator resolves through the package schemas' element ids, an absolute
/// extension address through the package catalog first; an IFRS locator resolves by the IFRS taxonomy's element id
/// convention (<c>ifrs-full_</c> and the name), since the IFRS schema itself is never in the package.
/// </summary>
public static partial class EsefExtensionTaxonomyParser
{
    public const string WiderNarrowerArcrole =
        "http://www.esma.europa.eu/xbrl/esef/arcrole/wider-narrower";
    private static readonly string[] SummationItemArcroles =
    [
        "http://www.xbrl.org/2003/arcrole/summation-item",
        "https://xbrl.org/2023/arcrole/summation-item",
    ];
    private const string StandardLabelRole = "http://www.xbrl.org/2003/role/label";
    private const string IfrsIdPrefix = "ifrs-full_";
    private const string IfrsHost = "xbrl.ifrs.org";
    private static readonly XNamespace Xs = "http://www.w3.org/2001/XMLSchema";
    private static readonly XNamespace Link = "http://www.xbrl.org/2003/linkbase";
    private static readonly XNamespace XLink = "http://www.w3.org/1999/xlink";
    private static readonly XNamespace Catalog = "urn:oasis:names:tc:entity:xmlns:xml:catalog";

    public static EsefExtensionTaxonomy Parse(
        IReadOnlyDictionary<string, byte[]> files,
        bool requireComplete = false
    )
    {
        var documents = files
            .Where(file =>
                file.Key.EndsWith(".xsd", StringComparison.OrdinalIgnoreCase)
                || file.Key.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
            )
            .Select(file => (Path: Normalize(file.Key), Document: Load(file.Value)))
            .ToList();
        if (
            requireComplete
            && (
                documents.Count == 0
                || documents.Any(file => file.Path == null || file.Document?.Root == null)
            )
        )
            throw new InvalidDataException(
                "The ESEF taxonomy is empty or contains unreadable files."
            );
        documents.RemoveAll(file => file.Path == null || file.Document?.Root == null);
        var elements = Elements(documents);
        var rewrites = CatalogRewrites(documents);
        var resolve = (string linkbase, string href) => Resolve(linkbase, href, elements, rewrites);
        var labels = Labels(documents, resolve);
        // Extension facts retain only a local name and prefix. Two schema namespaces
        // declaring that name cannot safely identify one of the filer's facts.
        var ambiguous = elements
            .Values.Distinct()
            .GroupBy(concept => concept.Name)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet();
        return new EsefExtensionTaxonomy
        {
            Labels = labels
                .Where(item => !item.Key.Concept.IsIfrs && item.Key.Role == StandardLabelRole)
                .Select(item => new EsefConceptLabel
                {
                    Namespace = item.Key.Concept.Namespace,
                    Name = item.Key.Concept.Name,
                    Label = item.Value,
                })
                .ToList(),
            IncomeLines = IncomeLines(documents, resolve, labels)
                .Where(line => line.Namespace == null || !ambiguous.Contains(line.Name))
                .ToList(),
            Anchors = Anchors(documents, resolve),
            Calculations = Calculations(documents, resolve),
        };
    }

    private static Dictionary<string, Concept> Elements(
        List<(string Path, XDocument Document)> documents
    )
    {
        var declared =
            from document in documents
            where document.Document.Root.Name == Xs + "schema"
            let target = (string)document.Document.Root.Attribute("targetNamespace")
            where !string.IsNullOrEmpty(target)
            from element in document.Document.Root.Elements(Xs + "element")
            let id = (string)element.Attribute("id")
            let name = (string)element.Attribute("name")
            where !string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(name)
            select (Key: document.Path + "#" + id, Concept: new Concept(target, name, false));
        var elements = new Dictionary<string, Concept>(StringComparer.Ordinal);
        foreach (var (key, concept) in declared)
            elements[key] = concept;
        return elements;
    }

    // An OASIS catalog maps the filer's published addresses onto the package folders, relative to the catalog file.
    private static List<(string Start, string Folder)> CatalogRewrites(
        List<(string Path, XDocument Document)> documents
    )
    {
        var rewrites = new List<(string Start, string Folder)>();
        foreach (
            var (path, catalog) in documents.Where(document =>
                document.Document.Root.Name == Catalog + "catalog"
            )
        )
        {
            foreach (var rewrite in catalog.Root.Elements(Catalog + "rewriteURI"))
            {
                var start = (string)rewrite.Attribute("uriStartString");
                var folder = Combine(path, (string)rewrite.Attribute("rewritePrefix"));
                if (!string.IsNullOrEmpty(start) && folder != null)
                    rewrites.Add((start, folder.EndsWith('/') ? folder : folder + "/"));
            }
        }
        return rewrites.OrderByDescending(rewrite => rewrite.Start.Length).ToList();
    }

    private static List<EsefConceptAnchor> Anchors(
        List<(string Path, XDocument Document)> documents,
        Func<string, string, Concept> resolve
    )
    {
        var anchors = new List<EsefConceptAnchor>();
        foreach (var (path, linkbase) in documents)
        {
            foreach (var link in linkbase.Root.Descendants(Link + "definitionLink"))
            {
                var locators = Locators(link, path, resolve);
                foreach (
                    var arc in link.Elements(Link + "definitionArc")
                        .Where(arc =>
                            (string)arc.Attribute(XLink + "arcrole") == WiderNarrowerArcrole
                        )
                )
                {
                    var narrower = locators[(string)arc.Attribute(XLink + "to") ?? ""].ToList();
                    foreach (var wider in locators[(string)arc.Attribute(XLink + "from") ?? ""])
                    {
                        anchors.AddRange(
                            narrower
                                .Select(concept => Anchor(wider, concept))
                                .Where(anchor => anchor != null)
                        );
                    }
                }
            }
        }
        return anchors
            .DistinctBy(anchor =>
                (anchor.Namespace, anchor.Name, anchor.IfrsName, anchor.IfrsIsWider)
            )
            .ToList();
    }

    // A prohibiting arc removes the arcs it names in any file of the package; a pair stated with two different
    // weights is ambiguous and dropped rather than guessed.
    private static List<EsefCalculationArc> Calculations(
        List<(string Path, XDocument Document)> documents,
        Func<string, string, Concept> resolve
    )
    {
        var stated = new List<(string Role, Concept Parent, Concept Child, decimal Weight)>();
        var prohibited = new HashSet<(string Role, Concept Parent, Concept Child)>();
        foreach (var (path, linkbase) in documents)
        {
            foreach (var link in linkbase.Root.Descendants(Link + "calculationLink"))
            {
                var role = (string)link.Attribute(XLink + "role") ?? "";
                var locators = Locators(link, path, resolve);
                foreach (
                    var arc in link.Elements(Link + "calculationArc")
                        .Where(arc =>
                            SummationItemArcroles.Contains((string)arc.Attribute(XLink + "arcrole"))
                        )
                )
                {
                    var isProhibited = (string)arc.Attribute("use") == "prohibited";
                    var weight = 0m;
                    if (
                        !isProhibited
                        && !decimal.TryParse(
                            (string)arc.Attribute("weight"),
                            NumberStyles.Float,
                            CultureInfo.InvariantCulture,
                            out weight
                        )
                    )
                        continue;
                    var children = locators[(string)arc.Attribute(XLink + "to") ?? ""].ToList();
                    foreach (var parent in locators[(string)arc.Attribute(XLink + "from") ?? ""])
                    {
                        foreach (var child in children)
                        {
                            if (isProhibited)
                                prohibited.Add((role, parent, child));
                            else
                                stated.Add((role, parent, child, weight));
                        }
                    }
                }
            }
        }
        return stated
            .Where(arc => !prohibited.Contains((arc.Role, arc.Parent, arc.Child)))
            .Distinct()
            .GroupBy(arc => (arc.Role, arc.Parent, arc.Child))
            .Where(group => group.Count() == 1)
            .Select(group => group.Single())
            .Select(arc => new EsefCalculationArc
            {
                Role = arc.Role,
                ParentNamespace = arc.Parent.Namespace,
                ParentName = arc.Parent.Name,
                ParentIsIfrs = arc.Parent.IsIfrs,
                ChildNamespace = arc.Child.Namespace,
                ChildName = arc.Child.Name,
                ChildIsIfrs = arc.Child.IsIfrs,
                Weight = arc.Weight,
            })
            .ToList();
    }

    // ESMA anchors join a filer concept to an IFRS one; an arc between two filer concepts places neither.
    private static EsefConceptAnchor Anchor(Concept wider, Concept narrower)
    {
        if (wider.IsIfrs == narrower.IsIfrs)
            return null;
        var extension = wider.IsIfrs ? narrower : wider;
        var ifrs = wider.IsIfrs ? wider : narrower;
        return new EsefConceptAnchor
        {
            Namespace = extension.Namespace,
            Name = extension.Name,
            IfrsName = ifrs.Name,
            IfrsIsWider = wider.IsIfrs,
        };
    }

    private static Dictionary<(Concept Concept, string Role), string> Labels(
        List<(string Path, XDocument Document)> documents,
        Func<string, string, Concept> resolve
    )
    {
        var candidates = new List<(Concept Concept, string Role, string Language, string Text)>();
        foreach (var (path, linkbase) in documents)
        {
            foreach (var link in linkbase.Root.Descendants(Link + "labelLink"))
            {
                var locators = Locators(link, path, resolve);
                var resources = link.Elements(Link + "label")
                    .ToLookup(label => (string)label.Attribute(XLink + "label") ?? "");
                foreach (var arc in link.Elements(Link + "labelArc"))
                {
                    foreach (var concept in locators[(string)arc.Attribute(XLink + "from") ?? ""])
                    {
                        foreach (var label in resources[(string)arc.Attribute(XLink + "to") ?? ""])
                        {
                            var text = label.Value.Trim();
                            if (text.Length > 0)
                                candidates.Add(
                                    (
                                        concept,
                                        (string)label.Attribute(XLink + "role")
                                            ?? StandardLabelRole,
                                        (string)label.Attribute(XNamespace.Xml + "lang") ?? "",
                                        text
                                    )
                                );
                        }
                    }
                }
            }
        }
        return candidates
            .GroupBy(candidate => (candidate.Concept, candidate.Role))
            .ToDictionary(
                group => group.Key,
                group =>
                    group
                        .OrderByDescending(candidate =>
                            candidate.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase)
                        )
                        .First()
                        .Text
            );
    }

    private static ILookup<string, Concept> Locators(
        XElement link,
        string path,
        Func<string, string, Concept> resolve
    ) =>
        link.Elements(Link + "loc")
            .Select(locator =>
                (
                    Label: (string)locator.Attribute(XLink + "label") ?? "",
                    Concept: resolve(path, (string)locator.Attribute(XLink + "href") ?? "")
                )
            )
            .Where(locator => locator.Concept != null)
            .ToLookup(locator => locator.Label, locator => locator.Concept);

    private static Concept Resolve(
        string linkbase,
        string href,
        Dictionary<string, Concept> elements,
        List<(string Start, string Folder)> rewrites
    )
    {
        var hash = href.IndexOf('#');
        if (hash <= 0 || hash == href.Length - 1)
            return null;
        var file = href[..hash];
        var id = href[(hash + 1)..];
        string path;
        if (Uri.TryCreate(file, UriKind.Absolute, out var address))
        {
            if (string.Equals(address.Host, IfrsHost, StringComparison.OrdinalIgnoreCase))
                return
                    id.StartsWith(IfrsIdPrefix, StringComparison.Ordinal)
                    && id.Length > IfrsIdPrefix.Length
                    ? new Concept(null, id[IfrsIdPrefix.Length..], true)
                    : null;
            var rewrite = rewrites.FirstOrDefault(rewrite =>
                file.StartsWith(rewrite.Start, StringComparison.Ordinal)
            );
            if (rewrite.Start == null)
                return null;
            path = Normalize(rewrite.Folder + file[rewrite.Start.Length..]);
        }
        else
        {
            path = Combine(linkbase, file);
        }
        return path != null && elements.TryGetValue(path + "#" + id, out var concept)
            ? concept
            : null;
    }

    // Package paths are compared after resolving "." and ".." segments against the referring file's folder.
    private static string Combine(string referrer, string relative)
    {
        if (relative == null)
            return null;
        try
        {
            var resolved = new Uri(
                new Uri("pkg://package/" + Uri.EscapeDataString(referrer).Replace("%2F", "/")),
                relative
            );
            return resolved.Scheme == "pkg"
                ? Uri.UnescapeDataString(resolved.AbsolutePath).TrimStart('/')
                : null;
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    private static string Normalize(string path) => Combine("", path);

    private static XDocument Load(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            using var reader = XmlReader.Create(
                stream,
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null }
            );
            return XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private sealed record Concept(string Namespace, string Name, bool IsIfrs);
}

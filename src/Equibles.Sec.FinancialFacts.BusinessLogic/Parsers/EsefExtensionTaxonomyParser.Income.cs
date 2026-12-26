using System.Globalization;
using System.Xml.Linq;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

public static partial class EsefExtensionTaxonomyParser
{
    // One role may also present comprehensive income. Only walk profit or loss itself plus
    // the IFRS attribution and per-share lines that can sit immediately beside it.
    private static List<EsefConceptLabel> IncomeLines(
        List<(string Path, XDocument Document)> documents,
        Func<string, string, Concept> resolve,
        Dictionary<(Concept Concept, string Role), string> labels
    )
    {
        var links = documents
            .SelectMany(file =>
                file.Document.Root.Descendants(Link + "presentationLink")
                    .Select(link => (file.Path, Link: link))
            )
            .GroupBy(item => (string)item.Link.Attribute(XLink + "role"));
        List<EsefConceptLabel> found = null;
        foreach (var role in links)
        {
            if (string.IsNullOrWhiteSpace(role.Key))
                continue;
            var arcs = new List<PresentationArc>();
            foreach (var (path, link) in role)
            {
                var locators = Locators(link, path, resolve);
                foreach (var arc in link.Elements(Link + "presentationArc"))
                {
                    if (
                        (string)arc.Attribute(XLink + "arcrole")
                        != "http://www.xbrl.org/2003/arcrole/parent-child"
                    )
                        continue;
                    var parents = locators[(string)arc.Attribute(XLink + "from") ?? ""]
                        .Take(2)
                        .ToList();
                    var children = locators[(string)arc.Attribute(XLink + "to") ?? ""]
                        .Take(2)
                        .ToList();
                    if (parents.Count != 1 || children.Count != 1)
                        continue;
                    var order = decimal.TryParse(
                        (string)arc.Attribute("order") ?? "1",
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out var value
                    )
                        ? value
                        : (decimal?)null;
                    arcs.Add(
                        new PresentationArc(
                            parents[0],
                            children[0],
                            order,
                            (string)arc.Attribute("preferredLabel") ?? StandardLabelRole,
                            (string)arc.Attribute("use") == "prohibited"
                        )
                    );
                }
            }

            var prohibited = arcs.Where(a => a.Prohibited)
                .Select(a => (a.Parent, a.Child))
                .ToHashSet();
            var active = arcs.Where(a => !prohibited.Contains((a.Parent, a.Child)))
                .Distinct()
                .ToList();
            var roots = active
                .Where(a =>
                    a.Parent
                        is {
                            IsIfrs: true,
                            Name: "IncomeStatementAbstract"
                                or "StatementOfComprehensiveIncomeAbstract"
                        }
                    && a.Child is { IsIfrs: true, Name: "ProfitLossAbstract" }
                )
                .ToList();
            if (roots.Count == 0)
                continue;
            if (roots.Count != 1 || found != null)
                return [];

            var root = roots[0].Parent;
            var byParent = active.ToLookup(a => a.Parent);
            if (active.Any(a => a.Child == root))
                return [];
            var visited = new HashSet<Concept> { root };
            found = [];
            bool Visit(Concept node, int depth)
            {
                if (depth > 32)
                    return false;
                var children = byParent[node]
                    .Where(a =>
                        node != root
                        || a == roots[0]
                        || a.Child
                            is {
                                IsIfrs: true,
                                Name: "ProfitLossAttributableToOwnersOfParent"
                                    or "ProfitLossAttributableToNoncontrollingInterests"
                                    or "BasicEarningsLossPerShare"
                                    or "DilutedEarningsLossPerShare"
                            }
                    )
                    .OrderBy(a => a.Order);
                decimal? previous = null;
                foreach (var arc in children)
                {
                    var child = arc.Child;
                    if (
                        arc.Order == null
                        || arc.Order == previous
                        || !visited.Add(child)
                        || visited.Count > EsefIncomePresentation.MaxRows
                    )
                        return false;
                    previous = arc.Order;
                    found.Add(
                        new EsefConceptLabel
                        {
                            Name = child.Name,
                            Namespace = child.Namespace,
                            Label =
                                labels.GetValueOrDefault((child, arc.PreferredLabel))
                                ?? labels.GetValueOrDefault((child, StandardLabelRole)),
                        }
                    );
                    if ((node != root || arc == roots[0]) && !Visit(child, depth + 1))
                        return false;
                }
                return true;
            }
            if (!Visit(root, 0) || !visited.Contains(new Concept(null, "ProfitLoss", true)))
                return [];
        }
        return found ?? [];
    }

    private sealed record PresentationArc(
        Concept Parent,
        Concept Child,
        decimal? Order,
        string PreferredLabel,
        bool Prohibited
    );
}

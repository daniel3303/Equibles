using System.Globalization;
using System.Xml.Linq;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

public static partial class EsefExtensionTaxonomyParser
{
    // The label roles that name a concept without saying anything about its sign, best first. A
    // negated role words the line for the opposite sign ("Impairment reversal (loss)"), and the
    // stored figure keeps the sign of the XBRL fact, so that wording would reverse its meaning.
    private static readonly string[] SignNeutralRoles =
    [
        StandardLabelRole,
        "http://www.xbrl.org/2003/role/totalLabel",
        "http://www.xbrl.org/2009/role/netLabel",
        "http://www.xbrl.org/2003/role/verboseLabel",
        "http://www.xbrl.org/2003/role/terseLabel",
    ];

    private const string ParentChildArcrole = "http://www.xbrl.org/2003/arcrole/parent-child";
    private const int MaxPresentationDepth = 32;

    private static readonly Concept ProfitLoss = new(null, "ProfitLoss", true);
    private static readonly Concept ProfitLossSection = new(null, "ProfitLossAbstract", true);

    // The IFRS headings an income statement hangs from, alone or on top of comprehensive income.
    private static readonly HashSet<Concept> IncomeHeadings =
    [
        new(null, "IncomeStatementAbstract", true),
        new(null, "StatementOfComprehensiveIncomeAbstract", true),
        ProfitLossSection,
    ];

    // What an income statement states below its profit. Everything else there is comprehensive income.
    private static readonly HashSet<Concept> BelowProfitLoss =
    [
        new(null, "ProfitLossAttributableToOwnersOfParent", true),
        new(null, "ProfitLossAttributableToNoncontrollingInterests", true),
        new(null, "BasicEarningsLossPerShare", true),
        new(null, "DilutedEarningsLossPerShare", true),
    ];

    // A statement of comprehensive income of its own opens with the profit and its attribution, so the income
    // statement is the role that states the most lines. Two roles that state as many, differently, prove neither.
    private static List<EsefConceptLabel> IncomeLines(
        List<(string Path, XDocument Document)> documents,
        Func<string, string, Concept> resolve,
        Dictionary<(Concept Concept, string Role), string> labels
    )
    {
        var statements = documents
            .SelectMany(file =>
                file.Document.Root.Descendants(Link + "presentationLink")
                    .Select(link => (file.Path, Link: link))
            )
            .GroupBy(item => (string)item.Link.Attribute(XLink + "role"))
            .Where(role => !string.IsNullOrWhiteSpace(role.Key))
            .SelectMany(role =>
                IncomeSections(
                    role.SelectMany(item => PresentationArcs(item.Link, item.Path, resolve))
                        .ToList()
                )
            )
            .GroupBy(section => section.Count(row => !IsHeading(row.Concept)))
            .Where(sections => sections.Key > 1)
            .MaxBy(sections => sections.Key)
            ?.ToList();
        if (
            statements == null
            || statements.Exists(section =>
                !section
                    .Select(row => row.Concept)
                    .SequenceEqual(statements[0].Select(row => row.Concept))
            )
        )
            return [];

        return statements[0]
            .Select(row => new EsefConceptLabel
            {
                Name = row.Concept.Name,
                Namespace = row.Concept.Namespace,
                Label = SignNeutralRoles
                    .OrderByDescending(role => role == row.PreferredLabel)
                    .Select(role => labels.GetValueOrDefault((row.Concept, role)))
                    .FirstOrDefault(label => label != null),
            })
            .ToList();
    }

    private static List<PresentationArc> PresentationArcs(
        XElement link,
        string path,
        Func<string, string, Concept> resolve
    )
    {
        var locators = Locators(link, path, resolve);
        return link.Elements(Link + "presentationArc")
            .Where(arc => (string)arc.Attribute(XLink + "arcrole") == ParentChildArcrole)
            .Select(arc =>
                (
                    Arc: arc,
                    Parents: locators[(string)arc.Attribute(XLink + "from") ?? ""].Take(2).ToList(),
                    Children: locators[(string)arc.Attribute(XLink + "to") ?? ""].Take(2).ToList()
                )
            )
            .Where(ends => ends.Parents.Count == 1 && ends.Children.Count == 1)
            .Select(ends => new PresentationArc(
                ends.Parents[0],
                ends.Children[0],
                decimal.TryParse(
                    (string)ends.Arc.Attribute("order") ?? "1",
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var order
                )
                    ? order
                    : null,
                (string)ends.Arc.Attribute("preferredLabel") ?? StandardLabelRole,
                (string)ends.Arc.Attribute("use") == "prohibited"
            ))
            .ToList();
    }

    // One section per topmost income heading of a role that reaches the profit in a proven order.
    private static IEnumerable<List<PresentedRow>> IncomeSections(List<PresentationArc> arcs)
    {
        var prohibited = arcs.Where(arc => arc.Prohibited)
            .Select(arc => (arc.Parent, arc.Child))
            .ToHashSet();
        var active = arcs.Where(arc => !prohibited.Contains((arc.Parent, arc.Child)))
            .Distinct()
            .ToList();
        var children = active.ToLookup(arc => arc.Parent);
        var parents = active.ToLookup(arc => arc.Child, arc => arc.Parent);
        return active
            .Select(arc => arc.Parent)
            .Distinct()
            .Where(IncomeHeadings.Contains)
            .Where(heading => !parents[heading].Any(IncomeHeadings.Contains))
            .Select(heading => IncomeSection(heading, children))
            .Where(section => section != null);
    }

    // The rows down to the profit, all rows of an explicit profit or loss section, and the attribution and
    // per-share lines below them. Siblings given the same order keep the sequence of the package. Null where the
    // profit is never reached, or where its own order is shared and what stands above it stays unproven.
    private static List<PresentedRow> IncomeSection(
        Concept heading,
        ILookup<Concept, PresentationArc> children
    )
    {
        var rows = new List<PresentedRow>();
        var placed = new HashSet<Concept>();
        return Visit(heading, heading == ProfitLossSection, 0) && placed.Contains(ProfitLoss)
            ? rows
            : null;

        bool Visit(Concept node, bool insideProfitLoss, int depth)
        {
            if (depth > MaxPresentationDepth)
                return false;
            PresentationArc previous = null;
            foreach (var arc in children[node].OrderBy(arc => arc.Order))
            {
                var belowProfit = placed.Contains(ProfitLoss) && !insideProfitLoss;
                var profitIsTied =
                    arc.Order == previous?.Order
                    && (arc.Child == ProfitLoss || previous?.Child == ProfitLoss);
                if (!belowProfit && (arc.Order == null || profitIsTied))
                    return false;
                previous = arc;
                // Some statements open with the profit and state it again at the end, where its section closes.
                if (arc.Child == ProfitLoss && rows.TrueForAll(row => IsHeading(row.Concept)))
                    continue;
                // A concept presented again (the profit repeated under its attribution) is the same figure.
                if ((!belowProfit || BelowProfitLoss.Contains(arc.Child)) && placed.Add(arc.Child))
                    rows.Add(new PresentedRow(arc.Child, arc.PreferredLabel));
                if (
                    rows.Count > EsefIncomePresentation.MaxRows
                    || !Visit(
                        arc.Child,
                        insideProfitLoss || arc.Child == ProfitLossSection,
                        depth + 1
                    )
                )
                    return false;
            }
            return true;
        }
    }

    private static bool IsHeading(Concept concept) =>
        concept.Name.EndsWith("Abstract", StringComparison.Ordinal);

    private sealed record PresentedRow(Concept Concept, string PreferredLabel);

    private sealed record PresentationArc(
        Concept Parent,
        Concept Child,
        decimal? Order,
        string PreferredLabel,
        bool Prohibited
    );
}

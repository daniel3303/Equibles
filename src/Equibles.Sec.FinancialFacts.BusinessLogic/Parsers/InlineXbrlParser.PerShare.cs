using AngleSharp.Dom;
using Equibles.Core.Documents;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

public partial class InlineXbrlParser
{
    internal PrintedPerShareReading ObservePerShare(
        string html,
        string issuerLei,
        CancellationToken cancellationToken
    )
    {
        var document = _parser.ParseDocument(XhtmlCompatibility.ExpandEmptyElements(html));
        var contexts = BuildContextMap(document);
        var units = BuildUnitMap(document);
        var namespaces = BuildNamespaceMap(document);
        // A repeated id cannot reliably identify the unit or issuer, even if only one definition parsed.
        foreach (var id in DuplicateIds(document, UnitLocalName))
            units.Remove(id);
        foreach (var id in DuplicateIds(document, ContextLocalName))
            contexts.Remove(id);

        var observations = new PrintedPerShareReader();
        foreach (var element in FindByLocalName(document, NonFractionLocalName))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = element.GetAttribute("name")?.Split(':');
            if (
                name is not [var taxonomy, var tag]
                || !units.TryGetValue(element.GetAttribute("unitref") ?? "", out var unit)
                || !PerShareScale.Judges(taxonomy, tag, unit)
                || element.GetAttribute("xsi:nil") == "1"
                || element.GetAttribute("nil") == "1"
                || !PrintedPerShareUnitReader.Visible(element)
                || element.Descendants<IElement>().Any(PrintedPerShareUnitReader.Hidden)
                || !TryParseFact(
                    element,
                    contexts,
                    units,
                    namespaces,
                    out var fact,
                    out _,
                    readPrintedUnit: false
                )
                || !PerShareScale.Judges(fact)
                || string.IsNullOrWhiteSpace(issuerLei)
                || !issuerLei.Equals(fact.ConsolidatedLei, StringComparison.OrdinalIgnoreCase)
                || !Uri.TryCreate(fact.Namespace, UriKind.Absolute, out var ns)
                || ns.Host != "xbrl.ifrs.org"
            )
                continue;
            observations.Add(element, fact);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return observations.Finish();
    }

    private static IEnumerable<string> DuplicateIds(IDocument document, string name) =>
        FindByLocalName(document, name)
            .Select(element => element.GetAttribute("id"))
            .Where(id => id != null)
            .GroupBy(id => id)
            .Where(group => group.Skip(1).Any())
            .Select(group => group.Key);
}

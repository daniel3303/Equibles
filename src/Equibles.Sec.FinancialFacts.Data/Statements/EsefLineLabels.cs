using System.Text.RegularExpressions;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// Names for the lines of an ESEF report. A package labels the filer's own concepts, while the names of IFRS concepts
/// live in the IFRS taxonomy it only points to, so they may be missing. The label stored with a concept is no
/// substitute: it can come from another report, or from a note that uses the concept for something narrower.
/// </summary>
public static partial class EsefLineLabels
{
    // IFRS concepts wider than the template line they fill: an income total holding more than
    // revenue, and finance costs holding more than interest.
    private static readonly string[] WiderThanTheirLine =
    [
        "RevenueAndOperatingIncome",
        "FinanceCosts",
    ];

    // Element names that do not read as their standard label.
    private static readonly Dictionary<string, string> StandardLabels = new(StringComparer.Ordinal)
    {
        ["RevenueAndOperatingIncome"] = "Revenue and other operating income",
        ["ProfitLoss"] = "Profit (loss) for the year",
        ["ProfitLossAttributableToOwnersOfParent"] =
            "Profit (loss) attributable to owners of parent",
        ["ProfitLossAttributableToNoncontrollingInterests"] =
            "Profit (loss) attributable to non-controlling interests",
        ["ShareOfProfitLossOfAssociatesAndJointVenturesAccountedForUsingEquityMethod"] =
            "Share of profit (loss) of associates and joint ventures accounted for using the equity method",
        ["ImpairmentLossImpairmentGainAndReversalOfImpairmentLossDeterminedInAccordanceWithIFRS9"] =
            "Impairment loss (gain) and reversal of impairment loss under IFRS 9",
    };

    /// <summary>
    /// The label of <paramref name="line"/> for the fact it shows. The template's label stands unless the fact comes
    /// from an ESEF report and its concept is wider than that label says; then the filing's own label is used, or the
    /// concept's standard one where the package gives none or has not been read.
    /// </summary>
    public static string For(
        StatementLine line,
        FinancialFact fact,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey
    )
    {
        if (fact?.Form?.IsEsef() != true || FilerStatementLines.IsFilerLine(line))
            return line.Label;
        var wider = WiderThanTheirLine.FirstOrDefault(tag =>
            conceptIdByKey.TryGetValue((FactTaxonomy.IfrsFull, tag), out var id)
            && id == fact.FinancialConceptId
        );
        return wider == null ? line.Label : line.FiledLabel ?? OfIfrsElement(wider);
    }

    /// <summary>An IFRS element's standard label, or its name split into words.</summary>
    public static string OfIfrsElement(string tag)
    {
        if (StandardLabels.TryGetValue(tag, out var label))
            return label;
        var words = WordStart().Split(tag);
        return string.Join(
            ' ',
            words.Select(
                (word, index) =>
                    index == 0 || word.Length > 1 && word.All(c => !char.IsLower(c))
                        ? word
                        : word.ToLowerInvariant()
            )
        );
    }

    [GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])")]
    private static partial Regex WordStart();
}

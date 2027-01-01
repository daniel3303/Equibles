using System.Text.RegularExpressions;
using Equibles.Sec.Data.Models;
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

    /// <summary>True for a concept that holds more than the template line it fills says.</summary>
    public static bool IsWiderThanItsLine((FactTaxonomy Taxonomy, string Tag) concept) =>
        concept.Taxonomy == FactTaxonomy.IfrsFull && WiderThanTheirLine.Contains(concept.Tag);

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
        [
            "DepreciationAmortisationAndImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLoss"
        ] =
            "Depreciation, amortisation and impairment loss (reversal of impairment loss) recognised in profit or loss",
        ["ExpenseByNature"] = "Expenses, by nature",
        ["OtherExpenseByNature"] = "Other expenses, by nature",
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
        return wider == null ? line.Label : line.FiledLabel ?? OfElement(wider);
    }

    /// <summary>The same label for a figure no stored concept holds, by the concept its filing states it under.</summary>
    public static string For(
        StatementLine line,
        DocumentType form,
        FinancialConceptAliases.ConceptRef concept
    ) =>
        form?.IsEsef() == true && IsWiderThanItsLine((concept.Taxonomy, concept.Tag))
            ? line.FiledLabel ?? OfElement(concept.Tag)
            : line.Label;

    /// <summary>
    /// A concept with no usable label by its element name: an IFRS element's standard label, otherwise the name split
    /// into words. A filer's own concept is stored under its prefix, which is left out.
    /// </summary>
    public static string OfElement(string tag)
    {
        if (StandardLabels.TryGetValue(tag, out var label))
            return label;
        var words = WordStart().Split(tag[(tag.IndexOf(':') + 1)..]);
        var name = string.Join(
            ' ',
            words.Select(
                (word, index) =>
                    index == 0 || word.Length > 1 && word.All(c => !char.IsLower(c))
                        ? word
                        : word.ToLowerInvariant()
            )
        );
        return OppositeSign().Replace(name, "($0)");
    }

    // An element name runs the two signs of a line together ("FinanceIncomeCost"); the taxonomy's labels set the
    // second one, which a negative figure means, in brackets.
    [GeneratedRegex(
        @"\b(?:(?<=profit )loss|(?<=gains )losses|(?<=gain )loss|(?<=earnings )loss|(?<=income )(?:cost|expense)|(?<=expense )income|(?<=increase )decrease|(?<=decrease )increase|(?<=loss )reversal of impairment loss)\b",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex OppositeSign();

    [GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])")]
    private static partial Regex WordStart();
}

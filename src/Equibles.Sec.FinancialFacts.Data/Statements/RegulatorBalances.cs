using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// Balances read only from the named regulator's periodic reports. A QName in the custom
/// taxonomy alone is no proof of origin, since an unrelated extension can use the same name.
/// </summary>
public static class RegulatorBalances
{
    public const string SharesIssued = "shares-issued";
    public const string IssuedBasisNote =
        "Issued ordinary shares include treasury shares. Each count is as filed at its period end, without split adjustment. Do not compute changes or ratios across different share bases.";

    private const string Edinet = "EDINET-";
    private const string Dart = "DART-";

    // Only the two counts have the same definition. A loan, a current instalment and a
    // whole borrowing line can all occur side by side, so none can fill another's gaps.
    private static readonly (string Alias, string Tag, string Prefix)[] Lines =
    [
        (SharesIssued, "edinet:SingleClassOrdinarySharesIssued", Edinet),
        (SharesIssued, "dart:SingleClassOrdinarySharesIssued", Dart),
        ("short-term-loans-payable", "jppfs_cor:ShortTermLoansPayable", Edinet),
        (
            "current-portion-of-long-term-loans-payable",
            "jppfs_cor:CurrentPortionOfLongTermLoansPayable",
            Edinet
        ),
        ("current-portion-of-bonds", "jppfs_cor:CurrentPortionOfBonds", Edinet),
        ("commercial-paper", "jppfs_cor:CommercialPapersLiabilities", Edinet),
        ("long-term-loans-payable", "jppfs_cor:LongTermLoansPayable", Edinet),
        ("bonds-payable", "jppfs_cor:BondsPayable", Edinet),
        ("current-borrowings-excluding-bonds", "jpigp_cor:BorrowingsCLIFRS", Edinet),
        ("noncurrent-borrowings-excluding-bonds", "jpigp_cor:BorrowingsNCLIFRS", Edinet),
        ("dart-short-term-borrowings", "dart:ShortTermBorrowings", Dart),
        ("short-term-borrowings", "ifrs-full:ShorttermBorrowings", Dart),
        (
            "current-portion-of-long-term-borrowings",
            "ifrs-full:CurrentPortionOfLongtermBorrowings",
            Dart
        ),
        (
            "current-loans-received-and-current-portion-of-noncurrent-loans-received",
            "ifrs-full:CurrentLoansReceivedAndCurrentPortionOfNoncurrentLoansReceived",
            Dart
        ),
        (
            "other-current-borrowings-and-current-portion-of-other-noncurrent-borrowings",
            "ifrs-full:OtherCurrentBorrowingsAndCurrentPortionOfOtherNoncurrentBorrowings",
            Dart
        ),
        ("current-bonds-issued", "dart:CurrentBondsIssued", Dart),
        ("current-portion-of-convertible-bonds", "dart:CurrentPortionOfConvertibleBonds", Dart),
        ("current-portion-of-bond-with-warrant", "dart:CurrentPortionOfBondWithWarrant", Dart),
        ("long-term-borrowings-gross", "dart:LongTermBorrowingsGross", Dart),
        (
            "noncurrent-portion-of-noncurrent-loans-received",
            "ifrs-full:NoncurrentPortionOfNoncurrentLoansReceived",
            Dart
        ),
        (
            "noncurrent-portion-of-noncurrent-bonds-issued",
            "ifrs-full:NoncurrentPortionOfNoncurrentBondsIssued",
            Dart
        ),
    ];

    internal static IEnumerable<IGrouping<string, string>> Aliases =>
        Lines.GroupBy(line => line.Alias, line => line.Tag);

    private static readonly string[] Tags = Lines.Select(line => line.Tag).ToArray();
    private static readonly string[] Japanese = Lines
        .Where(line => line.Prefix == Edinet)
        .Select(line => line.Tag)
        .ToArray();
    private static readonly string[] Counts = Lines
        .Where(line => line.Alias == SharesIssued)
        .Select(line => line.Tag)
        .ToArray();

    // Statement lines themselves resolve through the alias catalog, which includes these
    // balances. Read their tags only once that catalog is complete.
    private static readonly Lazy<string[]> StatementTags = new(() =>
        Enum.GetValues<FinancialStatementType>()
            .SelectMany(FinancialStatementConcepts.For)
            .SelectMany(line => line.Concepts)
            .Where(c => c.Taxonomy == FactTaxonomy.IfrsFull)
            .Select(c => c.Tag)
            .Distinct()
            .ToArray()
    );

    public static bool IsIssuedCount(FactTaxonomy taxonomy, string tag) =>
        taxonomy == FactTaxonomy.Custom && Counts.Contains(tag);

    public static bool IsReserved(FactTaxonomy taxonomy, string tag) =>
        taxonomy == FactTaxonomy.Custom && Tags.Contains(tag);

    public static IQueryable<Guid> ConceptIds(IQueryable<FinancialConcept> concepts) =>
        concepts
            .Where(c => c.Taxonomy == FactTaxonomy.Custom && Tags.Contains(c.Tag))
            .Select(c => c.Id);

    // A fiscal label can cover several dates. Require independent statement evidence from
    // the same report, even when the caller loads just the count, before ranking any rows.
    public static IQueryable<Guid> AdmittedIds(
        IQueryable<FinancialFact> consolidated,
        IQueryable<FinancialConcept> concepts
    )
    {
        var ids = ConceptIds(concepts);
        var japanese = concepts
            .Where(c => c.Taxonomy == FactTaxonomy.Custom && Japanese.Contains(c.Tag))
            .Select(c => c.Id);
        var counts = concepts
            .Where(c => c.Taxonomy == FactTaxonomy.Custom && Counts.Contains(c.Tag))
            .Select(c => c.Id);
        var tags = StatementTags.Value;
        var statement = concepts
            .Where(c => c.Taxonomy == FactTaxonomy.IfrsFull && tags.Contains(c.Tag))
            .Select(c => c.Id);
        var money = consolidated.Where(f =>
            f.Source == FinancialFactSource.ExchangeDisclosure
            && statement.Contains(f.FinancialConceptId)
            && CurrencyUnits.Codes.Contains(f.Unit)
        );

        return consolidated
            .Where(f =>
                ids.Contains(f.FinancialConceptId)
                && f.Source == FinancialFactSource.ExchangeDisclosure
                && f.PeriodType == FactPeriodType.Instant
                && f.PeriodStart == f.PeriodEnd
                && f.PeriodEnd <= f.FiledDate
            )
            .Where(f =>
                japanese.Contains(f.FinancialConceptId)
                    ? f.AccessionNumber.StartsWith(Edinet)
                        && f.AccessionNumber.Length > Edinet.Length
                    : f.AccessionNumber.StartsWith(Dart) && f.AccessionNumber.Length > Dart.Length
            )
            .Where(f =>
                counts.Contains(f.FinancialConceptId)
                    ? f.Unit == "shares" && f.Value > 0 && f.Value == Math.Truncate(f.Value)
                    : f.Unit != "shares"
            )
            .Where(f =>
                money.Any(m =>
                    m.EquityIssuerId == f.EquityIssuerId
                    && m.AccessionNumber == f.AccessionNumber
                    && m.Form == f.Form
                    && m.FiledDate == f.FiledDate
                    && m.FiscalYear == f.FiscalYear
                    && m.FiscalPeriod == f.FiscalPeriod
                    && m.PeriodEnd == f.PeriodEnd
                    && (f.Unit == "shares" ? true : m.Unit == f.Unit)
                )
            )
            .Select(f => f.Id);
    }
}

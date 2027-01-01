using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.BusinessLogic;

/// <summary>An original's filings that are reconciled together.</summary>
/// <param name="Original">The original's accession, null while it is not known.</param>
/// <param name="Members">Its stored filings, the original included.</param>
/// <param name="Redirects">Amendments here that name another original's date.</param>
internal sealed record InsiderFilingFamily(
    string Original,
    List<InsiderFamilyMember> Members,
    List<InsiderFamilyRedirect> Redirects
);

/// <summary>An amendment whose trades belong to another original than the date it names.</summary>
public sealed record InsiderFamilyRedirect(string Amendment, string NamedOriginal, string Original);

/// <summary>What reconciling one family does to the stored rows.</summary>
internal sealed class InsiderFamilyChange
{
    /// <summary>The filings in filing order, originals first.</summary>
    public IReadOnlyList<InsiderFamilyMember> Members { get; init; }

    /// <summary>One for each original the filings belong to.</summary>
    public List<InsiderFamilyReconciliation> Reconciliations { get; } = [];

    public IReadOnlyList<InsiderFamilyRedirect> Redirects { get; init; }

    /// <summary>Rows inserted, the incoming filing's own among them.</summary>
    public List<InsiderTransaction> Added { get; } = [];

    /// <summary>Stored rows an amendment replaced, as they were stored.</summary>
    public List<InsiderStoredRow> Removed { get; } = [];

    /// <summary>Rows that move to their source position, which must leave the old one first.</summary>
    public List<InsiderTransaction> Renumbered { get; } = [];

    /// <summary>Every row of the family as it was stored before the change.</summary>
    public List<InsiderStoredRow> Before { get; init; }

    /// <summary>The rows each filing ends with.</summary>
    public Dictionary<InsiderFamilyMember, List<InsiderTransaction>> After { get; } = [];

    /// <summary>Rows of other filings that now count as repeats of this family's trades.</summary>
    public List<InsiderTransaction> MarkedElsewhere { get; } = [];
}

/// <summary>A stored row's values, kept because the entity is changed in place.</summary>
internal sealed record InsiderStoredRow(
    Guid Id,
    string AccessionNumber,
    int Position,
    TransactionCode Code,
    DateOnly Date,
    long Shares,
    decimal Price,
    decimal ReportedPrice,
    long SharesAfter,
    string RepeatOf,
    bool IsCountedTrade
)
{
    public static InsiderStoredRow Of(InsiderTransaction row) =>
        new(
            row.Id,
            row.AccessionNumber,
            row.TransactionOrder,
            row.TransactionCode,
            row.TransactionDate,
            row.Shares,
            row.PricePerShare,
            row.ReportedPricePerShare,
            row.SharesOwnedAfter,
            row.RepeatOfAccessionNumber,
            InsiderRepeatedReports.IsTrade(row)
                && row.RepeatOfAccessionNumber == null
                && InsiderFilingParser.IsPlausibleTransactionDate(
                    row.TransactionDate,
                    row.FilingDate
                )
        );
}

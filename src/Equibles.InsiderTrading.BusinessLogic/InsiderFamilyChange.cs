using System.Globalization;
using System.Text.Json;
using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.BusinessLogic;

/// <summary>An original's filings that are reconciled together.</summary>
/// <param name="Original">The original's accession, null while it is not known.</param>
/// <param name="Members">Its stored filings, the original included.</param>
/// <param name="Redirects">Amendments here that name another original's date.</param>
/// <param name="IsJudged">False for a filing that states too little to be paired.</param>
internal sealed record InsiderFilingFamily(
    string Original,
    List<InsiderFamilyMember> Members,
    List<InsiderFamilyRedirect> Redirects,
    bool IsJudged = true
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

    /// <summary>The same trades in the owner's other filings, as the change leaves them.</summary>
    public List<InsiderTransaction> Counterparts { get; } = [];

    /// <summary>Rows of other filings that now count as repeats of this family's trades.</summary>
    public List<InsiderTransaction> MarkedElsewhere { get; } = [];
}

/// <summary>A stored row's values, kept because the entity is changed in place.</summary>
internal sealed record InsiderStoredRow(
    Guid Id,
    Guid IssuerId,
    string AccessionNumber,
    int Position,
    InsiderSecurityKind Table,
    TransactionCode Code,
    DateOnly Date,
    AcquiredDisposed Direction,
    long Shares,
    decimal Price,
    decimal ReportedPrice,
    long SharesAfter,
    decimal? FiledShares,
    decimal? FiledSharesAfter,
    string Claim,
    string RepeatOf,
    Guid OwnerId,
    string SecurityTitle,
    OwnershipNature Ownership,
    string Nature,
    string NatureNotes,
    string BalanceNotes,
    string NoteTexts,
    bool IsReported,
    bool IsCountedTrade
)
{
    public static InsiderStoredRow Of(InsiderTransaction row) =>
        new(
            row.Id,
            row.EquityIssuerId,
            row.AccessionNumber,
            row.TransactionOrder,
            row.SecurityKind,
            row.TransactionCode,
            row.TransactionDate,
            row.AcquiredDisposed,
            row.Shares,
            row.PricePerShare,
            row.ReportedPricePerShare,
            row.SharesOwnedAfter,
            row.FiledShares,
            row.FiledSharesAfter,
            row.SupersededAccessionNumber,
            row.RepeatOfAccessionNumber,
            row.InsiderOwnerId,
            row.SecurityTitle,
            row.OwnershipNature,
            row.NatureOfOwnership,
            List((row.OwnershipNatureFootnoteIds ?? []).Order(StringComparer.Ordinal)),
            List((row.BalanceFootnoteIds ?? []).Order(StringComparer.Ordinal)),
            List(row.Notes ?? []),
            // A marker and the "No Securities Owned" row, whatever code it was stored under, stand for
            // a filing that reports nothing.
            row.TransactionCode != TransactionCode.IngestMarker
                && (row.SecurityTitle != InsiderFilingParser.NoSecuritiesTitle || row.Shares != 0),
            InsiderRepeatedReports.IsTrade(row)
                && row.RepeatOfAccessionNumber == null
                && InsiderFilingParser.IsPlausibleTransactionDate(
                    row.TransactionDate,
                    row.FilingDate
                )
        );

    /// <summary>
    /// Everything that decides where the row stands and what it counts for. The effective price is
    /// left out: it is judged against market data that moves between a dry run and the writing pass.
    /// So are the exact amounts, which every row stored before they were kept gains from its document
    /// (<see cref="FiledAmounts"/>), and whose shares they are (<see cref="Holding"/>).
    /// </summary>
    public string Identity =>
        FormattableString.Invariant(
            $"{AccessionNumber}|{Position}|{IssuerId:N}|{(int)Table}|{(int)Code}|{Date:yyyy-MM-dd}|{(int)Direction}|{Shares}|{ReportedPrice:0.##########}|{SharesAfter}|{Claim}|{RepeatOf}|{(IsCountedTrade ? 1 : 0)}"
        );

    /// <summary>
    /// Whose shares the row counts and of which class: the owner, the security, direct or indirect, the
    /// holder as filed, and the footnotes cited on the holder and the balance with their texts, since
    /// "See footnote" names a holder in the note alone. A list, as any of it can hold any character.
    /// </summary>
    public string Holding =>
        List([
            AccessionNumber,
            Position.ToString(CultureInfo.InvariantCulture),
            OwnerId.ToString("N"),
            SecurityTitle,
            Ownership.ToString(),
            Nature,
            NatureNotes,
            BalanceNotes,
            NoteTexts,
        ]);

    /// <summary>
    /// Whether the row now counts for another holding than it was known to. A holder or footnote that
    /// was not read before is only filled in, as by every re-read.
    /// </summary>
    public bool ContradictsHoldingOf(InsiderStoredRow before) =>
        before.OwnerId != OwnerId
        || before.SecurityTitle != SecurityTitle
        || before.Ownership != Ownership
        || (!string.IsNullOrEmpty(before.Nature) && before.Nature != Nature)
        || (before.NatureNotes != NoNotes && before.NatureNotes != NatureNotes)
        || (before.BalanceNotes != NoNotes && before.BalanceNotes != BalanceNotes);

    private static readonly string NoNotes = List([]);

    private static string List(IEnumerable<string> values) => JsonSerializer.Serialize(values);

    /// <summary>The amounts exactly as filed, a missing one left blank.</summary>
    public string FiledAmounts =>
        FormattableString.Invariant(
            $"{AccessionNumber}|{Position}|{Exact(FiledShares)}|{Exact(FiledSharesAfter)}"
        );

    /// <summary>Whether an exact amount known before is another one, or none, now.</summary>
    public bool ContradictsAmountsOf(InsiderStoredRow before) =>
        (before.FiledShares != null && before.FiledShares != FiledShares)
        || (before.FiledSharesAfter != null && before.FiledSharesAfter != FiledSharesAfter);

    // The database keeps trailing zeros, which are no other amount.
    private static string Exact(decimal? amount) =>
        amount?.ToString("0.############################", CultureInfo.InvariantCulture);
}

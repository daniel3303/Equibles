using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Equibles.Core.Extensions;
using Equibles.InsiderTrading.Data.Extensions;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;

namespace Equibles.InsiderTrading.BusinessLogic.Models;

/// <summary>Why the re-read adds, removes or withholds a row.</summary>
public enum InsiderRepairCause
{
    /// <summary>The trade's date carries a time zone, which was refused before.</summary>
    ZonedDate,

    /// <summary>An amendment had deleted a trade it did not restate.</summary>
    PartialAmendment,

    /// <summary>An amendment restates the row, and the pair had not been reconciled.</summary>
    RestatedByAmendment,

    /// <summary>The same trade is already reported by another filing.</summary>
    RepeatedReport,

    Other,
}

/// <summary>One row the re-read changes, by its source identity.</summary>
public sealed record InsiderRepairRow(
    string AccessionNumber,
    int Position,
    TransactionCode Code,
    DateOnly Date,
    long Shares,
    decimal Price,
    long SharesAfter,
    InsiderRepairCause Cause,
    string RepeatOf = null
);

/// <summary>
/// A stored row whose issuer, table, code, day, position, original, known amount or holding changes.
/// </summary>
public sealed record InsiderRepairCorrection(string Before, string After);

/// <summary>
/// An original row replaced for another reason than the same trade or the same holder; the amended row
/// is null for a holding.
/// </summary>
public sealed record InsiderRepairReplacement(
    InsiderReplacementRule Rule,
    InsiderRepairRow Original,
    InsiderRepairRow Amended
);

/// <summary>
/// One holding whose exact amounts now prove the order its filing lists the trades in, which closes it
/// at another trade than the last day's.
/// </summary>
public sealed record InsiderRepairOrder(
    string AccessionNumber,
    string Security,
    string Holder,
    long ClosingByDay,
    long ClosingAsListed
);

/// <summary>What the re-read changes in one original report and its amendments.</summary>
public sealed class InsiderFamilyRepair
{
    /// <summary>The accession number of the family's first stored filing, which names it.</summary>
    public string Family { get; init; }

    public Guid IssuerId { get; init; }
    public int Year { get; init; }
    public List<InsiderRepairRow> Added { get; init; } = [];
    public List<InsiderRepairRow> Removed { get; init; } = [];

    /// <summary>Stored trades that stop counting, and ones that count again.</summary>
    public List<InsiderRepairRow> Withheld { get; init; } = [];
    public List<InsiderRepairRow> Released { get; init; } = [];

    /// <summary>Stored rows that stay and change in what tells them from others.</summary>
    public List<InsiderRepairCorrection> Corrected { get; init; } = [];

    /// <summary>Holdings read in the form's order from now on. No row changes, but a balance does.</summary>
    public List<InsiderRepairOrder> Reordered { get; init; } = [];

    /// <summary>
    /// Stored rows that gain the exact amounts their document states and had none. Told only, like the
    /// footnotes and the other values every re-read brings up to date: what it alters is in
    /// <see cref="Reordered"/>.
    /// </summary>
    public int RowsGainingFiledAmounts { get; init; }

    /// <summary>Every amended trade that no original could be told for, stored but never counted.</summary>
    public List<InsiderRepairRow> Unresolved { get; init; } = [];

    /// <summary>
    /// Trades corrected in their day, code or another part of the key, trades folded into one holder's,
    /// and holdings dropped for another reason than their holder being listed again.
    /// </summary>
    public List<InsiderRepairReplacement> Replacements { get; init; } = [];

    /// <summary>Holdings that stay although an amendment lists that security for other holders.</summary>
    public List<InsiderRepairRow> HoldingsKept { get; init; } = [];

    /// <summary>Amendments moved to the original their trades restate.</summary>
    public List<InsiderFamilyRedirect> Redirects { get; init; } = [];

    /// <summary>Amendments that report no trade although trades of the original stay.</summary>
    public int HoldingsOnlyAmendments { get; init; }

    /// <summary>Those among them with remarks or footnotes, which may withdraw a trade in words.</summary>
    public int HoldingsOnlyAmendmentsWithNotes { get; init; }

    public long SharesBoughtChange { get; init; }
    public long SharesSoldChange { get; init; }
    public decimal ValueBoughtChange { get; init; }
    public decimal ValueSoldChange { get; init; }

    public bool ChangesRows =>
        Added.Count
            + Removed.Count
            + Withheld.Count
            + Released.Count
            + Corrected.Count
            + Reordered.Count
        > 0;

    /// <summary>It changes rows, or a person should read how its amendment was paired.</summary>
    public bool NeedsALook =>
        ChangesRows
        || Unresolved.Count
            + Replacements.Count
            + HoldingsKept.Count
            + Redirects.Count
            + HoldingsOnlyAmendmentsWithNotes
            > 0;

    /// <summary>
    /// A fingerprint of every row of these filings before and after, with whether it counts and whose
    /// shares of which class it counts, of who signed them, of the notes that name their holders, of the
    /// same trades in the owner's other filings, and of the totals. The writing pass does what a dry
    /// run showed only when all of it is the same: an unchanged list of rows to add can still count
    /// differently once another filing reports one of them, and the same numbers can belong to
    /// another holder.
    /// </summary>
    public string Digest { get; init; }

    /// <summary>
    /// Whether any reported row comes, goes, or changes in identity, in counting or in its holding.
    /// </summary>
    internal static bool ChangesRowsOf(InsiderFamilyChange change)
    {
        if (!Identities(change.Before).SequenceEqual(Identities(RowsAfter(change))))
            return true;
        var before = change.Before.ToDictionary(row => row.Id);
        return RowsAfter(change)
            .Any(row =>
                row.IsReported
                && before.TryGetValue(row.Id, out var was)
                && row.ContradictsHoldingOf(was)
            );
    }

    private static IEnumerable<InsiderStoredRow> RowsAfter(InsiderFamilyChange change) =>
        change.After.Values.SelectMany(rows => rows).Select(InsiderStoredRow.Of);

    private static IEnumerable<string> Identities(IEnumerable<InsiderStoredRow> rows) =>
        rows.Where(row => row.IsReported).Select(row => row.Identity).Order(StringComparer.Ordinal);

    private static IEnumerable<string> FiledAmounts(IEnumerable<InsiderStoredRow> rows) =>
        rows.Where(row => row.IsReported)
            .Select(row => row.FiledAmounts)
            .Order(StringComparer.Ordinal);

    private static IEnumerable<string> Holdings(IEnumerable<InsiderStoredRow> rows) =>
        rows.Where(row => row.IsReported).Select(row => row.Holding).Order(StringComparer.Ordinal);

    // The quarter-end count tells joint owners by these, and no row names any but the first.
    private static IEnumerable<string> Signers(InsiderFamilyChange change) =>
        change
            .Members.Where(member => member.Root != null)
            .SelectMany(member =>
                InsiderFilingParser
                    .ParseReportingOwners(member.Root)
                    .Select(owner => $"{member.AccessionNumber}|{owner.Cik}|{owner.Name}")
            )
            .Order(StringComparer.Ordinal);

    // The holding notes each filing would store, by id. One that no row cites can still define the short
    // name a cited one uses, and so decide which holder that names. Other notes are not among them.
    private static IEnumerable<string> HoldingNotes(InsiderFamilyChange change) =>
        change
            .Members.Where(member => member.Root != null)
            .SelectMany(member =>
                InsiderFilingParser
                    .ParseHoldingNotes(member.Root)
                    .Select(note =>
                        JsonSerializer.Serialize(
                            new[] { member.AccessionNumber, note.Key, note.Value }
                        )
                    )
            )
            .Order(StringComparer.Ordinal);

    private static string DigestOf(InsiderFamilyChange change, IEnumerable<string> totals)
    {
        var counterparts = change.Counterparts.Select(InsiderStoredRow.Of).ToList();
        var lines = Identities(change.Before)
            .Select(row => "<" + row)
            .Concat(Identities(RowsAfter(change)).Select(row => ">" + row))
            .Concat(Identities(counterparts).Select(row => "=" + row))
            .Concat(Holdings(change.Before).Select(row => "<holding " + row))
            .Concat(Holdings(RowsAfter(change)).Select(row => ">holding " + row))
            .Concat(Holdings(counterparts).Select(row => "=holding " + row))
            .Concat(Signers(change).Select(signer => "signed " + signer))
            .Concat(HoldingNotes(change).Select(note => "noted " + note))
            .Concat(FiledAmounts(change.Before).Select(row => "<amounts " + row))
            .Concat(FiledAmounts(RowsAfter(change)).Select(row => ">amounts " + row))
            .Concat(totals);
        return Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines)))
        );
    }

    internal static InsiderFamilyRepair Of(InsiderFamilyChange change)
    {
        var members = change.Members.ToDictionary(member => member.AccessionNumber);
        var hasAmendment = change.Members.Any(member => member.IsAmendment);
        var zoned = change
            .Members.Where(member => member.Root != null)
            .SelectMany(member =>
                InsiderFilingParser
                    .SourceTrades(member.Root)
                    .Where(trade => XmlCalendarDate.WithoutZone(trade.Date) != trade.Date?.Trim())
                    .Select(trade => (member.AccessionNumber, trade.Position))
            )
            .ToHashSet();
        var before = change.Before.ToDictionary(row => row.Id);
        var after = change
            .After.SelectMany(member => member.Value)
            .Where(row => InsiderStoredRow.Of(row).IsReported)
            .ToList();
        var addedIds = change.Added.Select(row => row.Id).ToHashSet();

        InsiderRepairCause CauseOfAddition(InsiderTransaction row) =>
            zoned.Contains((row.AccessionNumber, row.TransactionOrder))
                ? InsiderRepairCause.ZonedDate
            : hasAmendment ? InsiderRepairCause.PartialAmendment
            : InsiderRepairCause.Other;

        var withheld = new List<InsiderRepairRow>();
        var released = new List<InsiderRepairRow>();
        var corrected = new List<InsiderRepairCorrection>();
        var gaining = new HashSet<Guid>();
        foreach (var row in after.Where(row => before.ContainsKey(row.Id)))
        {
            var was = before[row.Id];
            if (was.RepeatOf == null && row.RepeatOfAccessionNumber != null)
                withheld.Add(
                    Row(
                        row,
                        members.ContainsKey(row.RepeatOfAccessionNumber)
                            ? InsiderRepairCause.RestatedByAmendment
                            : InsiderRepairCause.RepeatedReport
                    )
                );
            else if (was.RepeatOf != null && row.RepeatOfAccessionNumber == null)
                released.Add(Row(row, InsiderRepairCause.RestatedByAmendment));

            var now = InsiderStoredRow.Of(row);
            var sameCounting = now with
            {
                RepeatOf = was.RepeatOf,
                IsCountedTrade = was.IsCountedTrade,
            };
            var contradicts = now.ContradictsAmountsOf(was) || now.ContradictsHoldingOf(was);
            if (
                now.IsReported
                && (
                    sameCounting.Identity != was.Identity
                    || contradicts
                    // Another filing is now the one it repeats.
                    || (
                        was.RepeatOf != null && now.RepeatOf != null && was.RepeatOf != now.RepeatOf
                    )
                )
            )
                corrected.Add(
                    contradicts
                        ? new InsiderRepairCorrection(
                            $"{was.Identity} as filed {was.FiledAmounts} {was.Holding}",
                            $"{now.Identity} as filed {now.FiledAmounts} {now.Holding}"
                        )
                        : new InsiderRepairCorrection(was.Identity, now.Identity)
                );
            if (
                now.IsReported
                && (
                    (was.FiledShares == null && now.FiledShares != null)
                    || (was.FiledSharesAfter == null && now.FiledSharesAfter != null)
                )
            )
                gaining.Add(row.Id);
        }
        withheld.AddRange(
            change.MarkedElsewhere.Select(row => Row(row, InsiderRepairCause.RepeatedReport))
        );

        var counted = change
            .Before.Where(row => row.IsCountedTrade)
            .Select(row => (row.Code, Shares: -row.Shares, Price: row.ReportedPrice))
            .Concat(
                after
                    .Select(InsiderStoredRow.Of)
                    .Where(row => row.IsCountedTrade)
                    .Select(row => (row.Code, row.Shares, Price: row.ReportedPrice))
            )
            .Concat(
                change.MarkedElsewhere.Select(row =>
                    (
                        Code: row.TransactionCode,
                        Shares: -row.Shares,
                        Price: row.ReportedPricePerShare
                    )
                )
            )
            .ToList();
        long Shares(TransactionCode code) =>
            counted.Where(row => row.Code == code).Sum(row => row.Shares);
        decimal Value(TransactionCode code) =>
            counted.Where(row => row.Code == code).Sum(row => row.Shares * row.Price);

        var holdingsOnly = change
            .Members.Where(member =>
                member.IsAmendment
                && member.Root != null
                && !InsiderFilingParser.SourceTrades(member.Root).Any()
                && after.Any(row =>
                    InsiderRepeatedReports.IsTrade(row) && !members[row.AccessionNumber].IsAmendment
                )
            )
            .ToList();
        var first = change.Members[0];
        // Every code that counts, by shares and filed value, not the two the report names alone.
        var totals = counted
            .GroupBy(row => row.Code)
            .OrderBy(code => code.Key)
            .Select(code =>
                FormattableString.Invariant(
                    $"{(int)code.Key}:{code.Sum(row => row.Shares)}:{code.Sum(row => row.Shares * row.Price):0.##########}"
                )
            );
        return new InsiderFamilyRepair
        {
            Family = first.AccessionNumber,
            IssuerId = first.IssuerId,
            Year = first.FilingDate.Year,
            Added = after
                .Where(row => addedIds.Contains(row.Id))
                .Select(row => Row(row, CauseOfAddition(row)))
                .ToList(),
            Removed = change
                .Removed.Select(row => new InsiderRepairRow(
                    row.AccessionNumber,
                    row.Position,
                    row.Code,
                    row.Date,
                    row.Shares,
                    row.ReportedPrice,
                    row.SharesAfter,
                    InsiderRepairCause.RestatedByAmendment
                ))
                .ToList(),
            Digest = DigestOf(change, totals),
            Corrected = corrected,
            Reordered = change.After.Values.SelectMany(rows => Reordered(rows, gaining)).ToList(),
            RowsGainingFiledAmounts = gaining.Count,
            Withheld = withheld,
            Released = released,
            Unresolved = change
                .Reconciliations.SelectMany(family => family.Unresolved)
                .Select(Restated)
                .ToList(),
            Replacements = change
                .Reconciliations.SelectMany(family => family.Replacements)
                .Where(replacement =>
                    replacement.Rule
                        is not (
                            InsiderReplacementRule.SameTrade
                            or InsiderReplacementRule.SameHolder
                        )
                )
                .Select(replacement => new InsiderRepairReplacement(
                    replacement.Rule,
                    Restated(replacement.Original),
                    replacement.Amended == null ? null : Restated(replacement.Amended)
                ))
                .ToList(),
            HoldingsKept = change
                .Reconciliations.SelectMany(family => family.HoldingsKept)
                .Select(Restated)
                .ToList(),
            Redirects = change.Redirects.ToList(),
            HoldingsOnlyAmendments = holdingsOnly.Count,
            HoldingsOnlyAmendmentsWithNotes = holdingsOnly.Count(member =>
                !string.IsNullOrWhiteSpace(member.Root.Element("remarks")?.Value)
                || member.Root.Element("footnotes")?.HasElements == true
            ),
            SharesBoughtChange = Shares(TransactionCode.Purchase),
            SharesSoldChange = Shares(TransactionCode.Sale),
            ValueBoughtChange = Value(TransactionCode.Purchase),
            ValueSoldChange = Value(TransactionCode.Sale),
        };

        // Of the rows a position read sees. Every trade of a holding has to prove its order, so the
        // order is new where one of them just gained its amounts.
        IEnumerable<InsiderRepairOrder> Reordered(
            List<InsiderTransaction> rows,
            HashSet<Guid> gaining
        ) =>
            InsiderPositionBalances
                .ReadAsListed(
                    rows.Where(row =>
                        row.SecurityKind == InsiderSecurityKind.NonDerivative
                        && InsiderStoredRow.Of(row).IsReported
                        && InsiderFilingParser.IsPlausibleTransactionDate(
                            row.TransactionDate,
                            row.FilingDate
                        )
                        && !(
                            row.RepeatOfAccessionNumber != null
                            && members.ContainsKey(row.RepeatOfAccessionNumber)
                        )
                    )
                )
                .Where(order => order.Exists(row => gaining.Contains(row.Id)))
                .Select(order =>
                    order.Where(row => row.TransactionCode != TransactionCode.Holding).ToList()
                )
                .Select(trades => new InsiderRepairOrder(
                    trades[0].AccessionNumber,
                    trades[0].SecurityTitle,
                    trades[0].NatureOfOwnership,
                    trades.OrderOldestFirst().Last().SharesOwnedAfter,
                    trades[^1].SharesOwnedAfter
                ));

        static InsiderRepairRow Restated(InsiderTransaction row) =>
            Row(row, InsiderRepairCause.RestatedByAmendment);

        static InsiderRepairRow Row(InsiderTransaction row, InsiderRepairCause cause) =>
            new(
                row.AccessionNumber,
                row.TransactionOrder,
                row.TransactionCode,
                row.TransactionDate,
                row.Shares,
                row.ReportedPricePerShare,
                row.SharesOwnedAfter,
                cause,
                row.RepeatOfAccessionNumber
            );
    }
}

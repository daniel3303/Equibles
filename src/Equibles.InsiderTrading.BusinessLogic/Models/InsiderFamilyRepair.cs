using System.Security.Cryptography;
using System.Text;
using Equibles.Core.Extensions;
using Equibles.InsiderTrading.Data.Models;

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
    InsiderRepairCause Cause
)
{
    internal string Identity =>
        FormattableString.Invariant(
            $"{AccessionNumber}|{Position}|{(int)Code}|{Date:yyyy-MM-dd}|{Shares}|{Price:0.####}|{SharesAfter}"
        );
}

/// <summary>
/// An original row replaced for another reason than the same trade or the same holder; the amended row
/// is null for a holding.
/// </summary>
public sealed record InsiderRepairReplacement(
    InsiderReplacementRule Rule,
    InsiderRepairRow Original,
    InsiderRepairRow Amended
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

    public bool ChangesRows => Added.Count + Removed.Count + Withheld.Count + Released.Count > 0;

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
    /// A fingerprint of every row changed, each counted as often as it occurs, so the writing pass
    /// can tell whether it is about to do what the dry run showed.
    /// </summary>
    public string Digest
    {
        get
        {
            var lines = Added
                .Select(row => "+" + row.Identity)
                .Concat(Removed.Select(row => "-" + row.Identity))
                .Concat(Withheld.Select(row => "<" + row.Identity))
                .Concat(Released.Select(row => ">" + row.Identity))
                .Order(StringComparer.Ordinal);
            return Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines)))
            );
        }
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
            .Where(row => row.TransactionCode != TransactionCode.IngestMarker)
            .ToList();
        var addedIds = change.Added.Select(row => row.Id).ToHashSet();

        InsiderRepairCause CauseOfAddition(InsiderTransaction row) =>
            zoned.Contains((row.AccessionNumber, row.TransactionOrder))
                ? InsiderRepairCause.ZonedDate
            : hasAmendment ? InsiderRepairCause.PartialAmendment
            : InsiderRepairCause.Other;

        var withheld = new List<InsiderRepairRow>();
        var released = new List<InsiderRepairRow>();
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
                cause
            );
    }
}

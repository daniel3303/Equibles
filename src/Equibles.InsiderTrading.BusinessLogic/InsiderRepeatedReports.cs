using System.Globalization;
using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.BusinessLogic;

/// <summary>
/// Finds trades one reporting owner reported in more than one filing at the same issuer, and marks
/// each later report with <see cref="InsiderTransaction.RepeatOfAccessionNumber"/>, so a trade is
/// counted once. EDGAR holds every one of these filings, so nothing is deleted. Seen on EDGAR: a
/// Form 4 submitted twice minutes apart, a group of more than ten reporting owners split across
/// accessions under the same lead owner, a later Form 4 that lists the owner's earlier trades
/// again, and an amendment whose stated original date names no stored filing.
/// </summary>
/// <remarks>
/// A trade's identity is its security, day, code, shares, as-filed price, balance after the trade
/// and ownership (direct or indirect, with the filed vehicle text). Two rules decide a repeat,
/// both only between filings of the same lead reporting owner:
/// <list type="bullet">
/// <item>A whole filing repeats an earlier one when every trade row matches, footnote texts
/// included. Indirect rows only repeat this way: one owner's trusts can hold identical balances
/// and trade identical lots (one filing per trust), and "See Footnotes" vehicles differ only in
/// their footnotes.</item>
/// <item>A direct row repeats an earlier filing's direct row on its own, footnotes aside: one
/// person's own balance after the trade pins the trade, so a later filing that re-lists it is the
/// same trade. Each earlier row absorbs at most one repeat from a filing.</item>
/// </list>
/// Filings of one family, an original and its amendments, are already reconciled row by row
/// (<see cref="InsiderFamilyReconciliation"/>): equal rows left there are separate trades, such as two
/// identical lots of which the amendment restated one. Only a direct row that differs from the
/// other in the direction alone is still a repeat inside a family.
/// The earliest-filed report stays (filing date, then accession number), whichever arrives first.
/// Marks are only ever added: a later supersession that removes the earlier report leaves its
/// repeats hidden, as the amendment now carries the trade.
/// </remarks>
public static class InsiderRepeatedReports
{
    /// <summary>
    /// Marks the repeats among one owner's trade rows at one issuer. Pass every trade row (not
    /// holdings or ingest markers) of each filing involved, already-marked rows included; rows of
    /// other owners or issuers are never compared. Returns the rows newly marked.
    /// </summary>
    public static List<InsiderTransaction> Mark(IEnumerable<InsiderTransaction> rows)
    {
        var marked = new List<InsiderTransaction>();
        var groups = rows.Where(IsTrade)
            .GroupBy(row => (row.EquityIssuerId, row.InsiderOwnerId))
            .ToList();
        foreach (var group in groups)
            marked.AddRange(MarkOwner(group));
        return marked;
    }

    public static bool IsTrade(InsiderTransaction row) =>
        row.TransactionCode != TransactionCode.Holding
        && row.TransactionCode != TransactionCode.IngestMarker
        && !string.IsNullOrEmpty(row.AccessionNumber);

    private static List<InsiderTransaction> MarkOwner(IEnumerable<InsiderTransaction> rows)
    {
        var filings = rows.GroupBy(row => row.AccessionNumber)
            .Select(filing => new Filing(filing.Key, filing.ToList()))
            .OrderBy(filing => filing.FilingDate)
            .ThenBy(filing => filing.Accession, StringComparer.Ordinal)
            .ToList();
        var marked = new List<InsiderTransaction>();
        for (var index = 1; index < filings.Count; index++)
        {
            var later = filings[index];
            var earlier = filings.Take(index).ToList();

            // A report whose every row is itself a repeat anchors nothing: its own anchor may be
            // an original that the later filing, an amendment, has just superseded, and the
            // amendment must stay counted.
            var sameFiling = earlier.FirstOrDefault(filing =>
                filing.Family != later.Family
                && filing.Section == later.Section
                && filing.Rows.Any(row => row.RepeatOfAccessionNumber == null)
            );
            if (sameFiling != null)
            {
                foreach (var row in later.Rows.Where(row => row.RepeatOfAccessionNumber == null))
                {
                    row.RepeatOfAccessionNumber = sameFiling.Accession;
                    marked.Add(row);
                }
                continue;
            }

            // Each earlier direct row still counted can absorb one repeat from this filing.
            var available = earlier
                .SelectMany(filing =>
                    filing
                        .Rows.Where(row =>
                            row.RepeatOfAccessionNumber == null
                            && row.OwnershipNature == OwnershipNature.Direct
                        )
                        .Select(row => (Key: TradeKey(row), Filing: filing, row.AcquiredDisposed))
                )
                .ToList();
            int Match(InsiderTransaction row)
            {
                var key = TradeKey(row);
                return available.FindIndex(entry =>
                    entry.Key == key
                    && (
                        entry.Filing.Family != later.Family
                        || entry.AcquiredDisposed != row.AcquiredDisposed
                    )
                );
            }

            foreach (
                var row in later
                    .Rows.Where(row =>
                        row.RepeatOfAccessionNumber == null
                        && row.OwnershipNature == OwnershipNature.Direct
                    )
                    .OrderBy(row => row.TransactionOrder)
            )
            {
                var match = Match(row);
                if (match < 0)
                    continue;
                row.RepeatOfAccessionNumber = available[match].Filing.Accession;
                available.RemoveAt(match);
                marked.Add(row);
            }
        }
        return marked;
    }

    // The trade a row reports, as filed. Acquired/disposed is left out: the code and the balance
    // after already fix the direction, and filers amend a mistyped one without changing the trade.
    internal static string TradeKey(InsiderTransaction row) =>
        string.Join(
            '\u001f',
            (int)row.SecurityKind,
            row.SecurityTitle?.Trim() ?? string.Empty,
            row.TransactionDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            (int)row.TransactionCode,
            row.Shares.ToString(CultureInfo.InvariantCulture),
            Normalize(row.ReportedPricePerShare).ToString(CultureInfo.InvariantCulture),
            row.SharesOwnedAfter.ToString(CultureInfo.InvariantCulture),
            (int)row.OwnershipNature,
            row.NatureOfOwnership?.Trim() ?? string.Empty
        );

    // "37.13" and "37.130" are one price; dividing by this one drops the trailing zeros.
    private static decimal Normalize(decimal value) => value / 1.0000000000000000000000000000m;

    private sealed class Filing
    {
        public Filing(string accession, List<InsiderTransaction> rows)
        {
            Accession = accession;
            Rows = rows;
            FilingDate = rows.Min(row => row.FilingDate);
            Family =
                rows.Select(row => row.SupersededAccessionNumber).FirstOrDefault(a => a != null)
                ?? accession;
            Section = string.Join(
                '\u001d',
                rows.Select(row =>
                        TradeKey(row)
                        + '\u001e'
                        + string.Join('\u001e', (row.Notes ?? []).Select(CollapseSpace))
                    )
                    .OrderBy(key => key, StringComparer.Ordinal)
            );
        }

        public string Accession { get; }
        public List<InsiderTransaction> Rows { get; }
        public DateOnly FilingDate { get; }

        // The original's accession, which an amendment claims.
        public string Family { get; }

        // Every trade row with its footnote texts, order-free: equal sections are one report.
        public string Section { get; }

        // The accessions of one split report can wrap a footnote's lines differently.
        private static string CollapseSpace(string note) =>
            string.Join(
                ' ',
                (note ?? string.Empty).Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
            );
    }
}

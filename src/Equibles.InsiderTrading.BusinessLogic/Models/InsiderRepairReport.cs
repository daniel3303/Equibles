using System.Text;

namespace Equibles.InsiderTrading.BusinessLogic.Models;

/// <summary>The outcome of a dry run over the stored ownership filings.</summary>
public sealed class InsiderRepairReport
{
    private readonly SortedDictionary<(int Year, InsiderRepairCause Cause), int[]> _rows = [];
    private readonly SortedDictionary<int, decimal[]> _totals = [];

    public int FilingsRead { get; internal set; }
    public int FamiliesWithAmendments { get; internal set; }

    /// <summary>Filings with stored XML and no row, which normal ingestion has to bring back.</summary>
    public int RowlessFilings { get; internal set; }

    /// <summary>The rows those filings' documents report.</summary>
    public int RowlessSourceRows { get; internal set; }

    public int UnreadableDocuments { get; internal set; }

    /// <summary>Filings whose stored rows do not all match their document: none is added to them.</summary>
    public int UnmatchedFilings { get; internal set; }

    public int TradesWithoutUsableDate { get; internal set; }
    public int Failed { get; internal set; }

    public int FamiliesChanged { get; private set; }
    public int FilingsChanged { get; private set; }
    public int RowsAdded { get; private set; }
    public int RowsRemoved { get; private set; }
    public int TradesWithheld { get; private set; }
    public int TradesReleased { get; private set; }
    public int RowsCorrected { get; private set; }
    public int HoldingsReordered { get; private set; }

    /// <summary>Rows that only gain the exact amounts their document states, in any family.</summary>
    public int RowsGainingFiledAmounts { get; private set; }
    public int UnresolvedTrades { get; private set; }
    public int HoldingsKept { get; private set; }
    public int Redirects { get; private set; }

    /// <summary>Replaced rows by rule, the plain restatements left out.</summary>
    public SortedDictionary<InsiderReplacementRule, int> Replacements { get; } = [];

    public int HoldingsOnlyAmendments { get; private set; }
    public int HoldingsOnlyAmendmentsWithNotes { get; private set; }

    internal void Add(InsiderFamilyRepair repair)
    {
        RowsGainingFiledAmounts += repair.RowsGainingFiledAmounts;
        UnresolvedTrades += repair.Unresolved.Count;
        HoldingsKept += repair.HoldingsKept.Count;
        Redirects += repair.Redirects.Count;
        foreach (var replacement in repair.Replacements)
            Replacements[replacement.Rule] = Replacements.GetValueOrDefault(replacement.Rule) + 1;
        HoldingsOnlyAmendments += repair.HoldingsOnlyAmendments;
        HoldingsOnlyAmendmentsWithNotes += repair.HoldingsOnlyAmendmentsWithNotes;
        if (!repair.ChangesRows)
            return;

        FamiliesChanged++;
        FilingsChanged += repair
            .Added.Concat(repair.Removed)
            .Concat(repair.Withheld)
            .Concat(repair.Released)
            .Select(row => row.AccessionNumber)
            // A correction is stated by the row's identity, which starts with its accession.
            .Concat(repair.Corrected.Select(row => row.Before.Split('|')[0]))
            .Concat(repair.Reordered.Select(holding => holding.AccessionNumber))
            .Distinct()
            .Count();
        RowsAdded += repair.Added.Count;
        RowsRemoved += repair.Removed.Count;
        TradesWithheld += repair.Withheld.Count;
        TradesReleased += repair.Released.Count;
        RowsCorrected += repair.Corrected.Count;
        HoldingsReordered += repair.Reordered.Count;
        Count(repair.Added, 0);
        Count(repair.Removed, 1);
        Count(repair.Withheld, 2);
        Count(repair.Released, 3);
        if (!_totals.TryGetValue(repair.Year, out var totals))
            _totals[repair.Year] = totals = new decimal[4];
        totals[0] += repair.SharesBoughtChange;
        totals[1] += repair.ValueBoughtChange;
        totals[2] += repair.SharesSoldChange;
        totals[3] += repair.ValueSoldChange;

        void Count(List<InsiderRepairRow> rows, int column)
        {
            foreach (var row in rows)
            {
                var key = (repair.Year, row.Cause);
                if (!_rows.TryGetValue(key, out var counts))
                    _rows[key] = counts = new int[4];
                counts[column]++;
            }
        }
    }

    public override string ToString()
    {
        var text = new StringBuilder();
        void Line(FormattableString line) => text.AppendLine(FormattableString.Invariant(line));
        Line(
            $"Filings read: {FilingsRead:N0}; families with amendments: {FamiliesWithAmendments:N0}"
        );
        Line(
            $"Without a stored row: {RowlessFilings:N0} filings reporting {RowlessSourceRows:N0} rows (normal ingestion brings them back)"
        );
        Line(
            $"Unreadable documents: {UnreadableDocuments:N0}; filings whose rows do not all match their document: {UnmatchedFilings:N0}; trades without a usable date: {TradesWithoutUsableDate:N0}; failed: {Failed:N0}"
        );
        Line(
            $"Changed: {FamiliesChanged:N0} families, {FilingsChanged:N0} filings; rows added {RowsAdded:N0}, removed {RowsRemoved:N0}; trades withheld {TradesWithheld:N0}, released {TradesReleased:N0}; rows corrected in place {RowsCorrected:N0}; holdings read in the form's order {HoldingsReordered:N0}"
        );
        Line($"Stored rows that gain their exact filed amounts: {RowsGainingFiledAmounts:N0}");
        Line(
            $"Unresolved amended trades: {UnresolvedTrades:N0}; amendments moved to the original their trades restate: {Redirects:N0}; holdings kept beside other holders' restated ones: {HoldingsKept:N0}"
        );
        foreach (var (rule, count) in Replacements)
            Line($"Replaced by rule {rule}: {count:N0}");
        Line(
            $"Holdings-only amendments beside kept trades: {HoldingsOnlyAmendments:N0}, with remarks or footnotes: {HoldingsOnlyAmendmentsWithNotes:N0}"
        );
        text.AppendLine().AppendLine("Year | Cause | Added | Removed | Withheld | Released");
        foreach (var ((year, cause), counts) in _rows)
            Line(
                $"{year} | {cause} | {counts[0]:N0} | {counts[1]:N0} | {counts[2]:N0} | {counts[3]:N0}"
            );
        text.AppendLine()
            .AppendLine("Year | Shares bought | Value bought | Shares sold | Value sold (change)");
        foreach (var (year, totals) in _totals)
            Line($"{year} | {totals[0]:N0} | {totals[1]:N0} | {totals[2]:N0} | {totals[3]:N0}");
        return text.ToString();
    }
}

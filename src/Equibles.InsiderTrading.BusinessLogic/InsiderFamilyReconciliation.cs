using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.BusinessLogic;

/// <summary>
/// Decides which rows of an original ownership report and its amendments count, whatever order the
/// filings arrived in. An amendment replaces only the trades it restates: most 4/As correct one
/// trade and are silent on the rest, and replacing the whole table deleted the others.
/// </summary>
/// <remarks>
/// Trades, in filing order, each amendment against what the filings before it left:
/// <list type="number">
/// <item>Rows equal in every filed value pair one to one.</item>
/// <item>The rest are compared by key: table, title, day, code, direction and ownership. Equal
/// numbers on both sides replace each other together. Otherwise rows pair by a value unique on both
/// sides (strike, then shares, then price). An amended row no original answers is a surplus; one
/// left over while the amendment states fewer rows than the original is unresolved: it is stored
/// but counts in no trade or position total, and the original stays as filed.</item>
/// <item>A surplus row replaces the one unmatched original equal to it in security, ownership,
/// direction, shares and price that differs only in the day or only in the code. Any other surplus
/// row is an added trade.</item>
/// </list>
/// Nothing is removed on remarks or footnotes, and the order of rows in a file decides nothing.
/// Holdings state a whole position, so an amendment's holdings replace every earlier holding of the
/// same table, and a declaration that no securities are owned clears them all.
/// </remarks>
public sealed class InsiderFamilyReconciliation
{
    private readonly List<InsiderTransaction> _live = [];
    private readonly HashSet<InsiderTransaction> _unresolved = [];
    private readonly List<InsiderRowReplacement> _replacements = [];
    private readonly List<InsiderTransaction> _holdingsOfOtherSecurities = [];
    private readonly List<InsiderTransaction> _directionOnly = [];

    private InsiderFamilyReconciliation() { }

    /// <summary>The rows that stay stored, unresolved ones included.</summary>
    public IReadOnlyList<InsiderTransaction> Kept => _live;

    /// <summary>Amended trades stored but kept out of every total.</summary>
    public IReadOnlySet<InsiderTransaction> Unresolved => _unresolved;

    public IReadOnlyList<InsiderRowReplacement> Replacements => _replacements;

    /// <summary>
    /// Holdings replaced by an amendment whose holdings of that table name other securities only: a
    /// filer who restates one security of two loses the other under the table rule.
    /// </summary>
    public IReadOnlyList<InsiderTransaction> HoldingsOfOtherSecurities =>
        _holdingsOfOtherSecurities;

    /// <summary>
    /// Added trades that equal a kept one in every filed value but the direction: probably a
    /// corrected direction, which no rule here pairs.
    /// </summary>
    public IReadOnlyList<InsiderTransaction> DirectionOnlyDifferences => _directionOnly;

    public static InsiderFamilyReconciliation Reconcile(IEnumerable<InsiderFamilyFiling> filings)
    {
        var reconciliation = new InsiderFamilyReconciliation();
        foreach (var filing in InFilingOrder(filings))
        {
            if (filing.IsAmendment)
                reconciliation.Amend(filing);
            else
                reconciliation._live.AddRange(filing.Rows);
        }
        return reconciliation;
    }

    // The original leads: an amendment accepted the same day can carry a lower accession number.
    private static IEnumerable<InsiderFamilyFiling> InFilingOrder(
        IEnumerable<InsiderFamilyFiling> filings
    ) =>
        filings
            .OrderBy(filing => filing.IsAmendment)
            .ThenBy(filing => filing.FilingDate)
            .ThenBy(filing => filing.AccessionNumber, StringComparer.Ordinal);

    private void Amend(InsiderFamilyFiling amendment)
    {
        ReplaceHoldings(amendment);
        ReplaceTrades(amendment.Rows.Where(IsTrade).ToList());
        _live.AddRange(amendment.Rows);
    }

    private void ReplaceHoldings(InsiderFamilyFiling amendment)
    {
        var holdings = amendment.Rows.Where(IsHolding).ToList();
        if (holdings.Count == 0 && !amendment.DeclaresNoSecurities)
            return;
        var tables = holdings.Select(row => row.SecurityKind).ToHashSet();
        // The no-securities row and holdings stored before tables were recorded name no table.
        var all = amendment.DeclaresNoSecurities || tables.Contains(InsiderSecurityKind.Unknown);
        var replaced = _live
            .Where(row =>
                IsHolding(row)
                && (
                    all
                    || row.SecurityKind == InsiderSecurityKind.Unknown
                    || tables.Contains(row.SecurityKind)
                )
            )
            .ToList();
        var restated = holdings.Select(row => (row.SecurityKind, Title(row))).ToHashSet();
        foreach (var row in replaced)
        {
            _live.Remove(row);
            _replacements.Add(new InsiderRowReplacement(row, null, false));
            if (!all && !restated.Contains((row.SecurityKind, Title(row))))
                _holdingsOfOtherSecurities.Add(row);
        }
    }

    private void ReplaceTrades(List<InsiderTransaction> amended)
    {
        if (amended.Count == 0)
            return;
        var earlier = _live.Where(row => IsTrade(row) && !_unresolved.Contains(row)).ToList();
        PairEqual(amended, earlier);

        var surplus = new List<InsiderTransaction>();
        foreach (var group in amended.GroupBy(Key).ToList())
        {
            var originals = earlier.Where(row => Key(row) == group.Key).ToList();
            var rows = group.ToList();
            WithholdUnstatedAmounts(rows, originals, earlier);
            if (rows.Count != originals.Count)
                foreach (var value in DistinguishingValues)
                    PairUnique(rows, originals, earlier, value);

            if (rows.Count >= originals.Count)
            {
                // Every original left under the key is restated, whichever row answers it. Where
                // some are, no single row is known to be the surplus one, so none goes looking for
                // an original of another day.
                foreach (var original in originals)
                    Replace(original, originals.Count == 1 && rows.Count == 1 ? rows[0] : null);
                if (originals.Count == 0)
                    surplus.AddRange(rows);
                earlier.RemoveAll(originals.Contains);
            }
            else
            {
                _unresolved.UnionWith(rows);
                // Some of these were restated, so none may answer for a trade of another day.
                earlier.RemoveAll(originals.Contains);
            }
        }

        CorrectDayOrCode(surplus, earlier);
        _directionOnly.AddRange(
            surplus.Where(row =>
                _live.Any(other =>
                    IsTrade(other)
                    && other.AcquiredDisposed != row.AcquiredDisposed
                    && FiledValues(other) with
                    {
                        Key = Key(other) with { Direction = row.AcquiredDisposed },
                    } == FiledValues(row)
                )
            )
        );
    }

    // Shares is 0 when the amount is missing, malformed or a fraction, which says nothing about the
    // trade: only a filed zero cancels it.
    private void WithholdUnstatedAmounts(
        List<InsiderTransaction> rows,
        List<InsiderTransaction> originals,
        List<InsiderTransaction> earlier
    )
    {
        if (originals.All(row => row.Shares == 0))
            return;
        var unstated = rows.Where(row => row.Shares == 0 && row.FiledShares != 0).ToList();
        if (unstated.Count == 0)
            return;
        _unresolved.UnionWith(unstated);
        rows.RemoveAll(unstated.Contains);
        if (rows.Count == 0)
        {
            earlier.RemoveAll(originals.Contains);
            originals.Clear();
        }
    }

    private static readonly Func<InsiderTransaction, decimal?>[] DistinguishingValues =
    [
        row => row.ExercisePrice,
        row => row.FiledShares ?? row.Shares,
        row => row.ReportedPricePerShare,
    ];

    private void PairUnique(
        List<InsiderTransaction> rows,
        List<InsiderTransaction> originals,
        List<InsiderTransaction> earlier,
        Func<InsiderTransaction, decimal?> value
    )
    {
        var unique = Singles(rows, value);
        var uniqueOriginals = Singles(originals, value);
        foreach (var (stated, row) in unique)
        {
            if (!uniqueOriginals.TryGetValue(stated, out var original))
                continue;
            Replace(original, row);
            rows.Remove(row);
            originals.Remove(original);
            earlier.Remove(original);
        }
    }

    private static Dictionary<decimal, InsiderTransaction> Singles(
        List<InsiderTransaction> rows,
        Func<InsiderTransaction, decimal?> value
    ) =>
        rows.Where(row => value(row) != null)
            .GroupBy(row => value(row).Value)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single());

    private void PairEqual(List<InsiderTransaction> amended, List<InsiderTransaction> earlier)
    {
        var originals = earlier.GroupBy(FiledValues).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var group in amended.GroupBy(FiledValues).ToList())
        {
            if (!originals.TryGetValue(group.Key, out var candidates))
                continue;
            foreach (var (row, original) in group.Zip(candidates).ToList())
            {
                Replace(original, row);
                amended.Remove(row);
                earlier.Remove(original);
            }
        }
    }

    private void CorrectDayOrCode(
        List<InsiderTransaction> surplus,
        List<InsiderTransaction> earlier
    )
    {
        // Judged before any is applied, so the order of the rows cannot decide, and only where each
        // side names the other alone.
        var pairs = surplus
            .Select(row => (Row: row, Originals: earlier.Where(o => Corrects(row, o)).ToList()))
            .Where(pair => pair.Originals.Count == 1)
            .GroupBy(pair => pair.Originals[0])
            .Where(group => group.Count() == 1)
            .Select(group => (group.Key, group.Single().Row))
            .ToList();
        foreach (var (original, row) in pairs)
        {
            _live.Remove(original);
            _replacements.Add(new InsiderRowReplacement(original, row, true));
            surplus.Remove(row);
        }
    }

    private static bool Corrects(InsiderTransaction amended, InsiderTransaction original)
    {
        var (row, other) = (Key(amended), Key(original));
        return amended.Shares > 0
            && (amended.FiledShares ?? amended.Shares) == (original.FiledShares ?? original.Shares)
            && amended.ReportedPricePerShare == original.ReportedPricePerShare
            && row with { Day = other.Day, Code = other.Code } == other
            && (row.Day == other.Day) != (row.Code == other.Code);
    }

    private void Replace(InsiderTransaction original, InsiderTransaction amended)
    {
        _live.Remove(original);
        _replacements.Add(new InsiderRowReplacement(original, amended, false));
    }

    private static bool IsHolding(InsiderTransaction row) =>
        row.TransactionCode == TransactionCode.Holding;

    // Before parser version 5 a holding was stored as Other like a genuine "other" trade, so such a
    // stored row neither replaces nor is replaced until its XML is read again.
    private static bool IsTrade(InsiderTransaction row) =>
        InsiderRepeatedReports.IsTrade(row)
        && !(
            row.TransactionCode == TransactionCode.Other
            && (
                row.ParserVersion < 5
                || (row.SecurityTitle == InsiderFilingParser.NoSecuritiesTitle && row.Shares == 0)
            )
        );

    private static TradeIdentity Key(InsiderTransaction row) =>
        new(
            row.SecurityKind,
            Title(row),
            row.TransactionDate,
            row.TransactionCode,
            row.AcquiredDisposed,
            row.OwnershipNature,
            Normalize(row.NatureOfOwnership)
        );

    private static FiledTrade FiledValues(InsiderTransaction row) =>
        new(
            Key(row),
            row.FiledShares ?? row.Shares,
            row.ReportedPricePerShare,
            row.SharesOwnedAfter,
            row.ExercisePrice,
            row.UnderlyingShares
        );

    private static string Title(InsiderTransaction row) => Normalize(row.SecurityTitle);

    private static string Normalize(string text) =>
        string.Join(
                ' ',
                (text ?? string.Empty).Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
            )
            .ToUpperInvariant();

    private sealed record TradeIdentity(
        InsiderSecurityKind Table,
        string Title,
        DateOnly Day,
        TransactionCode Code,
        AcquiredDisposed Direction,
        OwnershipNature Ownership,
        string Nature
    );

    private sealed record FiledTrade(
        TradeIdentity Key,
        decimal Shares,
        decimal Price,
        long SharesAfter,
        decimal? Strike,
        long? Underlying
    );
}

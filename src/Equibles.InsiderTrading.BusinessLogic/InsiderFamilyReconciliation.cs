using Equibles.InsiderTrading.Data.Extensions;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories.Holdings;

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
/// <item>One amended trade replaces several earlier ones that differ only in the holder when its shares
/// are their sum. Checked before the next step, which would pair one part and leave the rest.</item>
/// <item>The rest are compared by key: table, title, day, code, direction and holder. Equal numbers on
/// both sides replace each other together. Otherwise rows pair by a value unique on both sides
/// (strike, then shares, then price). An amended row no original answers is a surplus; one left over
/// while the amendment states fewer rows than the original is unresolved: it is stored but counts in no
/// trade or position total, and the original stays as filed.</item>
/// <item>A surplus row replaces the one unmatched original equal to it in security, holder, direction,
/// shares and price that differs only in the day or only in the code; then the one that differs in any
/// one of day, code, direction and title with equal shares and an equal filed balance, or in the holder
/// alone with every other filed value equal. Any other surplus row is an added trade and counts.</item>
/// </list>
/// Holdings are restated per holder: an amendment's lines of a security replace the earlier lines of
/// the holders they name and leave the other holders'. Nothing is removed on remarks or footnotes, and
/// the order of rows in a file decides nothing.
/// </remarks>
public sealed class InsiderFamilyReconciliation
{
    private readonly List<InsiderTransaction> _live = [];
    private readonly HashSet<InsiderTransaction> _unresolved = [];
    private readonly List<InsiderRowReplacement> _replacements = [];
    private readonly List<InsiderTransaction> _holdingsKept = [];
    private readonly HashSet<InsiderTransaction> _paired = [];
    private bool _restatesATrade;

    private InsiderFamilyReconciliation() { }

    /// <summary>The rows that stay stored, unresolved ones included.</summary>
    public IReadOnlyList<InsiderTransaction> Kept => _live;

    /// <summary>Amended trades stored but kept out of every total.</summary>
    public IReadOnlySet<InsiderTransaction> Unresolved => _unresolved;

    public IReadOnlyList<InsiderRowReplacement> Replacements => _replacements;

    /// <summary>
    /// Earlier holdings that stay although an amendment lists that security for other holders.
    /// </summary>
    public IReadOnlyList<InsiderTransaction> HoldingsKept => _holdingsKept;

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

    /// <summary>
    /// How much of an amendment's trades one original accounts for. Filers name the date of another
    /// filing by mistake, which the trades then contradict.
    /// </summary>
    public static InsiderTradeCoverage CoverageOf(
        InsiderFamilyFiling amendment,
        InsiderFamilyFiling original
    )
    {
        var trades = amendment.Rows.Where(IsTrade).ToList();
        if (trades.Count == 0)
            return InsiderTradeCoverage.NoTrades;
        var pair = Reconcile([original, amendment]);
        return trades.All(pair._paired.Contains) ? InsiderTradeCoverage.Every
            : pair._restatesATrade ? InsiderTradeCoverage.Some
            : InsiderTradeCoverage.None;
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
        // Balances the earlier filings left, read before the amended trades take their rows' place.
        var earlierTrades = _live.Where(IsResolvedTrade).ToList();
        // Trades first: one that stays unresolved says nothing about a holding either.
        ReplaceTrades(amendment.Rows.Where(IsTrade).ToList());
        ReplaceHoldings(amendment, earlierTrades);
        _live.AddRange(amendment.Rows);
    }

    private bool IsResolvedTrade(InsiderTransaction row) =>
        IsTrade(row) && !_unresolved.Contains(row);

    private void ReplaceHoldings(
        InsiderFamilyFiling amendment,
        List<InsiderTransaction> earlierTrades
    )
    {
        var earlier = _live.Where(IsHolding).ToList();
        if (amendment.DeclaresNoSecurities)
        {
            earlier.ForEach(row => Replace(row, null, InsiderReplacementRule.NoSecuritiesDeclared));
            return;
        }

        var amended = amendment.Rows.Where(IsHolding).ToList();
        var trades = amendment.Rows.Where(IsTrade).ToList();
        // The no-securities row and holdings stored before tables were recorded name no security that
        // could be compared, so any restatement takes their place.
        if (amended.Count > 0)
            foreach (
                var row in earlier
                    .Where(row =>
                        row.SecurityKind == InsiderSecurityKind.Unknown
                        || amended.Any(other => other.SecurityKind == InsiderSecurityKind.Unknown)
                    )
                    .ToList()
            )
                Drop(row, InsiderReplacementRule.SameHolder);

        foreach (var security in earlier.GroupBy(Security).ToList())
        {
            var lines = amended.Where(row => Security(row) == security.Key).ToList();
            if (lines.Count == 0)
                continue;
            var others = security.ToList();
            foreach (
                var row in security.Where(row => lines.Any(line => Holder(line) == Holder(row)))
            )
            {
                others.Remove(row);
                Drop(row, InsiderReplacementRule.SameHolder);
            }
            // A short list that names none of the earlier holders moves the whole position, as when
            // four trusts' shares are restated as held directly.
            if (trades.Count == 0 && others.Count == security.Count() && lines.Count < others.Count)
            {
                others.ForEach(row => Drop(row, InsiderReplacementRule.FewerHolders));
                continue;
            }
            foreach (
                var row in others.Where(row =>
                    IsFoldedInto(row, others, security, lines, earlierTrades)
                )
            )
                Drop(row, InsiderReplacementRule.FoldedHolding);
        }

        // A trade's balance is the newer word on its holder, zero included. Derivative rows of one
        // title are separate grants, and a footnote alone or several lines of one holder do not say
        // which line the trade means.
        foreach (
            var trade in trades.Where(row =>
                IsResolvedTrade(row)
                && row.SecurityKind == InsiderSecurityKind.NonDerivative
                && row.FiledSharesAfter != null
                && NamesHolder(row)
            )
        )
        {
            var older = earlier
                .Where(row => Security(row) == Security(trade) && Holder(row) == Holder(trade))
                .ToList();
            if (older.Count == 1)
                Drop(older[0], InsiderReplacementRule.ClosedByTrade);
        }

        _holdingsKept.AddRange(
            earlier.Where(row => amended.Any(line => Security(line) == Security(row)))
        );

        void Drop(InsiderTransaction row, InsiderReplacementRule rule)
        {
            earlier.Remove(row);
            Replace(row, null, rule);
        }
    }

    // Another holder's balance on the amendment rose by exactly this holding, and by no other one.
    private static bool IsFoldedInto(
        InsiderTransaction holding,
        List<InsiderTransaction> others,
        IEnumerable<InsiderTransaction> security,
        List<InsiderTransaction> lines,
        List<InsiderTransaction> earlierTrades
    )
    {
        if (
            holding.SharesOwnedAfter == 0
            || others.Count(row => row.SharesOwnedAfter == holding.SharesOwnedAfter) > 1
        )
            return false;
        return lines
            .GroupBy(Holder)
            .Any(holder =>
            {
                var before = security
                    .Where(row => Holder(row) == holder.Key)
                    .Select(row => row.SharesOwnedAfter)
                    .DefaultIfEmpty(LastTradedBalance(earlierTrades, holder.First()) ?? -1)
                    .Sum();
                return before >= 0
                    && holder.Sum(row => row.SharesOwnedAfter) - before == holding.SharesOwnedAfter;
            });
    }

    private static long? LastTradedBalance(
        List<InsiderTransaction> earlierTrades,
        InsiderTransaction line
    ) =>
        earlierTrades
            .Where(row =>
                row.FiledSharesAfter != null
                && Security(row) == Security(line)
                && Holder(row) == Holder(line)
            )
            .OrderOldestFirst()
            .Select(row => (long?)row.SharesOwnedAfter)
            .LastOrDefault();

    private void ReplaceTrades(List<InsiderTransaction> amended)
    {
        if (amended.Count == 0)
            return;
        var earlier = _live.Where(IsResolvedTrade).ToList();
        PairEqual(amended, earlier);
        FoldHolders(amended, earlier);

        var surplus = new List<InsiderTransaction>();
        foreach (var group in amended.GroupBy(Key).ToList())
        {
            var originals = earlier.Where(row => Key(row) == group.Key).ToList();
            var rows = group.ToList();
            _restatesATrade |= originals.Count > 0;
            WithholdUnstatedAmounts(rows, originals, earlier);
            if (rows.Count != originals.Count)
                foreach (var value in DistinguishingValues)
                    PairUnique(rows, originals, earlier, value);

            if (rows.Count >= originals.Count)
            {
                // Every original left under the key is restated, whichever row answers it. Where
                // some are, no single row is known to be the surplus one, so none goes looking for
                // an original of another day.
                if (rows.Count == originals.Count)
                    _paired.UnionWith(rows);
                foreach (var original in originals)
                    Replace(
                        original,
                        originals.Count == 1 && rows.Count == 1 ? rows[0] : null,
                        InsiderReplacementRule.SameTrade
                    );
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

        PairOnlyCandidates(surplus, earlier, CorrectsDayOrCode, InsiderReplacementRule.DayOrCode);
        PairOnlyCandidates(
            surplus,
            earlier,
            CorrectsOnePart,
            InsiderReplacementRule.OnePartOfTheKey
        );
    }

    // Filers split one trade between holders and then restate it under one of them. Only the whole set
    // of earlier rows that differ in nothing but the holder can be such a split.
    private void FoldHolders(List<InsiderTransaction> amended, List<InsiderTransaction> earlier)
    {
        foreach (var group in amended.GroupBy(Split).Where(group => group.Count() == 1).ToList())
        {
            var row = group.Single();
            var parts = earlier.Where(original => Split(original) == group.Key).ToList();
            if (
                parts.Count < 2
                || parts.Select(Holder).Distinct().Count() != parts.Count
                || parts.Sum(Shares) != Shares(row)
                || parts.Any(part => part.Shares == 0)
            )
                continue;
            foreach (var part in parts)
            {
                Pair(part, row, InsiderReplacementRule.FoldedHolders);
                earlier.Remove(part);
            }
            amended.Remove(row);
        }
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
        row => Shares(row),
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
            Pair(original, row, InsiderReplacementRule.SameTrade);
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
                Pair(original, row, InsiderReplacementRule.SameTrade);
                amended.Remove(row);
                earlier.Remove(original);
            }
        }
    }

    private void PairOnlyCandidates(
        List<InsiderTransaction> surplus,
        List<InsiderTransaction> earlier,
        Func<InsiderTransaction, InsiderTransaction, bool> corrects,
        InsiderReplacementRule rule
    )
    {
        // Judged before any is applied, so the order of the rows cannot decide, and only where each
        // side is the other's only candidate.
        var pairs = surplus
            .Select(row => (Row: row, Originals: earlier.Where(o => corrects(row, o)).ToList()))
            .Where(pair => pair.Originals.Count == 1)
            .Where(pair => surplus.Count(row => corrects(row, pair.Originals[0])) == 1)
            .Select(pair => (pair.Row, Original: pair.Originals[0]))
            .ToList();
        foreach (var (row, original) in pairs)
        {
            Pair(original, row, rule);
            surplus.Remove(row);
            earlier.Remove(original);
        }
    }

    private static bool CorrectsDayOrCode(InsiderTransaction amended, InsiderTransaction original)
    {
        var (row, other) = (Key(amended), Key(original));
        return amended.Shares > 0
            && Shares(amended) == Shares(original)
            && amended.ReportedPricePerShare == original.ReportedPricePerShare
            && row with { Day = other.Day, Code = other.Code } == other
            && (row.Day == other.Day) != (row.Code == other.Code);
    }

    private static bool CorrectsOnePart(InsiderTransaction amended, InsiderTransaction original)
    {
        var (row, other) = (Key(amended), Key(original));
        if (row.Table != other.Table || Shares(amended) != Shares(original))
            return false;
        var parts = new[]
        {
            row.Day != other.Day,
            row.Code != other.Code,
            row.Direction != other.Direction,
            row.Title != other.Title,
            row.Holder != other.Holder,
        };
        if (parts.Count(differs => differs) != 1)
            return false;
        // Two holders can trade equal lots and end at equal balances, so another holder is a
        // correction only where nothing else differs; the balance may, as it is another holder's.
        if (row.Holder != other.Holder)
            return amended.ReportedPricePerShare == original.ReportedPricePerShare
                && amended.ExercisePrice == original.ExercisePrice
                && amended.UnderlyingShares == original.UnderlyingShares
                && amended.FiledTerms == original.FiledTerms;
        return Balance(amended) is { } balance && balance == Balance(original);
    }

    // The balance after the trade as filed; null where none is stated. A row read without its document
    // has the stored number alone, where 0 may mean either.
    private static decimal? Balance(InsiderTransaction row) =>
        row.FiledSharesAfter ?? (row.SharesOwnedAfter == 0 ? null : row.SharesOwnedAfter);

    private void Pair(
        InsiderTransaction original,
        InsiderTransaction amended,
        InsiderReplacementRule rule
    )
    {
        _restatesATrade = true;
        _paired.Add(amended);
        Replace(original, amended, rule);
    }

    private void Replace(
        InsiderTransaction original,
        InsiderTransaction amended,
        InsiderReplacementRule rule
    )
    {
        _live.Remove(original);
        _replacements.Add(new InsiderRowReplacement(original, amended, rule));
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

    private static decimal Shares(InsiderTransaction row) => row.FiledShares ?? row.Shares;

    private static HolderIdentity Holder(InsiderTransaction row) =>
        new(row.OwnershipNature, InsiderHolderNames.Holder(row.NatureOfOwnership));

    private static (InsiderSecurityKind Table, string Title) Security(InsiderTransaction row) =>
        (row.SecurityKind, Title(row));

    private static TradeIdentity Key(InsiderTransaction row) =>
        new(
            row.SecurityKind,
            Title(row),
            row.TransactionDate,
            row.TransactionCode,
            row.AcquiredDisposed,
            Holder(row)
        );

    private static (TradeIdentity Trade, decimal Price) Split(InsiderTransaction row) =>
        (Key(row) with { Holder = null }, row.ReportedPricePerShare);

    private static FiledTrade FiledValues(InsiderTransaction row) =>
        new(
            Key(row),
            Shares(row),
            row.ReportedPricePerShare,
            Balance(row),
            row.ExercisePrice,
            row.UnderlyingShares,
            row.FiledTerms
        );

    private static string Title(InsiderTransaction row) =>
        InsiderHolderNames.Words(row.SecurityTitle);

    // Indirect rows that only point at a footnote can be several holders under one text.
    private static bool NamesHolder(InsiderTransaction row) =>
        row.OwnershipNature == OwnershipNature.Direct || Holder(row).Nature.Length > 0;

    private sealed record HolderIdentity(OwnershipNature Ownership, string Nature);

    private sealed record TradeIdentity(
        InsiderSecurityKind Table,
        string Title,
        DateOnly Day,
        TransactionCode Code,
        AcquiredDisposed Direction,
        HolderIdentity Holder
    );

    private sealed record FiledTrade(
        TradeIdentity Key,
        decimal Shares,
        decimal Price,
        decimal? SharesAfter,
        decimal? Strike,
        long? Underlying,
        string Terms
    );
}

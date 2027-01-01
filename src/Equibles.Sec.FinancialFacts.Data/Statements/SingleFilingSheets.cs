using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The balance sheet dates read from one filing. Each line of a date normally reads its own newest filing, so a later
/// filing that restates some lines leaves a sheet that no longer balances: Microsoft's annual report of August 2018
/// restates only the equity of 30 June 2016 (83,090M, beside assets of 193,468M and liabilities of 121,471M filed a year
/// before). Such a date reads the newest filing that states assets, liabilities and equity and balances. Any other date
/// is left as it is: the lines shown balance, one filing states them together, a newer whole sheet only looks mixed beside
/// an older equity, or no filing balances.
/// </summary>
/// <remarks>
/// The cost is accepted: the later figure of a line restated alone is not shown for that date. Only balance sheet lines
/// are read so: a note's disclosure as of the same date keeps its newest filing. A reader of every filing's version (a
/// valuation's history, a figure as originally reported or as known on a day) never uses this.
/// </remarks>
public sealed class SingleFilingSheets
{
    // How far liabilities and equity may sit from the assets, as a part of the assets.
    private const decimal Tolerance = 0.01m;

    /// <summary>No date reads one filing.</summary>
    public static readonly SingleFilingSheets None = new([], new HashSet<Guid>());

    private static readonly Dictionary<(FactTaxonomy Taxonomy, string Tag), Role> Roles = new()
    {
        [(FactTaxonomy.UsGaap, "Assets")] = Role.Assets,
        [(FactTaxonomy.IfrsFull, "Assets")] = Role.Assets,
        [(FactTaxonomy.UsGaap, "Liabilities")] = Role.Liabilities,
        [(FactTaxonomy.IfrsFull, "Liabilities")] = Role.Liabilities,
        [
            (
                FactTaxonomy.UsGaap,
                "StockholdersEquityIncludingPortionAttributableToNoncontrollingInterest"
            )
        ] = Role.TotalEquity,
        [(FactTaxonomy.IfrsFull, "Equity")] = Role.TotalEquity,
        [(FactTaxonomy.UsGaap, "StockholdersEquity")] = Role.OwnersEquity,
        [(FactTaxonomy.IfrsFull, "EquityAttributableToOwnersOfParent")] = Role.OwnersEquity,
        [(FactTaxonomy.UsGaap, "MinorityInterest")] = Role.NoncontrollingInterests,
        [(FactTaxonomy.IfrsFull, "NoncontrollingInterests")] = Role.NoncontrollingInterests,
        [
            (
                FactTaxonomy.UsGaap,
                "TemporaryEquityCarryingAmountIncludingPortionAttributableToNoncontrollingInterests"
            )
        ] = Role.TemporaryEquity,
        [(FactTaxonomy.UsGaap, "TemporaryEquityCarryingAmountAttributableToParent")] =
            Role.OwnersTemporaryEquity,
        [(FactTaxonomy.UsGaap, "RedeemableNoncontrollingInterestEquityCarryingAmount")] =
            Role.RedeemableInterests,
        [(FactTaxonomy.UsGaap, "RedeemableNoncontrollingInterestEquityCommonCarryingAmount")] =
            Role.RedeemableCommonInterests,
        [(FactTaxonomy.UsGaap, "RedeemableNoncontrollingInterestEquityPreferredCarryingAmount")] =
            Role.RedeemablePreferredInterests,
    };

    private readonly ILookup<(Guid IssuerId, DateOnly Date, string Unit), Sheet> _sheets;

    private readonly IReadOnlySet<Guid> _lineConceptIds;

    private SingleFilingSheets(IReadOnlyCollection<Sheet> sheets, IReadOnlySet<Guid> lineConceptIds)
    {
        _lineConceptIds = lineConceptIds;
        _sheets = sheets.ToLookup(sheet => sheet.Key);
        IssuerIds = sheets
            .Where(sheet => sheet.AccessionNumber != null)
            .Select(sheet => sheet.Key.IssuerId)
            .ToHashSet();
        AccessionNumbers = sheets
            .Select(sheet => sheet.AccessionNumber)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The concepts <see cref="From"/> judges by.</summary>
    public static IReadOnlyCollection<(FactTaxonomy Taxonomy, string Tag)> TotalConcepts =>
        Roles.Keys;

    /// <summary>True when no date reads one filing, so a reader has nothing to replace.</summary>
    public bool IsEmpty => IssuerIds.Count == 0;

    /// <summary>The issuers with such a date, so a reader of many companies looks further into these alone.</summary>
    public IReadOnlySet<Guid> IssuerIds { get; }

    /// <summary>The filings those dates read.</summary>
    public IReadOnlySet<string> AccessionNumbers { get; }

    /// <summary>Judges every date of every issuer in <paramref name="totals"/>, consolidated balances only.</summary>
    /// <param name="lineConceptIds">
    /// The concepts of the balance sheet's lines (<see cref="FinancialStatementConcepts.BalanceSheetConcepts"/>). A
    /// figure of any other concept is read as it was.
    /// </param>
    public static SingleFilingSheets From(
        IEnumerable<StatedSheetTotal> totals,
        IReadOnlySet<Guid> lineConceptIds
    ) =>
        new(
            [
                .. totals
                    .Where(total => Roles.ContainsKey((total.Taxonomy, total.Tag)))
                    .GroupBy(total => (total.IssuerId, total.Date, total.Unit, total.Taxonomy))
                    .Select(date => new Sheet(
                        (date.Key.IssuerId, date.Key.Date, date.Key.Unit),
                        ChosenFiling(date),
                        date.Select(total => total.AccessionNumber)
                            .ToHashSet(StringComparer.Ordinal)
                    )),
            ],
            lineConceptIds
        );

    /// <summary>
    /// The one filing the date <paramref name="fact"/> is stated at reads its balance sheet from, null where each line
    /// keeps its own newest filing.
    /// </summary>
    public string AccessionFor(FinancialFact fact)
    {
        if (IsEmpty || !IsBalance(fact))
            return null;
        // A filer that changed its accounting standard has a sheet under each, and a figure reads the one its own
        // filing belongs to.
        var sheets = _sheets[(fact.EquityIssuerId, fact.PeriodEnd, fact.Unit)].ToList();
        var own = sheets.FindAll(sheet => sheet.Filings.Contains(fact.AccessionNumber));
        return (own.Count > 0 ? own : sheets) is [var only] ? only.AccessionNumber : null;
    }

    /// <summary>
    /// <paramref name="facts"/> with each balance sheet line of a date that reads one filing left with that filing's
    /// figure. A line the filing does not state keeps what it had, so no line is ever emptied, and a fact in no line is
    /// never touched. The figure appears under every fiscal stamp the line had for the date, so a reader that looks
    /// periods up by stamp finds the same ones.
    /// </summary>
    /// <param name="lines">Each balance sheet line's concepts, preferred first.</param>
    /// <param name="unitsOf">
    /// The units the reader settles an issuer's two currencies by, where it does not count the issuer's rows in
    /// <paramref name="facts"/>. The line stays in the currency that choice shows.
    /// </param>
    public List<FinancialFact> Read(
        IReadOnlyCollection<FinancialFact> facts,
        IEnumerable<IReadOnlyList<Guid>> lines,
        Func<Guid, SeriesUnits> unitsOf = null
    )
    {
        if (IsEmpty)
            return facts.ToList();

        var ranks = lines.Select(Ranks).ToList();
        var left = new HashSet<FinancialFact>(ReferenceEqualityComparer.Instance);
        var kept = new HashSet<FinancialFact>(ReferenceEqualityComparer.Instance);
        var added = new List<FinancialFact>();
        // One issuer at a time: its currencies are its own, whoever else is read beside it.
        foreach (
            var issuer in facts
                .Where(fact => IssuerIds.Contains(fact.EquityIssuerId))
                .GroupBy(fact => fact.EquityIssuerId)
        )
        {
            var units =
                unitsOf?.Invoke(issuer.Key)
                ?? new SeriesUnits(issuer.Where(fact => fact.PeriodStart == fact.PeriodEnd));
            foreach (var date in issuer.Where(IsBalance).GroupBy(fact => fact.PeriodEnd))
            foreach (var line in ranks)
                ReadDate(
                    date.Where(fact => line.ContainsKey(fact.FinancialConceptId)).ToList(),
                    line,
                    units
                );
        }
        // A concept two lines share stays whole while one of them still reads it.
        return
        [
            .. facts.Where(fact => !left.Contains(fact) || kept.Contains(fact)),
            .. added.DistinctBy(fact =>
                (
                    fact.EquityIssuerId,
                    fact.FinancialConceptId,
                    fact.PeriodEnd,
                    fact.FiscalYear,
                    fact.FiscalPeriod
                )
            ),
        ];

        void ReadDate(
            List<FinancialFact> stated,
            IReadOnlyDictionary<Guid, int> line,
            SeriesUnits units
        )
        {
            if (stated.Count == 0)
                return;
            var shown = FinancialFactSeriesShaper.ByAuthority(stated, line, false, units)[0];
            var served = AccessionFor(shown) is { } accession
                ? stated.FindAll(fact =>
                    fact.AccessionNumber == accession && fact.Unit == shown.Unit
                )
                : [];
            if (served.Count == 0)
            {
                kept.UnionWith(stated);
                return;
            }
            // Another currency's figures stay, but for one that would now come before the figure shown: the filing that
            // states the sheet can state it in two currencies, or be older than another currency's newest.
            var first = FinancialFactSeriesShaper.ByAuthority(served, line, false, units)[0];
            kept.UnionWith(served);
            kept.UnionWith(
                stated.Where(fact => fact.Unit != shown.Unit && ComesAfter(fact, first, line))
            );
            left.UnionWith(stated);
            foreach (var concept in served.GroupBy(fact => fact.FinancialConceptId))
            foreach (
                var (year, period) in stated
                    .Where(fact => fact.Unit == shown.Unit)
                    .Select(fact => (fact.FiscalYear, fact.FiscalPeriod))
                    .Distinct()
                    .Except(concept.Select(fact => (fact.FiscalYear, fact.FiscalPeriod)))
            )
                added.Add(concept.First().Restamped(year, period));
        }
    }

    /// <summary>
    /// <see cref="Read"/> for the facts of one line, as a history or a comparison reads it. A line of no balance sheet,
    /// such as a note's remaining performance obligations, is returned as it is.
    /// </summary>
    public List<FinancialFact> ReadLine(
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlyDictionary<Guid, int> conceptPriority,
        Func<Guid, SeriesUnits> unitsOf = null
    ) =>
        Read(
            facts,
            [
                [
                    .. facts
                        .Select(fact => fact.FinancialConceptId)
                        .Distinct()
                        .Where(_lineConceptIds.Contains)
                        .OrderBy(id => conceptPriority.GetValueOrDefault(id, int.MaxValue)),
                ],
            ],
            unitsOf
        );

    /// <summary><see cref="Read"/> for the facts of a balance sheet, the filer's own lines included.</summary>
    public List<FinancialFact> ReadStatement(
        IReadOnlyCollection<FinancialFact> facts,
        IEnumerable<StatementLine> lines,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey,
        SeriesUnits units = null
    ) =>
        Read(
            facts,
            lines.Select<StatementLine, IReadOnlyList<Guid>>(line =>
                [
                    .. line
                        .Concepts.Select(concept =>
                            conceptIdByKey.GetValueOrDefault((concept.Taxonomy, concept.Tag))
                        )
                        .Where(id => id != Guid.Empty)
                        .Distinct(),
                ]
            ),
            _ => units
        );

    /// <summary>
    /// <see cref="Read"/> for a reader that projects its rows and picks one concept at a time: each concept's rows of a
    /// date that reads one filing are left with that filing's, where it states the concept. Rows of a concept that is no
    /// balance sheet line are untouched.
    /// </summary>
    public List<T> ReadRows<T>(IReadOnlyCollection<T> rows, Func<T, StatedBalance> balanceOf)
    {
        if (IsEmpty)
            return rows.ToList();
        var chosen = rows.Select(balanceOf)
            .Where(row =>
                row.PeriodStart == row.PeriodEnd
                && row.AccessionNumber != null
                && _lineConceptIds.Contains(row.ConceptId)
                && _sheets[(row.IssuerId, row.PeriodEnd, row.Unit)]
                    .Any(sheet => sheet.AccessionNumber == row.AccessionNumber)
            )
            .GroupBy(KeyOf)
            .ToDictionary(row => row.Key, row => row.First().AccessionNumber);
        return rows.Where(row =>
                balanceOf(row) is var balance
                && (
                    balance.PeriodStart != balance.PeriodEnd
                    || !chosen.TryGetValue(KeyOf(balance), out var accession)
                    || accession == balance.AccessionNumber
                )
            )
            .ToList();

        static (Guid, Guid, DateOnly, string) KeyOf(StatedBalance row) =>
            (row.IssuerId, row.ConceptId, row.PeriodEnd, row.Unit);
    }

    // A dimensional cut is no line of the sheet, and a flow has no date.
    private static bool IsBalance(FinancialFact fact) =>
        fact.PeriodStart == fact.PeriodEnd && string.IsNullOrEmpty(fact.DimensionsKey);

    // Whether a reader that ranks by form first, or by concept first, finds the figure only after another one.
    private static bool ComesAfter(
        FinancialFact fact,
        FinancialFact other,
        IReadOnlyDictionary<Guid, int> line
    )
    {
        var (form, otherForm) = (
            FinancialFactSourcePriority.Rank(fact.Form),
            FinancialFactSourcePriority.Rank(other.Form)
        );
        var (rank, otherRank) = (line[fact.FinancialConceptId], line[other.FinancialConceptId]);
        if (form < otherForm || rank < otherRank)
            return false;
        return form > otherForm
            || rank > otherRank
            || fact.FiledDate < other.FiledDate
            || fact.FiledDate == other.FiledDate
                && Comparer<string>.Default.Compare(fact.AccessionNumber, other.AccessionNumber)
                    < 0;
    }

    private static Dictionary<Guid, int> Ranks(IReadOnlyList<Guid> line) =>
        line.Select((id, rank) => (id, rank)).ToDictionary(item => item.id, item => item.rank);

    // The newest filing of a date that states all three totals and balances. Null where the totals a reader shows come
    // from one filing or balance, or where no filing balances.
    private static string ChosenFiling(IEnumerable<StatedSheetTotal> date)
    {
        var filings = date.GroupBy(total => total.AccessionNumber)
            .Select(Filing.Of)
            .OrderBy(filing => filing.FormRank)
            .ThenByDescending(filing => filing.FiledDate)
            .ThenByDescending(filing => filing.AccessionNumber)
            .ToList();
        // What a reader shows of each line: the best form, then the line's preferred concept, then the newest filing. So
        // the owners' equity comes before a total that includes noncontrolling interests, however new that total is.
        var assets = filings.Find(filing => filing.Assets != null);
        var liabilities = filings.Find(filing => filing.Liabilities != null);
        var equity = filings
            .Where(filing => filing.OwnersEquity != null || filing.TotalEquity != null)
            .OrderBy(filing => filing.FormRank)
            .ThenBy(filing => filing.OwnersEquity == null)
            .FirstOrDefault();
        if (
            assets is not { Assets: { } shownAssets and > 0 }
            || liabilities is not { Liabilities: { } shownLiabilities }
            || equity is not { WholeEquity: { } shownEquity }
        )
            return null;
        // The filings that state the assets and liabilities shown beside an equity of their own.
        var whole = filings.FindAll(filing =>
            filing.Assets == shownAssets
            && filing.Liabilities == shownLiabilities
            && filing.WholeEquity != null
        );
        // A later filing can repeat one line of a sheet another filing states whole, so the figures decide, not only the
        // filings they are read from.
        if (
            whole.Exists(filing =>
                equity.OwnersEquity != null
                    ? filing.OwnersEquity == equity.OwnersEquity
                    : filing.TotalEquity == equity.TotalEquity
            )
        )
            return null;
        // Nor is a whole sheet mixed because an older filing's owners' equity is shown before its total: only an equity
        // filed after it restates it. The older filing can be another company's, a shell the filer was merged into.
        if (whole.Exists(filing => filings.IndexOf(filing) < filings.IndexOf(equity)))
            return null;
        return ShownBalances(filings, shownAssets, shownLiabilities, equity, shownEquity)
            ? null
            : filings.Find(filing => filing.Balances())?.AccessionNumber;
    }

    // Whether the lines shown add up. What the equity's own filing states beside it applies; an adjustment only another
    // filing states may belong to an equity since recast, so the sheet stands if it adds up with it or without it.
    private static bool ShownBalances(
        List<Filing> filings,
        decimal assets,
        decimal liabilities,
        Filing equity,
        decimal wholeEquity
    )
    {
        List<decimal> equities = [wholeEquity];
        if (equity is { TotalEquity: null, Noncontrolling: null, OwnersEquity: { } owners })
        {
            if (
                filings.Find(filing => filing.Noncontrolling != null) is
                { Noncontrolling: { } interests }
            )
                equities.Add(owners + interests);
            // A total stated only beside another owners' equity answers for the one since restated alone no more. A
            // total never stated beside one proves no restatement: an untagged noncontrolling interest can be between.
            if (filings.Find(filing => filing.TotalEquity != null) is { TotalEquity: { } total })
            {
                var beside = filings.FindAll(filing =>
                    filing.TotalEquity == total && filing.OwnersEquity != null
                );
                if (beside.Count == 0 || beside.Exists(filing => filing.OwnersEquity == owners))
                    equities.Add(total);
            }
        }
        List<decimal> temporary;
        if (equity.TemporaryEquity != 0m)
        {
            temporary = [equity.TemporaryEquity, equity.LargestTemporaryEquity];
            // One amount under both tags is stated once.
            if (
                equities.Contains(equity.TemporaryEquity)
                || equity.OwnersEquity == equity.TemporaryEquity
            )
                temporary.Add(0m);
        }
        else
        {
            temporary = [0m];
            if (filings.Find(filing => filing.Temporary.Count > 0) is { } other)
                temporary.AddRange([other.TemporaryEquity, other.LargestTemporaryEquity]);
        }
        return equities.Exists(own =>
            temporary.Exists(apart => AddsUp(assets, liabilities + own + apart))
        );
    }

    private static bool AddsUp(decimal assets, decimal claims) =>
        Math.Abs(claims - assets) <= Tolerance * assets;

    private enum Role
    {
        Assets,
        Liabilities,
        TotalEquity,
        OwnersEquity,
        NoncontrollingInterests,
        TemporaryEquity,
        OwnersTemporaryEquity,
        RedeemableInterests,
        RedeemableCommonInterests,
        RedeemablePreferredInterests,
    }

    // One accounting standard's sheet of a date in one unit, and the filings that state any of its totals.
    private sealed record Sheet(
        (Guid IssuerId, DateOnly Date, string Unit) Key,
        string AccessionNumber,
        IReadOnlySet<string> Filings
    );

    private sealed record Filing(
        string AccessionNumber,
        int FormRank,
        DateOnly FiledDate,
        decimal? Assets,
        decimal? Liabilities,
        decimal? TotalEquity,
        decimal? OwnersEquity,
        decimal? Noncontrolling,
        // Equity outside total equity, one entry for each separate amount.
        IReadOnlyList<decimal> Temporary
    )
    {
        public decimal? WholeEquity => TotalEquity ?? OwnersEquity + (Noncontrolling ?? 0m);

        public decimal TemporaryEquity => Temporary.Sum();

        public decimal LargestTemporaryEquity => Temporary.DefaultIfEmpty().Max();

        // With every adjustment the filing states. One that adds up only while an adjustment is ignored proves nothing:
        // it can hold that amount in another line or belong to another basis.
        public bool Balances()
        {
            if (Assets is not { } assets || assets <= 0m)
                return false;
            if (Liabilities is not { } liabilities || WholeEquity is not { } equity)
                return false;
            var claims = liabilities + equity;
            if (AddsUp(assets, claims + TemporaryEquity))
                return true;
            // One amount tagged as equity and as temporary equity is stated once.
            var isTheEquity = TemporaryEquity == equity || TemporaryEquity == OwnersEquity;
            return isTheEquity && AddsUp(assets, claims);
        }

        public static Filing Of(IGrouping<string, StatedSheetTotal> totals)
        {
            decimal? Stated(Role role) =>
                totals
                    .Where(total => Roles[(total.Taxonomy, total.Tag)] == role)
                    .Max(total => (decimal?)total.Value);
            // A total is read alone and its parts only without it; one amount under two tags counts once.
            decimal?[] temporary =
                Stated(Role.TemporaryEquity) is { } whole ? [whole]
                : Stated(Role.RedeemableInterests) is { } redeemable
                    ? [Stated(Role.OwnersTemporaryEquity), redeemable]
                :
                [
                    Stated(Role.OwnersTemporaryEquity),
                    Stated(Role.RedeemableCommonInterests),
                    Stated(Role.RedeemablePreferredInterests),
                ];
            return new Filing(
                totals.Key,
                totals.Min(total => FinancialFactSourcePriority.Rank(total.Form)),
                totals.Max(total => total.FiledDate),
                Stated(Role.Assets),
                Stated(Role.Liabilities),
                Stated(Role.TotalEquity),
                Stated(Role.OwnersEquity),
                Stated(Role.NoncontrollingInterests),
                [.. temporary.OfType<decimal>().Distinct()]
            );
        }
    }
}

using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The balance sheet dates read from one filing. Each line of a date normally reads its own newest filing, so a later
/// filing that restates some lines leaves a sheet that no longer balances: Microsoft's annual report of August 2018
/// restates only the equity of 30 June 2016 (83,090M, beside assets of 193,468M and liabilities of 121,471M filed a year
/// before). Such a date reads the newest filing that states assets, liabilities and equity and balances. Any other date
/// is left as it is: the newest lines balance, one filing states them all, or no filing balances.
/// </summary>
/// <remarks>
/// The cost is accepted: the later figure of a line restated alone is not shown for that date. A reader of every
/// filing's version (a valuation's history, a figure as originally reported) never uses this.
/// </remarks>
public sealed class SingleFilingSheets
{
    // How far liabilities and equity may sit from the assets, as a part of the assets.
    private const decimal Tolerance = 0.01m;

    /// <summary>No date reads one filing.</summary>
    public static readonly SingleFilingSheets None = new([]);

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
        // Equity outside total equity: each names the whole of it or its largest part, so they are never added up.
        [(FactTaxonomy.UsGaap, "TemporaryEquityCarryingAmountAttributableToParent")] =
            Role.TemporaryEquity,
        [
            (
                FactTaxonomy.UsGaap,
                "TemporaryEquityCarryingAmountIncludingPortionAttributableToNoncontrollingInterests"
            )
        ] = Role.TemporaryEquity,
        [(FactTaxonomy.UsGaap, "RedeemableNoncontrollingInterestEquityCarryingAmount")] =
            Role.TemporaryEquity,
        [(FactTaxonomy.UsGaap, "RedeemableNoncontrollingInterestEquityCommonCarryingAmount")] =
            Role.TemporaryEquity,
        [(FactTaxonomy.UsGaap, "RedeemableNoncontrollingInterestEquityPreferredCarryingAmount")] =
            Role.TemporaryEquity,
    };

    private readonly ILookup<(Guid IssuerId, DateOnly Date, string Unit), Sheet> _sheets;

    private SingleFilingSheets(IReadOnlyCollection<Sheet> sheets)
    {
        _sheets = sheets.ToLookup(sheet => sheet.Key);
        IssuerIds = sheets
            .Where(sheet => sheet.AccessionNumber != null)
            .Select(sheet => sheet.Key.IssuerId)
            .ToHashSet();
    }

    /// <summary>The concepts <see cref="From"/> judges by.</summary>
    public static IReadOnlyCollection<(FactTaxonomy Taxonomy, string Tag)> TotalConcepts =>
        Roles.Keys;

    /// <summary>True when no date reads one filing, so a reader has nothing to replace.</summary>
    public bool IsEmpty => IssuerIds.Count == 0;

    /// <summary>The issuers with such a date, so a reader of many companies looks further into these alone.</summary>
    public IReadOnlySet<Guid> IssuerIds { get; }

    /// <summary>Judges every date of every issuer in <paramref name="totals"/>, consolidated balances only.</summary>
    public static SingleFilingSheets From(IEnumerable<StatedSheetTotal> totals) =>
        new([
            .. totals
                .Where(total => Roles.ContainsKey((total.Taxonomy, total.Tag)))
                .GroupBy(total => (total.IssuerId, total.Date, total.Unit, total.Taxonomy))
                .Select(date => new Sheet(
                    (date.Key.IssuerId, date.Key.Date, date.Key.Unit),
                    ChosenFiling(date),
                    date.Select(total => total.AccessionNumber).ToHashSet(StringComparer.Ordinal)
                )),
        ]);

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
    /// figure alone. A line the filing does not state keeps what it had, so no line is ever emptied. The figure appears
    /// under every fiscal stamp the line had for the date, so a reader that looks periods up by stamp finds the same ones.
    /// </summary>
    /// <param name="lines">Each line's concepts, preferred first. A concept in none of them is a line of its own.</param>
    public List<FinancialFact> Read(
        IReadOnlyCollection<FinancialFact> facts,
        IEnumerable<IReadOnlyList<Guid>> lines
    )
    {
        if (IsEmpty)
            return facts.ToList();

        var ranks = lines.Select(Ranks).ToList();
        var named = ranks.SelectMany(line => line.Keys).ToHashSet();
        ranks.AddRange(
            facts
                .Select(fact => fact.FinancialConceptId)
                .Distinct()
                .Where(id => !named.Contains(id))
                .Select(id => Ranks([id]))
        );

        var units = new SeriesUnits(facts);
        var dates = facts
            .Where(IsBalance)
            .GroupBy(fact => (fact.EquityIssuerId, fact.PeriodEnd))
            .Where(date => date.Any(fact => AccessionFor(fact) != null));
        var left = new HashSet<FinancialFact>(ReferenceEqualityComparer.Instance);
        var kept = new HashSet<FinancialFact>(ReferenceEqualityComparer.Instance);
        var added = new List<FinancialFact>();
        foreach (var date in dates)
        {
            foreach (var line in ranks)
            {
                var stated = date.Where(fact => line.ContainsKey(fact.FinancialConceptId)).ToList();
                if (stated.Count == 0)
                    continue;
                var shown = FinancialFactSeriesShaper.ByAuthority(stated, line, false, units)[0];
                var accession = AccessionFor(shown);
                var served =
                    accession == null
                        ? []
                        : stated.FindAll(fact =>
                            fact.AccessionNumber == accession && fact.Unit == shown.Unit
                        );
                if (served.Count == 0)
                {
                    kept.UnionWith(stated);
                    continue;
                }
                kept.UnionWith(served);
                left.UnionWith(stated);
                foreach (var concept in served.GroupBy(fact => fact.FinancialConceptId))
                foreach (
                    var (year, period) in stated
                        .Select(fact => (fact.FiscalYear, fact.FiscalPeriod))
                        .Distinct()
                        .Except(concept.Select(fact => (fact.FiscalYear, fact.FiscalPeriod)))
                )
                    added.Add(concept.First().Restamped(year, period));
            }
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
    }

    /// <summary><see cref="Read(IReadOnlyCollection{FinancialFact}, IEnumerable{IReadOnlyList{Guid}})"/> for facts of one line.</summary>
    public List<FinancialFact> ReadLine(
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlyDictionary<Guid, int> conceptPriority
    ) =>
        Read(
            facts,
            [
                [
                    .. facts
                        .Select(fact => fact.FinancialConceptId)
                        .Distinct()
                        .OrderBy(id => conceptPriority.GetValueOrDefault(id, int.MaxValue)),
                ],
            ]
        );

    /// <summary><see cref="Read(IReadOnlyCollection{FinancialFact}, IEnumerable{IReadOnlyList{Guid}})"/> for facts of a whole statement.</summary>
    public List<FinancialFact> ReadStatement(
        IReadOnlyCollection<FinancialFact> facts,
        IEnumerable<StatementLine> lines,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey
    ) =>
        Read(
            facts,
            lines.Select(line =>
                (IReadOnlyList<Guid>)
                    [
                        .. line
                            .Concepts.Select(concept =>
                                conceptIdByKey.GetValueOrDefault((concept.Taxonomy, concept.Tag))
                            )
                            .Where(id => id != Guid.Empty)
                            .Distinct(),
                    ]
            )
        );

    /// <summary>
    /// <see cref="Read"/> for a reader that projects its rows and picks one concept at a time: each concept's rows of a
    /// date that reads one filing are left with that filing's, where it states the concept.
    /// </summary>
    public List<T> ReadRows<T>(IReadOnlyCollection<T> rows, Func<T, StatedBalance> balanceOf)
    {
        if (IsEmpty)
            return rows.ToList();
        var chosen = rows.Select(balanceOf)
            .Where(row =>
                row.PeriodStart == row.PeriodEnd
                && row.AccessionNumber != null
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

    private static Dictionary<Guid, int> Ranks(IReadOnlyList<Guid> line) =>
        line.Select((id, rank) => (id, rank)).ToDictionary(item => item.id, item => item.rank);

    // The newest filing of a date, in the order every reader ranks filings in, that states all three totals and
    // balances; null where the newest lines balance already, one filing states them, or no filing balances.
    private static string ChosenFiling(IEnumerable<StatedSheetTotal> date)
    {
        var filings = date.GroupBy(total => total.AccessionNumber)
            .Select(Filing.Of)
            .OrderBy(filing => filing.FormRank)
            .ThenByDescending(filing => filing.FiledDate)
            .ThenByDescending(filing => filing.AccessionNumber)
            .ToList();
        var assets = filings.Find(filing => filing.Assets != null);
        var liabilities = filings.Find(filing => filing.Liabilities != null);
        var equity = filings.Find(filing => filing.Equity != null);
        if (assets?.Assets is not > 0 || liabilities == null || equity == null)
            return null;
        if (ReferenceEquals(assets, liabilities) && ReferenceEquals(liabilities, equity))
            return null;

        var owners = filings.Find(filing => filing.OwnersEquity != null)?.OwnersEquity;
        // A reader shows the owners' equity where one is stated. A total stated only beside another owners' equity answers
        // for the one since restated alone no more, and the sheet shown no longer adds up. A total never stated beside
        // one proves no restatement: the difference can be a noncontrolling interest no filing tags.
        var total = filings.Find(filing => filing.TotalEquity != null)?.TotalEquity;
        var beside = filings.FindAll(filing =>
            filing.TotalEquity == total && filing.OwnersEquity != null
        );
        if (
            owners != null
            && beside.Count > 0
            && !beside.Exists(filing => filing.OwnersEquity == owners)
        )
            total = null;
        var noncontrolling = filings.Find(filing => filing.Noncontrolling != null)?.Noncontrolling;
        var temporary = filings.Find(filing => filing.Temporary != null)?.Temporary;
        // Every way the newest lines can add up counts.
        if (
            Balances(
                assets.Assets.Value,
                liabilities.Liabilities.Value,
                [
                    equity.Equity,
                    equity.EquityWithNoncontrolling,
                    total,
                    owners,
                    owners + noncontrolling,
                ],
                temporary
            )
        )
            return null;
        return filings
            .Find(filing =>
                filing is { Assets: > 0, Liabilities: not null, Equity: not null }
                && Balances(
                    filing.Assets.Value,
                    filing.Liabilities.Value,
                    [filing.Equity, filing.EquityWithNoncontrolling],
                    filing.Temporary
                )
            )
            ?.AccessionNumber;
    }

    private static bool Balances(
        decimal assets,
        decimal liabilities,
        IEnumerable<decimal?> equities,
        decimal? temporary
    ) =>
        equities
            .OfType<decimal>()
            .SelectMany(equity => new[] { equity, equity + (temporary ?? 0m) })
            .Any(equity => Math.Abs(liabilities + equity - assets) <= Tolerance * assets);

    private enum Role
    {
        Assets,
        Liabilities,
        TotalEquity,
        OwnersEquity,
        NoncontrollingInterests,
        TemporaryEquity,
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
        decimal? Temporary
    )
    {
        public decimal? Equity => TotalEquity ?? OwnersEquity;

        public decimal? EquityWithNoncontrolling =>
            TotalEquity ?? OwnersEquity + (Noncontrolling ?? 0m);

        public static Filing Of(IGrouping<string, StatedSheetTotal> totals)
        {
            decimal? Largest(Role role) =>
                totals
                    .Where(total => Roles[(total.Taxonomy, total.Tag)] == role)
                    .Max(total => (decimal?)total.Value);
            return new Filing(
                totals.Key,
                totals.Min(total => FinancialFactSourcePriority.Rank(total.Form)),
                totals.Max(total => total.FiledDate),
                Largest(Role.Assets),
                Largest(Role.Liabilities),
                Largest(Role.TotalEquity),
                Largest(Role.OwnersEquity),
                Largest(Role.NoncontrollingInterests),
                Largest(Role.TemporaryEquity)
            );
        }
    }
}

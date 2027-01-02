using Equibles.CommonStocks.Data.Models;
using Equibles.Core.AutoWiring;
using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.BusinessLogic.Calculations;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;

// One concept compared across companies for one period: each company's pick, with the folds and readings a
// single-company read applies (bank top line, operating costs, depreciation total, continuing-operations EPS, owners'
// profit sign, a host's own net income). Calendar lines fiscal years up by the calendar year holding most of their days.
// Shared by the MCP CompareFinancialFact tool and the REST compare route, so both answer with the same figures.
[Service]
public class FinancialFactComparisonReader
{
    private readonly StatementFactRepository _financialFactRepository;
    private readonly FinancialConceptRepository _financialConceptRepository;
    private readonly FinancialConceptResolver _concepts;
    private readonly INetIncomeFactsReader _netIncomeFactsReader;
    private readonly FinancialConceptAnchorRepository _financialConceptAnchorRepository;
    private readonly FinancialConceptCalculationRepository _financialConceptCalculationRepository;
    private readonly IReadOnlyList<IStandInFactSource> _standInSources;
    private readonly IAnnualFinancialFactsReader _annualFactsReader;
    private readonly ReportedFinancialStatementRepository _reportedStatementRepository;
    private readonly RevenueTotalsOptIn _revenueTotalsOptIn;
    private readonly IFactCalculationReader _factCalculationReader;

    // The net income reader is optional: a host without one reads every issuer's filed net income. The anchor
    // repository is optional too: without it, capital expenditures read only the lines the alias names. Without a host
    // source, a stand-in that reads no anchors gives nothing. Without an annual facts reader, every issuer's annual
    // figures are its facts', where the statement repository proves the years later reports restated. Without the
    // opt-in, only a part proven within the selected filing gives way to its total. Without a calculation reader,
    // every stored figure is a reported one.
    [ActivatorUtilitiesConstructor]
    public FinancialFactComparisonReader(
        StatementFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        INetIncomeFactsReader netIncomeFactsReader = null,
        FinancialConceptAnchorRepository financialConceptAnchorRepository = null,
        IEnumerable<IStandInFactSource> standInSources = null,
        FinancialConceptCalculationRepository financialConceptCalculationRepository = null,
        IAnnualFinancialFactsReader annualFactsReader = null,
        ReportedFinancialStatementRepository reportedStatementRepository = null,
        RevenueTotalsOptIn revenueTotalsOptIn = null,
        IFactCalculationReader factCalculationReader = null
    )
    {
        _factCalculationReader = factCalculationReader;
        _revenueTotalsOptIn = revenueTotalsOptIn;
        _reportedStatementRepository = reportedStatementRepository;
        _annualFactsReader = annualFactsReader;
        _financialConceptAnchorRepository = financialConceptAnchorRepository;
        _financialConceptCalculationRepository = financialConceptCalculationRepository;
        _standInSources = [.. standInSources ?? []];
        _financialFactRepository = financialFactRepository;
        _financialConceptRepository = financialConceptRepository;
        _concepts = new FinancialConceptResolver(
            financialFactRepository,
            financialConceptRepository
        );
        _netIncomeFactsReader = netIncomeFactsReader;
    }

    // The signature without the calculation reader, for a host compiled against it: to a compiled caller an added
    // optional parameter is another signature. It has no defaults, so a call that leaves arguments out binds to the
    // constructor above, which is also the one a container builds.
    public FinancialFactComparisonReader(
        StatementFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        INetIncomeFactsReader netIncomeFactsReader,
        FinancialConceptAnchorRepository financialConceptAnchorRepository,
        IEnumerable<IStandInFactSource> standInSources,
        FinancialConceptCalculationRepository financialConceptCalculationRepository,
        IAnnualFinancialFactsReader annualFactsReader,
        ReportedFinancialStatementRepository reportedStatementRepository,
        RevenueTotalsOptIn revenueTotalsOptIn
    )
        : this(
            financialFactRepository,
            financialConceptRepository,
            netIncomeFactsReader,
            financialConceptAnchorRepository,
            standInSources,
            financialConceptCalculationRepository,
            annualFactsReader,
            reportedStatementRepository,
            revenueTotalsOptIn,
            factCalculationReader: null
        ) { }

    // Null when the concept has no ingested data. An issuer without a figure for the period has no entry.
    public async Task<FinancialFactComparison> Compare(
        IReadOnlyList<FinancialConceptAliases.ConceptRef> conceptRefs,
        IEnumerable<EquityIssuer> issuers,
        int fiscalYear,
        SecFiscalPeriod period,
        bool calendar
    )
    {
        var (conceptPriority, conceptsById) = await _concepts.ResolveConcepts(conceptRefs);
        var stocks = issuers.DistinctBy(issuer => issuer.Id).ToList();
        // A host that states an issuer's annual figures (IAnnualFinancialFactsReader) is the issuer's whole answer for
        // a fiscal year, as GetFinancialFact shows it; quarters stay the facts'.
        var annualMetric =
            period == SecFiscalPeriod.FullYear ? AnnualFactsMetrics.Of(conceptRefs) : null;
        var annual =
            annualMetric == null
                ? AnnualFactRows.Empty
                : await AnnualFactRows.Read(_annualFactsReader, stocks);
        // An issuer whose stated figures are its only ones still compares where no concept was ingested. So does an
        // alias read past its own concepts, as depreciation's sums and the stand-ins are, as GetFinancialFact reads it.
        var noOwnConcepts =
            conceptPriority.Count == 0
            && !stocks.Any(stock =>
                annual.Annual(stock.Id, annualMetric.GetValueOrDefault())?.Count > 0
            );
        var foldsRevenue = BankTopLine.IsRevenue(conceptRefs);
        if (
            noOwnConcepts
            && !foldsRevenue
            && !DepreciationTotal.IsFamily(conceptRefs)
            && !AnchoredStandIns
                .ForAll(conceptRefs)
                .Any(s =>
                    AnchoredStandInFacts.CanLoad(
                        s,
                        _financialConceptAnchorRepository,
                        _standInSources
                    )
                )
        )
            return null;

        var stockIds = stocks.Select(s => s.Id).ToList();
        var yearsFromReports = stocks.ToDictionary(s => s.Id, s => s.FiscalYearsFromReports);
        // The revenue alias also loads a bank's net interest and noninterest income,
        // which stand in for a missing or partial revenue line (BankTopLine).
        var bankComponentIds = foldsRevenue
            ? await _concepts.ResolveBankLines()
            : (
                NetInterestIncome: new HashSet<Guid>(),
                NoninterestIncome: new HashSet<Guid>(),
                InterestExpense: new HashSet<Guid>(),
                Lines: new Dictionary<Guid, string>()
            );
        // A total proven against a part tagged above it is judged on each issuer's whole history, so the
        // period compared shows the figure GetFinancialFact shows (RevenueTotalProof). A bank's quarter can
        // differ: one period compared alone shows the sum one filing states for it, as its statement does,
        // where the series leaves it empty beside a year on another basis (WithheldBankRevenue).
        var filedTotals =
            foldsRevenue && _revenueTotalsOptIn == null
                ? await FiledRevenueTotals.Load(
                    _financialFactRepository,
                    _financialConceptRepository,
                    stockIds
                )
                : null;
        var revenueTotals = foldsRevenue
            ? await RevenueTotalFacts.Load(
                _revenueTotalsOptIn,
                _financialFactRepository,
                _financialConceptRepository,
                stockIds
            )
            : RevenueTotals.None;
        // The cost lines continue through operating costs per issuer
        // (OperatingCostsContinuation); gross profit loads what proves a mis-tag.
        var claimableAlias = OperatingCostsContinuation.ClaimableAlias(conceptRefs);
        var operatingCosts =
            claimableAlias == null
                ? (Ids: new HashSet<Guid>(), ClaimedStockIds: new HashSet<Guid>())
                : await _concepts.ResolveOperatingCostsClaims(
                    claimableAlias,
                    stockIds,
                    conceptsById
                );
        var grossProfitComponents = GrossProfitMistag.IsGrossProfit(conceptRefs)
            ? await _concepts.ResolveGrossProfitComponents()
            : [];
        // Net income compares the line a host proves for each issuer it reads its own way
        // (INetIncomeFactsReader), as GetFinancialFact reads it.
        var hostNetIncome = new Dictionary<Guid, NetIncomeReading>();
        if (OwnersProfitSign.IsNetIncome(conceptRefs))
        {
            var readings = new List<(EquityIssuer Stock, NetIncomeReading Reading)>();
            foreach (var stock in stocks)
            {
                readings.Add((stock, await ReadHostNetIncome(stock)));
            }
            foreach (var (stock, reading) in readings.Where(read => read.Reading != null))
            {
                hostNetIncome[stock.Id] = reading;
                foreach (var (conceptId, conceptRef) in reading.Concepts)
                {
                    conceptsById.TryAdd(conceptId, conceptRef);
                    conceptPriority.TryAdd(conceptId, 0);
                }
            }
        }
        // A balance sheet line reads the filing its whole sheet reads, as GetFinancialFact and the statement show it.
        var sheets = FinancialStatementConcepts.IsBalanceSheetLine(conceptRefs)
            ? await SingleFilingSheetFacts.Load(
                _financialFactRepository,
                _financialConceptRepository,
                stockIds
            )
            : SingleFilingSheets.None;
        var partialRevenue = new HashSet<Guid>();
        var unprovenRevenue = new HashSet<Guid>();
        // One fiscal year's pick per company, and the companies whose gross profit that pick proves
        // mis-tagged. A calendar comparison runs it for the two years that can hold the calendar year.
        async Task<(Dictionary<Guid, FinancialFact> Best, HashSet<Guid> Mistagged)> Slice(int year)
        {
            var loadedConceptIds = conceptPriority
                .Keys.Concat(bankComponentIds.NetInterestIncome)
                .Concat(bankComponentIds.NoninterestIncome)
                .Concat(bankComponentIds.InterestExpense)
                .Concat(bankComponentIds.Lines.Keys)
                .Concat(operatingCosts.Ids)
                .Concat(grossProfitComponents.SelectMany(c => c.Ids))
                .ToList();
            // A Q4 request must also load the year's fp=FY rows: filers whose
            // Company Facts carry Q4 frames report the discrete fourth quarter
            // under the FullYear stamp (see ReportedQuarterPromotion).
            var includeFullYearForQ4 = period == SecFiscalPeriod.Q4;
            List<SecFiscalPeriod> periods = includeFullYearForQ4
                ? [period, SecFiscalPeriod.FullYear]
                : [period];
            // A filing can stamp a bank's lines of these very dates with another fiscal year. They choose no figure
            // here: they only show that one needs the bank's evidence. No other company tags them, so the same read
            // takes them along. A fiscal year ends within a year of the calendar year it is named for.
            var bankLineIds = bankComponentIds
                .NetInterestIncome.Concat(bankComponentIds.NoninterestIncome)
                .ToList();
            var (firstEnd, lastEnd) = (
                new DateOnly(year - 1, 1, 1),
                new DateOnly(year + 1, 12, 31)
            );
            var read = await _financialFactRepository
                .GetConsolidatedByIssuerIds(stockIds)
                .Where(f => loadedConceptIds.Contains(f.FinancialConceptId))
                .Where(f =>
                    f.FiscalYear == year && periods.Contains(f.FiscalPeriod)
                    || bankLineIds.Contains(f.FinancialConceptId)
                        && f.PeriodEnd >= firstEnd
                        && f.PeriodEnd <= lastEnd
                )
                .ToListAsync();
            var bankLines = read.Where(f => bankLineIds.Contains(f.FinancialConceptId))
                .ToLookup(f => f.EquityIssuerId);
            // The bank's other lines only tell whether its net interest is net.
            bool CanMakeAFigure(FinancialFact f) =>
                !bankComponentIds.Lines.ContainsKey(f.FinancialConceptId)
                || bankLineIds.Contains(f.FinancialConceptId)
                || bankComponentIds.InterestExpense.Contains(f.FinancialConceptId);
            var facts = read.FindAll(f =>
                f.FiscalYear == year && periods.Contains(f.FiscalPeriod) && CanMakeAFigure(f)
            );
            // Depreciation and amortization is judged on each issuer's whole history, so the
            // period compared shows the figure GetFinancialFact shows (DepreciationTotal).
            if (DepreciationTotal.IsFamily(conceptRefs))
            {
                var depreciation = await DepreciationTotalFacts.Load(
                    _financialFactRepository,
                    _financialConceptRepository,
                    stockIds,
                    financialConceptAnchorRepository: _financialConceptAnchorRepository,
                    financialConceptCalculationRepository: _financialConceptCalculationRepository
                );
                conceptPriority = depreciation.Priority;
                facts = depreciation
                    .Facts.Where(f =>
                        f.FiscalYear == year
                        && (
                            f.FiscalPeriod == period
                            || (includeFullYearForQ4 && f.FiscalPeriod == SecFiscalPeriod.FullYear)
                        )
                    )
                    .ToList();
            }
            // Diluted EPS is judged on each issuer's whole history too, as GetFinancialFact
            // reads it (ContinuingOperationsEps).
            else if (ContinuingOperationsEps.IsFamily(conceptRefs))
            {
                var eps = await ContinuingOperationsEpsFacts.Load(
                    _financialFactRepository,
                    _financialConceptRepository,
                    stockIds
                );
                conceptPriority = eps.Priority;
                foreach (var (conceptId, conceptRef) in eps.ConceptsById)
                    conceptsById.TryAdd(conceptId, conceptRef);
                facts = eps
                    .Facts.Where(f =>
                        f.FiscalYear == year
                        && (
                            f.FiscalPeriod == period
                            || (includeFullYearForQ4 && f.FiscalPeriod == SecFiscalPeriod.FullYear)
                        )
                    )
                    .ToList();
            }
            // An alias with anchored stand-ins is judged on each issuer's whole history too, as GetFinancialFact
            // reads it, each definition filling what the ones before it leave (AnchoredStandIn).
            else if (
                AnchoredStandIns
                    .ForAll(conceptRefs)
                    .Where(s =>
                        AnchoredStandInFacts.CanLoad(
                            s,
                            _financialConceptAnchorRepository,
                            _standInSources
                        )
                    )
                    .ToList() is
                { Count: > 0 } anchoredStandIns
            )
            {
                var folded = await _financialFactRepository
                    .GetConsolidatedByIssuerIds(stockIds)
                    .Where(f => loadedConceptIds.Contains(f.FinancialConceptId))
                    .ToListAsync();
                // Only this slice's periods read their filings' statements (AnchoredStandInFacts.FiscalStamps).
                var stamps = new AnchoredStandInFacts.FiscalStamps(
                    [year],
                    includeFullYearForQ4 ? [period, SecFiscalPeriod.FullYear] : [period]
                );
                foreach (var anchoredStandIn in anchoredStandIns)
                {
                    var standIns = await AnchoredStandInFacts.Load(
                        anchoredStandIn,
                        _financialFactRepository,
                        _financialConceptRepository,
                        _financialConceptAnchorRepository,
                        stockIds,
                        sources: _standInSources,
                        financialConceptCalculationRepository: _financialConceptCalculationRepository,
                        stamps: stamps
                    );
                    (folded, conceptPriority) = standIns.Fold(folded, conceptPriority);
                }
                facts = (await FromOneFiling(folded))
                    .Where(f =>
                        f.FiscalYear == year
                        && (
                            f.FiscalPeriod == period
                            || (includeFullYearForQ4 && f.FiscalPeriod == SecFiscalPeriod.FullYear)
                        )
                    )
                    .ToList();
            }
            // The slice can miss the sheet's filing, which may stamp the date with another year, so the line of a company
            // with such a sheet is read over its whole history.
            else if (!sheets.IsEmpty)
            {
                var companies = sheets.IssuerIds.ToList();
                var history = await _financialFactRepository
                    .GetConsolidatedByIssuerIds(companies)
                    .Where(f => loadedConceptIds.Contains(f.FinancialConceptId))
                    .ToListAsync();
                facts =
                [
                    .. facts.Where(f => !sheets.IssuerIds.Contains(f.EquityIssuerId)),
                    .. (await FromOneFiling(history)).Where(f =>
                        f.FiscalYear == year && periods.Contains(f.FiscalPeriod)
                    ),
                ];
            }
            // A filing's two currencies are settled as the pick below settles them, by all its rows.
            async Task<List<FinancialFact>> FromOneFiling(List<FinancialFact> history)
            {
                if (sheets.IsEmpty)
                    return history;
                var units = await FilingUnits.Load(_financialFactRepository, history);
                return sheets.ReadLine(history, conceptPriority, units.GetValueOrDefault);
            }

            // A foreign filer's owners' profit reads the sign its filing proves, as
            // GetFinancialFact reads it (OwnersProfitSign).
            if (OwnersProfitSign.IsNetIncome(conceptRefs))
                facts = (
                    await OwnersProfitSignFacts.Read(
                        _financialFactRepository,
                        _financialConceptRepository,
                        stockIds,
                        facts,
                        conceptPriority.Keys.ToHashSet()
                    )
                ).Facts;
            // A bank's net interest income tagged with gross interest reads the normalized figure,
            // as GetFinancialFact reads it (NormalizedNetInterestIncome).
            if (NormalizedNetInterestIncome.IsNetInterestIncome(conceptRefs))
            {
                var normalized = await NormalizedNetInterestIncomeFacts.Read(
                    _financialFactRepository,
                    stockIds,
                    facts,
                    conceptPriority.Keys.ToHashSet()
                );
                // A replacement can restore a comparative's own stamp. Keep the requested bucket
                // and the annual rows needed to promote its FY-stamped fourth quarter.
                facts = normalized
                    .Facts.Where(f =>
                        f.FiscalYear == year
                        && (
                            f.FiscalPeriod == period
                            || (includeFullYearForQ4 && f.FiscalPeriod == SecFiscalPeriod.FullYear)
                        )
                    )
                    .ToList();
            }
            // A second quarter that repeats its filing's half-year is withheld, as in GetFinancialFact
            // (OperatingCashFlowQuarterEvidence). Only filed figures compare, so none is worked out for it.
            facts = await OperatingCashFlowQuarterFacts.WithoutRefused(
                _financialFactRepository,
                stockIds,
                conceptRefs,
                period,
                facts
            );
            if (hostNetIncome.Count > 0)
                facts =
                [
                    .. facts.Where(f => !hostNetIncome.ContainsKey(f.EquityIssuerId)),
                    // No quarter the host worked out, as for every other issuer compared, and none it withholds.
                    .. hostNetIncome.Values.SelectMany(reading =>
                        reading.Facts.Where(f =>
                            reading.Compares(f)
                            && f.FiscalYear == year
                            && (
                                f.FiscalPeriod == period
                                || (
                                    includeFullYearForQ4
                                    && f.FiscalPeriod == SecFiscalPeriod.FullYear
                                )
                            )
                        )
                    ),
                ];

            if (includeFullYearForQ4 && FinancialConceptAliases.AreInstant(conceptRefs))
            {
                // A balance has no span to promote it by: the year's answers where the year closes on a
                // fourth quarter, as GetFinancialFact shows it.
                var issuerIds = facts.Select(f => f.EquityIssuerId).Distinct().ToList();
                facts = QuarterlyBalanceDates.FourthQuarterBalances(
                    facts,
                    await QuarterlyBalanceDates.Load(
                        _financialFactRepository.GetConsolidatedByIssuerIds(issuerIds)
                    )
                );
            }
            else if (includeFullYearForQ4)
            {
                // Promote per company: only a quarter-span row ending exactly
                // where the company's own year does is that year's fourth
                // quarter — comparative re-filings in the slice end earlier
                // and belong to the prior year. The remaining fp=FY rows
                // (the annual totals) are dropped, never compared as Q4.
                facts = facts
                    .Where(f => f.FiscalPeriod == SecFiscalPeriod.Q4)
                    .Concat(
                        facts
                            .GroupBy(f => f.EquityIssuerId)
                            .SelectMany(ReportedQuarterPromotion.PromotedFourthQuartersForYearSlice)
                    )
                    .ToList();
            }

            var unitsByIssuer = await FilingUnits.Load(_financialFactRepository, facts);

            // Same deterministic pick as GetFinancialFact: canonical periodic
            // sources win before the alias's primary tag, then latest filing and
            // accession provide stable amendment ordering (Postgres has no
            // implicit row order).
            var byIssuer = facts.GroupBy(f => f.EquityIssuerId).ToList();
            var best = byIssuer
                .Select(g => (StockId: g.Key, Fact: SelectFrom(g)))
                .Where(item => item.Fact != null)
                .ToDictionary(item => item.StockId, item => item.Fact);
            FinancialFact SelectFrom(IGrouping<Guid, FinancialFact> g, BankSumProof proof = null)
            {
                var own = g.Where(f => conceptPriority.ContainsKey(f.FinancialConceptId)).ToList();
                // Only revenue folds: the fold also drops revenue slices (RevenueSlices),
                // which no other concept's tags are.
                List<FinancialFact> withheld = [];
                var (candidates, priority) = !foldsRevenue
                    ? (own, new Dictionary<Guid, int>(conceptPriority))
                    : BankTopLine.Fold(
                        own,
                        PartsOf(g, bankComponentIds.NetInterestIncome),
                        PartsOf(g, bankComponentIds.NoninterestIncome),
                        conceptPriority,
                        // One period shows none of the filer's history, so its interest
                        // expense is what proves revenue before interest expense.
                        PartsOf(g, bankComponentIds.InterestExpense),
                        revenueTotals,
                        concepts: null,
                        proof,
                        out withheld
                    );
                if (proof != null)
                    candidates = WithheldBankRevenue
                        .None.AndFiledZeros(withheld.FindAll(proof.WithholdsFiledZero))
                        .KeepPlaces(candidates, candidates);
                (candidates, priority) = OperatingCostsContinuation.Fold(
                    claimableAlias,
                    operatingCosts.ClaimedStockIds.Contains(g.Key) ? claimableAlias : null,
                    candidates,
                    priority,
                    g.Where(f => operatingCosts.Ids.Contains(f.FinancialConceptId)).ToList()
                );
                var selected = FinancialFactSeriesShaper.PickBestFact(
                    candidates,
                    priority,
                    units: unitsByIssuer.GetValueOrDefault(g.Key)
                );
                return selected?.FinancialConceptId != BankTopLine.ConceptId && filedTotals != null
                    ? filedTotals.ForSelection(selected)
                    : selected;
            }
            static List<FinancialFact> PartsOf(
                IEnumerable<FinancialFact> facts,
                IReadOnlySet<Guid> ids
            ) => facts.Where(f => ids.Contains(f.FinancialConceptId)).ToList();
            bool IsBeforeInterest(IGrouping<Guid, FinancialFact> g, FinancialFact selected) =>
                foldsRevenue
                && selected != null
                && selected.FinancialConceptId != BankTopLine.ConceptId
                && BankTopLine.IsReportedBeforeInterest(
                    selected,
                    PartsOf(g, bankComponentIds.NetInterestIncome),
                    PartsOf(g, bankComponentIds.NoninterestIncome),
                    PartsOf(g, bankComponentIds.InterestExpense)
                );
            // A period alone never shows the bank's other lines, which can prove or refuse its sum: one read for them all.
            // The two parts can be tagged in separate reports, the later one under its own fiscal year. Such an issuer
            // has no initial pick at all, but its filings can still prove the exact quarter.
            var beforeInterest = byIssuer
                .Where(g => IsBeforeInterest(g, best.GetValueOrDefault(g.Key)))
                .Select(g => g.Key)
                .ToHashSet();
            var statesBankLine = facts
                .Where(f =>
                    bankComponentIds.NetInterestIncome.Contains(f.FinancialConceptId)
                    || bankComponentIds.NoninterestIncome.Contains(f.FinancialConceptId)
                )
                .Select(f => f.EquityIssuerId)
                .ToHashSet();
            var banks = bankLines.Select(own => own.Key).Where(NeedsEvidence).ToList();
            bool NeedsEvidence(Guid id)
            {
                if (beforeInterest.Contains(id))
                    return true;
                if (!best.TryGetValue(id, out var selected))
                    return statesBankLine.Contains(id);
                if (selected.FinancialConceptId == BankTopLine.ConceptId)
                    return true;
                var beside = LinesBeside(selected);
                return BankTopLine.IsFee(
                        conceptsById.GetValueOrDefault(selected.FinancialConceptId)
                    ) && (beside.Count > 0 || statesBankLine.Contains(id))
                    || HasComponentWitness(selected, beside)
                    || IsUnexplained(selected, beside);
            }
            // What any filing states of the bank's two lines for the figure's exact dates and currency.
            List<FinancialFact> LinesBeside(FinancialFact figure) =>
                RevenueFiling.TryOf(figure, out var filing)
                    ?
                    [
                        .. bankLines[figure.EquityIssuerId]
                            .Where(f =>
                                RevenueFiling.TryOf(f, out var own) && own.Period == filing.Period
                            ),
                    ]
                    : [];
            // Even the standard revenue tag can be a component. Load shared proof only where
            // this column has both bank parts and the candidate is smaller than its interest line.
            bool HasComponentWitness(FinancialFact candidate, IEnumerable<FinancialFact> parts)
            {
                if (!RevenueFiling.TryOf(candidate, out var filing))
                    return false;
                var column = parts
                    .Where(f =>
                        f.Form == candidate.Form
                        && f.FiledDate == candidate.FiledDate
                        && RevenueFiling.TryOf(f, out var own)
                        && own == filing
                    )
                    .ToList();
                return column.Exists(f =>
                        bankComponentIds.NetInterestIncome.Contains(f.FinancialConceptId)
                        && candidate.Value < Math.Abs(f.Value)
                    )
                    && column.Exists(f =>
                        bankComponentIds.NoninterestIncome.Contains(f.FinancialConceptId)
                    );
            }

            // A net interest tag can hold gross interest, which refuses the period's sum, and only other lines tell. They
            // are not asked for where the figure is its own filing's two lines added up and every other filing repeats
            // those. A tag that names net revenue also needs a line that shows the interest to be net, and so does a
            // net interest line that another filing repeats: that filing can show it to be gross.
            bool IsUnexplained(FinancialFact candidate, List<FinancialFact> beside)
            {
                if (beside.Count == 0)
                    return false;
                var interest = OwnLine(candidate, beside, BankTopLine.NetInterestIncomeAlias);
                var other = OwnLine(candidate, beside, BankTopLine.NoninterestIncomeAlias);
                return interest + other != candidate.Value
                    || beside.Exists(f =>
                        f.Value
                        != (
                            bankComponentIds.NetInterestIncome.Contains(f.FinancialConceptId)
                                ? interest
                                : other
                        )
                    )
                    || (
                        BankTopLine.IsNetOfInterest(
                            conceptsById.GetValueOrDefault(candidate.FinancialConceptId)
                        )
                        || beside.Exists(f =>
                            bankComponentIds.NetInterestIncome.Contains(f.FinancialConceptId)
                            && !IsOneFiling(f, candidate)
                        )
                    ) && !BankTopLine.StatesNetInterest(OwnColumn(candidate, read));
            }
            decimal? OwnLine(FinancialFact figure, List<FinancialFact> lines, string alias)
            {
                var ids =
                    alias == BankTopLine.NetInterestIncomeAlias
                        ? bankComponentIds.NetInterestIncome
                        : bankComponentIds.NoninterestIncome;
                return
                    lines
                        .Where(f => ids.Contains(f.FinancialConceptId) && IsOneFiling(f, figure))
                        .Select(f => f.Value)
                        .Distinct()
                        .ToList()
                        is [var amount]
                    ? amount
                    : null;
            }
            List<(string Tag, decimal Value)> OwnColumn(
                FinancialFact figure,
                List<FinancialFact> lines
            ) =>
                [
                    .. lines
                        .Where(f =>
                            f.EquityIssuerId == figure.EquityIssuerId
                            && bankComponentIds.Lines.ContainsKey(f.FinancialConceptId)
                            && IsOneFiling(f, figure)
                            && RevenueFiling.TryOf(f, out var own)
                            && RevenueFiling.TryOf(figure, out var filing)
                            && own.Period == filing.Period
                        )
                        .Select(f => (bankComponentIds.Lines[f.FinancialConceptId], f.Value)),
                ];
            static bool IsOneFiling(FinancialFact left, FinancialFact right) =>
                (left.AccessionNumber, left.FiledDate) == (right.AccessionNumber, right.FiledDate)
                && left.Form == right.Form;

            var proofs = new Dictionary<Guid, BankSumProof>();
            var readings = new Dictionary<Guid, BankTopLineFacts.ProofReading>();
            BankRevenueAfterProvision AfterProvisionOf(Guid id) =>
                readings.GetValueOrDefault(id)?.AfterProvisionRevenue
                ?? BankRevenueAfterProvision.None;
            // A tag after the loan loss provision leaves the period to its two lines. The series can keep them out beside a
            // year on another basis, which one period alone does not show. Every version of the lines is asked, since a
            // later report stamps the period with its own year.
            FinancialFact SumAlone(Guid id)
            {
                var own = facts.FindAll(f => f.EquityIssuerId == id);
                var tags = own.FindAll(f => conceptPriority.ContainsKey(f.FinancialConceptId));
                List<FinancialFact> Lines(IEnumerable<FinancialFact> from, HashSet<Guid> ids) =>
                    [.. from.Where(f => ids.Contains(f.FinancialConceptId))];
                var bank = new BankTopLineFacts.Components(
                    Lines(bankLines[id], bankComponentIds.NetInterestIncome),
                    Lines(bankLines[id], bankComponentIds.NoninterestIncome),
                    []
                ).With(readings[id]);
                var candidates = bank.Judge(conceptsById, tags);
                if (!tags.Exists(candidates.IsAfterProvision))
                    return null;
                var (sums, priority) = BankTopLine.Fold(
                    [],
                    Lines(own, bankComponentIds.NetInterestIncome),
                    Lines(own, bankComponentIds.NoninterestIncome),
                    conceptPriority
                );
                var sum = FinancialFactSeriesShaper.PickBestFact(
                    sums,
                    priority,
                    units: unitsByIssuer.GetValueOrDefault(id)
                );
                if (sum == null)
                    return null;
                // Only the tag of these very dates leaves a place for the sum.
                var samePeriod = tags.FindAll(SameSpan);
                if (!samePeriod.Exists(candidates.IsAfterProvision))
                    return null;
                if (
                    samePeriod.Exists(f =>
                        !candidates.Withholds(f) && !proofs[id].WithholdsFiledZero(f)
                    )
                )
                    return null;
                // Confirm can replace the selected operands, so judge the column it actually returns.
                return
                    bank.Confirm(sum) is { } confirmed
                    && SameSpan(confirmed)
                    && candidates.IsWholeSum(confirmed)
                    ? confirmed
                    : null;

                bool SameSpan(FinancialFact candidate) =>
                    (candidate.PeriodStart, candidate.PeriodEnd, candidate.Unit)
                    == (sum.PeriodStart, sum.PeriodEnd, sum.Unit);
            }
            if (banks.Count > 0)
            {
                var ordinary = banks.Where(id => !beforeInterest.Contains(id)).ToList();
                if (ordinary.Count > 0)
                    readings = await BankTopLineFacts.LoadProofReadings(
                        _financialFactRepository,
                        ordinary
                    );
                proofs = readings.ToDictionary(own => own.Key, own => own.Value.Proof);
                // A filed zero that states no revenue was one of the figures the pick started from. Only the proof
                // tells it, and every pick such a zero can have settled, the zero itself or a sum over it, has one here.
                foreach (
                    var g in byIssuer.Where(g =>
                        proofs.TryGetValue(g.Key, out var proof)
                        && g.Any(f =>
                            conceptPriority.ContainsKey(f.FinancialConceptId)
                            && proof.WithholdsFiledZero(f)
                        )
                    )
                )
                {
                    var selected = SelectFrom(g, proofs[g.Key]);
                    if (selected == null)
                        best.Remove(g.Key);
                    else
                        best[g.Key] = selected;
                    if (!IsBeforeInterest(g, selected))
                        continue;
                    beforeInterest.Add(g.Key);
                    proofs.Remove(g.Key);
                }
                var canonical = await BankRevenueSeries.ReadPeriods(
                    _financialFactRepository,
                    _financialConceptRepository,
                    _revenueTotalsOptIn,
                    beforeInterest,
                    year,
                    period,
                    yearsFromReports,
                    readings
                );
                // Where the filings refuse the sum, what each filing proves of its own revenue tag decides, and the
                // series has judged them all. The fold above cannot: it added the refused tag up.
                var refused = ordinary
                    .Where(id =>
                        proofs.TryGetValue(id, out var proof)
                        && facts.Exists(f =>
                            f.EquityIssuerId == id
                            && conceptPriority.ContainsKey(f.FinancialConceptId)
                            && (proof.RefusesRevenueOf(f) || AfterProvisionOf(id).ProvesAmountOf(f))
                        )
                    )
                    .ToHashSet();
                var judged = await BankRevenueSeries.ReadPeriods(
                    _financialFactRepository,
                    _financialConceptRepository,
                    _revenueTotalsOptIn,
                    refused,
                    year,
                    period,
                    yearsFromReports,
                    readings,
                    excludeDisputedProvision: true
                );
                foreach (var stockId in banks)
                {
                    if (refused.Contains(stockId))
                    {
                        if (judged.TryGetValue(stockId, out var stated))
                        {
                            best[stockId] = stated;
                            continue;
                        }
                        if (SumAlone(stockId) is { } alone)
                        {
                            best[stockId] = alone;
                            continue;
                        }
                        best.Remove(stockId);
                        // Only a tag left out beside the refused sum explains the gap.
                        var leftOut = facts.FindAll(f =>
                            f.EquityIssuerId == stockId
                            && conceptPriority.ContainsKey(f.FinancialConceptId)
                            && (
                                proofs[stockId].RefusesRevenueOf(f)
                                    && proofs[stockId].WithholdsRevenue(f, conceptsById)
                                || AfterProvisionOf(stockId).Read(f)
                                    == BankRevenueReading.AfterProvision
                            )
                        );
                        if (leftOut.Exists(proofs[stockId].WithholdsReportedComponent))
                            partialRevenue.Add(stockId);
                        else if (leftOut.Count > 0)
                            unprovenRevenue.Add(stockId);
                        continue;
                    }
                    if (beforeInterest.Contains(stockId))
                    {
                        // The filing's own basis is known here; its comparable history can
                        // select another measure only after considering the other periods.
                        var resolved = canonical.GetValueOrDefault(stockId);
                        if (resolved == null)
                            best.Remove(stockId);
                        else
                            best[stockId] = resolved;
                        continue;
                    }
                    var parts = facts
                        .Where(f => f.EquityIssuerId == stockId)
                        .ToLookup(f => f.FinancialConceptId);
                    var bank = new BankTopLineFacts.Components(
                        [.. bankComponentIds.NetInterestIncome.SelectMany(id => parts[id])],
                        [.. bankComponentIds.NoninterestIncome.SelectMany(id => parts[id])],
                        []
                    ).With(proofs.GetValueOrDefault(stockId, BankSumProof.None));
                    var candidate = best.GetValueOrDefault(stockId);
                    var concept =
                        candidate == null
                            ? null
                            : conceptsById.GetValueOrDefault(candidate.FinancialConceptId);
                    var confirmed = bank.Confirm(candidate, concept);
                    // What no filing states in this period is the series' to show, as the statement takes it.
                    if (
                        candidate == null
                            ? bank.Proof.Sums.Any(f =>
                                f.FiscalYear == year && f.FiscalPeriod == period
                            )
                            : bank.Proof.NeedsTwoReports(confirmed)
                    )
                        confirmed = await BankRevenueSeries.LoadReported(
                            _financialFactRepository,
                            _financialConceptRepository,
                            _revenueTotalsOptIn,
                            stockId,
                            year,
                            period,
                            yearsFromReports[stockId]
                        );
                    if (confirmed != null)
                        best[stockId] = confirmed;
                    else
                    {
                        best.Remove(stockId);
                        if (bank.Proof.WithholdsRevenueComponent(candidate, concept))
                            partialRevenue.Add(stockId);
                    }
                }
                // A bank can print the total of the line it never tags in its own statement.
                foreach (var stated in await StatedBankTotals(proofs, best, year, period))
                    best[stated.EquityIssuerId] = stated;

                // Only an issuer with an eligible loss needs the full series' basis check.
                var signedIssuers = proofs
                    .Where(pair =>
                    {
                        var selected = best.GetValueOrDefault(pair.Key);
                        var concept =
                            selected == null
                                ? null
                                : conceptsById.GetValueOrDefault(selected.FinancialConceptId);
                        return (selected == null || BankTopLine.IsFee(concept))
                            && pair.Value.ReadVerifiedNegativeRevenue()
                                .Exists(row =>
                                    (row.FiscalYear, row.FiscalPeriod) == (year, period)
                                    && (
                                        selected == null
                                        || BankSumProof.ReplacesFee(row, selected, concept)
                                    )
                                );
                    })
                    .Select(pair => pair.Key)
                    .ToList();
                foreach (
                    var (issuerId, row) in await BankRevenueSeries.ReadPeriods(
                        _financialFactRepository,
                        _financialConceptRepository,
                        _revenueTotalsOptIn,
                        signedIssuers,
                        year,
                        period,
                        yearsFromReports,
                        readings
                    )
                )
                    if (BankSumProof.IsVerifiedNegativeRevenue(row))
                        best[issuerId] = row;
            }
            if (foldsRevenue && period == SecFiscalPeriod.FullYear)
            {
                var replaced = await WithLaterReports(
                    best,
                    conceptPriority.Keys.ToList(),
                    conceptsById
                );
                // The later report's figure is another filing's, which nothing above has judged.
                var others = replaced
                    .Where(row => !ReferenceEquals(row.Value, best[row.Key]))
                    .ToDictionary(row => row.Key, row => row.Value);
                var unread = others
                    .Where(row =>
                        !proofs.ContainsKey(row.Key)
                        && IsUnexplained(row.Value, LinesBeside(row.Value))
                    )
                    .Select(row => row.Key)
                    .ToList();
                if (unread.Count > 0)
                {
                    foreach (
                        var (id, reading) in await BankTopLineFacts.LoadProofReadings(
                            _financialFactRepository,
                            unread
                        )
                    )
                    {
                        readings[id] = reading;
                        proofs[id] = reading.Proof;
                    }
                }
                foreach (
                    var id in others
                        .Where(row =>
                            proofs
                                .GetValueOrDefault(row.Key)
                                ?.WithholdsRevenue(row.Value, conceptsById) == true
                            || AfterProvisionOf(row.Key).Read(row.Value)
                                == BankRevenueReading.AfterProvision
                        )
                        .Select(row => row.Key)
                )
                {
                    replaced[id] = best[id];
                }
                best = replaced;
            }
            // The stated figure replaces the pick, also for an issuer the facts gave none; a year the host withholds
            // leaves the issuer without one, never with the facts' pick.
            if (annualMetric is { } metric)
                foreach (var stock in stocks.Where(stock => annual.Overrides(stock.Id, metric)))
                {
                    best.Remove(stock.Id);
                    if (annual.ComparableFor(stock.Id, metric, year) is { } stated)
                        best[stock.Id] = stated;
                }
            var mistagged =
                grossProfitComponents.Count == 0
                    ? []
                    : best.Where(entry =>
                        {
                            var stockFacts = facts
                                .Where(f => f.EquityIssuerId == entry.Key)
                                .ToList();
                            var picks = grossProfitComponents
                                .Select(c =>
                                    FinancialFactSeriesShaper.PickBestFact(
                                        stockFacts.Where(f => c.Ids.Contains(f.FinancialConceptId)),
                                        c.Priority,
                                        units: unitsByIssuer.GetValueOrDefault(entry.Key)
                                    )
                                )
                                .ToList();
                            return picks.All(pick => pick != null)
                                && GrossProfitMistag
                                    .MistaggedRows(
                                        [entry.Value],
                                        [picks[0]],
                                        [picks[1]],
                                        [picks[2]]
                                    )
                                    .Count > 0;
                        })
                        .Select(entry => entry.Key)
                        .ToHashSet();
            return (best, mistagged);
        }

        Dictionary<Guid, FinancialFact> bestByStock;
        HashSet<Guid> mistaggedStockIds;
        if (!calendar)
        {
            (bestByStock, mistaggedStockIds) = await Slice(fiscalYear);
        }
        else
        {
            var endingInYear = await Slice(fiscalYear);
            var endingNextYear = await Slice(fiscalYear + 1);
            var chosen = CalendarYearAlignment.Choose(
                fiscalYear,
                endingInYear.Best,
                endingNextYear.Best
            );
            bestByStock = chosen.ToDictionary(entry => entry.Key, entry => entry.Value.Fact);
            mistaggedStockIds = chosen
                .Where(entry =>
                    (
                        entry.Value.Stamp == fiscalYear ? endingInYear : endingNextYear
                    ).Mistagged.Contains(entry.Key)
                )
                .Select(entry => entry.Key)
                .ToHashSet();
        }
        if (noOwnConcepts && bestByStock.Count == 0)
            return null;

        return new FinancialFactComparison(bestByStock, mistaggedStockIds, conceptsById)
        {
            Annual = annual,
            PartialRevenueIssuerIds = partialRevenue
                .Where(id => !bestByStock.ContainsKey(id))
                .ToHashSet(),
            UnprovenRevenueIssuerIds = unprovenRevenue
                .Where(id => !bestByStock.ContainsKey(id))
                .ToHashSet(),
            Calculations = new FactCalculations(
                _factCalculationReader,
                annual,
                hostNetIncome.Values
            ),
        };
    }

    // The period's total of each bank left without one, where its own statement proves it, as GetFinancialFact shows it.
    // The year's other revenue is read with it: a year keeps one measure.
    private async Task<List<FinancialFact>> StatedBankTotals(
        Dictionary<Guid, BankSumProof> proofs,
        IReadOnlyDictionary<Guid, FinancialFact> best,
        int year,
        SecFiscalPeriod period
    )
    {
        bool IsMissing(FinancialFact figure) =>
            (figure.FiscalYear, figure.FiscalPeriod) == (year, period)
            && (
                !best.TryGetValue(figure.EquityIssuerId, out var selected)
                || BankStatedTotals.IsMissing(figure, [selected])
            );

        var issuerIds = BankStatedCandidates.Of(proofs.Values, IsMissing).IssuerIds;
        if (issuerIds.Count == 0)
            return [];
        FinancialConceptAliases.TryResolve(BankTopLine.RevenueAlias, out var refs);
        var lines = (
            await _financialConceptRepository.Resolve(
                refs.Select(c => c.Taxonomy).Distinct().ToList(),
                refs.Select(c => c.Tag).Distinct().ToList()
            )
        )
            .Where(line => refs.Any(c => (c.Taxonomy, c.Tag) == (line.Taxonomy, line.Tag)))
            .ToList();
        var conceptsById = lines.ToDictionary(
            line => line.Id,
            line => new FinancialConceptAliases.ConceptRef(line.Taxonomy, line.Tag)
        );
        // No stored revenue concept means no revenue, and an empty list of lines would read every line.
        List<FinancialFact> revenue =
            lines.Count == 0
                ? []
                : await _financialFactRepository
                    .GetConsolidatedByIssuerIds(issuerIds, lines)
                    .AsNoTracking()
                    .Where(f => f.FiscalYear == year && f.PeriodType == FactPeriodType.Duration)
                    .ToListAsync();
        var stated = await BankStatedTotalFacts.Load(
            _financialFactRepository,
            [.. issuerIds.Select(id => proofs[id])],
            revenue,
            conceptsById,
            IsMissing
        );
        return [.. issuerIds.SelectMany(id => stated.For(id).Fill([]))];
    }

    // A year a later annual report restates under another tag reads that report's figure, as GetFinancialFact shows it
    // (LaterReportRevenue). A host that states annual figures its own way says whether they do.
    private async Task<Dictionary<Guid, FinancialFact>> WithLaterReports(
        Dictionary<Guid, FinancialFact> best,
        List<Guid> conceptIds,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> conceptsById
    )
    {
        if (_annualFactsReader is { ReadsLaterReports: false })
            return best;
        return (
            await LaterReportRevenueFacts.Replace(
                _financialFactRepository,
                _reportedStatementRepository?.GetAll(),
                best.Values,
                conceptIds,
                conceptsById
            )
        ).ToDictionary(f => f.EquityIssuerId);
    }

    private Task<NetIncomeReading> ReadHostNetIncome(EquityIssuer stock) =>
        _netIncomeFactsReader == null
            ? Task.FromResult<NetIncomeReading>(null)
            : _netIncomeFactsReader.Read(stock);
}

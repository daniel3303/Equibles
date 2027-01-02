using System.ComponentModel;
using System.Globalization;
using System.Text;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Core.Contracts;
using Equibles.Core.Extensions;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.BusinessLogic.Extensions;
using Equibles.Errors.Data.Models;
using Equibles.Mcp;
using Equibles.Mcp.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.BusinessLogic.Calculations;
using Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;
using Equibles.Sec.FinancialFacts.BusinessLogic.NotedFigures;
using Equibles.Sec.FinancialFacts.BusinessLogic.ReleaseStatements;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Captures;
using Equibles.Sec.FinancialFacts.Mcp.Contracts;
using Equibles.Sec.FinancialFacts.Mcp.Helpers;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Equibles.Sec.FinancialFacts.Mcp.Tools;

[McpServerToolType]
public class FinancialFactsTools
{
    private const int MaxResultsCap = 200;
    private const int MaxTickers = 25;
    private const int MaxUnmarkedSeriesLagDays = 550;

    private readonly StatementFactRepository _financialFactRepository;
    private readonly FinancialConceptRepository _financialConceptRepository;
    private readonly EquityIssuerRepository _commonStockRepository;
    private readonly StockSplitRepository _stockSplitRepository;
    private readonly DocumentRepository _documentRepository;
    private readonly ReleaseStatementFigureRepository _releaseFigureRepository;
    private readonly McpToolRunner _runner;
    private readonly INetIncomeFactsReader _netIncomeFactsReader;
    private readonly FinancialConceptResolver _conceptResolver;
    private readonly FinancialFactComparisonReader _comparisonReader;
    private readonly FinancialConceptAnchorRepository _financialConceptAnchorRepository;
    private readonly FinancialConceptCalculationRepository _financialConceptCalculationRepository;
    private readonly IReadOnlyList<IStandInFactSource> _standInSources;
    private readonly IAnnualFinancialFactsReader _annualFactsReader;
    private readonly RevenueTotalsOptIn _revenueTotalsOptIn;
    private readonly ReportedFinancialStatementRepository _reportedStatementRepository;
    private readonly InterimReportForms _interimReportForms;
    private readonly AsFirstFiledRevenueQuarterOptIn _asFirstFiledRevenueOptIn;
    private readonly ReleaseStatedRevenueRepository _statedRevenueRepository;
    private readonly IDirectFinancialFact _direct;
    private readonly IFactCalculationReader _factCalculationReader;
    private readonly INotedFigureSource _notedFigureSource;
    private readonly ILogger<FinancialFactsTools> _logger;

    // The document repository is optional: a host without the filings module has no stored
    // earnings release to point at. Without an annual facts reader, annual rows are the facts',
    // where the statement repository proves the years later reports restated. Without a calculation
    // reader, every stored figure is a reported one. Without a noted figure source, a period no fact
    // fills has no row; the comparison is never given it.
    [ActivatorUtilitiesConstructor]
    public FinancialFactsTools(
        StatementFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        EquityIssuerRepository commonStockRepository,
        StockSplitRepository stockSplitRepository,
        ErrorManager errorManager,
        ILogger<FinancialFactsTools> logger,
        DocumentRepository documentRepository = null,
        ReleaseStatementFigureRepository releaseFigureRepository = null,
        INetIncomeFactsReader netIncomeFactsReader = null,
        FinancialConceptAnchorRepository financialConceptAnchorRepository = null,
        IEnumerable<IStandInFactSource> standInSources = null,
        FinancialConceptCalculationRepository financialConceptCalculationRepository = null,
        IAnnualFinancialFactsReader annualFactsReader = null,
        ReportedFinancialStatementRepository reportedStatementRepository = null,
        RevenueTotalsOptIn revenueTotalsOptIn = null,
        InterimReportForms interimReportForms = null,
        AsFirstFiledRevenueQuarterOptIn asFirstFiledRevenueOptIn = null,
        ReleaseStatedRevenueRepository statedRevenueRepository = null,
        IDirectFinancialFact direct = null,
        IFactCalculationReader factCalculationReader = null,
        INotedFigureSource notedFigureSource = null
    )
    {
        _notedFigureSource = notedFigureSource;
        _factCalculationReader = factCalculationReader;
        _direct = direct;
        _statedRevenueRepository = statedRevenueRepository;
        _asFirstFiledRevenueOptIn = asFirstFiledRevenueOptIn;
        _interimReportForms = interimReportForms ?? InterimReportForms.SixKOnly;
        _revenueTotalsOptIn = revenueTotalsOptIn;
        _reportedStatementRepository = reportedStatementRepository;
        _annualFactsReader = annualFactsReader;
        _netIncomeFactsReader = netIncomeFactsReader;
        _financialConceptAnchorRepository = financialConceptAnchorRepository;
        _financialConceptCalculationRepository = financialConceptCalculationRepository;
        _standInSources = [.. standInSources ?? []];
        _documentRepository = documentRepository;
        _releaseFigureRepository = releaseFigureRepository;
        _financialFactRepository = financialFactRepository;
        _financialConceptRepository = financialConceptRepository;
        _commonStockRepository = commonStockRepository;
        _stockSplitRepository = stockSplitRepository;
        _logger = logger;
        _runner = new McpToolRunner(logger, errorManager.AsMcpErrorReporter());
        _conceptResolver = new FinancialConceptResolver(
            financialFactRepository,
            financialConceptRepository
        );
        _comparisonReader = new FinancialFactComparisonReader(
            financialFactRepository,
            financialConceptRepository,
            netIncomeFactsReader,
            financialConceptAnchorRepository,
            _standInSources,
            financialConceptCalculationRepository,
            annualFactsReader,
            reportedStatementRepository,
            revenueTotalsOptIn,
            factCalculationReader
        );
    }

    // The earlier signatures, for a host compiled against one: to a compiled caller an added optional parameter is
    // another signature. They have no defaults, so a call that leaves arguments out binds to the constructor above,
    // which is also the one a container builds.
    public FinancialFactsTools(
        StatementFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        EquityIssuerRepository commonStockRepository,
        StockSplitRepository stockSplitRepository,
        ErrorManager errorManager,
        ILogger<FinancialFactsTools> logger,
        DocumentRepository documentRepository,
        ReleaseStatementFigureRepository releaseFigureRepository,
        INetIncomeFactsReader netIncomeFactsReader,
        FinancialConceptAnchorRepository financialConceptAnchorRepository,
        IEnumerable<IStandInFactSource> standInSources,
        FinancialConceptCalculationRepository financialConceptCalculationRepository,
        IAnnualFinancialFactsReader annualFactsReader,
        ReportedFinancialStatementRepository reportedStatementRepository,
        RevenueTotalsOptIn revenueTotalsOptIn,
        InterimReportForms interimReportForms,
        AsFirstFiledRevenueQuarterOptIn asFirstFiledRevenueOptIn,
        ReleaseStatedRevenueRepository statedRevenueRepository,
        IDirectFinancialFact direct
    )
        : this(
            financialFactRepository,
            financialConceptRepository,
            commonStockRepository,
            stockSplitRepository,
            errorManager,
            logger,
            documentRepository,
            releaseFigureRepository,
            netIncomeFactsReader,
            financialConceptAnchorRepository,
            standInSources,
            financialConceptCalculationRepository,
            annualFactsReader,
            reportedStatementRepository,
            revenueTotalsOptIn,
            interimReportForms,
            asFirstFiledRevenueOptIn,
            statedRevenueRepository,
            direct,
            factCalculationReader: null
        ) { }

    public FinancialFactsTools(
        StatementFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        EquityIssuerRepository commonStockRepository,
        StockSplitRepository stockSplitRepository,
        ErrorManager errorManager,
        ILogger<FinancialFactsTools> logger,
        DocumentRepository documentRepository,
        ReleaseStatementFigureRepository releaseFigureRepository,
        INetIncomeFactsReader netIncomeFactsReader,
        FinancialConceptAnchorRepository financialConceptAnchorRepository,
        IEnumerable<IStandInFactSource> standInSources,
        FinancialConceptCalculationRepository financialConceptCalculationRepository,
        IAnnualFinancialFactsReader annualFactsReader,
        ReportedFinancialStatementRepository reportedStatementRepository,
        RevenueTotalsOptIn revenueTotalsOptIn,
        InterimReportForms interimReportForms,
        AsFirstFiledRevenueQuarterOptIn asFirstFiledRevenueOptIn,
        ReleaseStatedRevenueRepository statedRevenueRepository,
        IDirectFinancialFact direct,
        IFactCalculationReader factCalculationReader
    )
        : this(
            financialFactRepository,
            financialConceptRepository,
            commonStockRepository,
            stockSplitRepository,
            errorManager,
            logger,
            documentRepository,
            releaseFigureRepository,
            netIncomeFactsReader,
            financialConceptAnchorRepository,
            standInSources,
            financialConceptCalculationRepository,
            annualFactsReader,
            reportedStatementRepository,
            revenueTotalsOptIn,
            interimReportForms,
            asFirstFiledRevenueOptIn,
            statedRevenueRepository,
            direct,
            factCalculationReader,
            notedFigureSource: null
        ) { }

    [McpServerTool(Name = "GetFinancialFact", Title = "Financial Concept Lookup", ReadOnly = true)]
    [Description(
        "Get one financial concept (e.g. revenue, net income, diluted EPS, total assets, operating cash flow) over time for a company, from SEC Company Facts (structured XBRL), or the issuer's regulatory filings for a listing outside the US. For shares-issued, see the period-end legal count including treasury shares, without split adjustment. Otherwise latest restated values unless asOriginallyReported is set: one row per fiscal period for flows, per as-of date for balances and share counts, each with its actual start/end; rows marked (calculated) are figures no filing states; fiscal years and quarters follow the company's own calendar. Warns when the alias ends well before the company's other facts, which can indicate an XBRL tag change. Adds a newer earnings release's figures as preliminary, or names that 8-K. Dimensioned disclosures such as customer concentration are not covered. For a full statement use GetFinancialStatement; to compare peers use CompareFinancialFact."
    )]
    public Task<string> GetFinancialFact(
        [Description(
            "Stock ticker, e.g. AAPL or MSFT, MIC:TICKER for a non-US listing (XPAR:AIR), or a US listing's ID"
        )]
            string ticker,
        [Description(
            "Concept alias: 'revenue', 'net-income', 'eps-diluted', 'total-assets', 'operating-cash-flow'; an unknown value lists every alias"
        )]
            string concept,
        [Description("Only this SEC form, '10-K' or '10-Q'")] string form = null,
        [Description("Earliest period end, YYYY-MM-DD")] string fromDate = null,
        [Description("Latest period end, YYYY-MM-DD")] string toDate = null,
        [Description("Periods to return, newest first (default 40, max 200)")] int maxResults = 40,
        [Description(
            "true: each period's earliest available filed value instead of the latest restatement; Source Report says whether it is that period's own report, a later one, or not confirmed; calculated rows stay, marked (default false)"
        )]
            bool asOriginallyReported = false,
        [Description(
            "'FY', 'Q1' to 'Q4', or 'H1'/'H2' where the company reported half-years. A quarterly reporter's year-end balance answers 'Q4' too. For additive income and cash-flow lines, a missing fourth quarter or second half is shown as (derived) when one compatible set of figures supports the year and its earlier quarters or first half; form-filtered and originally reported reads show filed figures only"
        )]
            string fiscalPeriod = null
    )
    {
        return _runner.Execute(
            async () =>
            {
                if (string.IsNullOrWhiteSpace(ticker))
                    return "A ticker symbol is required.";

                if (string.IsNullOrWhiteSpace(concept))
                    return $"A concept is required. {SupportedAliasesNote()}";

                var (stock, stockError) =
                    await _commonStockRepository.ResolveIssuerIncludingDelisted(ticker);
                if (stockError != null)
                    return McpToolExecutor.MarkTickerResolutionError(ticker, stockError);

                var known = FinancialConceptAliases.TryResolveReported(
                    concept,
                    out var conceptRefs
                );
                if (!known && !IsDirect(concept))
                    return $"Unknown concept '{concept}'. {SupportedAliasesNote()}";

                DocumentType formFilter = null;
                if (!string.IsNullOrWhiteSpace(form))
                {
                    formFilter = DocumentType.FromDisplayName(form.Trim());
                    if (formFilter == null)
                        return $"Unknown form '{form}'. Use e.g. '10-K' or '10-Q'.";
                }

                if (!TryParseBound(fromDate, out var fromBound))
                    return $"Unknown date '{fromDate}'. Use YYYY-MM-DD.";
                if (!TryParseBound(toDate, out var toBound))
                    return $"Unknown date '{toDate}'. Use YYYY-MM-DD.";

                SecFiscalPeriod? periodFilter = null;
                if (!string.IsNullOrWhiteSpace(fiscalPeriod))
                {
                    if (
                        !FactArgs.TryParsePeriod(
                            fiscalPeriod,
                            out var parsedPeriod,
                            halfYears: true
                        )
                    )
                        return McpOutput.InvalidArgument(
                            "fiscalPeriod",
                            fiscalPeriod,
                            "'FY', 'Q1'..'Q4', 'H1' or 'H2'"
                        );
                    periodFilter = parsedPeriod;
                }

                if (!known)
                    return await _direct.History(
                        stock,
                        formFilter,
                        fromBound,
                        toBound,
                        periodFilter,
                        Math.Clamp(maxResults, 1, MaxResultsCap),
                        asOriginallyReported
                    );

                // conceptId → alias priority (0 = the alias's primary tag). Used
                // to break ties deterministically when one period carries facts
                // under several of the alias's tags (the ASC 606 transition).
                var (conceptPriority, conceptsById) = await ResolveConcepts(conceptRefs);
                // A host that states the issuer's annual figures (IAnnualFinancialFactsReader) replaces the annual
                // rows of the default reading; a form filter or the as-originally-reported reading asks for filed
                // figures, which stay the facts'.
                var annualMetric =
                    formFilter == null && !asOriginallyReported
                        ? AnnualFactsMetrics.Of(conceptRefs)
                        : null;
                var annual =
                    annualMetric == null
                        ? AnnualFactRows.Empty
                        : await AnnualFactRows.Read(_annualFactsReader, [stock]);
                var statedAnnual = annualMetric is { } stated
                    ? annual.Annual(stock.Id, stated)
                    : null;
                string NothingIngested()
                {
                    AnswerOutcome.Mark(AnswerOutcome.NoData, EquityListingSymbol.Display(stock));
                    return $"No '{concept}' data has been ingested for {EquityListingSymbol.Display(stock)}.";
                }
                var standIns = AnchoredStandIns
                    .ForAll(conceptRefs)
                    .Where(s =>
                        AnchoredStandInFacts.CanLoad(
                            s,
                            _financialConceptAnchorRepository,
                            _standInSources
                        )
                    )
                    .ToList();
                // What a host holds outside its facts for the line, printed for a period nothing else fills.
                var noted = await NotedFigureRows.Read(
                    _notedFigureSource,
                    stock,
                    conceptRefs,
                    areBalances: FinancialConceptAliases.IsInstant(concept),
                    _logger
                );
                // An alias read past its own concepts, as depreciation's sums and the stand-ins are, reads them where
                // no concept of its own was ingested, as the statement does: a database holding only a company that
                // tags its capex as payments for capital improvements has no concept of the alias.
                var noOwnConcepts =
                    conceptPriority.Count == 0 && (statedAnnual == null || statedAnnual.Count == 0);
                // A bank can report its whole top line through the two components alone.
                var readsRevenue = BankTopLine.IsRevenue(conceptRefs);
                if (
                    noOwnConcepts
                    && !readsRevenue
                    && noted.IsEmpty
                    && standIns.Count == 0
                    && !DepreciationTotal.IsFamily(conceptRefs)
                )
                    return NothingIngested();

                var issuerFacts = _financialFactRepository.GetConsolidatedByIssuerId(stock.Id);
                List<FinancialFact> facts;
                // Depreciation and amortization leaves out a slice tagged beside the total and
                // sums its two parts where no total is tagged (DepreciationTotal).
                if (DepreciationTotal.IsFamily(conceptRefs))
                {
                    var depreciation = await DepreciationTotalFacts.Load(
                        _financialFactRepository,
                        _financialConceptRepository,
                        [stock.Id],
                        financialConceptAnchorRepository: _financialConceptAnchorRepository,
                        financialConceptCalculationRepository: _financialConceptCalculationRepository
                    );
                    (facts, conceptPriority) = (depreciation.Facts, depreciation.Priority);
                }
                // Diluted EPS reads a continuing-operations figure for a period the filer tags no
                // other and reports no discontinued operations (ContinuingOperationsEps).
                else if (ContinuingOperationsEps.IsFamily(conceptRefs))
                {
                    var eps = await ContinuingOperationsEpsFacts.Load(
                        _financialFactRepository,
                        _financialConceptRepository,
                        [stock.Id]
                    );
                    (facts, conceptPriority) = (eps.Facts, eps.Priority);
                    foreach (var (conceptId, conceptRef) in eps.ConceptsById)
                        conceptsById.TryAdd(conceptId, conceptRef);
                }
                else
                    facts = await issuerFacts
                        .Where(f => conceptPriority.Keys.Contains(f.FinancialConceptId))
                        .ToListAsync();
                // An alias with anchored stand-ins reads them where its own lines state nothing, each
                // definition filling what the ones before it leave (AnchoredStandIn).
                foreach (var anchoredStandIn in standIns)
                {
                    var history = await AnchoredStandInFacts.Load(
                        anchoredStandIn,
                        _financialFactRepository,
                        _financialConceptRepository,
                        _financialConceptAnchorRepository,
                        [stock.Id],
                        sources: _standInSources,
                        financialConceptCalculationRepository: _financialConceptCalculationRepository,
                        asOriginallyReported: asOriginallyReported
                    );
                    (facts, conceptPriority) = history.Fold(facts, conceptPriority);
                }
                // A balance sheet line reads the filing its whole sheet reads (SingleFilingSheets), judged after the
                // folds so a figure they refuse never returns. A form filter and the as-originally-reported reading ask
                // for filed figures, and a note's disclosure as of a date is no line of the sheet.
                var balancesAsFiled = facts;
                if (
                    FinancialStatementConcepts.IsBalanceSheetLine(conceptRefs)
                    && formFilter == null
                    && !asOriginallyReported
                )
                    facts = (
                        await SingleFilingSheetFacts.Load(
                            _financialFactRepository,
                            _financialConceptRepository,
                            [stock.Id]
                        )
                    ).ReadLine(facts, conceptPriority);
                // The alias's rows as filed, before any reading below replaces one.
                var filedFacts = facts;
                var revenueTotals = ComparableRevenueTotals.None;
                var withheld = WithheldBankRevenue.None;
                var normalizedNetInterest = NormalizedNetInterestIncome.Unchanged(facts);
                BankTopLineFacts.Components bank = null;
                if (readsRevenue)
                {
                    revenueTotals = await RevenueTotalFacts.LoadAlias(
                        _revenueTotalsOptIn,
                        _financialFactRepository,
                        _financialConceptRepository,
                        [stock.Id],
                        held: filedFacts
                    );
                    if (asOriginallyReported)
                        revenueTotals = revenueTotals.AsOriginallyReported();
                    bank = await BankTopLineFacts.Load(
                        _financialFactRepository,
                        _financialConceptRepository,
                        stock.Id
                    );
                    (facts, conceptPriority, withheld) = bank.Read(
                        facts,
                        conceptPriority,
                        conceptsById,
                        revenueTotals,
                        asOriginallyReported
                    );
                    if (!asOriginallyReported && formFilter == null)
                        (facts, withheld) = bank.WithoutContradicted(facts, withheld);
                    facts = bank.WithConfirmedYears(
                        facts,
                        conceptPriority,
                        withheld,
                        asOriginallyReported
                    );
                }
                else if (NormalizedNetInterestIncome.IsNetInterestIncome(conceptRefs))
                {
                    normalizedNetInterest = await NormalizedNetInterestIncomeFacts.Read(
                        _financialFactRepository,
                        [stock.Id],
                        facts,
                        conceptPriority.Keys.ToHashSet(),
                        formFilter: formFilter
                    );
                    facts = normalizedNetInterest.Facts;
                }
                if (
                    noOwnConcepts
                    && noted.IsEmpty
                    && facts.Count == 0
                    && (
                        bank == null
                        || (
                            BankStatedCandidates
                                .Of([bank.Proof], _ => true, asOriginallyReported)
                                .IsEmpty
                            && bank.Proof.ReadVerifiedNegativeRevenue(asOriginallyReported).Count
                                == 0
                        )
                    )
                )
                    return NothingIngested();
                // The operating-expenses and total-costs lines continue through a filer's
                // operating costs where its history proves them one line (OperatingCostsContinuation).
                var claimableAlias = OperatingCostsContinuation.ClaimableAlias(conceptRefs);
                if (claimableAlias != null)
                {
                    var operatingCosts = await LoadOperatingCostsClaimedBy(
                        claimableAlias,
                        issuerFacts
                    );
                    (facts, conceptPriority) = OperatingCostsContinuation.Fold(
                        claimableAlias,
                        claimableAlias,
                        facts,
                        conceptPriority,
                        operatingCosts.Facts
                    );
                    foreach (var (conceptId, conceptRef) in operatingCosts.ConceptsById)
                        conceptsById.TryAdd(conceptId, conceptRef);
                }
                // A foreign filer's owners' profit tagged with the opposite sign reads the sign its
                // filing proves; the as-originally-reported reading keeps the tag (OwnersProfitSign).
                IReadOnlySet<FinancialFact> ownersProfitNegated = new HashSet<FinancialFact>();
                // A host that proves the issuer's net income its own way states the line read here
                // (INetIncomeFactsReader); the as-originally-reported reading keeps the tags.
                var hostNetIncome =
                    OwnersProfitSign.IsNetIncome(conceptRefs) && !asOriginallyReported
                        ? await ReadHostNetIncome(stock)
                        : null;
                // The figures half-years are read from. A host states net income by quarter and year only, so
                // beside it they are the filings' own figures of the profit it states, the owners'.
                var (halfYearFacts, halfYearPriority) = (facts, conceptPriority);
                if (hostNetIncome != null)
                {
                    halfYearFacts = facts
                        .Where(f =>
                            conceptsById.TryGetValue(f.FinancialConceptId, out var reference)
                            && OwnersProfitSign.IsOwnersProfit(reference.Taxonomy, reference.Tag)
                        )
                        .ToList();
                    facts = [.. hostNetIncome.Facts];
                    conceptPriority = hostNetIncome.Concepts.Keys.ToDictionary(id => id, _ => 0);
                    foreach (var (conceptId, conceptRef) in hostNetIncome.Concepts)
                        conceptsById.TryAdd(conceptId, conceptRef);
                }
                else if (OwnersProfitSign.IsNetIncome(conceptRefs) && !asOriginallyReported)
                {
                    var ownersReading = await OwnersProfitSignFacts.Read(
                        _financialFactRepository,
                        _financialConceptRepository,
                        [stock.Id],
                        facts,
                        conceptPriority.Keys.ToHashSet()
                    );
                    (facts, ownersProfitNegated) = (ownersReading.Facts, ownersReading.Negated);
                    halfYearFacts = facts;
                }
                var halfYearReporting = HalfYearReporting.None;
                if (
                    !FinancialConceptAliases.IsInstant(concept)
                    && HalfYearReporting.MayHold(halfYearFacts, _interimReportForms)
                )
                {
                    halfYearReporting = await HalfYearFacts.Load(
                        _financialFactRepository,
                        _financialConceptRepository,
                        stock.Id,
                        _interimReportForms
                    );
                    if (hostNetIncome != null)
                    {
                        var ownersReading = await OwnersProfitSignFacts.Read(
                            _financialFactRepository,
                            _financialConceptRepository,
                            [stock.Id],
                            halfYearFacts,
                            halfYearPriority.Keys.ToHashSet()
                        );
                        (halfYearFacts, ownersProfitNegated) = (
                            ownersReading.Facts,
                            ownersReading.Negated
                        );
                    }
                }
                var companyLatestPeriodEnd = await _financialFactRepository
                    .GetConsolidatedByIssuerId(stock.Id)
                    .MaxAsync(f => (DateOnly?)f.PeriodEnd);

                // A quarter the filer reports only inside a cumulative figure (six or nine months, or
                // the year) is worked out from that fiscal year's own figures and marked; a form filter
                // or the as-originally-reported reading asks for filed figures only.
                var derived = new HashSet<FinancialFact>(ReferenceEqualityComparer.Instance);
                var firstFiled =
                    !asOriginallyReported && BankTopLine.IsRevenue(conceptRefs)
                        ? await FirstFiledReleaseCheckReader.Load(
                            _asFirstFiledRevenueOptIn,
                            _statedRevenueRepository,
                            _releaseFigureRepository,
                            stock.Id
                        )
                        : null;
                var picked = normalizedNetInterest.FilterDerived(
                    PickRows(
                        concept,
                        facts,
                        conceptPriority,
                        hostNetIncome,
                        revenueTotals,
                        filedFacts,
                        asOriginallyReported,
                        formFilter,
                        derived,
                        firstFiled,
                        yearsFromReports: stock.FiscalYearsFromReports,
                        withheld: withheld,
                        bankPeriods: bank?.Proof.Periods,
                        balancesAsFiled: balancesAsFiled
                    )
                );
                // A year a later annual report restates under another tag shows that report's figure
                // (LaterReportRevenue), read after the quarters are worked out so they keep the year as
                // its own report filed it. A form filter and the as-originally-reported reading ask for
                // filed figures, and a host that states annual figures its own way says whether its rows do.
                // Each such year is kept with the figure its own report filed.
                var restatedYears = new Dictionary<FinancialFact, decimal>(
                    ReferenceEqualityComparer.Instance
                );
                if (
                    _annualFactsReader is null or { ReadsLaterReports: true }
                    && statedAnnual == null
                    && formFilter == null
                    && !asOriginallyReported
                    && BankTopLine.IsRevenue(conceptRefs)
                )
                {
                    var filed = picked;
                    picked = withheld.Standing(
                        filed,
                        await LaterReportRevenueFacts.Replace(
                            _financialFactRepository,
                            _reportedStatementRepository?.GetAll(),
                            filed,
                            conceptPriority.Keys.ToList(),
                            conceptsById
                        )
                    );
                    foreach (var (own, later) in filed.Zip(picked))
                        if (!ReferenceEquals(own, later))
                            restatedYears.Add(later, own.Value);
                }
                // The stated annual rows replace the picked ones after the quarters are worked out, so every quarter
                // stays the facts'; the coverage the note judges is then the history shown.
                if (annualMetric is { } replacedMetric)
                {
                    picked = annual.ReplaceAnnual(stock.Id, replacedMetric, picked);
                    foreach (var year in picked.Where(annual.IsRestated))
                        restatedYears.Add(year, annual.InOwnReport(year).Value);
                }
                if (firstFiled != null && restatedYears.Count > 0)
                {
                    picked = LaterReportRevenue.MarkFirstFiledQuarters(
                        picked,
                        restatedYears.Keys,
                        facts,
                        firstFiled
                    );
                    derived.UnionWith(picked.Where(f => f.AsFirstFiled));
                }
                // A host's own quarters are the host's to hold back.
                if (hostNetIncome == null)
                    picked = DerivedFourthQuarter.WithoutReplacedYears(picked);
                // A second half is worked out from the year shown, so the half-years follow every replacement of it.
                List<FinancialFact> HalfYearRows(
                    IReadOnlyCollection<FinancialFact> beside,
                    bool original,
                    DocumentType onForm
                ) =>
                    withheld.Standing(
                        normalizedNetInterest.FilterDerived(
                            HalfYearSelection.ForSeries(
                                concept,
                                halfYearReporting,
                                halfYearFacts,
                                halfYearPriority,
                                beside,
                                revenueTotals,
                                original,
                                onForm
                            )
                        )
                    );
                List<FinancialFact> ReadWithoutFirstFiled(List<FinancialFact> rows)
                {
                    if (!rows.Exists(f => f.AsFirstFiled))
                        return rows;
                    // Rendering tracks derived facts by reference, including the freshly picked baseline rows.
                    var without = normalizedNetInterest.FilterDerived(
                        PickRows(
                            concept,
                            facts,
                            conceptPriority,
                            hostNetIncome,
                            revenueTotals,
                            filedFacts,
                            false,
                            null,
                            derived,
                            firstFiled: null,
                            yearsFromReports: stock.FiscalYearsFromReports,
                            withheld: withheld,
                            bankPeriods: bank?.Proof.Periods
                        )
                    );
                    return DerivedFourthQuarter.WithoutReplacedYears([
                        .. without.Where(f => f.FiscalPeriod != SecFiscalPeriod.FullYear),
                        .. rows.Where(f => f.FiscalPeriod == SecFiscalPeriod.FullYear),
                    ]);
                }

                // Notes see the filled reading before they can decide whether a first-filed quarter is an addition.
                List<FinancialFact> BesideNoted(
                    List<FinancialFact> candidates,
                    List<FinancialFact> current,
                    IReadOnlyCollection<FinancialFact> halfYearRows,
                    IReadOnlyCollection<ReleaseStatementFigure> releases,
                    Func<FinancialFact, bool> keepingInputs
                )
                {
                    if (!candidates.Exists(f => f.AsFirstFiled))
                        return current;
                    var notes = noted.Beside(
                        [.. current, .. halfYearRows],
                        filedFacts,
                        conceptRefs,
                        form: null,
                        earliestFiled: false,
                        releases
                    );
                    return BankRevenueSeries.OverlayFirstFiled(
                        candidates,
                        current,
                        firstFiled,
                        keepingInputs,
                        f => !notes.Exists(row => noted.Fills(f, row))
                    );
                }
                var withoutFirstFiled = ReadWithoutFirstFiled(picked);
                var halfYears = HalfYearRows(withoutFirstFiled, asOriginallyReported, formFilter);
                derived.UnionWith(halfYears.Where(f => f.WorkedOutFrom != null));
                bool InRequestedDates(DateOnly periodEnd) =>
                    (fromBound == null || periodEnd >= fromBound.Value)
                    && (toBound == null || periodEnd <= toBound.Value);
                bool InRequestedSpan(FinancialFact f) =>
                    (periodFilter == null || f.FiscalPeriod == periodFilter.Value)
                    && InRequestedDates(f.PeriodEnd);
                // A bank's total only its own statement names fills what is still missing, after every figure is
                // worked out. Request the filings behind shown periods and their calculated inputs.
                List<FinancialFact> finished = [.. withoutFirstFiled, .. halfYears];
                Func<FinancialFact, bool> bankScope =
                    bank == null
                        ? InRequestedSpan
                        : BankStatedTotals.ScopeWithInputs(
                            finished,
                            InRequestedSpan,
                            asOriginallyReported
                        );
                var bankTotals =
                    bank == null
                        ? BankStatedTotals.None
                        : await BankStatedTotalFacts.Load(
                            _financialFactRepository,
                            [bank.Proof],
                            filedFacts,
                            conceptsById,
                            // A host that states annual figures its own way answers for every year.
                            figure =>
                                bankScope(figure)
                                && (
                                    statedAnnual == null
                                    || figure.FiscalPeriod != SecFiscalPeriod.FullYear
                                )
                                && BankStatedTotals.IsMissing(
                                    figure,
                                    finished,
                                    asOriginallyReported
                                ),
                            asOriginallyReported: asOriginallyReported
                        );
                var filled = bankTotals.Fill(finished, asOriginallyReported, formFilter);
                Func<FinancialFact, bool> keepingSignedInputs = _ => true;
                if (bank != null)
                {
                    var dependents = filled
                        .Concat(picked.Where(row => row.AsFirstFiled))
                        .Where(InRequestedSpan);
                    (filled, keepingSignedInputs) =
                        bank.Proof.FillVerifiedNegativeRevenueForPeriods(
                            filled,
                            filled,
                            dependents,
                            conceptsById,
                            asOriginallyReported,
                            formFilter,
                            inScope: InRequestedSpan,
                            eligible: figure =>
                                figure.FiscalPeriod != SecFiscalPeriod.FullYear
                                || statedAnnual == null
                        );
                }
                var current = withoutFirstFiled;
                if (!ReferenceEquals(finished, filled))
                {
                    var halfYearRows = halfYears.ToHashSet<FinancialFact>(
                        ReferenceEqualityComparer.Instance
                    );
                    current = filled.FindAll(f => !halfYearRows.Contains(f));
                    halfYears = filled.FindAll(halfYearRows.Contains);
                }
                var latestStated = current
                    .Where(f =>
                        (BankStatedTotals.IsStated(f) || BankSumProof.IsVerifiedNegativeRevenue(f))
                        && InRequestedSpan(f)
                    )
                    .Max(f => (DateOnly?)f.PeriodEnd);
                // Apply the same release selection used in the answer before notes can fill a period.
                var releaseFigures =
                    formFilter == null
                        ? ReleaseFigureReader
                            .ForAlias(
                                await PreliminaryReleaseFigures.Load(
                                    _releaseFigureRepository,
                                    _financialFactRepository,
                                    _stockSplitRepository,
                                    stock.Id
                                ),
                                concept
                            )
                            .Where(figure =>
                                InRequestedDates(figure.PeriodEnd)
                                && (
                                    periodFilter == null
                                    || ReleaseFigureReader
                                        .PeriodOf(figure)
                                        .Answers(periodFilter.Value)
                                )
                            )
                            .ToList()
                        : [];
                var keepingInputs = BankStatedTotals.KeepingInputs(finished, filled);
                picked = BesideNoted(
                    picked,
                    current,
                    halfYears,
                    releaseFigures,
                    row => keepingInputs(row) && keepingSignedInputs(row)
                );
                // Every row is chosen and worked out by here. The noted rows keep to a list of their own, which only
                // the table and its notes read. A stored fact comes first even where this reading shows none for its
                // period, because a form filter or a rule left it out.
                var notedRows = noted.Beside(
                    [.. picked, .. halfYears],
                    filedFacts,
                    conceptRefs,
                    formFilter,
                    earliestFiled: asOriginallyReported,
                    releaseFigures
                );
                if (
                    periodFilter is SecFiscalPeriod.H1 or SecFiscalPeriod.H2
                    && FinancialConceptAliases.IsInstant(concept)
                )
                {
                    picked = BalancesAtEndOf(periodFilter.Value, picked);
                    notedRows = BalancesAtEndOf(periodFilter.Value, notedRows);
                }
                else if (
                    periodFilter == SecFiscalPeriod.Q4
                    && FinancialConceptAliases.IsInstant(concept)
                )
                    picked = WithFourthQuarterBalances(
                        picked,
                        await QuarterlyBalanceDates.Load(issuerFacts),
                        PickInstantRows(
                            facts.FindAll(f => f.FiscalPeriod == SecFiscalPeriod.Q4),
                            conceptPriority,
                            asOriginallyReported,
                            formFilter,
                            balancesAsFiled.FindAll(f => f.FiscalPeriod == SecFiscalPeriod.Q4)
                        )
                    );
                else
                    picked = [.. picked, .. halfYears];
                var aliasLatestPeriodEnd =
                    statedAnnual != null
                        ? picked.Count == 0
                            ? (DateOnly?)null
                            : picked.Max(f => f.PeriodEnd)
                        : facts.Count == 0
                            ? null
                            : facts.Max(f => f.PeriodEnd);
                if (
                    latestStated is { } statedEnd
                    && (aliasLatestPeriodEnd == null || statedEnd > aliasLatestPeriodEnd)
                )
                    aliasLatestPeriodEnd = statedEnd;
                // A noted row is on record, so it moves the end of what the note calls missing.
                if (
                    notedRows.Max(f => (DateOnly?)f.PeriodEnd) is { } notedEnd
                    && (aliasLatestPeriodEnd == null || notedEnd > aliasLatestPeriodEnd)
                )
                    aliasLatestPeriodEnd = notedEnd;
                var coverageNote = BuildCoverageNote(
                    EquityListingSymbol.Display(stock),
                    aliasLatestPeriodEnd,
                    companyLatestPeriodEnd
                );
                var perPeriod = picked
                    .Concat(notedRows)
                    .Where(InRequestedSpan)
                    .OrderByDescending(f => f.PeriodEnd)
                    .ToList();

                var printed = perPeriod.Take(Math.Clamp(maxResults, 1, MaxResultsCap)).ToList();
                // What the answer goes on to check, sum up and compare is the rows without the noted ones.
                var shown = printed.Where(f => noted.Of(f) == null).ToList();
                var shownNoted = printed.Where(f => noted.Of(f) != null).ToList();
                // A form filter cuts rows and changes no reason, so why a period is empty is read from the answer
                // without it.
                var (reasonFacts, reasonWithheld, reasonRows) = (facts, withheld, picked);
                HashSet<(int, SecFiscalPeriod)> onForm = null;
                if (bank != null && formFilter != null)
                {
                    if (!asOriginallyReported)
                        (reasonFacts, reasonWithheld) = bank.WithoutContradicted(facts, withheld);
                    reasonRows =
                    [
                        .. picked,
                        .. PickRows(
                            concept,
                            reasonFacts,
                            conceptPriority,
                            hostNetIncome,
                            revenueTotals,
                            filedFacts,
                            asOriginallyReported,
                            null,
                            new HashSet<FinancialFact>(ReferenceEqualityComparer.Instance),
                            firstFiled,
                            yearsFromReports: stock.FiscalYearsFromReports,
                            withheld: reasonWithheld,
                            bankPeriods: bank.Proof.Periods
                        ),
                    ];
                    // A period none of whose figures is on the form is missing because of the filter.
                    onForm = reasonWithheld
                        .Quarters(reasonFacts)
                        .Concat(reasonWithheld.Years)
                        .Where(f => StatementTableForms.Filed(f.Form) == formFilter)
                        .Select(f => (f.FiscalYear, f.FiscalPeriod))
                        .ToHashSet();
                }
                bool IsAskedFor(FinancialFact f) =>
                    onForm?.Contains((f.FiscalYear, f.FiscalPeriod)) != false && InRequestedSpan(f);
                bool IsLeftEmpty(FinancialFact f) =>
                    IsAskedFor(f)
                    && (printed.Count == perPeriod.Count || f.PeriodEnd >= printed[^1].PeriodEnd)
                    && !shownNoted.Exists(row => noted.Fills(f, row));
                var emptyQuarters = OtherBasisNote(
                    stock,
                    (bank?.OnAnotherBasis(reasonWithheld, reasonFacts, reasonRows) ?? []).Where(
                        IsLeftEmpty
                    )
                );
                // The fee is on record, so an answer without a figure must not say the line is not.
                var partialRevenue =
                    bank?.PartialOnly(reasonWithheld, reasonFacts, conceptsById, reasonRows) ?? [];
                // Nor is a tag nothing proves whole called a part.
                var unprovenRevenue =
                    bank?.UnprovenOnly(reasonWithheld, reasonFacts, conceptsById, reasonRows) ?? [];
                var partialNote = WithheldRevenueNote(
                    stock,
                    partialRevenue.Where(IsLeftEmpty),
                    unprovenRevenue.Where(IsLeftEmpty)
                );
                // Counts how often half-years are asked for: the tool's own log line names no company.
                var halfYearsShown = shown.Count(f =>
                    f.FiscalPeriod is SecFiscalPeriod.H1 or SecFiscalPeriod.H2
                );
                if (halfYearsShown > 0)
                    _logger.LogInformation(
                        "Answered {Count} half-years of {Ticker}",
                        halfYearsShown,
                        EquityListingSymbol.Display(stock)
                    );

                // A request bounded to history is not asking for the period the release covers.
                var newerRelease = await NewerEarningsRelease.Find(
                    _financialFactRepository,
                    _documentRepository,
                    stock.Id
                );
                var preliminary = PreliminaryReleaseFigures.Render(
                    releaseFigures.Select(figure => ((string)null, figure)).ToList(),
                    stock
                );
                var releaseNote =
                    preliminary.Length > 0 ? preliminary
                    : newerRelease != null
                    && (toBound == null || toBound.Value > newerRelease.LatestPeriodEnd)
                        ? newerRelease.Note
                    : "";

                if (printed.Count == 0)
                {
                    if (preliminary.Length == 0)
                        AnswerOutcome.Mark(
                            AnswerOutcome.NoData,
                            EquityListingSymbol.Display(stock)
                        );
                    // The rows the alias holds under the default reading, which the filters cut.
                    var onRecord = picked;
                    if (formFilter != null || asOriginallyReported)
                    {
                        onRecord = normalizedNetInterest.FilterDerived(
                            PickRows(
                                concept,
                                facts,
                                conceptPriority,
                                hostNetIncome,
                                revenueTotals,
                                filedFacts,
                                false,
                                null,
                                new HashSet<FinancialFact>(ReferenceEqualityComparer.Instance),
                                firstFiled,
                                yearsFromReports: stock.FiscalYearsFromReports,
                                // The filters asked for the original reading; what is on record is the current one.
                                withheld: bank == null
                                    ? withheld
                                    : withheld.JudgedBy(bank.Judge(conceptsById, filedFacts)),
                                bankPeriods: bank?.Proof.Periods
                            )
                        );
                        var without = ReadWithoutFirstFiled(onRecord);
                        List<FinancialFact> onRecordBeforeFill =
                        [
                            .. without,
                            .. HalfYearRows(without, false, null),
                        ];
                        var onRecordFilled = bankTotals.Fill(onRecordBeforeFill);
                        onRecord = BesideNoted(
                            onRecord,
                            onRecordFilled,
                            [],
                            releaseFigures,
                            BankStatedTotals.KeepingInputs(onRecordBeforeFill, onRecordFilled)
                        );
                    }
                    var onRecordNotes = noted.Beside(
                        onRecord,
                        filedFacts,
                        conceptRefs,
                        form: null,
                        earliestFiled: false,
                        releaseFigures
                    );
                    onRecord = [.. onRecord, .. onRecordNotes];
                    if (onRecord.Count == 0)
                        partialNote ??= WithheldRevenueNote(stock, partialRevenue, unprovenRevenue);
                    return (
                            partialNote == null
                                ? $"No '{concept}' data found for {EquityListingSymbol.Display(stock)} with the given filters."
                                : $"No supported '{concept}' total is on record for {EquityListingSymbol.Display(stock)} with the given filters. {partialNote}"
                        )
                        + await EmptyAnswerReason(
                            stock,
                            concept,
                            // As filed: a reading that leaves every row out does not make the line untagged.
                            filedFacts.Count > 0
                                || facts.Count > 0
                                || statedAnnual?.Count > 0
                                || (
                                    releaseFigures.Count == 0
                                        ? !noted.IsEmpty
                                        : onRecordNotes.Count > 0
                                )
                                || onRecord.Exists(BankStatedTotals.IsStated),
                            onRecord,
                            formFilter != null,
                            companyLatestPeriodEnd
                        )
                        + (emptyQuarters == null ? "" : $" {emptyQuarters}")
                        + releaseNote;
                }

                var splits = printed.Any(f =>
                    SplitKind(f, conceptsById, annual, noted) != FactSplitKind.None
                )
                    ? await _stockSplitRepository
                        .GetEffectiveByStock(stock.Id, DateOnly.FromDateTime(DateTime.UtcNow))
                        .ToListAsync()
                    : [];

                var changeRefusals = new ChangeRefusals(
                    picked,
                    revenueTotals,
                    RestatedYearBreaks.Find(picked, restatedYears, filedFacts),
                    facts
                )
                {
                    AnnualMeasures = bank is { StatesAnnualMeasures: true }
                        ? bank.ReadAnnualMeasures(
                            conceptsById,
                            filedFacts,
                            picked,
                            asOriginallyReported
                        )
                        : null,
                    ShareBasisChanges =
                        FinancialConceptAliases.Canonical(concept) == RegulatorBalances.SharesIssued
                            // A price-only event leaves both legal counts on the same basis.
                            // An unattributed event still makes a change unsafe to show.
                            ? splits
                                .Where(split =>
                                    !FactSplitScope.Refutes(FactSplitKind.ObservedShareCount, split)
                                )
                                .Select(split => split.EffectiveDate)
                                .ToArray()
                            : [],
                };
                var calculations = new FactCalculations(
                    _factCalculationReader,
                    annual,
                    [hostNetIncome]
                );
                var (table, capture) = RenderFactHistory(
                    concept,
                    stock,
                    asOriginallyReported,
                    printed,
                    perPeriod.Count,
                    coverageNote,
                    splits,
                    conceptsById,
                    await FactDocuments.Load(
                        _documentRepository,
                        printed.Where(f => !derived.Contains(f))
                    ),
                    derived,
                    annual,
                    changeRefusals,
                    calculations,
                    noted,
                    asOriginallyReported
                        ? await SourceReports.Load(_documentRepository, printed)
                        : null
                );
                var notes = capture.Notes.ToList();
                void NoteRefusal(ChangeRefusal refusal, string note)
                {
                    if (
                        !capture.Rows.Any(row =>
                            row.YearChangeRefusal == refusal || row.FiveYearChangeRefusal == refusal
                        )
                    )
                        return;
                    table += $"\n_{note}_\n";
                    notes.Add(note);
                }
                var hasAfterProvision = picked.Exists(f =>
                    changeRefusals.AnnualMeasures?.BasisOf(f) == BankRevenueBasis.AfterProvision
                );
                NoteRefusal(
                    ChangeRefusal.BankRevenueBasisChanged,
                    hasAfterProvision
                        ? "Growth comparisons are withheld between annual revenue on different bases: before interest expense, after it, or after the loan-loss provision as well."
                        : "Growth comparisons are withheld between annual revenue before and after interest expense."
                );
                NoteRefusal(
                    ChangeRefusal.BankRevenueBasisUnconfirmed,
                    hasAfterProvision
                        ? "Growth comparisons are withheld where the filings do not confirm that both years state revenue on one basis, before interest expense, after it, or after the loan-loss provision as well."
                        : "Growth comparisons are withheld where the filings do not confirm that both years state revenue on one basis, before or after interest expense."
                );
                table += DepreciationFootnotes(shown, notes);
                var shownStandIns = AnchoredStandIns
                    .All.Where(s => s.IsLabelled && shown.Any(s.IsStandIn))
                    .ToList();
                table += string.Concat(shownStandIns.Select(StandInFootnote));
                notes.AddRange(shownStandIns.Select(StandInFootnoteCardText));
                if (
                    (asOriginallyReported || formFilter != null)
                    && FinancialConceptAliases.Canonical(concept) == "operating-cash-flow"
                    && RepeatedHalfYearNote(facts, conceptPriority.Keys, shown) is { } repeatedNote
                )
                {
                    table += $"\n_{repeatedNote}_\n";
                    notes.Add(repeatedNote);
                }
                // A quarter derived from a negated cumulative figure carries the proven sign too.
                if (
                    shown.Any(f =>
                        OwnersProfitSign.ShowsNegated(ownersProfitNegated, f)
                        || annual.IsSignCorrected(f)
                        || derived.Contains(f)
                            && ownersProfitNegated.Any(n =>
                                n.FiscalYear == f.FiscalYear && n.Unit == f.Unit
                            )
                    )
                )
                {
                    table += $"\n_{OwnersProfitSign.NegatedNote}_\n";
                    notes.Add(OwnersProfitSignCardNote);
                }
                // A host stating or withholding the year, or a later report restating it, shows another annual
                // figure than the filed one the fourth quarter is worked out from, so the quarters need not add up
                // to the year shown.
                var derivedQuarters = shown
                    .Where(f => derived.Contains(f) && f.FiscalPeriod != SecFiscalPeriod.H2)
                    .ToList();
                if (derivedQuarters.Count > 0)
                {
                    var yearOverridden =
                        statedAnnual != null
                        || derivedQuarters.Any(f =>
                            f.AsFirstFiled
                            || restatedYears.Keys.Any(year =>
                                year.PeriodStart <= f.PeriodStart && year.PeriodEnd >= f.PeriodEnd
                            )
                        );
                    table += yearOverridden ? DerivedFromFiledYearFootnote : DerivedFootnote;
                    notes.Add(
                        yearOverridden
                            ? DerivedFromFiledYearFootnoteCardText
                            : DerivedFootnoteCardText
                    );
                }
                if (shown.Any(f => f.AsFirstFiled))
                {
                    table += AsFirstFiledFootnote;
                    notes.Add(AsFirstFiledFootnoteCardText);
                }
                if (shown.Any(f => derived.Contains(f) && f.FiscalPeriod == SecFiscalPeriod.H2))
                {
                    table += DerivedHalfYearFootnote;
                    notes.Add(DerivedHalfYearFootnoteCardText);
                }
                string PeriodName(FinancialFact f) =>
                    f.FiscalPeriod == SecFiscalPeriod.FullYear
                        ? $"FY{FiscalYearLabel.For(f.FiscalYear, stock)}"
                        : $"FY{FiscalYearLabel.For(f.FiscalYear, stock)} {f.FiscalPeriod.NameForHumans()}";
                var notConfirmed = NotedFigureNotes.For(
                    shownNoted.Select(f => (PeriodName(f), noted.Of(f))),
                    figure => FactMarkdown.Cell(figure.Marker)
                );
                table += notConfirmed.Table;
                var calculated = CalculationNotes.For(
                    shown.Select(f => (PeriodName(f), f, derived.Contains(f))),
                    calculations,
                    calculation => calculation.Marker,
                    namesRows: false
                );
                table += calculated.Table;
                var shownRestated = shown.Where(restatedYears.ContainsKey).ToList();
                if (shownRestated.Count > 0)
                {
                    var note = RestatedYearNote(shownRestated);
                    table += $"\n_{note}_\n";
                    notes.Add(note);
                }
                if (emptyQuarters != null)
                {
                    table += $"\n_{emptyQuarters}_\n";
                    notes.Add(emptyQuarters);
                }
                if (partialNote != null)
                {
                    table += $"\n_{partialNote}_\n";
                    notes.Add(partialNote);
                }
                // The rows keep the filer's tagged figure; a gross profit that is the period's
                // operating income is named, and the statement shows the derived figure.
                var tagWarning = GrossProfitMistag.IsGrossProfit(conceptRefs)
                    ? GrossProfitMistag.Warning(
                        await MistaggedGrossProfitRows(
                            issuerFacts,
                            shown,
                            asOriginallyReported,
                            stock.FiscalYearsFromReports
                        ),
                        stock.FiscalYearLabelOffset
                    )
                    : null;
                table += releaseNote;
                // A card keeps two notes, so the line that changes the reading of every figure comes first.
                if (preliminary.Length > 0)
                {
                    notes.Insert(0, PreliminaryReleaseFigures.CardLead);
                }
                else if (newerRelease != null && releaseNote.Length > 0)
                {
                    notes.Insert(0, newerRelease.CardNote);
                }
                // The card's notes leave out the answer's pointers to other tools, which only a model can follow.
                if (tagWarning != null)
                {
                    var warning =
                        $"{tagWarning} GetFinancialStatement shows Revenue − Cost of Revenue for those periods.";
                    table += $"\n_{warning}_\n";
                    notes.Add(tagWarning);
                }
                // What a figure is comes before what surrounds it: the card must not call a calculated one reported.
                if (calculated.Card.Length > 0)
                    notes.Insert(0, calculated.Card);
                // And what is not confirmed before that.
                if (notConfirmed.Card.Length > 0)
                    notes.Insert(0, notConfirmed.Card);
                McpResultCapture.Record(capture with { Notes = notes });
                return table;
            },
            "GetFinancialFact",
            $"ticker: {FactMarkdown.Clean(ticker)}, concept: {FactMarkdown.Clean(concept)}, "
                + $"form: {FactMarkdown.Clean(form)}, "
                + $"fiscalPeriod: {FactMarkdown.Clean(fiscalPeriod)}",
            lead: ListingIdLead.For(_commonStockRepository, ticker)
        );
    }

    // An as-filed reading keeps the figure a filing states for the second quarter, also where it is the half-year's.
    private static string RepeatedHalfYearNote(
        List<FinancialFact> facts,
        IEnumerable<Guid> conceptIds,
        IEnumerable<FinancialFact> shown
    )
    {
        var cashFlow = OperatingCashFlowQuarterEvidence.Read(facts, conceptIds.ToHashSet());
        var ends = shown
            .Where(cashFlow.IsRepeatedHalfYear)
            .Select(f => f.PeriodEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .Distinct()
            .ToList();
        return ends.Count == 0
            ? null
            : $"The filing reports the half-year amount under the second quarter ended {string.Join(", ", ends)}: "
                + "that figure covers six months, not three.";
    }

    private const string OwnersProfitSignCardNote =
        "Net income takes the sign the filing's own totals prove.";

    // How many of a statement's tagged lines an empty answer names; GetFinancialStatement shows them all.
    private const int MaxTaggedLinesNamed = 6;

    // One reading of the alias's rows, before the date and fiscal-period filters. A quarter the
    // reading works out from cumulative figures lands in derived; a form filter or the
    // as-originally-reported reading asks for filed figures only.
    private static List<FinancialFact> PickRows(
        string concept,
        List<FinancialFact> facts,
        IReadOnlyDictionary<Guid, int> conceptPriority,
        NetIncomeReading hostNetIncome,
        ComparableRevenueTotals revenueTotals,
        List<FinancialFact> filedFacts,
        bool asOriginallyReported,
        DocumentType formFilter,
        HashSet<FinancialFact> derived,
        FirstFiledReleaseChecks firstFiled,
        bool yearsFromReports,
        WithheldBankRevenue withheld,
        BankPeriodEvidence bankPeriods,
        IReadOnlyCollection<FinancialFact> balancesAsFiled = null
    )
    {
        if (FinancialConceptAliases.IsInstant(concept))
            return PickInstantRows(
                facts,
                conceptPriority,
                asOriginallyReported,
                formFilter,
                balancesAsFiled ?? facts
            );

        var alias = FinancialConceptAliases.Canonical(concept);
        // A vetoed interest amount can still date the report that stated it. Only the normalized
        // line can supply a value, a quarter to promote or an input to a calculation.
        var reportYearEvidence =
            yearsFromReports && alias == NormalizedNetInterestIncome.Alias ? filedFacts : null;
        if (hostNetIncome != null)
        {
            // The host's own worked-out quarters stand for the ones this tool would work
            // out, so a quarter the host holds back stays absent; a form filter drops them.
            var picked = FlowFactRows.Pick(
                facts,
                conceptPriority,
                false,
                formFilter,
                yearsFromReports,
                reportYearEvidence
            );
            derived.UnionWith(picked.Where(hostNetIncome.Derived.Contains));
            return picked;
        }
        if (
            formFilter == null
            && !asOriginallyReported
            && FinancialConceptAliases.IsAdditiveFlow(concept)
        )
            return FlowFactRows.PickWithDerivedQuarters(
                facts,
                conceptPriority,
                StatementQuarterDerivation.IsNonNegative(alias),
                revenueTotals,
                filedFacts,
                derived,
                firstFiled,
                yearsFromReports: yearsFromReports,
                withheld: withheld,
                bankPeriods: bankPeriods,
                reportYearEvidence: reportYearEvidence,
                operatingCashFlow: alias == "operating-cash-flow"
            );
        return withheld.KeepPlaces(
            withheld.Filter(
                FlowFactRows.Pick(
                    facts,
                    conceptPriority,
                    asOriginallyReported,
                    formFilter,
                    yearsFromReports,
                    reportYearEvidence
                ),
                facts
            ),
            facts
        );
    }

    // Why an alias answered no rows, read only then: the filters cut every row it holds, the
    // company has no structured facts at all, or its filings tag no line under the alias.
    private async Task<string> EmptyAnswerReason(
        EquityIssuer stock,
        string concept,
        bool aliasHasFacts,
        IReadOnlyCollection<FinancialFact> onRecord,
        bool formFiltered,
        DateOnly? companyLatestPeriodEnd
    )
    {
        var alias = FinancialConceptAliases.Canonical(concept);
        if (aliasHasFacts)
            return OnRecordNote(alias, onRecord, formFiltered);
        if (companyLatestPeriodEnd == null)
            return " " + FinancialStatementTools.NoStructuredFacts(stock);
        return await TaggedLinesNote(stock, alias);
    }

    // The span and fiscal periods of the rows the filters cut, so the caller can widen them; the
    // forms they were filed on when a form filter cut them.
    private static string OnRecordNote(
        string alias,
        IReadOnlyCollection<FinancialFact> rows,
        bool formFiltered
    )
    {
        if (rows.Count == 0)
            return "";
        var periods = rows.Select(f => f.FiscalPeriod)
            .Distinct()
            .Order()
            .Select(period => period.NameForHumans());
        var forms = formFiltered
            ? rows.Select(f => StatementTableForms.Filed(f.Form)?.DisplayName)
                .Where(name => name != null)
                .Distinct()
                .Order(StringComparer.Ordinal)
                .ToList()
            : [];
        return $" Rows on record for '{alias}' have period ends from {rows.Min(f => f.PeriodEnd):yyyy-MM-dd} "
            + $"to {rows.Max(f => f.PeriodEnd):yyyy-MM-dd} and fiscal periods {string.Join(", ", periods)}"
            + (forms.Count > 0 ? $", filed on {string.Join(", ", forms)}" : "")
            + ".";
    }

    // The issuer's own tagged lines of the statement that holds the alias, in the statement's
    // catalog order; what its tags show, never a claim about its business.
    private async Task<string> TaggedLinesNote(EquityIssuer stock, string alias)
    {
        var note = $" Its filings on record tag no '{alias}' line";
        var statementType = Enum.GetValues<FinancialStatementType>()
            .Where(type => FinancialStatementConcepts.For(type).Any(line => line.Alias == alias))
            .Cast<FinancialStatementType?>()
            .FirstOrDefault();
        if (statementType == null)
            return note + ".";

        var lines = FinancialStatementConcepts.For(statementType.Value);
        var (taxonomies, tags) = StatementLineFacts.CollectConceptPairs(lines);
        var concepts = await _financialConceptRepository
            .GetMatching(taxonomies, tags)
            .Select(c => new
            {
                c.Id,
                c.Taxonomy,
                c.Tag,
            })
            .ToListAsync();
        var conceptIdByKey = concepts.ToDictionary(c => (c.Taxonomy, c.Tag), c => c.Id);
        var conceptIds = concepts.Select(c => c.Id).ToList();
        var reported = (
            await _financialFactRepository
                .GetConsolidatedByIssuerId(stock.Id)
                .Where(f => conceptIds.Contains(f.FinancialConceptId))
                .Select(f => f.FinancialConceptId)
                .Distinct()
                .ToListAsync()
        ).ToHashSet();
        var tagged = lines
            .Where(line =>
                line.Alias != alias
                && StatementLineFacts.IsEverReported(line, conceptIdByKey, reported)
            )
            .Take(MaxTaggedLinesNamed)
            .Select(line => $"'{line.Alias}'")
            .ToList();
        return tagged.Count == 0
            ? note + "."
            : $"{note}; the {statementType.Value.NameForHumans().ToLowerInvariant()} lines they tag include "
                + $"{string.Join(", ", tagged)}.";
    }

    // A balance is stamped by its date alone, whether the company reports quarters or half-years: a first half
    // ends where a second quarter does, a second half with the fiscal year.
    private static List<FinancialFact> BalancesAtEndOf(
        SecFiscalPeriod halfYear,
        IEnumerable<FinancialFact> balances
    ) =>
        balances
            .Where(f =>
                // A stored balance never carries a half-year's label; a noted one can.
                f.FiscalPeriod == halfYear
                || (
                    halfYear == SecFiscalPeriod.H1
                        ? f.FiscalPeriod == SecFiscalPeriod.Q2
                        : f.FiscalPeriod is SecFiscalPeriod.FullYear or SecFiscalPeriod.Q4
                )
            )
            .Select(f => f.Restamped(f.FiscalYear, halfYear))
            .ToList();

    // The rows with each fourth quarter's balance settled (QuarterlyBalanceDates), for a read of that quarter alone.
    // A balance filed as the quarter's own can share its date with the year's, whose stamp the picked row then carries.
    private static List<FinancialFact> WithFourthQuarterBalances(
        IReadOnlyCollection<FinancialFact> picked,
        IReadOnlyDictionary<(Guid Issuer, int Year), DateOnly> closes,
        IReadOnlyCollection<FinancialFact> filedFourthQuarters
    )
    {
        var filed = filedFourthQuarters.ToDictionary(f => (f.FiscalYear, f.PeriodEnd));
        var rows = picked
            .Select(f => filed.GetValueOrDefault((f.FiscalYear, f.PeriodEnd)) ?? f)
            .ToList();
        var quarters = QuarterlyBalanceDates.FourthQuarterBalances(rows, closes);
        var dates = quarters.Select(f => f.PeriodEnd).ToHashSet();
        return
        [
            .. rows.Where(f =>
                f.FiscalPeriod != SecFiscalPeriod.Q4 && !dates.Contains(f.PeriodEnd)
            ),
            .. quarters,
        ];
    }

    // A balance or share count is one row per as-of date, so a cover-page count and the quarter-end
    // balance-sheet count both publish. The date and fiscal-period filters then apply to the rows.
    private static List<FinancialFact> PickInstantRows(
        List<FinancialFact> facts,
        IReadOnlyDictionary<Guid, int> conceptPriority,
        bool asOriginallyReported,
        DocumentType formFilter,
        // The rows before a date read one filing, whose currencies still settle every other date.
        IReadOnlyCollection<FinancialFact> asFiled
    )
    {
        return FinancialFactSeriesShaper.PickPerDate(
            OnForm(facts),
            conceptPriority,
            asOriginallyReported,
            new SeriesUnits(OnForm(asFiled).Where(f => f.PeriodStart == f.PeriodEnd))
        );

        IEnumerable<FinancialFact> OnForm(IEnumerable<FinancialFact> rows) =>
            rows.Where(f => formFilter == null || StatementTableForms.Filed(f.Form) == formFilter);
    }

    [McpServerTool(
        Name = "CompareFinancialFact",
        Title = "Compare Financials Across Companies",
        ReadOnly = true
    )]
    [Description(
        "Compare one financial concept across several companies for the same fiscal period (peer comparison): one row per ticker with the latest restated value (shares-issued stays as filed at each period end, including treasury shares, without split adjustment); tickers with no data are listed separately; a value marked (calculated) is one no filing states. By default fiscal periods follow each company's OWN calendar (e.g. NVDA's fiscal 2025 ended January 2025), so rows can cover very different months; check the Period End column. For a calendar year ('2025 revenue of NVDA, AMD and INTC'), pass basis 'calendar'."
    )]
    public Task<string> CompareFinancialFact(
        [Description(
            "Up to 25 tickers; MIC:TICKER for a non-US listing (XPAR:AIR), or a US listing's ID"
        )]
            string[] tickers,
        [Description(
            "Concept alias: 'revenue', 'net-income', 'eps-diluted'; an unknown value lists every alias"
        )]
            string concept,
        [Description(
            "Year to compare, e.g. 2025. Basis 'fiscal': each company's period ending in that calendar year, so a January year end covers mostly the year before (NVDA's fiscal 2025 ended January 2025); a company that names years by their start (most January year-end retailers) is labelled with its own name. Basis 'calendar': each company's fiscal year holding most of its days in that year"
        )]
            int fiscalYear,
        [Description("'FY' (default) or 'Q1' to 'Q4'")] string fiscalPeriod = "FY",
        [Description(
            "'fiscal' (default): each company's own fiscal calendar. 'calendar': fiscal years lined up by the calendar year holding most of their days; FY only"
        )]
            string basis = null
    )
    {
        return _runner.Execute(
            async () =>
            {
                if (string.IsNullOrWhiteSpace(concept))
                    return $"A concept is required. {SupportedAliasesNote()}";

                var known = FinancialConceptAliases.TryResolveReported(
                    concept,
                    out var conceptRefs
                );
                if (!known && !IsDirect(concept))
                    return $"Unknown concept '{concept}'. {SupportedAliasesNote()}";

                if (!FactArgs.TryParsePeriod(fiscalPeriod, out var period))
                    return $"Unknown period '{fiscalPeriod}'. Use 'FY' or 'Q1'..'Q4'.";

                var basisName = string.IsNullOrWhiteSpace(basis)
                    ? "fiscal"
                    : basis.Trim().ToLowerInvariant();
                if (basisName is not ("fiscal" or "calendar"))
                    return McpOutput.InvalidArgument("basis", basis, "'fiscal' or 'calendar'");
                var calendar = basisName == "calendar";
                // Calendar quarters would place discrete quarters, which many filers never report for Q4.
                if (calendar && period != SecFiscalPeriod.FullYear)
                    return "basis 'calendar' lines up whole fiscal years only; use fiscalPeriod 'FY'.";

                var (requested, tickerError) = ParseComparisonTickers(tickers);
                if (tickerError != null)
                    return tickerError;

                if (!known)
                    return await _direct.Compare(requested, fiscalYear, period, calendar);

                // Two queries instead of 2N: batch-load the requested stocks,
                // then all matching facts in one go keyed by company.
                var stocks = await _commonStockRepository.GetUsByTickers(requested).ToListAsync();
                var stockByTicker = BuildComparisonStockMap(requested, stocks);
                // A venue symbol, or a provider suffix the US directory does not know, names a
                // listing outside the US; its issuer's facts compare like any other.
                foreach (
                    var ticker in requested.Where(ticker =>
                        !stockByTicker.ContainsKey(ticker)
                        && (
                            ticker.Contains(EquityListingSymbol.DisplaySeparator)
                            || ticker.Contains('.')
                        )
                    )
                )
                {
                    var (venueStock, venue, _) = await _commonStockRepository.ResolveListing(
                        ticker
                    );
                    if (venue == null)
                        continue;
                    stockByTicker.Add(ticker, venueStock);
                    if (stocks.All(stock => stock.Id != venueStock.Id))
                        stocks.Add(venueStock);
                }

                foreach (
                    var listingId in requested.Where(ticker => UsListingId.TryParse(ticker, out _))
                )
                {
                    var (company, _) =
                        await _commonStockRepository.ResolveCompanyHistoryIncludingDelisted(
                            listingId
                        );
                    if (company == null)
                        continue;
                    stockByTicker.Add(listingId, company);
                    if (stocks.All(stock => stock.Id != company.Id))
                        stocks.Add(company);
                }

                var comparison = await _comparisonReader.Compare(
                    conceptRefs,
                    stocks,
                    fiscalYear,
                    period,
                    calendar
                );
                if (comparison == null)
                {
                    AnswerOutcome.Mark(AnswerOutcome.NoData, string.Join(", ", requested));
                    return $"No '{concept}' data has been ingested.";
                }
                var conceptsById = comparison.ConceptsById;
                var bestByStock = comparison.BestByIssuer;
                var mistaggedStockIds = comparison.MistaggedIssuerIds;

                var (rows, skipped) = BuildComparisonRows(
                    requested,
                    stockByTicker,
                    bestByStock,
                    comparison.PartialRevenueIssuerIds,
                    comparison.UnprovenRevenueIssuerIds
                );
                var splitAdjustedStockIds = rows.Where(row =>
                        comparison.SplitKindOf(row.Fact) != FactSplitKind.None
                    )
                    .Select(row => row.Fact.EquityIssuerId)
                    .Distinct()
                    .ToList();
                var splitsByStock =
                    splitAdjustedStockIds.Count == 0
                        ? new Dictionary<Guid, List<StockSplit>>()
                        : (
                            await _stockSplitRepository
                                .GetEffective(DateOnly.FromDateTime(DateTime.UtcNow))
                                .Where(split =>
                                    splitAdjustedStockIds.Contains(split.EquityIssuerId)
                                )
                                .ToListAsync()
                        )
                            .GroupBy(split => split.EquityIssuerId)
                            .ToDictionary(group => group.Key, group => group.ToList());

                var (table, capture) = RenderComparison(
                    concept,
                    fiscalYear,
                    period,
                    rows,
                    skipped,
                    splitsByStock,
                    stocks.ToDictionary(
                        stock => stock.Id,
                        stock => UsEquityDirectory.MainLine(stock).Id
                    ),
                    conceptsById,
                    stocks.ToDictionary(stock => stock.Id, EquityListingSymbol.Display),
                    await FactDocuments.Load(_documentRepository, rows.Select(row => row.Fact)),
                    calendar
                        ? stocks.GroupBy(stock => stock.Id).ToDictionary(g => g.Key, g => g.First())
                        : null,
                    comparison.Annual,
                    comparison.Calculations
                );
                var mistaggedTickers = rows.Where(row =>
                        mistaggedStockIds.Contains(row.Fact.EquityIssuerId)
                    )
                    .Select(row => row.Ticker)
                    .ToList();
                var notes = capture.Notes.ToList();
                table += DepreciationFootnotes(rows.Select(row => row.Fact), notes);
                var rowStandIns = AnchoredStandIns
                    .All.Where(s => s.IsLabelled && rows.Any(row => s.IsStandIn(row.Fact)))
                    .ToList();
                table += string.Concat(rowStandIns.Select(StandInFootnote));
                notes.AddRange(rowStandIns.Select(StandInFootnoteCardText));
                // A calendar table prints each company's own year label in its Fiscal Year column.
                var ownNaming = calendar ? "" : OwnNamingFootnote(rows, stocks);
                table += ownNaming;
                if (ownNaming.Length > 0)
                    notes.Add(ownNaming.Trim().Trim('_'));
                if (mistaggedTickers.Count > 0)
                {
                    var warning =
                        $"Tag warning: the figure {string.Join(", ", mistaggedTickers)} "
                        + "tagged as gross profit for this period equals its operating income, "
                        + "while Revenue − Cost of Revenue states a different figure";
                    table +=
                        $"\n_{warning}; GetFinancialStatement shows Revenue − Cost of Revenue._\n";
                    notes.Add(warning + ".");
                }
                var calculated = CalculationNotes.For(
                    rows.Select(row =>
                        (
                            FactMarkdown.Cell(row.Ticker),
                            row.Fact,
                            comparison.CalculationOf(row.Fact) == null
                        )
                    ),
                    comparison.Calculations,
                    calculation => calculation.Marker,
                    namesRows: true
                );
                table += calculated.Table;
                if (calculated.Card.Length > 0)
                    notes.Insert(0, calculated.Card);
                if (capture.Rows.Count > 0)
                    McpResultCapture.Record(capture with { Notes = notes });
                return table;
            },
            "CompareFinancialFact",
            $"tickers: {FactMarkdown.Clean(string.Join(",", tickers ?? []))}, concept: {FactMarkdown.Clean(concept)}, "
                + $"year: {fiscalYear}, period: {FactMarkdown.Clean(fiscalPeriod)}, basis: {FactMarkdown.Clean(basis)}"
        );
    }

    public Task<string> CompareFinancialFact(
        string tickers,
        string concept,
        int fiscalYear,
        string fiscalPeriod = "FY",
        string basis = null
    ) =>
        CompareFinancialFact(
            // Empty segments are kept, never dropped: a batch like "AAPL,,MSFT" is
            // malformed and must reach ParseComparisonTickers to be reported as an
            // invalid ticker. Removing them here silently narrows the caller's
            // request and answers for fewer companies than were asked for.
            tickers?.Split(',', StringSplitOptions.TrimEntries),
            concept,
            fiscalYear,
            fiscalPeriod,
            basis
        );

    // The year compared is the calendar year each period ends in; a company that names that year
    // for the year it starts in is told apart, so its own documents still read as the same year.
    internal static string OwnNamingFootnote(
        IEnumerable<(string Ticker, string Name, FinancialFact Fact)> rows,
        IEnumerable<EquityIssuer> stocks
    )
    {
        var issuers = stocks.GroupBy(stock => stock.Id).ToDictionary(g => g.Key, g => g.First());
        var named = rows.Where(row =>
                issuers.TryGetValue(row.Fact.EquityIssuerId, out var issuer)
                && FiscalYearLabel.For(row.Fact.FiscalYear, issuer) != row.Fact.FiscalYear
            )
            .Select(row =>
                $"{row.Ticker} names this year FY{FiscalYearLabel.For(row.Fact.FiscalYear, issuers[row.Fact.EquityIssuerId])}"
            )
            .ToList();
        return named.Count == 0 ? "" : $"\n_Own naming: {string.Join("; ", named)}._\n";
    }

    // A stand-in (depreciation and amortization's, or an anchored one) is marked on its own row, so a table that
    // mixes stated figures and stand-ins says which is which; the footnote explains the mark.
    private static string SumMark(FinancialFact fact) =>
        (DepreciationTotal.MarkerFor(fact) ?? AnchoredStandIns.MarkerFor(fact)) is { } marker
            ? " " + marker
            : "";

    // A calculated figure keeps its filing's form and date, so the mark is all that tells its row from a reported one.
    private static string CalculationMark(FactCalculation calculation) =>
        calculation == null ? "" : " " + FactMarkdown.Cell(calculation.Marker);

    private const string SumFootnoteText =
        DepreciationTotal.SumMarker + ": " + DepreciationTotal.SumNote;

    private const string SumFootnote = "\n_" + SumFootnoteText + "_\n";

    private const string SumFootnoteCardText =
        DepreciationTotal.SumMarker
        + " marks depreciation & amortization added up from its reported parts.";

    private const string ImpairmentFootnote =
        "\n_"
        + DepreciationTotal.ImpairmentMarker
        + ": "
        + DepreciationTotal.ImpairmentNote
        + "_\n";

    private const string ImpairmentFootnoteCardText =
        DepreciationTotal.ImpairmentMarker
        + " marks depreciation & amortization that includes impairment.";

    private const string ImpairmentSumFootnote =
        "\n_"
        + DepreciationTotal.ImpairmentSumMarker
        + ": "
        + DepreciationTotal.SumNote
        + " "
        + DepreciationTotal.ImpairmentNote
        + "_\n";

    private const string ImpairmentSumFootnoteCardText =
        DepreciationTotal.ImpairmentSumMarker
        + " marks depreciation & amortization summed from parts that may include impairment.";

    // One footnote per mark the rows carry: a sum, a figure with impairment, or a sum that may include impairment.
    private static string DepreciationFootnotes(
        IEnumerable<FinancialFact> facts,
        List<string> notes
    )
    {
        var marks = facts
            .Where(DepreciationTotal.IsStandIn)
            .Select(f => (DepreciationTotal.IsSum(f), DepreciationTotal.IsImpairmentInclusive(f)))
            .ToHashSet();
        var table = "";
        if (marks.Contains((true, false)))
        {
            table += SumFootnote;
            notes.Add(SumFootnoteCardText);
        }
        if (marks.Contains((false, true)))
        {
            table += ImpairmentFootnote;
            notes.Add(ImpairmentFootnoteCardText);
        }
        if (marks.Contains((true, true)))
        {
            table += ImpairmentSumFootnote;
            notes.Add(ImpairmentSumFootnoteCardText);
        }
        return table;
    }

    private static string StandInFootnote(AnchoredStandIn standIn) =>
        "\n_" + standIn.Marker + ": " + standIn.Note + "_\n";

    private static string StandInFootnoteCardText(AnchoredStandIn standIn) =>
        standIn.Marker + " marks " + standIn.Describes + ".";

    // Its quarters stay on their own reports, so the rows shown need not add up.
    // Null when no quarter is left empty beside its year.
    private static string OtherBasisNote(EquityIssuer stock, IEnumerable<FinancialFact> quarters)
    {
        var labels = quarters
            .OrderByDescending(f => f.PeriodEnd)
            .Select(f =>
                $"FY{FiscalYearLabel.For(f.FiscalYear, stock)} {f.FiscalPeriod.NameForHumans()}"
            )
            .ToList();
        return labels.Count switch
        {
            0 => null,
            1 =>
                $"No revenue is shown for {labels[0]}: the year and this quarter are reported on different bases.",
            _ =>
                $"No revenue is shown for {string.Join(", ", labels)}: the year and these quarters are reported on different bases.",
        };
    }

    private static string RestatedYearNote(IReadOnlyCollection<FinancialFact> years)
    {
        var ends = string.Join(
            ", ",
            years
                .Select(f => f.PeriodEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                .Order()
        );
        return years.Count == 1
            ? $"The year ended {ends} is as a later annual report states it; its quarters are not restated with it and may not add up to it."
            : $"The years ended {ends} are as later annual reports state them; their quarters are not restated with them and may not add up to them.";
    }

    // Null when every period without revenue has another reason.
    // A figure is called a part only where its filing proves it one.
    private static string WithheldRevenueNote(
        EquityIssuer stock,
        IEnumerable<FinancialFact> partial,
        IEnumerable<FinancialFact> unproven
    )
    {
        string[] notes =
        [
            .. new[]
            {
                Note(
                    partial,
                    "the filing's tagged figure does not cover total bank revenue",
                    "the filings' tagged figures do not cover total bank revenue"
                ),
                Note(
                    unproven,
                    "the filing does not confirm that its tagged figure is total bank revenue",
                    "the filings do not confirm that their tagged figures are total bank revenue"
                ),
            }.OfType<string>(),
        ];
        return notes.Length == 0 ? null : string.Join(" ", notes);

        string Note(IEnumerable<FinancialFact> periods, string one, string several)
        {
            var labels = periods
                .OrderByDescending(f => f.PeriodEnd)
                .Select(f =>
                    f.FiscalPeriod == SecFiscalPeriod.FullYear
                        ? $"FY{FiscalYearLabel.For(f.FiscalYear, stock)}"
                        : $"FY{FiscalYearLabel.For(f.FiscalYear, stock)} {f.FiscalPeriod.NameForHumans()}"
                )
                .ToList();
            return labels.Count == 0
                ? null
                : $"No revenue is shown for {string.Join(", ", labels)}: "
                    + (labels.Count == 1 ? one : several)
                    + ", and the structured figures on record do not support the total.";
        }
    }

    private const string DerivedMarker = "(derived)";

    // Beside the table's own (as filed), which speaks of splits.
    private const string AsFirstFiledMarker = "(derived, as first filed)";

    private const string DerivedFootnote =
        "\n_"
        + DerivedMarker
        + ": a quarter the filer reports only inside a cumulative figure, worked out from that fiscal "
        + "year's own figures: a second or third quarter as the cumulative figure less the one before "
        + "it, a fourth as the year row less the three quarter rows shown. It has no filing of its own; "
        + "Filed is the latest filing among the figures it comes from._\n";

    private const string DerivedFootnoteCardText =
        "A quarter with no form is worked out from its fiscal year's cumulative figures.";

    private const string DerivedFromFiledYearFootnote =
        "\n_"
        + DerivedMarker
        + ": a quarter the filer reports only inside a cumulative figure, worked out from that fiscal "
        + "year's filed figures: a second or third quarter as the cumulative figure less the one before "
        + "it, a fourth as the filed annual figure less the three filed quarters. The annual figures shown "
        + "are not always the filed ones, so a derived quarter may not add up to the year shown. It has no "
        + "filing of its own; Filed is the latest filing among the figures it comes from._\n";

    private const string DerivedFromFiledYearFootnoteCardText =
        "A quarter with no form is worked out from its fiscal year's filed figures and may not add up to the year shown.";

    private const string AsFirstFiledFootnote =
        "\n_"
        + AsFirstFiledMarker
        + ": a later annual report restated the year but not its quarters. This fourth quarter is the year "
        + "as its own annual report first stated it, less the first three quarters as first filed, so "
        + "the four quarters need not add up to a restated year._\n";

    private const string AsFirstFiledFootnoteCardText =
        "A fourth quarter as first filed comes from its year's own report and need not add up to a year restated later.";

    private const string DerivedHalfYearFootnote =
        "\n_"
        + DerivedMarker
        + ": a second half no filing on record states, worked out as the year row less the first half. "
        + "It has no filing of its own; Filed is the latest filing among the figures it comes from._\n";

    private const string DerivedHalfYearFootnoteCardText =
        "A half-year with no form is its fiscal year less the first half.";

    private static string RenderFactHistoryTable(
        string concept,
        EquityIssuer stock,
        bool asOriginallyReported,
        List<FinancialFact> perPeriod,
        int totalPeriods,
        string coverageNote,
        IReadOnlyList<StockSplit> splits,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> conceptsById
    ) =>
        RenderFactHistory(
            concept,
            stock,
            asOriginallyReported,
            perPeriod,
            totalPeriods,
            coverageNote,
            splits,
            conceptsById,
            FactDocuments.Empty
        ).Table;

    // The table and the capture of the rows it printed, with the notes under it.
    private static (string Table, FinancialFactHistoryCapture Capture) RenderFactHistory(
        string concept,
        EquityIssuer stock,
        bool asOriginallyReported,
        List<FinancialFact> perPeriod,
        int totalPeriods,
        string coverageNote,
        IReadOnlyList<StockSplit> splits,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> conceptsById,
        FactDocuments sources,
        IReadOnlySet<FinancialFact> derived = null,
        AnnualFactRows annual = null,
        ChangeRefusals changeRefusals = null,
        FactCalculations calculations = null,
        NotedFigureRows noted = null,
        SourceReports reports = null
    )
    {
        noted ??= NotedFigureRows.Empty;
        calculations ??= FactCalculations.None;
        annual ??= AnnualFactRows.Empty;
        changeRefusals ??= ChangeRefusals.None;
        reports ??= SourceReports.None;
        // A bank's yearly revenue says on each row whether it is before or after interest expense.
        var measures = perPeriod.Exists(f => f.FiscalPeriod == SecFiscalPeriod.FullYear)
            ? changeRefusals.AnnualMeasures
            : null;
        var rows = new List<FinancialFactCaptureRow>();
        var notedRows = new List<FinancialFactCaptureRow>();
        var notes = new List<string>();
        // The company filed no calculated figure, so the heading cannot vouch for those rows.
        var calculatedMarks = string.Join(
            ", ",
            perPeriod
                .Where(f => derived?.Contains(f) != true && noted.Of(f) == null)
                .Select(calculations.Of)
                .Where(calculation => calculation != null)
                .Select(calculation => FactMarkdown.Cell(calculation.Marker))
                .Distinct()
        );
        // Structured data can begin after a period's first report, so the heading promises no more than the
        // earliest filing on record.
        var basis =
            asOriginallyReported
                ? "earliest available filings"
                    + (calculatedMarks.Length > 0 ? $", except rows marked {calculatedMarks}" : "")
            : FinancialConceptAliases.Canonical(concept) == RegulatorBalances.SharesIssued
                ? "latest filed counts"
            : "latest restated";
        var result = MarkdownTable.Start(
            $"{concept} for {EquityListingSymbol.Display(stock)} ({FactMarkdown.Cell(stock.Name)}) — {basis}:",
            "| Period Start | Period End | FY | Period | Value | Unit | Form | Filed | Accession |"
                + sources.Header
                + (asOriginallyReported ? SourceReports.Header : "")
                + (measures == null ? "" : " Revenue Measure |"),
            "|--------------|------------|---:|--------|------:|------|------|-------|-----------|"
                + sources.Separator
                + (asOriginallyReported ? SourceReports.Separator : "")
                + (measures == null ? "" : "-----------------|")
        );
        var splitAdjusted = false;
        var unresolvedBasis = false;
        var issuedCount = false;
        var firstReportUnproven = false;
        result.AppendRows(
            perPeriod,
            f =>
            {
                var figure = noted.Of(f);
                var kind = SplitKind(f, conceptsById, annual, noted);
                var listingId = UsEquityDirectory.MainLine(stock).Id;
                var restated =
                    figure == null
                        ? annual.Restate(f, kind, splits, listingId)
                        : NotedFigureRows.Restate(figure, kind, splits, listingId);
                var value = restated.Value;
                issuedCount |= restated.Kind == FactSplitKind.IssuedShareCount;
                unresolvedBasis |= restated.Unresolved;
                splitAdjusted |= restated.Adjusted;
                var isDerived = derived?.Contains(f) == true;
                var calculation = isDerived || figure != null ? null : calculations.Of(f);
                var documentId = sources.IdFor(f);
                // No filing states a calculated figure, so it has no source report.
                var report = asOriginallyReported && calculation == null ? reports.Of(f) : null;
                firstReportUnproven |= report is { Kind: not SourceReportKind.OwnPeriod };
                var measure = figure == null ? MeasureLabel(measures, f) : null;
                var row = CaptureRow(
                    f,
                    FiscalYearLabel.For(f.FiscalYear, stock),
                    value,
                    restated.AsFiled,
                    documentId,
                    annual.FiledDateOf(f),
                    isDerived
                ) with
                {
                    SourceReport = report,
                    RevenueMeasure = measure,
                };
                if (figure != null)
                    notedRows.Add(row with { Noted = figure });
                else
                    rows.Add(
                        row with
                        {
                            YearChangeRefusal = changeRefusals.Against(f, yearsBack: 1),
                            FiveYearChangeRefusal = changeRefusals.Against(f, yearsBack: 5),
                            Calculation = calculation,
                        }
                    );
                return $"| {f.PeriodStart:yyyy-MM-dd} | {f.PeriodEnd:yyyy-MM-dd} | {FiscalYearLabel.For(f.FiscalYear, stock)} | "
                    + $"{f.FiscalPeriod.NameForHumans()} | "
                    + $"{FactMarkdown.Value(value, f.Unit)}{(restated.AsFiled ? " (as filed)" : "")}{SumMark(f)}{(isDerived ? " " + (f.AsFirstFiled ? AsFirstFiledMarker : DerivedMarker) : "")}{CalculationMark(calculation)}{(figure == null ? "" : " " + FactMarkdown.Cell(figure.Marker))} | "
                    + $"{FactMarkdown.Cell(f.Unit)} | "
                    + $"{FactMarkdown.Cell(f.Form?.DisplayName)} | "
                    + $"{annual.FiledDateOf(f):yyyy-MM-dd} | "
                    + $"{FactMarkdown.Cell(f.AccessionNumber)} |"
                    // Last, so the columns every reading has keep their places.
                    + sources.Cell(documentId)
                    + (
                        asOriginallyReported
                            ? $" {(report == null ? "" : SourceReports.Cell(report))} |"
                            : ""
                    )
                    + (measures == null ? "" : $" {measure} |");
            }
        );

        result.Append(sources.Note);

        // The answer prints each note in full; its card takes a short line for its reader.
        void Note(string text, string card)
        {
            result.AppendLine($"\n_{text}_");
            notes.Add(card);
        }
        if (firstReportUnproven)
            Note(SourceReports.Note, SourceReports.CardNote);
        if (issuedCount)
            Note(RegulatorBalances.IssuedBasisNote, RegulatorBalances.IssuedBasisNote);
        if (splitAdjusted)
            Note(FinancialFactSplitAdjustment.Note, FinancialFactSplitAdjustment.CardNote);
        if (unresolvedBasis)
            Note(
                FinancialFactSplitAdjustment.UnresolvedNote,
                FinancialFactSplitAdjustment.UnresolvedCardNote
            );
        if (FiscalYearLabel.Note(stock) is { } namingNote)
            Note(namingNote, "Fiscal years are named for the calendar year they start in.");

        // Rows are newest first, so "first N" reads correctly; a no-op empty
        // line when nothing was cut off.
        if (perPeriod.Count < totalPeriods)
        {
            var truncation = McpOutput.TruncationNote(
                perPeriod.Count,
                totalPeriods,
                cap: MaxResultsCap,
                atCapAdvice: "narrow the period range with fromDate/toDate to see older periods"
            );
            result.AppendLine();
            result.AppendLine(truncation);
            // The card states the cut without the answer's advice on arguments, which only a model can act on.
            notes.Add($"Showing the newest {perPeriod.Count} of {totalPeriods} periods.");
        }

        // A card keeps two notes, and a series that stops early is the one its reader most needs told.
        if (coverageNote != null)
        {
            result.AppendLine($"\n_{coverageNote}_");
            notes.Insert(
                0,
                "Recent rows may be missing: the company may have changed how it tags this measure."
            );
        }

        return (
            result.ToString(),
            new FinancialFactHistoryCapture(
                stock,
                concept,
                asOriginallyReported,
                rows,
                totalPeriods,
                notes
            )
            {
                NotedRows = notedRows,
            }
        );
    }

    // Null for a year without interest expense, whose total is the same before and after it, and for anything but a bank's
    // year.
    private static string MeasureLabel(BankAnnualMeasures measures, FinancialFact row) =>
        measures == null || row.FiscalPeriod != SecFiscalPeriod.FullYear
            ? null
            : measures.BasisOf(row) switch
            {
                BankRevenueBasis.AfterProvision => "after interest expense and loan-loss provision",
                // A filed provision of zero is worth saying, also in a year without interest expense.
                _ when measures.IsAfterProvision(row) =>
                    "after interest expense, no loan-loss provision",
                _ when measures.IsEither(row) => null,
                BankRevenueBasis.Net => "after interest expense",
                BankRevenueBasis.BeforeInterest => "before interest expense",
                _ => "unconfirmed",
            };

    private static FinancialFactCaptureRow CaptureRow(
        FinancialFact fact,
        int fiscalYear,
        decimal value,
        bool asFiled,
        Guid? documentId,
        DateOnly? filed,
        bool derived = false
    ) =>
        new(
            fiscalYear,
            fact.FiscalPeriod,
            fact.PeriodStart,
            fact.PeriodEnd,
            value,
            fact.Unit,
            asFiled,
            DepreciationTotal.IsSum(fact),
            fact.Form?.DisplayName,
            filed,
            derived,
            DepreciationTotal.IsImpairmentInclusive(fact),
            AnchoredStandIns.MarkerFor(fact),
            documentId,
            AsFirstFiled: fact.AsFirstFiled
        );

    internal static string BuildCoverageNote(
        string ticker,
        DateOnly? aliasLatestPeriodEnd,
        DateOnly? companyLatestPeriodEnd
    )
    {
        if (
            aliasLatestPeriodEnd == null
            || companyLatestPeriodEnd == null
            || companyLatestPeriodEnd.Value.DayNumber - aliasLatestPeriodEnd.Value.DayNumber
                <= MaxUnmarkedSeriesLagDays
        )
            return null;

        return $"Coverage warning: this alias ends {aliasLatestPeriodEnd:yyyy-MM-dd}, while "
            + $"other structured facts for {FactMarkdown.Cell(ticker)} reach "
            + $"{companyLatestPeriodEnd:yyyy-MM-dd}. The filer may have changed XBRL tags; "
            + "missing recent rows do not establish that the measure stopped.";
    }

    private static (
        List<(string Ticker, string Name, FinancialFact Fact)> Rows,
        List<string> Skipped
    ) BuildComparisonRows(
        IReadOnlyList<string> requested,
        IReadOnlyDictionary<string, EquityIssuer> stockByTicker,
        IReadOnlyDictionary<Guid, FinancialFact> bestByStock,
        IReadOnlySet<Guid> partialRevenueStockIds,
        IReadOnlySet<Guid> unprovenRevenueStockIds
    )
    {
        var rows = new List<(string Ticker, string Name, FinancialFact Fact)>();
        var skipped = new List<string>();
        // A company's primary and secondary tickers (GOOGL/GOOG) resolve to the
        // same stock; a second request string for a stock already in the table
        // would duplicate its row, so it is reported instead of re-added.
        var rowTickerByStockId = new Dictionary<Guid, string>();
        foreach (var ticker in requested)
        {
            if (!stockByTicker.TryGetValue(ticker, out EquityIssuer stock))
            {
                skipped.Add(
                    $"{FactMarkdown.Cell(ticker)} (not found in the tracked SEC issuer set)"
                );
                continue;
            }
            if (rowTickerByStockId.TryGetValue(stock.Id, out var firstTicker))
            {
                skipped.Add($"{FactMarkdown.Cell(ticker)} (same company as {firstTicker})");
                continue;
            }
            rowTickerByStockId.Add(stock.Id, ticker);
            if (!bestByStock.TryGetValue(stock.Id, out var best))
            {
                skipped.Add(
                    $"{FactMarkdown.Cell(ticker)} "
                        + (
                            partialRevenueStockIds.Contains(stock.Id)
                                ? "(the tagged figure does not cover total revenue)"
                            : unprovenRevenueStockIds.Contains(stock.Id)
                                ? "(the filing does not confirm its tagged figure is total revenue)"
                            : "(no data)"
                        )
                );
                continue;
            }
            // The row stays traceable to the caller's input: a secondary-ticker
            // request shows that ticker, with the primary in parentheses.
            var label =
                ticker == EquityListingSymbol.Display(stock)
                    ? EquityListingSymbol.Display(stock)
                    : $"{ticker} ({EquityListingSymbol.Display(stock)})";
            rows.Add((label, stock.Name, best));
        }
        return (rows, skipped);
    }

    internal static Dictionary<string, EquityIssuer> BuildComparisonStockMap(
        IReadOnlyList<string> requested,
        IReadOnlyList<EquityIssuer> stocks
    )
    {
        var stockByTicker = new Dictionary<string, EquityIssuer>(StringComparer.Ordinal);
        foreach (var ticker in requested)
        {
            EquityIssuer stock = ResolveComparisonStock(stocks, ticker);
            if (stock != null)
                stockByTicker.Add(ticker, stock);
        }
        return stockByTicker;
    }

    internal static (List<string> Tickers, string Error) ParseComparisonTickers(string[] tickers)
    {
        if (tickers == null || tickers.Length == 0)
            return ([], "At least one ticker is required.");

        var segments = tickers.Select(ticker => ticker?.Trim()).ToList();
        if (segments.All(string.IsNullOrWhiteSpace))
            return ([], "At least one ticker is required.");
        if (segments.Count > MaxTickers)
            return ([], $"Too many tickers ({segments.Count}). The maximum is {MaxTickers}.");

        var requested = new List<string>();
        var seenTickers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var segment in segments)
        {
            var normalizedTicker =
                EquityListingSymbol.TryParse(segment, out var venueCode, out var venueTicker)
                    ? EquityListingSymbol.Display(venueTicker, null, venueCode)
                : UsListingId.TryParse(segment, out var listingId) ? listingId.ToString()
                : TickerNormalizer.NormalizeListed(segment);
            if (normalizedTicker == null)
                return (
                    [],
                    $"Invalid ticker '{segment}'. Use 1-32 ASCII letters, digits, dots, or dashes."
                );
            if (seenTickers.Add(normalizedTicker))
                requested.Add(normalizedTicker);
        }
        return (requested, null);
    }

    internal static (List<string> Tickers, string Error) ParseComparisonTickers(string tickers) =>
        ParseComparisonTickers(
            // Empty segments are kept, never dropped: a batch like "AAPL,,MSFT" is
            // malformed and must reach ParseComparisonTickers to be reported as an
            // invalid ticker. Removing them here silently narrows the caller's
            // request and answers for fewer companies than were asked for.
            tickers?.Split(',', StringSplitOptions.TrimEntries)
        );

    private static EquityIssuer ResolveComparisonStock(
        IReadOnlyList<EquityIssuer> stocks,
        string ticker
    ) =>
        stocks
            .Where(stock => SecondaryTickerPolicy.ResolveListedTicker(stock, ticker) == ticker)
            .OrderBy(stock => UsEquityDirectory.MainLine(stock).Ticker == ticker ? 0 : 1)
            .ThenBy(stock => UsEquityDirectory.MainLine(stock).Ticker, StringComparer.Ordinal)
            .FirstOrDefault();

    // Peer period ends further apart than one calendar quarter mean the rows
    // cover materially different calendar months (NVDA's fiscal Q2 2025 ended
    // July 2024; AMD's ended June 2025) — flag it so the comparison is never
    // read as same-calendar-period.
    private const int MaxAlignedPeriodEndSpreadDays = 92;

    private static string RenderComparisonTable(
        string concept,
        int fiscalYear,
        SecFiscalPeriod period,
        List<(string Ticker, string Name, FinancialFact Fact)> rows,
        List<string> skipped,
        IReadOnlyDictionary<Guid, List<StockSplit>> splitsByStock,
        IReadOnlyDictionary<Guid, Guid> listingIdsByStock,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> conceptsById
    ) =>
        RenderComparison(
            concept,
            fiscalYear,
            period,
            rows,
            skipped,
            splitsByStock,
            listingIdsByStock,
            conceptsById,
            new Dictionary<Guid, string>(),
            FactDocuments.Empty
        ).Table;

    // The table and the capture of the rows it printed, with the notes under it.
    private static (string Table, FinancialFactComparisonCapture Capture) RenderComparison(
        string concept,
        int fiscalYear,
        SecFiscalPeriod period,
        List<(string Ticker, string Name, FinancialFact Fact)> rows,
        List<string> skipped,
        IReadOnlyDictionary<Guid, List<StockSplit>> splitsByStock,
        IReadOnlyDictionary<Guid, Guid> listingIdsByStock,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> conceptsById,
        IReadOnlyDictionary<Guid, string> symbolsByStock,
        FactDocuments sources,
        IReadOnlyDictionary<Guid, EquityIssuer> calendarIssuers = null,
        AnnualFactRows annual = null,
        FactCalculations calculations = null
    )
    {
        calculations ??= FactCalculations.None;
        annual ??= AnnualFactRows.Empty;
        var calendar = calendarIssuers != null;
        var captured = new List<FinancialFactComparisonRow>();
        var notes = new List<string>();
        var result = calendar
            ? MarkdownTable.Start(
                $"{concept} — calendar {fiscalYear} peer comparison (each company's fiscal year holding most of its days in {fiscalYear}):",
                "| Ticker | Company | Value | Unit | Fiscal Year | Period | Form | Filed |"
                    + sources.Header,
                "|--------|---------|------:|------|-------------|--------|------|-------|"
                    + sources.Separator
            )
            : MarkdownTable.Start(
                $"{concept} — {fiscalYear} {period.NameForHumans()} peer comparison:",
                "| Ticker | Company | Value | Unit | Period End | Form | Filed |" + sources.Header,
                "|--------|---------|------:|------|-----------|------|-------|" + sources.Separator
            );
        var evenSplit = false;
        var splitAdjusted = false;
        var unresolvedBasis = false;
        var issuedCount = false;
        result.AppendRows(
            rows,
            r =>
            {
                var splits = splitsByStock.GetValueOrDefault(r.Fact.EquityIssuerId) ?? [];
                var restated = annual.Restate(
                    r.Fact,
                    SplitKind(r.Fact, conceptsById, annual),
                    splits,
                    listingIdsByStock[r.Fact.EquityIssuerId]
                );
                var value = restated.Value;
                issuedCount |= restated.Kind == FactSplitKind.IssuedShareCount;
                unresolvedBasis |= restated.Unresolved;
                splitAdjusted |= restated.Adjusted;
                var ownYear =
                    calendar && calendarIssuers.TryGetValue(r.Fact.EquityIssuerId, out var issuer)
                        ? FiscalYearLabel.For(r.Fact.FiscalYear, issuer)
                        : r.Fact.FiscalYear;
                var even =
                    calendar
                    && CalendarYearAlignment.ShareIn(r.Fact, fiscalYear)
                        < CalendarYearAlignment.EvenSplitShare;
                evenSplit |= even;
                var calculation = calculations.Of(r.Fact);
                var documentId = sources.IdFor(r.Fact);
                captured.Add(
                    new FinancialFactComparisonRow(
                        r.Ticker,
                        r.Name,
                        CaptureRow(
                            r.Fact,
                            ownYear,
                            value,
                            restated.AsFiled,
                            documentId,
                            annual.FiledDateOf(r.Fact)
                        ) with
                        {
                            Calculation = calculation,
                        },
                        symbolsByStock.GetValueOrDefault(r.Fact.EquityIssuerId),
                        even
                    )
                );
                var periodCells = $"{r.Fact.PeriodEnd:yyyy-MM-dd} | ";
                if (calendar)
                {
                    periodCells =
                        $"FY{ownYear}{(even ? " †" : "")} | "
                        + (
                            r.Fact.PeriodStart == r.Fact.PeriodEnd
                                ? $"at {r.Fact.PeriodEnd:yyyy-MM-dd}"
                                : $"{r.Fact.PeriodStart:yyyy-MM-dd} to {r.Fact.PeriodEnd:yyyy-MM-dd}"
                        )
                        + " | ";
                }
                return $"| {FactMarkdown.Cell(r.Ticker)} | {FactMarkdown.Cell(r.Name)} | "
                    + $"{FactMarkdown.Value(value, r.Fact.Unit)}{(restated.AsFiled ? " (as filed)" : "")}{SumMark(r.Fact)}{CalculationMark(calculation)} | "
                    + $"{FactMarkdown.Cell(r.Fact.Unit)} | "
                    + periodCells
                    + $"{FactMarkdown.Cell(r.Fact.Form?.DisplayName)} | "
                    + $"{annual.FiledDateOf(r.Fact):yyyy-MM-dd} |"
                    + sources.Cell(documentId);
            }
        );

        result.Append(sources.Note);

        // The answer prints each note in full; its card takes a short line for its reader.
        void Note(string text, string card)
        {
            result.AppendLine($"\n_{text}_");
            notes.Add(card);
        }
        if (issuedCount)
            Note(RegulatorBalances.IssuedBasisNote, RegulatorBalances.IssuedBasisNote);
        if (splitAdjusted)
            Note(FinancialFactSplitAdjustment.Note, FinancialFactSplitAdjustment.CardNote);
        if (unresolvedBasis)
            Note(
                FinancialFactSplitAdjustment.UnresolvedNote,
                FinancialFactSplitAdjustment.UnresolvedCardNote
            );

        if (rows.Count == 0)
        {
            var none = calendar
                ? $"No company reported '{concept}' for a fiscal year falling mostly in {fiscalYear}."
                : $"No company reported '{concept}' for {fiscalYear} {period.NameForHumans()}.";
            Note(none, none);
        }

        if (evenSplit)
            Note(
                "† This fiscal year splits about evenly between two calendar years; it is listed under the one holding more of its days.",
                "† splits about evenly between two calendar years; listed under the one holding more of its days."
            );

        // A calendar table lines periods up on purpose, so its period ends always span about a year.
        if (rows.Count > 1 && !calendar)
        {
            var earliest = rows.Min(r => r.Fact.PeriodEnd);
            var latest = rows.Max(r => r.Fact.PeriodEnd);
            if (latest.DayNumber - earliest.DayNumber > MaxAlignedPeriodEndSpreadDays)
                Note(
                    $"Note: fiscal calendars differ across these companies — period ends "
                        + $"span {earliest:yyyy-MM-dd} to {latest:yyyy-MM-dd}. Each row covers "
                        + "that company's own fiscal period, not the same calendar months.",
                    $"Fiscal calendars differ: period ends span {earliest:yyyy-MM-dd} to {latest:yyyy-MM-dd}."
                );
        }

        // Listings outside the US report in their own currency, so mixed units are not comparable as written.
        var units = rows.Select(r => r.Fact.Unit)
            .Where(unit => !string.IsNullOrWhiteSpace(unit))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (units.Count > 1)
            Note(
                $"Note: these rows are in different units ({FactMarkdown.Cell(string.Join(", ", units))}); "
                    + "convert them to one currency before comparing values.",
                $"These rows are in different units: {string.Join(", ", units)}."
            );

        if (skipped.Count > 0)
        {
            var skippedNote = $"Skipped: {string.Join(", ", skipped)}.";
            Note(skippedNote, skippedNote);
        }

        return (
            result.ToString(),
            new FinancialFactComparisonCapture(
                concept,
                fiscalYear,
                period,
                captured,
                notes,
                calendar
            )
        );
    }

    // The operating-costs facts the alias claims (OperatingCostsContinuation), with their concept
    // variants; empty when the issuer's history proves no continuation into this alias.
    private async Task<(
        List<FinancialFact> Facts,
        Dictionary<Guid, FinancialConceptAliases.ConceptRef> ConceptsById
    )> LoadOperatingCostsClaimedBy(string alias, IQueryable<FinancialFact> issuerFacts)
    {
        var history = await LoadOperatingCostLines(issuerFacts);
        return
            OperatingCostsContinuation.Claimant(
                history.OperatingCosts,
                history.OperatingExpenses,
                history.TotalCosts
            ) == alias
            ? (history.OperatingCosts, history.OperatingCostsConceptsById)
            : ([], []);
    }

    private async Task<(
        List<FinancialFact> OperatingCosts,
        List<FinancialFact> OperatingExpenses,
        List<FinancialFact> TotalCosts,
        Dictionary<Guid, FinancialConceptAliases.ConceptRef> OperatingCostsConceptsById
    )> LoadOperatingCostLines(IQueryable<FinancialFact> issuerFacts)
    {
        var (operatingCostIds, operatingCostsById) = await ResolveAliasConcepts(
            OperatingCostsContinuation.OperatingCostsAlias
        );
        if (operatingCostIds.Count == 0)
            return ([], [], [], []);
        var (operatingExpenseIds, _) = await ResolveAliasConcepts(
            OperatingCostsContinuation.OperatingExpensesAlias
        );
        var (totalCostIds, _) = await ResolveAliasConcepts(
            OperatingCostsContinuation.TotalCostsAlias
        );
        var ids = operatingCostIds.Concat(operatingExpenseIds).Concat(totalCostIds).ToList();
        var facts = await issuerFacts.Where(f => ids.Contains(f.FinancialConceptId)).ToListAsync();
        return (
            facts.Where(f => operatingCostIds.Contains(f.FinancialConceptId)).ToList(),
            facts.Where(f => operatingExpenseIds.Contains(f.FinancialConceptId)).ToList(),
            facts.Where(f => totalCostIds.Contains(f.FinancialConceptId)).ToList(),
            operatingCostsById
        );
    }

    // The shown gross-profit rows holding operating income, against the issuer's operating income,
    // revenue and cost of revenue picked the same way per fiscal period (GrossProfitMistag).
    private async Task<List<FinancialFact>> MistaggedGrossProfitRows(
        IQueryable<FinancialFact> issuerFacts,
        List<FinancialFact> shown,
        bool asOriginallyReported,
        bool yearsFromReports
    )
    {
        var components = await ResolveGrossProfitComponents();
        if (components.Count == 0)
            return [];

        var ids = components.SelectMany(c => c.Ids).ToList();
        var facts = await issuerFacts.Where(f => ids.Contains(f.FinancialConceptId)).ToListAsync();
        var rows = components
            .Select(c =>
                FlowFactRows.Pick(
                    facts.Where(f => c.Ids.Contains(f.FinancialConceptId)).ToList(),
                    c.Priority,
                    asOriginallyReported,
                    formFilter: null,
                    yearsFromReports
                )
            )
            .ToList();
        return GrossProfitMistag.MistaggedRows(shown, rows[0], rows[1], rows[2]);
    }

    private Task<NetIncomeReading> ReadHostNetIncome(EquityIssuer stock) =>
        _netIncomeFactsReader == null
            ? Task.FromResult<NetIncomeReading>(null)
            : _netIncomeFactsReader.Read(stock);

    private Task<(
        Dictionary<Guid, int> Priority,
        Dictionary<Guid, FinancialConceptAliases.ConceptRef> ConceptsById
    )> ResolveConcepts(IReadOnlyList<FinancialConceptAliases.ConceptRef> conceptRefs) =>
        _conceptResolver.ResolveConcepts(conceptRefs);

    private Task<(
        HashSet<Guid> Ids,
        Dictionary<Guid, FinancialConceptAliases.ConceptRef> ConceptsById
    )> ResolveAliasConcepts(string alias) => _conceptResolver.ResolveAliasConcepts(alias);

    private Task<
        List<(HashSet<Guid> Ids, Dictionary<Guid, int> Priority)>
    > ResolveGrossProfitComponents() => _conceptResolver.ResolveGrossProfitComponents();

    // A figure a host stated carries its own classification (AnnualFact.SplitKind), a noted one its own concept.
    private static FactSplitKind SplitKind(
        FinancialFact fact,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> conceptsById,
        AnnualFactRows annual = null,
        NotedFigureRows noted = null
    ) =>
        (annual ?? AnnualFactRows.Empty).SplitKind(
            fact,
            noted?.Of(fact)?.Concept ?? conceptsById.GetValueOrDefault(fact.FinancialConceptId)
        );

    // Accepts an absent bound (null/blank → no bound) but rejects a non-empty
    // value that is not an ISO yyyy-MM-dd date, so a typo can't silently widen
    // the result set.
    private static bool TryParseBound(string value, out DateOnly? bound)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            bound = null;
            return true;
        }

        if (
            DateOnly.TryParseExact(
                value.Trim(),
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsed
            )
        )
        {
            bound = parsed;
            return true;
        }

        bound = null;
        return false;
    }

    private bool IsDirect(string concept) =>
        string.Equals(concept.Trim(), _direct?.Key, StringComparison.OrdinalIgnoreCase);

    private string SupportedAliasesNote()
    {
        return "Supported: "
            + $"{string.Join(", ", FinancialConceptAliases.SupportedAliases)} "
            + (_direct == null ? "" : $"Direct requests only: {_direct.Key}. ")
            + "(common synonyms like 'sales', 'r&d', 'ocf' also work).";
    }
}

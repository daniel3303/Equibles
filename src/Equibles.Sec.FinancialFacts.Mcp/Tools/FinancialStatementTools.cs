using System.ComponentModel;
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
using Equibles.Sec.FinancialFacts.Mcp.Helpers;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Equibles.Sec.FinancialFacts.Mcp.Tools;

[McpServerToolType]
public class FinancialStatementTools
{
    private readonly StatementFactRepository _financialFactRepository;
    private readonly FinancialConceptRepository _financialConceptRepository;
    private readonly EquityIssuerRepository _commonStockRepository;
    private readonly StockSplitRepository _stockSplitRepository;
    private readonly DocumentRepository _documentRepository;
    private readonly ReleaseStatementFigureRepository _releaseFigureRepository;
    private readonly McpToolRunner _runner;

    // The document repository is optional: a host without the filings module has no stored
    // earnings release to point at.
    // Optional: without it, capital expenditures read only the lines the alias names.
    private readonly FinancialConceptAnchorRepository _financialConceptAnchorRepository;
    private readonly FinancialConceptCalculationRepository _financialConceptCalculationRepository;
    private readonly IReadOnlyList<IStandInFactSource> _standInSources;
    private readonly ReportedFinancialStatementRepository _reportedStatementRepository;

    // Optional: without it, the revenue, net income and diluted EPS lines of a fiscal year are the facts'.
    private readonly IAnnualFinancialFactsReader _annualFactsReader;
    private readonly RevenueTotalsOptIn _revenueTotalsOptIn;
    private readonly InterimReportForms _interimReportForms;
    private readonly AsFirstFiledRevenueQuarterOptIn _asFirstFiledRevenueOptIn;
    private readonly ReleaseStatedRevenueRepository _statedRevenueRepository;
    private readonly ILogger<FinancialStatementTools> _logger;

    // Optional: without it, every stored figure is a reported one.
    private readonly IFactCalculationReader _factCalculationReader;

    // Optional: without it, a line no fact fills is left out.
    private readonly INotedFigureSource _notedFigureSource;

    [ActivatorUtilitiesConstructor]
    public FinancialStatementTools(
        StatementFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        EquityIssuerRepository commonStockRepository,
        StockSplitRepository stockSplitRepository,
        ErrorManager errorManager,
        ILogger<FinancialStatementTools> logger,
        DocumentRepository documentRepository = null,
        ReleaseStatementFigureRepository releaseFigureRepository = null,
        FinancialConceptAnchorRepository financialConceptAnchorRepository = null,
        IEnumerable<IStandInFactSource> standInSources = null,
        ReportedFinancialStatementRepository reportedStatementRepository = null,
        FinancialConceptCalculationRepository financialConceptCalculationRepository = null,
        IAnnualFinancialFactsReader annualFactsReader = null,
        RevenueTotalsOptIn revenueTotalsOptIn = null,
        InterimReportForms interimReportForms = null,
        AsFirstFiledRevenueQuarterOptIn asFirstFiledRevenueOptIn = null,
        ReleaseStatedRevenueRepository statedRevenueRepository = null,
        IFactCalculationReader factCalculationReader = null,
        INotedFigureSource notedFigureSource = null
    )
    {
        _notedFigureSource = notedFigureSource;
        _factCalculationReader = factCalculationReader;
        _statedRevenueRepository = statedRevenueRepository;
        _asFirstFiledRevenueOptIn = asFirstFiledRevenueOptIn;
        _interimReportForms = interimReportForms ?? InterimReportForms.SixKOnly;
        _revenueTotalsOptIn = revenueTotalsOptIn;
        _annualFactsReader = annualFactsReader;
        _reportedStatementRepository = reportedStatementRepository;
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
    }

    // The earlier signatures, for a host compiled against one: to a compiled caller an added optional parameter is
    // another signature. They have no defaults, so a call that leaves arguments out binds to the constructor above,
    // which is also the one a container builds.
    public FinancialStatementTools(
        StatementFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        EquityIssuerRepository commonStockRepository,
        StockSplitRepository stockSplitRepository,
        ErrorManager errorManager,
        ILogger<FinancialStatementTools> logger,
        DocumentRepository documentRepository,
        ReleaseStatementFigureRepository releaseFigureRepository,
        FinancialConceptAnchorRepository financialConceptAnchorRepository,
        IEnumerable<IStandInFactSource> standInSources,
        ReportedFinancialStatementRepository reportedStatementRepository,
        FinancialConceptCalculationRepository financialConceptCalculationRepository,
        IAnnualFinancialFactsReader annualFactsReader,
        RevenueTotalsOptIn revenueTotalsOptIn,
        InterimReportForms interimReportForms,
        AsFirstFiledRevenueQuarterOptIn asFirstFiledRevenueOptIn,
        ReleaseStatedRevenueRepository statedRevenueRepository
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
            financialConceptAnchorRepository,
            standInSources,
            reportedStatementRepository,
            financialConceptCalculationRepository,
            annualFactsReader,
            revenueTotalsOptIn,
            interimReportForms,
            asFirstFiledRevenueOptIn,
            statedRevenueRepository,
            factCalculationReader: null
        ) { }

    public FinancialStatementTools(
        StatementFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        EquityIssuerRepository commonStockRepository,
        StockSplitRepository stockSplitRepository,
        ErrorManager errorManager,
        ILogger<FinancialStatementTools> logger,
        DocumentRepository documentRepository,
        ReleaseStatementFigureRepository releaseFigureRepository,
        FinancialConceptAnchorRepository financialConceptAnchorRepository,
        IEnumerable<IStandInFactSource> standInSources,
        ReportedFinancialStatementRepository reportedStatementRepository,
        FinancialConceptCalculationRepository financialConceptCalculationRepository,
        IAnnualFinancialFactsReader annualFactsReader,
        RevenueTotalsOptIn revenueTotalsOptIn,
        InterimReportForms interimReportForms,
        AsFirstFiledRevenueQuarterOptIn asFirstFiledRevenueOptIn,
        ReleaseStatedRevenueRepository statedRevenueRepository,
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
            financialConceptAnchorRepository,
            standInSources,
            reportedStatementRepository,
            financialConceptCalculationRepository,
            annualFactsReader,
            revenueTotalsOptIn,
            interimReportForms,
            asFirstFiledRevenueOptIn,
            statedRevenueRepository,
            factCalculationReader,
            notedFigureSource: null
        ) { }

    [McpServerTool(Name = "GetFinancialStatement", Title = "Financial Statements", ReadOnly = true)]
    [Description(
        "Get a company's income statement, balance sheet or cash-flow statement for one fiscal year and period, from SEC Company Facts (structured XBRL) or, outside the US, the issuer's regulatory filings: the standard lines plus those the company states itself, latest restated, for one exact period end. Quarterly income and cash-flow lines cover one discrete quarter; H1 and H2 cover a half-year the company reported. Lines marked 'Derived' are computed: Q2 and Q3 from consecutive year-to-date figures, a requested Q4 from the fiscal year less its first nine months, a requested H2 from the fiscal year less H1. 'Calculated' lines are computed figures no filing states. Lines without sufficient compatible figures are omitted. A Q4 balance sheet shows reported year-end balances. Adds a newer earnings release's figures as preliminary, or names that 8-K. For segment and geographic revenue use GetRevenueBreakdown; for one line across periods or companies, GetFinancialFact or CompareFinancialFact."
    )]
    public Task<string> GetFinancialStatement(
        [Description(
            "Stock ticker, e.g. AAPL or MSFT, MIC:TICKER for a non-US listing (XPAR:AIR), or a US listing's ID"
        )]
            string ticker,
        [Description(
            "'income' (default), 'balance' or 'cashflow' ('is'/'p&l', 'bs' and 'cf' also work)"
        )]
            string statement = "income",
        [Description(
            "Fiscal year as the company names it, e.g. 2023 (default: the latest period with line items)"
        )]
            int? year = null,
        [Description(
            "'FY', 'Q1' to 'Q4', or 'H1'/'H2' where the company reported half-years (default: the latest period with line items). Ask for 'Q4' or 'H2' to get figures derived from the annual statement; EPS and weighted-average shares need a reported quarter or half-year"
        )]
            string period = null,
        [Description(
            "The statement as it stood on this day, YYYY-MM-DD (2025-06-30), for backtests: only figures filed by then, never a later restatement or period, and per-share values on that day's share count (default today)"
        )]
            string asOf = null
    )
    {
        return _runner.Execute(
            async () =>
            {
                if (string.IsNullOrWhiteSpace(ticker))
                    return "A ticker symbol is required.";

                DateOnly? knownOn = null;
                if (!string.IsNullOrWhiteSpace(asOf))
                {
                    if (!McpOutput.TryParseDate(asOf, out var parsedAsOf))
                        return McpOutput.InvalidArgument("asOf", asOf, "yyyy-MM-dd");
                    knownOn = DateOnly.FromDateTime(parsedAsOf);
                }
                // Every read below takes the same limit, so the periods offered and the figures shown agree.
                var knownFacts = knownOn is { } day
                    ? (StatementFactRepository)_financialFactRepository.KnownOn(day)
                    : _financialFactRepository;

                var (stock, stockError) =
                    await _commonStockRepository.ResolveIssuerIncludingDelisted(ticker);
                if (stockError != null)
                    return McpToolExecutor.MarkTickerResolutionError(ticker, stockError);

                if (!TryParseStatement(statement, out var statementType))
                    return $"Unknown statement '{statement}'. Use 'income', 'balance', or 'cashflow'.";

                // Parse the period once into a nullable; null means "no explicit
                // period requested" (default to latest), a value means the caller
                // asked for that exact period.
                SecFiscalPeriod? requestedPeriod = null;
                if (period != null)
                {
                    if (!FactArgs.TryParsePeriod(period, out var parsedPeriod, halfYears: true))
                        return $"Unknown period '{period}'. Use 'FY', 'Q1'..'Q4', 'H1' or 'H2'.";
                    requestedPeriod = parsedPeriod;
                }

                var statementLines = FinancialStatementConcepts.For(statementType);
                var (taxonomies, tags) = StatementLineFacts.CollectConceptPairs(statementLines);

                var concepts = await _financialConceptRepository.Resolve(taxonomies, tags);
                var conceptIdByKey = concepts.ToDictionary(c => (c.Taxonomy, c.Tag), c => c.Id);
                var conceptIds = concepts.Select(c => c.Id).ToHashSet();
                // What a host holds outside its facts for these lines, printed where nothing else fills one.
                var noted = await NotedFigureRows.Read(
                    _notedFigureSource,
                    stock,
                    statementLines.SelectMany(line => line.Concepts),
                    areBalances: statementType == FinancialStatementType.BalanceSheet,
                    _logger,
                    knownOn
                );
                // Whether the operating costs continue another cost line only the issuer's whole
                // history proves, so it is decided once, not per period.
                var operatingCostsClaimant =
                    statementType == FinancialStatementType.IncomeStatement
                        ? await OperatingCostsClaimant(knownFacts, stock, conceptIdByKey)
                        : null;

                // Period availability is scoped to the requested statement's
                // concepts: a (year, Q4) that only exists via balance-sheet
                // instants must not validate an income-statement request and
                // then render an empty table. The balance sheet is the exception:
                // it is dated by its period's flows and loaded by that date, and the
                // newest period's instants can sit one bucket away (HD's May 2026
                // sheet is stamped fiscal 2026 while its flows are stamped 2027), so
                // a period with flows must be offered even when it holds no instant.
                // The year is typed in the company's own naming; periods are stored under the
                // calendar year they end in (FiscalYearLabel).
                var storedYear = year is { } typed
                    ? FiscalYearLabel.Stored(typed, stock)
                    : (int?)null;
                // Only releases this answer can print can stop a note from offering or dating a period.
                var releaseFigures = ReleaseFigureReader
                    .ForStatement(
                        await PreliminaryReleaseFigures.Load(
                            _releaseFigureRepository,
                            knownFacts,
                            _stockSplitRepository,
                            stock.Id,
                            knownOn
                        ),
                        statementType
                    )
                    .Where(row =>
                        (storedYear == null || row.Figure.FiscalYear == storedYear.Value)
                        && (
                            requestedPeriod == null
                            || ReleaseFigureReader
                                .PeriodOf(row.Figure)
                                .Answers(requestedPeriod.Value)
                        )
                    )
                    .ToList();
                noted.ExcludeReleases(statementLines, releaseFigures);
                var (candidates, halfYears, periodError) = await ResolveStatementPeriods(
                    knownFacts,
                    stock,
                    statementType,
                    storedYear,
                    requestedPeriod,
                    statementType == FinancialStatementType.BalanceSheet
                        ? await StatementConceptIds()
                        : conceptIds,
                    conceptIds,
                    noted
                );
                // A request for an earlier fiscal year is not asking for the period the release covers.
                var newerRelease = await NewerEarningsRelease.Find(
                    knownFacts,
                    _documentRepository,
                    stock.Id,
                    knownOn
                );
                var preliminary = PreliminaryReleaseFigures.Render(
                    releaseFigures.Select(row => (row.Line.Label, row.Figure)).ToList(),
                    stock
                );
                var releaseNote =
                    preliminary.Length > 0 ? preliminary
                    : newerRelease != null
                    && (storedYear == null || storedYear.Value >= newerRelease.LatestFiscalYear)
                        ? newerRelease.Note
                    : "";
                if (periodError != null)
                {
                    if (preliminary.Length == 0)
                        AnswerOutcome.Mark(
                            AnswerOutcome.NoData,
                            EquityListingSymbol.Display(stock)
                        );
                    return periodError + releaseNote;
                }

                // A host that states the issuer's annual figures (IAnnualFinancialFactsReader) gives the fiscal-year
                // lines it states, read once for every period tried. A statement read as of a past day shows what
                // was filed by then, so it keeps the facts'.
                var annual =
                    knownOn == null && statementType != FinancialStatementType.BalanceSheet
                        ? await AnnualFactRows.Read(_annualFactsReader, [stock])
                        : AnnualFactRows.Empty;
                var pinned = year != null && requestedPeriod != null;
                var periodsToTry = candidates.Take(pinned ? 1 : MaxDefaultPeriodAttempts).ToList();

                // Revenue reads the total its filing proves where a part is tagged above it, the figure the fact
                // series shows for the period (RevenueTotalProof). Whether a bank's sum stands for its revenue is
                // read from its whole history, so where the series shows that sum the line takes it
                // (BankRevenueSeries). Both are the issuer's, so they are read once for every period tried.
                var revenueTotals = RevenueTotals.None;
                var bankRevenue = BankRevenueSeries.Rows.None;
                BankTopLineFacts.Components bank = null;
                FirstFiledReleaseChecks firstFiled = null;
                if (statementLines.Any(line => BankTopLine.IsRevenue(line.Concepts)))
                {
                    firstFiled =
                        knownOn == null
                            ? await FirstFiledReleaseCheckReader.Load(
                                _asFirstFiledRevenueOptIn,
                                _statedRevenueRepository,
                                _releaseFigureRepository,
                                stock.Id
                            )
                            : null;
                    bank = await BankTopLineFacts.Load(knownFacts, concepts, stock.Id);
                    var comparable = await RevenueTotalFacts.LoadAlias(
                        _revenueTotalsOptIn,
                        knownFacts,
                        _financialConceptRepository,
                        [stock.Id]
                    );
                    revenueTotals = comparable;
                    var statementPeriods = periodsToTry.ToHashSet();
                    bankRevenue = await BankRevenueSeries.LoadWithReplacedYears(
                        knownFacts,
                        bank,
                        concepts,
                        comparable,
                        stock.Id,
                        firstFiled,
                        _annualFactsReader is null or { ReadsLaterReports: true }
                            ? _reportedStatementRepository?.GetAll()
                            : null,
                        annual,
                        row => statementPeriods.Contains((row.FiscalYear, row.FiscalPeriod)),
                        yearsFromReports: stock.FiscalYearsFromReports
                    );
                }

                // An exact year and period render as asked. Otherwise the newest period that renders
                // wins: a Q2 bucket can hold only six-month running totals, which a quarterly
                // statement cannot present, and offering it would hide the filer's latest year.
                string firstEmpty = null;
                (int FiscalYear, SecFiscalPeriod FiscalPeriod)? skipped = null;
                foreach (var candidate in periodsToTry)
                {
                    var (table, empty, capture) = await RenderPeriod(
                        knownFacts,
                        knownOn,
                        stock,
                        statementType,
                        statementLines,
                        conceptIdByKey,
                        conceptIds,
                        candidate.FiscalYear,
                        candidate.FiscalPeriod,
                        operatingCostsClaimant,
                        halfYears,
                        noted,
                        revenueTotals,
                        bankRevenue,
                        bank,
                        firstFiled,
                        requestedPeriod == SecFiscalPeriod.Q4,
                        annual,
                        pinned
                    );
                    if (table != null)
                    {
                        // A first half and the second quarter end on one day, so neither is newer than the other.
                        if (
                            skipped is { } passed
                            && passed.FiscalYear == candidate.FiscalYear
                            && (passed.FiscalPeriod, candidate.FiscalPeriod)
                                is
                                    (SecFiscalPeriod.Q2, SecFiscalPeriod.H1)
                                    or
                                    (SecFiscalPeriod.H1, SecFiscalPeriod.Q2)
                        )
                            skipped = null;
                        var note = skipped is { } newer
                            ? SkippedPeriodNote(
                                stock,
                                statementType,
                                newer.FiscalYear,
                                newer.FiscalPeriod
                            )
                            : "";
                        // A card keeps two notes, so what changes the reading of every figure comes first.
                        McpResultCapture.Record(
                            capture with
                            {
                                Notes =
                                [
                                    .. new[]
                                    {
                                        capture.NotedFigureNote,
                                        capture.CalculationNote,
                                        preliminary.Length > 0 ? PreliminaryReleaseFigures.CardLead
                                        : newerRelease != null && releaseNote.Length > 0
                                            ? newerRelease.CardNote
                                        : "",
                                        skipped is { } skippedPeriod
                                            ? SkippedPeriodCardNote(
                                                stock,
                                                statementType,
                                                skippedPeriod.FiscalYear,
                                                skippedPeriod.FiscalPeriod
                                            )
                                            : "",
                                    }.Where(text => text.Length > 0),
                                    .. capture.Notes,
                                ],
                            }
                        );
                        return table + note + releaseNote;
                    }
                    firstEmpty ??= empty;
                    skipped ??= candidate;
                }
                if (preliminary.Length == 0)
                    AnswerOutcome.Mark(AnswerOutcome.NoData, EquityListingSymbol.Display(stock));
                return firstEmpty + releaseNote;
            },
            "GetFinancialStatement",
            $"ticker: {FactMarkdown.Clean(ticker)}, statement: {FactMarkdown.Clean(statement)}, "
                + $"year: {year}, period: {FactMarkdown.Clean(period)}",
            lead: ListingIdLead.For(_commonStockRepository, ticker)
        );
    }

    // Renders one fiscal (year, period): the table and its capture, or null with the message that explains its absence.
    private async Task<(
        string Table,
        string Empty,
        FinancialStatementCapture Capture
    )> RenderPeriod(
        StatementFactRepository knownFacts,
        DateOnly? knownOn,
        EquityIssuer stock,
        FinancialStatementType statementType,
        IReadOnlyList<StatementLine> statementLines,
        Dictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey,
        HashSet<Guid> conceptIds,
        int selectedYear,
        SecFiscalPeriod selectedPeriod,
        string operatingCostsClaimant,
        HalfYearReporting halfYears,
        NotedFigureRows noted,
        RevenueTotals revenueTotals,
        BankRevenueSeries.Rows bankRevenue,
        BankTopLineFacts.Components bank,
        FirstFiledReleaseChecks firstFiled,
        bool explicitFourthQuarter = false,
        AnnualFactRows annual = null,
        bool pinned = false
    )
    {
        annual ??= AnnualFactRows.Empty;
        // Only a caller who asks for Q4 gets a fourth quarter worked out from the year; the default
        // period never lands on one.
        var deriveFourthQuarter = explicitFourthQuarter && selectedPeriod == SecFiscalPeriod.Q4;
        // A balance sheet is dated where its period's own flows end and loaded at
        // that date from whichever bucket holds it: the bucket's own latest instant
        // is a subsequent-event stray for GE (2020-01-01 over 2019-12-31) and the
        // NEXT year's sheet for every January-year-end retailer. With no flow to date
        // it by, the bucket-and-anchor path below still applies.
        var balanceSheetDate =
            statementType == FinancialStatementType.BalanceSheet
                ? await BalanceSheetDateResolver.Resolve(
                    knownFacts,
                    _financialConceptRepository,
                    stock,
                    selectedYear,
                    selectedPeriod
                )
                : null;
        // A fourth quarter with no flows of its own ends where its fiscal year does: the sheet is the
        // one stated at the year's measured end, never balances subtracted.
        if (
            balanceSheetDate == null
            && deriveFourthQuarter
            && statementType == FinancialStatementType.BalanceSheet
        )
            balanceSheetDate = await BalanceSheetDateResolver.Resolve(
                knownFacts,
                _financialConceptRepository,
                stock,
                selectedYear,
                SecFiscalPeriod.FullYear
            );

        // With no flow and no stored balance of the period to date it, a noted balance does, and the sheet then shows
        // every balance stored for that day, whatever period it is stamped with.
        if (
            balanceSheetDate == null
            && statementType == FinancialStatementType.BalanceSheet
            && noted.EndOf(selectedYear, selectedPeriod) is { } notedDate
            && !await knownFacts
                .GetConsolidatedByIssuerId(stock.Id)
                .AnyAsync(f =>
                    f.FiscalYear == selectedYear
                    && f.FiscalPeriod == selectedPeriod
                    && conceptIds.Contains(f.FinancialConceptId)
                )
        )
            balanceSheetDate = notedDate;

        var allEvidence = balanceSheetDate is { } statedAt
            ? await knownFacts
                .GetByIssuerId(stock.Id)
                .Where(f =>
                    conceptIds.Contains(f.FinancialConceptId)
                    && f.PeriodEnd == statedAt
                    && f.PeriodStart == statedAt
                )
                .ToListAsync()
            : await knownFacts
                .GetByIssuerId(stock.Id)
                .Where(f =>
                    f.FiscalYear == selectedYear
                    && conceptIds.Contains(f.FinancialConceptId)
                    && (
                        f.PeriodType != FactPeriodType.Duration
                        || f.PeriodEnd >= f.PeriodStart
                            && f.PeriodEnd
                                <= f.PeriodStart.AddDays(
                                    StatementLineFacts.MaxSupportedDurationDays
                                )
                    )
                )
                .ToListAsync();

        // The evidence keeps every dimension for the interim check below, so the consolidated
        // lines pass the repository's gates (by-nature cost of sales, an operating income tagged
        // with its expense total) here instead of at the query.
        var withheld = (
            await knownFacts.GetWithheldConsolidatedIds(stock.Id).ToListAsync()
        ).ToHashSet();
        var facts = allEvidence
            .Where(f => f.DimensionsKey == "" && !withheld.Contains(f.Id))
            .ToList();
        facts = StatementLineFacts.RejectAmbiguousInterimAnnualFacts(
            facts,
            allEvidence,
            selectedPeriod
        );
        var sheets = SingleFilingSheets.None;
        if (
            statementType == FinancialStatementType.BalanceSheet
            && (balanceSheetDate ?? SingleFilingSheetFacts.DateOf(facts, selectedPeriod))
                is { } sheetDate
        )
        {
            sheets = await SingleFilingSheetFacts.Load(
                knownFacts,
                _financialConceptRepository,
                [stock.Id],
                sheetDate
            );
            if (balanceSheetDate == null)
                facts = await SingleFilingSheetFacts.WithOtherStamps(
                    knownFacts,
                    sheets,
                    stock.Id,
                    facts,
                    sheetDate,
                    selectedYear,
                    selectedPeriod,
                    conceptIds
                );
        }
        // Depreciation and amortization reads as the issuer's whole history folds it, so the
        // statement and the fact series show one figure for a period (DepreciationTotal).
        if (statementLines.Any(line => DepreciationTotal.IsFamily(line.Concepts)))
            facts = await DepreciationTotalFacts.ForStatement(
                knownFacts,
                _financialConceptRepository,
                stock.Id,
                facts,
                selectedYear,
                financialConceptAnchorRepository: _financialConceptAnchorRepository,
                financialConceptCalculationRepository: _financialConceptCalculationRepository
            );
        // A line with an anchored stand-in reads as the issuer's whole history folds it, the figure the fact series
        // shows for the period (AnchoredStandIn).
        foreach (
            var standIn in AnchoredStandIns.All.Where(s =>
                statementLines.Any(line => s.IsFamily(line.Concepts))
                && AnchoredStandInFacts.CanLoad(
                    s,
                    _financialConceptAnchorRepository,
                    _standInSources
                )
            )
        )
            facts = await AnchoredStandInFacts.ForStatement(
                standIn,
                knownFacts,
                _financialConceptRepository,
                _financialConceptAnchorRepository,
                stock.Id,
                facts,
                selectedYear,
                balanceSheetDate: balanceSheetDate,
                sources: _standInSources,
                financialConceptCalculationRepository: _financialConceptCalculationRepository
            );
        // Diluted EPS reads a continuing operations' figure where its filing proves it the whole, the
        // figure the fact series shows for the period (ContinuingOperationsEps).
        if (statementLines.Any(line => ContinuingOperationsEps.IsFamily(line.Concepts)))
            facts = await ContinuingOperationsEpsFacts.ForStatement(
                knownFacts,
                _financialConceptRepository,
                stock.Id,
                facts,
                selectedYear,
                conceptIdByKey
            );
        // The figures another one stands for still show that a year was restated.
        var revenueConcepts = statementLines
            .Where(line => BankTopLine.IsRevenue(line.Concepts))
            .SelectMany(line => line.Concepts)
            .Select(c => (Id: conceptIdByKey.GetValueOrDefault((c.Taxonomy, c.Tag)), Concept: c))
            .Where(line => line.Id != Guid.Empty)
            .DistinctBy(line => line.Id)
            .ToDictionary(line => line.Id, line => line.Concept);
        var revenueConceptIds = revenueConcepts.Keys.ToHashSet();
        bool IsUnconfirmedComponent(FinancialFact fact) =>
            bank != null
            && bank.Proof.WithholdsRevenueComponent(
                fact,
                revenueConcepts.GetValueOrDefault(fact.FinancialConceptId)
            )
            && bank.Proof.For(fact) == null;
        List<FinancialFact> RemovedFrom(IEnumerable<FinancialFact> flows) =>
            revenueTotals.RemovedFrom(
                flows.Where(f => revenueConceptIds.Contains(f.FinancialConceptId)).ToList()
            );
        // A part gives its place to the proven total before a quarter is derived from it.
        var removedRevenue = RemovedFrom(facts);
        facts = revenueTotals.Read(facts);
        // A filed zero that states no revenue leaves before a quarter is derived from it, as in the series.
        bool IsFiledZero(FinancialFact fact) =>
            bank != null
            && revenueConceptIds.Contains(fact.FinancialConceptId)
            && bank.Proof.WithholdsFiledZero(fact);
        List<FinancialFact> WithoutFiledZeros(List<FinancialFact> flows) =>
            flows.Exists(IsFiledZero) ? flows.FindAll(f => !IsFiledZero(f)) : flows;
        var filedZeros = facts.FindAll(IsFiledZero);
        facts = WithoutFiledZeros(facts);
        // A revenue tag that cannot be the bank's revenue leaves before a quarter is derived from it, so an earlier
        // filing's proven total can still fill the line, as in the series. Every figure derived later is judged by the
        // ones it comes from.
        var revenueCandidates = bank?.Judge(
            revenueConcepts,
            facts.FindAll(f => revenueConceptIds.Contains(f.FinancialConceptId))
        );
        bool IsWithheldRevenue(FinancialFact fact) =>
            revenueCandidates != null
            && revenueConceptIds.Contains(fact.FinancialConceptId)
            && revenueCandidates.Withholds(fact);
        var unprovenRevenue = facts.FindAll(IsWithheldRevenue);
        if (unprovenRevenue.Count > 0)
            facts = facts.FindAll(f => !IsWithheldRevenue(f));
        static bool IsQuarter(FinancialFact fact) =>
            fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber
            <= FiscalPeriodSpanDays.MaxQuarter;
        // A quarter left out is not worked out again from the longer figures around it, unless they prove it.
        bool IsRebuilt(FinancialFact fact) =>
            revenueCandidates != null
            && StatementQuarterDerivation.IsDerived(fact)
            && revenueConceptIds.Contains(fact.FinancialConceptId)
            && (
                IsWithheldRevenue(fact)
                || unprovenRevenue.Exists(own =>
                    IsQuarter(own)
                    // A zero, or a part, says nothing against the longer figures, which are judged on their own.
                    && (
                        bank.Proof.WithholdsRevenue(own, revenueConcepts)
                        || revenueCandidates.IsAfterProvision(own)
                    )
                    && own.PeriodEnd == fact.PeriodEnd
                    && own.Unit == fact.Unit
                    && !revenueCandidates.ProvesRemainder(fact)
                )
            );
        // A foreign filer's owners' profit tagged with the opposite sign reads the sign its filing
        // proves, before a quarter is derived from it (OwnersProfitSign).
        var ownersProfitSign = OwnersProfitSign.Unchanged(facts);
        var netIncomeLine = statementLines.FirstOrDefault(line =>
            OwnersProfitSign.IsNetIncome(line.Concepts)
        );
        if (netIncomeLine != null)
        {
            ownersProfitSign = await OwnersProfitSignFacts.Read(
                knownFacts,
                _financialConceptRepository,
                [stock.Id],
                facts,
                netIncomeLine
                    .Concepts.Where(concept =>
                        conceptIdByKey.ContainsKey((concept.Taxonomy, concept.Tag))
                    )
                    .Select(concept => conceptIdByKey[(concept.Taxonomy, concept.Tag)])
                    .ToHashSet()
            );
            facts = ownersProfitSign.Facts;
        }
        // A cost of revenue tagged below zero reads the sign its own filing proves (CostSign).
        var costSign = CostSign.Unchanged(facts);
        var costLine = statementLines.FirstOrDefault(line =>
            CostSign.IsCostOfRevenue(line.Concepts)
        );
        if (costLine != null)
        {
            costSign = await CostSignFacts.Read(
                knownFacts,
                _financialConceptRepository,
                stock.Id,
                facts,
                costLine
                    .Concepts.Where(concept =>
                        conceptIdByKey.ContainsKey((concept.Taxonomy, concept.Tag))
                    )
                    .Select(concept => conceptIdByKey[(concept.Taxonomy, concept.Tag)])
                    .ToHashSet()
            );
            facts = costSign.Facts;
        }
        // A bank's net interest income tagged with gross interest reads the normalized figure
        // (NormalizedNetInterestIncome); reuses the already-loaded BankSumProof when available.
        var normalizedNetInterest = NormalizedNetInterestIncome.Unchanged(facts);
        HashSet<Guid> netInterestConceptIds = null;
        var netInterestLine = statementLines.FirstOrDefault(line =>
            NormalizedNetInterestIncome.IsNetInterestIncome(line.Concepts)
        );
        if (netInterestLine != null)
        {
            netInterestConceptIds = netInterestLine
                .Concepts.Where(concept =>
                    conceptIdByKey.ContainsKey((concept.Taxonomy, concept.Tag))
                )
                .Select(concept => conceptIdByKey[(concept.Taxonomy, concept.Tag)])
                .ToHashSet();
            normalizedNetInterest =
                bank != null
                    ? NormalizedNetInterestIncome.Read(facts, bank.Proof, netInterestConceptIds)
                    : await NormalizedNetInterestIncomeFacts.Read(
                        knownFacts,
                        [stock.Id],
                        facts,
                        netInterestConceptIds
                    );
            facts = normalizedNetInterest.Facts;
        }

        // Revenue's fourth quarter as first filed, kept apart from the figures the statement shows without it.
        List<FinancialFact> revenueAsFirstFiled = [];
        // A partial quarter can leave the line empty for an independently proven first-filed quarter.
        var partialRevenue = new Dictionary<Guid, (string Annual, string Interim)?>();
        // A half-year is read from the figures as filed, before a quarter is worked out from them.
        List<FinancialFact> halfYearFacts = [];
        if (statementType != FinancialStatementType.BalanceSheet)
        {
            var rejectNegativeConceptIds = StatementQuarterDerivation.GetNonNegativeConceptIds(
                statementLines,
                conceptIdByKey
            );
            halfYearFacts = normalizedNetInterest.FilterDerived(
                HalfYearSelection.ForStatement(
                    halfYears,
                    facts,
                    statementLines,
                    conceptIdByKey,
                    rejectNegativeConceptIds
                )
            );
            var cashFlowIds = OperatingCashFlowQuarterEvidence.ConceptIds(conceptIdByKey);
            facts = normalizedNetInterest.FilterDerived(
                StatementQuarterDerivation
                    .AppendDerived(
                        facts,
                        rejectNegativeConceptIds,
                        cashFlowIds,
                        await OperatingCashFlowQuarterFacts.NextYearWitnesses(
                            knownFacts,
                            stock.Id,
                            cashFlowIds,
                            selectedYear,
                            selectedPeriod,
                            facts
                        )
                    )
                    .Concat(halfYearFacts)
                    .ToList()
            );
            // A fourth quarter must not start from a quarter that cannot stand.
            facts = facts.FindAll(f => !IsRebuilt(f));
            if (deriveFourthQuarter)
            {
                var withQuarters = facts;
                var priorYear = await FlowsStamped(knownFacts, stock, selectedYear - 1, conceptIds);
                var vintages = WithoutFiledZeros(revenueTotals.Read(priorYear));
                List<FinancialFact> removed = [.. removedRevenue, .. RemovedFrom(priorYear)];
                // An annual report compares with the two years before it.
                var nextYear = WithoutFiledZeros(
                    await FlowsStamped(knownFacts, stock, selectedYear + 1, conceptIds)
                );
                List<FinancialFact> laterVersions =
                [
                    .. nextYear,
                    .. WithoutFiledZeros(
                        await FlowsStamped(knownFacts, stock, selectedYear + 2, conceptIds)
                    ),
                ];
                if (bank != null && netInterestConceptIds is { Count: > 0 })
                {
                    vintages = NormalizedNetInterestIncome
                        .Read(vintages, bank.Proof, netInterestConceptIds)
                        .Facts;
                    laterVersions = NormalizedNetInterestIncome
                        .Read(laterVersions, bank.Proof, netInterestConceptIds)
                        .Facts;
                }
                facts = normalizedNetInterest.FilterDerived(
                    StatementFourthQuarter.Append(
                        withQuarters,
                        allEvidence,
                        vintages,
                        statementLines,
                        conceptIdByKey,
                        rejectNegativeConceptIds,
                        selectedYear,
                        removed: removed,
                        revenueTotals: revenueTotals,
                        laterVersions: laterVersions,
                        withheldBankYears: bankRevenue.WithheldYears.FindAll(f =>
                            f.FiscalYear == selectedYear
                        ),
                        partialRevenue: partialRevenue
                    )
                );
                if (firstFiled != null && revenueConceptIds.Count > 0)
                {
                    // Concepts that may not take the revenue line's place where its own quarter is withheld.
                    var refused = new HashSet<Guid>();
                    // A reported component without a proven total leaves the revenue line empty and cannot bar its
                    // independently proven quarter as first filed.
                    var firstFiledInputs =
                        bank == null
                            ? withQuarters
                            : withQuarters.FindAll(f => !IsUnconfirmedComponent(f));
                    revenueAsFirstFiled = StatementFourthQuarter
                        .Append(
                            firstFiledInputs,
                            allEvidence,
                            vintages,
                            statementLines.Where(line => BankTopLine.IsRevenue(line.Concepts)),
                            conceptIdByKey,
                            rejectNegativeConceptIds,
                            selectedYear,
                            asFirstFiledConceptIds: revenueConceptIds,
                            firstFiled: firstFiled,
                            laterReports: nextYear.FindAll(f =>
                                revenueConceptIds.Contains(f.FinancialConceptId)
                            ),
                            refusedStandIns: refused,
                            removed: removed,
                            revenueTotals: revenueTotals,
                            laterVersions: laterVersions
                        )
                        .FindAll(f => f.AsFirstFiled && !refused.Contains(f.FinancialConceptId));
                }
            }
        }
        // A derived operating-income quarter is only as precise as the spans it subtracts.
        var derivedOperatingIncomeRounding = StatementLineFacts.DerivedOperatingIncomeRounding(
            facts,
            conceptIdByKey
        );
        facts = facts.FindAll(f => !IsRebuilt(f));
        revenueAsFirstFiled = revenueAsFirstFiled.FindAll(f => !IsRebuilt(f));
        if (balanceSheetDate == null)
            facts = facts.Where(f => f.FiscalPeriod == selectedPeriod).ToList();
        // With no fact to date it, the statement ends where the period's noted figures do.
        var notedEnd =
            facts.Count > 0 || noted.IsEmpty
                ? null
                : balanceSheetDate ?? noted.EndOf(selectedYear, selectedPeriod);
        // A quarter as first filed dates only a statement that nothing it shows without that quarter does.
        var showsWithoutFirstFiled = facts.Count > 0 || notedEnd != null;
        if (!showsWithoutFirstFiled)
            facts = revenueAsFirstFiled;
        if (facts.Count == 0 && notedEnd == null)
            return (
                null,
                EmptyPeriodMessage(
                    stock,
                    statementType,
                    selectedYear,
                    selectedPeriod,
                    allEvidence,
                    halfYearFacts,
                    deriveFourthQuarter
                ),
                null
            );

        // A filing re-reports comparative spans under its own fiscal stamp, and a stale
        // concept can retain an earlier end under the same (year, period). Anchor the
        // statement to one actual period end before selecting line values so it cannot
        // silently combine different balance dates or flow endpoints. A balance sheet
        // loaded by its date already shares one; the anchor is a no-op there.
        // No balance-sheet dates are loaded, and none are needed: the lines above are
        // consolidated only, so the latest conforming span IS the entity's own
        // measured endpoint and the rule provably cannot move a consolidated-only
        // fact set (StatementLineFactsAnchorTests). A surface that also loads
        // DIMENSIONAL facts must pass them — see FinancialStatementsHelper.
        facts = StatementLineFacts.AnchorToLatestPeriodEnd(
            facts,
            selectedPeriod,
            reportedPeriodEnds: []
        );
        // A later filing that restates some lines leaves a sheet that no longer balances, so such a date reads one
        // filing (SingleFilingSheets), judged after the folds so a figure they refuse never returns.
        var units = new SeriesUnits(facts);
        facts = sheets.ReadStatement(facts, statementLines, conceptIdByKey, units);

        // A 10-Q tags each line under one fiscal (year, period) for both the
        // discrete quarter and the fiscal year-to-date span, and re-reports prior
        // comparative instants (the prior fiscal-year-end balance) under that same
        // identity. Picking by filed date alone surfaces the year-to-date as the
        // quarter and mixes the comparative balance-sheet columns, so the statement
        // stops balancing (#1546). Prefer the span matching the period's granularity,
        // then the instant ending latest, then the latest restatement — the same
        // selection the web surfaces apply in
        // FinancialStatementsHelper.PickCurrentlyReportedFact.
        var latestByConcept = StatementLineFacts.PickCurrentlyReportedByConcept(
            facts,
            selectedPeriod,
            units
        );
        // Anchored, every fact left ends on one day.
        var periodEnd = facts.Count > 0 ? facts[0].PeriodEnd : notedEnd.Value;
        // A fact stored for the line and period comes before a noted figure even where the statement shows none, because
        // it is stamped with another period or a rule left it out, and on whichever day the host's figures date the period.
        var label = (selectedYear, selectedPeriod);
        var (firstEnd, lastEnd) = noted.EndsAround(label, periodEnd);
        var stored = noted.IsEmpty
            ? []
            : await knownFacts
                .GetConsolidatedByIssuerId(stock.Id)
                .Where(f =>
                    f.PeriodEnd >= firstEnd
                    && f.PeriodEnd <= lastEnd
                    && conceptIds.Contains(f.FinancialConceptId)
                )
                .ToListAsync();
        FinancialFact NotedFor(StatementLine line) =>
            noted.For(line, label, periodEnd) is { } figure
            && !noted.IsStored(figure, line, label, periodEnd, stored, conceptIdByKey)
                ? figure
                : null;
        // A cash flow statement is its cash flow lines. An issuer whose facts hold only an income
        // statement and a balance sheet still fills this template's Net Income line, and that
        // lone row read as the whole statement.
        if (statementType == FinancialStatementType.CashFlow)
        {
            var ownLines = statementLines.Where(line => line.Alias != NetIncomeAlias).ToList();
            // A depreciation and amortization stand-in is no evidence of a cash flow statement
            // either: a sum is built from income-statement parts.
            var statesOwnLine = ownLines.Any(line =>
                StatementLineFacts
                    .PickConceptFact(
                        line,
                        conceptIdByKey,
                        latestByConcept,
                        operatingCostsClaimant,
                        derivedOperatingIncomeRounding
                    )
                    .Fact
                    is { } own
                    && !DepreciationTotal.IsStandIn(own)
                || NotedFor(line) != null
            );
            if (!statesOwnLine)
            {
                var ownConceptIds = ownLines
                    .SelectMany(line => line.Concepts)
                    .Where(concept => conceptIdByKey.ContainsKey((concept.Taxonomy, concept.Tag)))
                    .Select(concept => conceptIdByKey[(concept.Taxonomy, concept.Tag)])
                    .ToHashSet();
                return (
                    null,
                    allEvidence.Any(fact => ownConceptIds.Contains(fact.FinancialConceptId))
                        ? EmptyPeriodMessage(
                            stock,
                            statementType,
                            selectedYear,
                            selectedPeriod,
                            allEvidence,
                            halfYearFacts,
                            deriveFourthQuarter
                        )
                        : $"No cash flow figures are held for {EquityListingSymbol.Display(stock)} "
                            + $"for FY{FiscalYearLabel.For(selectedYear, stock)} {selectedPeriod.NameForHumans()}: its facts for "
                            + "that year state no operating, investing or financing cash flow line. "
                            + "Use statement 'income' or 'balance' for the figures held.",
                    null
                );
            }
        }

        // The filer's own face lines the template has no place for (FilerStatementLines), each
        // read for the exact period the lines above show.
        var filerStatement =
            _reportedStatementRepository == null
                ? null
                : await FilerStatementLineFacts.ForStatement(
                    knownFacts,
                    _financialConceptRepository,
                    _reportedStatementRepository,
                    stock.Id,
                    statementType,
                    selectedPeriod,
                    statementLines,
                    latestByConcept.Values,
                    knownOn
                );
        if (filerStatement != null)
        {
            statementLines = filerStatement.Lines;
            // The caller's lookup serves every period it tries; this period's filer lines stay its own.
            conceptIdByKey = new(conceptIdByKey);
            foreach (var (key, conceptId) in filerStatement.ConceptIdByKey)
            {
                conceptIdByKey.TryAdd(key, conceptId);
            }
            foreach (var (conceptId, fact) in filerStatement.Facts)
            {
                latestByConcept.TryAdd(conceptId, fact);
            }
        }

        var statementEnd = LatestDurationEnd(latestByConcept);
        // What else fills a line fills it before a noted figure does, also where no fact shown dates the statement.
        if (!noted.IsEmpty)
            statementEnd ??= periodEnd;
        var currency = CurrencyOfFlows(latestByConcept);
        (FinancialConceptAliases.ConceptRef Concept, FinancialFact Fact) Pick(
            StatementLine line,
            IReadOnlyDictionary<Guid, FinancialFact> factByConceptId
        ) =>
            StatementLineFacts.PickConceptFact(
                line,
                conceptIdByKey,
                factByConceptId,
                operatingCostsClaimant,
                derivedOperatingIncomeRounding
            );
        // A sum picked from the period alone may join two filings, or cite a later report that repeats only one part.
        // Confirm it before deciding what is already shown, or it can block a valid first-filed quarter. One only two
        // reports prove is the series' to show, or to leave empty beside a year on another basis, so it stands only
        // where the series of the same reading shows it.
        (
            FinancialConceptAliases.ConceptRef Concept,
            FinancialFact Fact,
            bool IsComponentWithheld
        ) PickRevenue(
            StatementLine line,
            IReadOnlyDictionary<Guid, FinancialFact> factByConceptId,
            List<FinancialFact> bankRows
        )
        {
            var (concept, picked) = Pick(line, factByConceptId);
            if (bank == null)
                return (concept, picked, false);
            // The raw tag can be a component even when selection first tried to sum its filing's other tags.
            var isComponentWithheld = line.Concepts.Any(reference =>
                conceptIdByKey.TryGetValue((reference.Taxonomy, reference.Tag), out var id)
                && factByConceptId.TryGetValue(id, out var fact)
                && bank.Proof.WithholdsRevenueComponent(fact, reference)
            );
            var own = Confirmed(picked, concept);
            var series = bankRows.Find(row =>
                row.FiscalYear == selectedYear
                && row.FiscalPeriod == selectedPeriod
                && row.PeriodEnd == statementEnd
                && (currency == null || row.Unit == currency)
            );
            if (
                series == null
                || BankSumProof.IsVerifiedNegativeRevenue(series)
                    && own != null
                    && !BankSumProof.ReplacesFee(series, own, concept)
                || series.AsFirstFiled
                    && own != null
                    && StatementLineFacts.StatedBankSum(conceptIdByKey, latestByConcept) != null
            )
                return (concept, own, isComponentWithheld);
            return (null, Confirmed(series, null), false);

            FinancialFact Confirmed(
                FinancialFact fact,
                FinancialConceptAliases.ConceptRef statedAs
            ) =>
                bank.Confirm(fact, statedAs) is { } sum
                && (
                    !bank.Proof.NeedsTwoReports(sum)
                    || bankRows.Exists(row =>
                        row.FiscalYear == selectedYear
                        && row.FiscalPeriod == selectedPeriod
                        && row.PeriodEnd == sum.PeriodEnd
                        && row.Unit == sum.Unit
                    )
                )
                    ? sum
                    : null;
        }
        if (partialRevenue.Count > 0 && showsWithoutFirstFiled)
        {
            var line = statementLines.First(l => BankTopLine.IsRevenue(l.Concepts));
            var candidate = PickRevenue(line, latestByConcept, bankRevenue.Today).Fact;
            if (
                candidate != null
                && !DropsTodaysRevenue(candidate)
                && !BankStatedTotals.IsStated(candidate)
                && StatementQuarterDerivation.IsDerived(candidate)
                && partialRevenue.TryGetValue(candidate.FinancialConceptId, out var pair)
                && await Corroborated(
                    knownFacts,
                    candidate,
                    line.Concepts.Select(c => conceptIdByKey.GetValueOrDefault((c.Taxonomy, c.Tag)))
                        .Where(id => id != Guid.Empty)
                        .ToList(),
                    pair
                )
            )
                partialRevenue.Remove(candidate.FinancialConceptId);
        }

        // The line is picked without the quarter as first filed, then with it: that one fills an empty line or
        // labels the figure already there, and otherwise the figure stays. A noted figure holds the line's place too,
        // though it is printed later. Without figures of its own the statement is read from the first-filed ones, and
        // none of those is a figure it shows without them.
        var addsRevenue = false;
        // The filing tags a component, or a zero, for the line, so leaving it out is not the filer's silence.
        var componentWithheld = filedZeros.Exists(zero =>
            zero.FiscalPeriod == selectedPeriod
            && zero.PeriodEnd == statementEnd
            && StatementLineFacts.MeasuresGranularity(zero, selectedPeriod)
        );
        (FinancialConceptAliases.ConceptRef Concept, FinancialFact Fact) Revenue(StatementLine line)
        {
            var today = TodaysRevenue(line);
            if (
                firstFiled == null
                || selectedPeriod != SecFiscalPeriod.Q4
                || BankStatedTotals.IsStated(today.Fact)
                || BankSumProof.IsVerifiedNegativeRevenue(today.Fact)
            )
                return today;
            // A figure left out above is not shown, so the quarter as first filed takes its place as an added one.
            // Known limit: the release is checked against the year and the quarter as their own report filed them, also
            // for a year a merger or a host's figure has since replaced. A release that had to agree with the
            // replacement could never confirm a quarter as first filed.
            var withFirstFiled = latestByConcept
                .Where(row => !IsUnconfirmedComponent(row.Value))
                .ToDictionary(row => row.Key, row => row.Value);
            foreach (var quarter in revenueAsFirstFiled.Where(f => f.PeriodEnd == statementEnd))
                withFirstFiled[quarter.FinancialConceptId] = quarter;
            var (concept, asked, _) = PickRevenue(line, withFirstFiled, bankRevenue.WithFirstFiled);
            if (asked == null && today.Fact == null && revenueAsFirstFiled.Count > 0)
            {
                // An unconfirmed independent pick cannot block a separately proven first-filed candidate.
                var candidates = withFirstFiled
                    .Where(row => row.Value.AsFirstFiled)
                    .ToDictionary(row => row.Key, row => row.Value);
                (concept, asked, _) = PickRevenue(line, candidates, bankRevenue.WithFirstFiled);
            }
            if (
                asked is not { AsFirstFiled: true }
                || FallsWithSeriesYear(asked, bankRevenue.WithFirstFiled)
                || bankRevenue.ReplacedYears.Contains(selectedYear)
                    && !bankRevenue.WithFirstFiled.Exists(row =>
                        row.AsFirstFiled
                        && (row.FiscalYear, row.FiscalPeriod, row.PeriodEnd, row.Unit, row.Value)
                            == (
                                asked.FiscalYear,
                                asked.FiscalPeriod,
                                asked.PeriodEnd,
                                asked.Unit,
                                asked.Value
                            )
                    )
                || !firstFiled.TakesOver(asked, today.Fact)
                || today.Fact == null && NotedFor(line) != null
            )
                return today;
            addsRevenue |= today.Fact == null;
            return (concept, asked);
        }
        (FinancialConceptAliases.ConceptRef Concept, FinancialFact Fact) TodaysRevenue(
            StatementLine line
        )
        {
            if (!showsWithoutFirstFiled)
                return default;
            var (concept, fact, isComponentWithheld) = PickRevenue(
                line,
                latestByConcept,
                bankRevenue.Today
            );
            componentWithheld |= isComponentWithheld;
            if (DropsTodaysRevenue(fact))
                return default;
            var isPart =
                fact != null
                && !BankStatedTotals.IsStated(fact)
                && StatementQuarterDerivation.IsDerived(fact)
                && partialRevenue.ContainsKey(fact.FinancialConceptId);
            // The company filed a figure, only not its whole revenue, so the answer says why the line is empty.
            componentWithheld |= isPart;
            return isPart ? default : (concept, fact);
        }
        // A locally worked-out quarter leaves with its replaced year.
        bool DropsTodaysRevenue(FinancialFact fact) =>
            FallsWithSeriesYear(fact, bankRevenue.Today)
            || selectedPeriod == SecFiscalPeriod.Q4
                && bankRevenue.ReplacedYears.Contains(selectedYear)
                && !BankStatedTotals.IsStated(fact)
                && (fact is { WorkedOutFrom: not null } or { Form: null });
        // A year proved by the printed statement cannot have a quarter rebuilt from unverified component tags.
        bool FallsWithSeriesYear(FinancialFact fact, List<FinancialFact> rows) =>
            selectedPeriod == SecFiscalPeriod.Q4
            && (fact is { WorkedOutFrom: not null } or { Form: null })
            && rows.Exists(row =>
                row.FiscalYear == selectedYear
                && row.FiscalPeriod == SecFiscalPeriod.FullYear
                && row.Source == FinancialFactSource.ReportedStatement
            )
            && !rows.Exists(row =>
                row.FiscalYear == selectedYear && row.FiscalPeriod == selectedPeriod
            );
        var selected = statementLines
            .Select(line =>
            {
                var (concept, fact) = BankTopLine.IsRevenue(line.Concepts)
                    ? Revenue(line)
                    : Pick(line, latestByConcept);
                return (Line: line, Concept: concept, Fact: fact);
            })
            .ToList();
        // An added quarter alone makes no statement unless its year was asked for: the search for the newest year
        // that renders would stop here instead of at the year it answers with without the quarter. A noted figure
        // makes one without it.
        if (
            !pinned
            && addsRevenue
            && selected.TrueForAll(row =>
                row.Fact is { AsFirstFiled: true } || row.Fact == null && NotedFor(row.Line) == null
            )
        )
            selected = [];
        // A fiscal year's line a host states is its figure for the period the statement is anchored to, or no
        // figure: a line it withholds stays empty, never refilled from another concept or a dimensional fact.
        if (selectedPeriod == SecFiscalPeriod.FullYear && !annual.IsEmpty)
            selected = StatedAnnualLines(
                stock.Id,
                selectedYear,
                selected,
                latestByConcept,
                annual,
                statementEnd
            );
        // Every line is chosen and worked out by here, so a noted figure can only be printed.
        selected = selected.ConvertAll(row =>
            row.Fact == null && NotedFor(row.Line) is { } figure
                ? (row.Line, noted.Of(figure).Concept, figure)
                : row
        );
        var splitSensitive = selected.Any(row =>
            row.Fact != null && annual.SplitKind(row.Fact, row.Concept) != FactSplitKind.None
        );
        var splits = splitSensitive
            ? await _stockSplitRepository
                .GetEffectiveByStock(stock.Id, knownOn ?? DateOnly.FromDateTime(DateTime.UtcNow))
                .ToListAsync()
            : [];

        var unprovenOnLine = unprovenRevenue.FindAll(f =>
            f.FiscalPeriod == selectedPeriod
            && f.PeriodEnd == statementEnd
            && IsQuarter(f) == (selectedPeriod != SecFiscalPeriod.FullYear)
        );
        componentWithheld |= unprovenOnLine.Exists(f =>
            bank.Proof.WithholdsReportedComponent(f) || revenueCandidates.IsFeeInside(f)
        );
        var revenueLeftOut = selected.Exists(row =>
            row.Fact == null && BankTopLine.IsRevenue(row.Line.Concepts)
        );
        var (table, capture) = RenderStatementTable(
            stock,
            statementType,
            selectedYear,
            selectedPeriod,
            selected,
            conceptIdByKey,
            latestByConcept,
            splits,
            await FactDocuments.Load(_documentRepository, selected.Select(row => row.Fact)),
            derivedOperatingIncomeRounding,
            ownersProfitSign,
            costSign,
            knownOn,
            annual,
            new FactCalculations(_factCalculationReader, annual, []),
            noted,
            revenueLeftOut && componentWithheld,
            revenueLeftOut && unprovenOnLine.Count > 0
        );
        // Counts how often half-years are asked for: the tool's own log line names no company.
        if (table != null && selectedPeriod is SecFiscalPeriod.H1 or SecFiscalPeriod.H2)
            _logger.LogInformation(
                "Answered {Count} half-years of {Ticker}",
                1,
                EquityListingSymbol.Display(stock)
            );
        return (
            table,
            table == null
                ? EmptyPeriodMessage(
                    stock,
                    statementType,
                    selectedYear,
                    selectedPeriod,
                    allEvidence,
                    halfYearFacts,
                    deriveFourthQuarter
                )
                : null,
            capture
        );
    }

    // A quarter whose flows are all cumulative spans has figures, just none a discrete-quarter
    // statement can show, so it must not read as a period the filer left unreported. It says what is
    // on record, a half-year included, never how often the company reports.
    private static string EmptyPeriodMessage(
        EquityIssuer stock,
        FinancialStatementType statementType,
        int fiscalYear,
        SecFiscalPeriod fiscalPeriod,
        IEnumerable<FinancialFact> evidence,
        IEnumerable<FinancialFact> halfYearFacts,
        bool derivesFourthQuarter = false
    )
    {
        var statementName = statementType.NameForHumans().ToLowerInvariant();
        var label = $"FY{FiscalYearLabel.For(fiscalYear, stock)} {fiscalPeriod.NameForHumans()}";
        if (derivesFourthQuarter && statementType != FinancialStatementType.BalanceSheet)
            return $"No discrete {statementName} lines are available for {EquityListingSymbol.Display(stock)} "
                + $"{label}. The filings on record do not provide a reported fourth quarter or enough "
                + "compatible figures to derive one. Use period 'FY' for annual figures or "
                + "GetFinancialFact to inspect an individual line.";
        if (
            fiscalPeriod == SecFiscalPeriod.H2
            && statementType != FinancialStatementType.BalanceSheet
        )
            return $"No {statementName} lines are available for {EquityListingSymbol.Display(stock)} "
                + $"{label}. The filings on record do not provide a reported second half or compatible "
                + "figures to derive one. Use period 'H1' for the first half or 'FY' for annual figures.";
        var yearToDateOnly =
            fiscalPeriod != SecFiscalPeriod.FullYear
            && statementType != FinancialStatementType.BalanceSheet
            && evidence.Any(fact =>
                fact.FiscalPeriod == fiscalPeriod
                && fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber
                    > FiscalPeriodSpanDays.MaxQuarter
            );
        if (!yearToDateOnly)
            return $"No {statementName} line items were reported by {EquityListingSymbol.Display(stock)} "
                + $"for {label}.";
        var firstHalf =
            fiscalPeriod == SecFiscalPeriod.Q2
                ? halfYearFacts
                    .Where(f => f.FiscalPeriod == SecFiscalPeriod.H1)
                    .MaxBy(f => f.PeriodEnd)
                : null;
        return $"{EquityListingSymbol.Display(stock)} has no discrete-quarter {statementName} line items "
            + $"for {label}: its flows are cumulative spans from which no discrete quarter can be formed. "
            + (
                firstHalf == null
                    ? "Use period 'FY' for annual figures."
                    : $"The half-year from {firstHalf.PeriodStart:yyyy-MM-dd} to {firstHalf.PeriodEnd:yyyy-MM-dd} "
                        + "is on record: use period 'H1'."
            );
    }

    private const string NetIncomeAlias = "net-income";

    private const string DerivedQuarterNote =
        "Derived quarter figures use consecutive year-to-date amounts for Q2 and Q3, or the fiscal "
        + "year less Q1 through Q3 for Q4. The filing date is the latest input date. Some lines may "
        + "be unavailable.";

    // Starts as every worked-out quarter's basis does: readers tell one by that prefix.
    private const string AsFirstFiledBasis = "Derived quarter (as first filed)";

    private const string AsFirstFiledNote =
        "As first filed: a later annual report restated the year but not its quarters. The figure is the "
        + "year as its own annual report first stated it, less the first three quarters as first "
        + "filed, so the four quarters need not add up to the restated year.";

    private const string AsFirstFiledCardNote =
        "Revenue as first filed comes from the year's own report and need not add up to a year restated later.";

    private const string DerivedHalfYearNote =
        "Derived half-year figures are the fiscal year less its first half. The filing date is the "
        + "latest input date. Some lines may be unavailable.";

    // The same concepts' flows under one fiscal stamp. The prior year's as first filed show whether the
    // annual report recast it (FilingVintage), the next year's whether a report that repeats this year
    // is that year's own (FirstFiledFourthQuarter). A fact's fiscal stamp comes from the
    // period it measures, not the filing, so every later version of the year and of its quarters
    // (a next year's comparative) already sits in the year's own bucket. The consolidated accessor
    // applies the withheld-fact gates itself.
    private static Task<List<FinancialFact>> FlowsStamped(
        StatementFactRepository knownFacts,
        EquityIssuer stock,
        int fiscalYear,
        HashSet<Guid> conceptIds
    ) =>
        knownFacts
            .GetConsolidatedByIssuerId(stock.Id)
            .Where(f =>
                f.FiscalYear == fiscalYear
                && conceptIds.Contains(f.FinancialConceptId)
                && f.PeriodType == FactPeriodType.Duration
                && f.PeriodEnd >= f.PeriodStart
                && f.PeriodEnd <= f.PeriodStart.AddDays(StatementLineFacts.MaxSupportedDurationDays)
            )
            .ToListAsync();

    // Only a derived quarter about to leave the line can use this evidence. A discrete
    // quarter can be stamped under another fiscal year, so check the measured dates.
    private static async Task<bool> Corroborated(
        StatementFactRepository knownFacts,
        FinancialFact quarter,
        IReadOnlyList<Guid> revenueIds,
        (string Annual, string Interim)? original
    )
    {
        var annual = original?.Annual;
        var interim = original?.Interim;
        var evidence = await (
            from f in knownFacts.GetConsolidatedByIssuerId(quarter.EquityIssuerId)
            where
                revenueIds.Contains(f.FinancialConceptId) && f.PeriodType == FactPeriodType.Duration
            let sameQuarter = f.Unit == quarter.Unit
                && f.PeriodStart == quarter.PeriodStart
                && f.PeriodEnd == quarter.PeriodEnd
            let laterInAnnual = annual != null
                && f.AccessionNumber == annual
                && f.PeriodEnd > quarter.PeriodEnd
            let laterInInterim = interim != null
                && f.AccessionNumber == interim
                && f.PeriodEnd >= quarter.PeriodStart
            where sameQuarter || laterInAnnual || laterInInterim
            select f
        ).ToListAsync();
        var preferred = revenueIds.TakeWhile(id => id != quarter.FinancialConceptId).ToHashSet();
        bool Direct(FinancialFact f) =>
            f.EquityIssuerId == quarter.EquityIssuerId
            && f.PeriodType == FactPeriodType.Duration
            && f.PeriodStart == quarter.PeriodStart
            && f.PeriodEnd == quarter.PeriodEnd
            && f.Unit == quarter.Unit
            && !string.IsNullOrWhiteSpace(f.AccessionNumber)
            && FinancialFactSourcePriority.Rank(f.Form) == 0
            && StatementQuarterDerivation.OneBasis(f, quarter);

        var direct = evidence.FindAll(Direct);
        var same = direct.FindAll(f => f.FinancialConceptId == quarter.FinancialConceptId);
        if (
            same.Exists(f => f.Value != quarter.Value)
            || direct.Exists(f =>
                preferred.Contains(f.FinancialConceptId) && f.Value > quarter.Value
            )
        )
            return false;

        // A report stating a later period is repeating these amounts as comparatives.
        return same.Count > 0
            || original != null
                && !evidence.Exists(f =>
                    f.AccessionNumber == annual && f.PeriodEnd > quarter.PeriodEnd
                    || f.AccessionNumber == interim && f.PeriodEnd >= quarter.PeriodStart
                );
    }

    private static string SkippedPeriodNote(
        EquityIssuer stock,
        FinancialStatementType statementType,
        int fiscalYear,
        SecFiscalPeriod fiscalPeriod
    ) =>
        $"\n_FY{FiscalYearLabel.For(fiscalYear, stock)} {fiscalPeriod.NameForHumans()} is newer but has no "
        + $"{statementType.NameForHumans().ToLowerInvariant()} line items this tool can show, so "
        + "the newest period that has them is shown._\n";

    private static string SkippedPeriodCardNote(
        EquityIssuer stock,
        FinancialStatementType statementType,
        int fiscalYear,
        SecFiscalPeriod fiscalPeriod
    ) =>
        $"FY{FiscalYearLabel.For(fiscalYear, stock)} {fiscalPeriod.NameForHumans()} is newer, but none of its "
        + $"{statementType.NameForHumans().ToLowerInvariant()} figures can be shown here.";

    private static (string Table, FinancialStatementCapture Capture) RenderStatementTable(
        EquityIssuer stock,
        FinancialStatementType statementType,
        int selectedYear,
        SecFiscalPeriod selectedPeriod,
        IReadOnlyList<(
            StatementLine Line,
            FinancialConceptAliases.ConceptRef Concept,
            FinancialFact Fact
        )> selected,
        Dictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey,
        Dictionary<Guid, FinancialFact> latestByConcept,
        IReadOnlyList<StockSplit> splits,
        FactDocuments sources,
        decimal derivedOperatingIncomeRounding,
        OwnersProfitSign.Reading ownersProfitSign = null,
        CostSign.Reading costSign = null,
        DateOnly? knownOn = null,
        AnnualFactRows annual = null,
        FactCalculations calculations = null,
        NotedFigureRows noted = null,
        bool revenueIsPartial = false,
        bool revenueIsUnproven = false
    )
    {
        noted ??= NotedFigureRows.Empty;
        calculations ??= FactCalculations.None;
        annual ??= AnnualFactRows.Empty;
        var result = MarkdownTable.Start(
            $"{statementType.NameForHumans()} for {EquityListingSymbol.Display(stock)} "
                + $"({FactMarkdown.Cell(stock.Name)}) — "
                + $"FY{FiscalYearLabel.For(selectedYear, stock)} {selectedPeriod.NameForHumans()}:",
            "| Line Item | Value | Unit | Basis | Period Start | Period End | Form | Filed |"
                + sources.Header,
            "|-----------|------:|------|-------|--------------|------------|------|-------|"
                + sources.Separator
        );

        var lines = new List<FinancialStatementCaptureLine>();
        var printed = new List<(string Name, FinancialFact Fact, bool WorkedOut)>();
        var printedNoted = new List<(string Name, NotedFigure Figure)>();
        var notes = new List<string>();
        var rendered = 0;
        var omitted = 0;
        var splitAdjusted = false;
        var unresolvedBasis = false;
        var grossProfitReplaced = false;
        var depreciationSummed = false;
        var depreciationWithImpairment = false;
        var standInsShown = new List<AnchoredStandIn>();
        var netIncomeNegated = false;
        var costNegated = false;
        var netIncomeWithheld = false;
        var offStatementShown = false;
        var esefLinesShown = false;
        DateOnly? earliestFiled = null;
        DateOnly? latestFiled = null;
        foreach (var (line, reportedConcept, fact) in selected)
        {
            if (fact == null)
            {
                // The template carries industry-specific lines (bank/insurer/
                // REIT top lines) most filers never report — dash-only rows
                // are noise, so unreported lines are omitted and counted.
                omitted++;
                // A fiscal year whose net income the host states, or withholds, is its answer, so the facts' reason
                // for leaving the line out is not; any other period's line is the facts' and keeps it.
                netIncomeWithheld |=
                    line.Alias == NetIncomeAlias
                    && !(
                        selectedPeriod == SecFiscalPeriod.FullYear
                        && annual.Overrides(stock.Id, AnnualFactsMetric.NetIncome)
                    )
                    && ownersProfitSign != null
                    && ownersProfitSign.WithheldPeriods.Any(period =>
                        latestByConcept.Values.Any(shown =>
                            shown.PeriodStart == period.Start && shown.PeriodEnd == period.End
                        )
                    );
                continue;
            }

            var notedFigure = noted.Of(fact);
            var splitKind = annual.SplitKind(fact, reportedConcept);
            var listingId = UsEquityDirectory.MainLine(stock).Id;
            var restated =
                notedFigure == null
                    ? annual.Restate(fact, splitKind, splits, listingId)
                    : NotedFigureRows.Restate(notedFigure, splitKind, splits, listingId);
            var value = restated.Value;
            var unresolved = restated.Unresolved;
            unresolvedBasis |= unresolved;
            splitAdjusted |= restated.Adjusted;
            var replaced = StatementLineFacts.ReplacesMistaggedGrossProfit(
                line,
                conceptIdByKey,
                latestByConcept,
                derivedOperatingIncomeRounding
            );
            grossProfitReplaced |= replaced;
            var summed = DepreciationTotal.IsSum(fact);
            depreciationSummed |= summed;
            var withImpairment = DepreciationTotal.IsImpairmentInclusive(fact);
            depreciationWithImpairment |= withImpairment;
            // An unmarked stand-in reads as the line it fills (AnchoredStandIn.IsLabelled).
            var anchoredStandIn = AnchoredStandIns.LabelOf(fact);
            if (anchoredStandIn != null && !standInsShown.Contains(anchoredStandIn))
                standInsShown.Add(anchoredStandIn);
            // A figure a host states names no filing when none states it alone, which is how a worked-out quarter
            // is told apart; it is never one.
            var derivedQuarter =
                annual.FigureOf(fact) == null
                && StatementQuarterDerivation.IsDerived(fact)
                && !NormalizedNetInterestIncome.IsAnnualPartitionCalculation(fact);
            // A quarter derived from a negated cumulative figure carries the proven sign too.
            netIncomeNegated |=
                line.Alias == NetIncomeAlias
                && (
                    annual.IsSignCorrected(fact)
                    || ownersProfitSign != null
                        && (
                            OwnersProfitSign.ShowsNegated(ownersProfitSign.Negated, fact)
                            || derivedQuarter
                                && ownersProfitSign.Negated.Any(n =>
                                    n.FiscalYear == fact.FiscalYear && n.Unit == fact.Unit
                                )
                        )
                );
            costNegated |=
                costSign != null
                && CostSign.IsCostOfRevenue(line.Concepts)
                && costSign.IncludesNegated(fact);
            var filed = annual.FiledDateOf(fact);
            // A figure a host states that no one filing states is not shown as reported: its basis is left empty.
            var statedWithoutFiling =
                annual.FigureOf(fact) != null
                && fact.Form == null
                && string.IsNullOrEmpty(fact.AccessionNumber);
            var calculation = derivedQuarter || notedFigure != null ? null : calculations.Of(fact);
            var basis =
                notedFigure != null ? notedFigure.Basis
                : replaced ? "Derived"
                : summed && withImpairment ? "Sum of reported parts, incl. impairment"
                : summed ? "Sum of reported parts"
                : withImpairment ? "Includes impairment"
                : anchoredStandIn != null ? anchoredStandIn.Basis
                : derivedQuarter
                    ? fact.FiscalPeriod == SecFiscalPeriod.H2 ? "Derived half-year"
                        : fact.AsFirstFiled ? AsFirstFiledBasis
                        : "Derived quarter"
                : statedWithoutFiling ? ""
                : "Reported";
            // A stand-in keeps its own qualification beside the calculation: each says something the other does not.
            if (calculation != null)
                basis = basis is "Reported" or ""
                    ? calculation.Basis
                    : $"{calculation.Basis}; {basis}";
            if (line.IsOffStatement)
            {
                offStatementShown = true;
                basis = basis is "Reported" or ""
                    ? OffStatementFigures.Basis
                    : $"{basis}, {OffStatementFigures.Basis.ToLowerInvariant()}";
            }
            var documentId = sources.IdFor(fact);
            var label =
                notedFigure == null
                    ? EsefLineLabels.For(line, fact, conceptIdByKey)
                    : EsefLineLabels.For(line, notedFigure.Form, notedFigure.Concept);
            esefLinesShown |= fact.Form?.IsEsef() == true && FilerStatementLines.IsFilerLine(line);
            lines.Add(
                new FinancialStatementCaptureLine(
                    label,
                    // A filer line has no alias GetFinancialFact reads, so its card row has no drill.
                    FilerStatementLines.IsFilerLine(line)
                        ? null
                        : line.Alias,
                    basis,
                    new FinancialFactCaptureRow(
                        FiscalYearLabel.For(fact.FiscalYear, stock),
                        fact.FiscalPeriod,
                        fact.PeriodStart,
                        fact.PeriodEnd,
                        value,
                        fact.Unit,
                        unresolved,
                        summed,
                        fact.Form?.DisplayName,
                        filed,
                        WithImpairment: withImpairment,
                        StandInMarker: anchoredStandIn?.Marker,
                        DocumentId: documentId,
                        AsFirstFiled: fact.AsFirstFiled
                    )
                    {
                        Calculation = calculation,
                        Noted = notedFigure,
                    }
                )
            );
            if (notedFigure == null)
                printed.Add((FactMarkdown.Cell(label), fact, derivedQuarter));
            else
                printedNoted.Add((FactMarkdown.Cell(label), notedFigure));
            result.AppendLine(
                $"| {FactMarkdown.Cell(label)} | "
                    + $"{FactMarkdown.Value(value, fact.Unit)}{(unresolved ? " (as filed)" : "")} | "
                    + $"{FactMarkdown.Cell(fact.Unit)} | "
                    + $"{FactMarkdown.Cell(basis)} | "
                    + $"{fact.PeriodStart:yyyy-MM-dd} | "
                    + $"{fact.PeriodEnd:yyyy-MM-dd} | "
                    + $"{FactMarkdown.Cell(fact.Form?.DisplayName)} | "
                    + $"{filed:yyyy-MM-dd} |"
                    + sources.Cell(documentId)
            );
            rendered++;
            // A line with no filed date names no filing, so it widens neither end of the range.
            if (filed != null && (earliestFiled == null || filed < earliestFiled))
                earliestFiled = filed;
            if (filed != null && (latestFiled == null || filed > latestFiled))
                latestFiled = filed;
        }

        if (rendered == 0)
            return (null, null);

        result.Append(sources.Note);

        // The answer prints each note in full; its card takes a short line for its reader, most important first.
        void Note(string text, string card)
        {
            result.AppendLine($"\n_{text}_");
            notes.Add(card);
        }
        if (omitted > 0)
            result.AppendLine(
                "\n_Line items the filer did not report for this period are omitted._"
            );
        if (revenueIsPartial || revenueIsUnproven)
            Note(
                "Revenue is left out although the filing tags some: the structured figures on record do not support the total.",
                revenueIsPartial
                    ? "Revenue is left out because the tagged figure does not cover the total."
                    : "Revenue is left out because the filing does not confirm that the tagged figure is the total."
            );

        if (esefLinesShown)
            Note(
                "Includes disclosed profit or loss lines in filing order, with signed XBRL amounts. The available lines may not form a complete statement.",
                "Includes disclosed profit or loss lines. Coverage may be partial."
            );
        if (splitAdjusted)
            Note(
                FinancialFactSplitAdjustment.NoteOn(knownOn),
                FinancialFactSplitAdjustment.CardNote
            );
        if (unresolvedBasis)
            Note(
                FinancialFactSplitAdjustment.UnresolvedNoteOn(knownOn),
                FinancialFactSplitAdjustment.UnresolvedCardNote
            );
        if (grossProfitReplaced)
            Note(
                GrossProfitMistag.ReplacedNote,
                "Gross Profit is Revenue − Cost of Revenue where the tagged figure was operating income."
            );
        if (depreciationSummed)
            Note(
                DepreciationTotal.SumNote,
                "Depreciation & amortization adds the reported parts where no total is tagged."
            );
        if (depreciationWithImpairment)
            Note(
                DepreciationTotal.ImpairmentNote,
                "Depreciation & amortization includes impairment where no charge without it is tagged."
            );
        foreach (var standIn in standInsShown)
            Note(standIn.Note, standIn.Marker + " marks " + standIn.Describes + ".");
        if (offStatementShown)
            Note(
                OffStatementFigures.Note,
                "The statement does not list the rows outside it and adds up without them; do not add them."
            );
        if (netIncomeNegated)
            Note(
                OwnersProfitSign.NegatedNote,
                "Net income takes the sign the filing's own totals prove."
            );
        if (costNegated)
            Note(
                CostSign.NegatedNote,
                "Cost of revenue is tagged below zero and read as positive."
            );
        if (netIncomeWithheld)
            Note(
                OwnersProfitSign.WithheldNote,
                "Net income is left out: this filing cannot check its sign, which others prove wrong."
            );
        if (FiscalYearLabel.Note(stock) is { } namingNote)
            Note(namingNote, "Fiscal years are named for the calendar year they start in.");

        if (
            selectedPeriod is SecFiscalPeriod.H1 or SecFiscalPeriod.H2
            && statementType != FinancialStatementType.BalanceSheet
        )
        {
            result.AppendLine("\n_All flow rows span one half-year._");
            if (selectedPeriod == SecFiscalPeriod.H2)
                Note(DerivedHalfYearNote, DerivedHalfYearNote);
        }
        else if (
            selectedPeriod != SecFiscalPeriod.FullYear
            && statementType != FinancialStatementType.BalanceSheet
        )
            Note(
                "All flow rows span one discrete quarter. " + DerivedQuarterNote,
                DerivedQuarterNote
            );

        var hasFirstFiled = lines.Any(line => line.Fact.AsFirstFiled);
        if (hasFirstFiled)
            Note(AsFirstFiledNote, AsFirstFiledCardNote);

        // Each line independently takes its latest restatement, so one
        // statement can mix filing vintages — flag it so a partially restated
        // total that disagrees with non-restated components is explainable.
        if (earliestFiled != latestFiled)
            Note(
                "Values reflect the latest restatement per line"
                    + (hasFirstFiled ? ", except revenue as first filed" : "")
                    + "; source filings span "
                    + $"{earliestFiled:yyyy-MM-dd} to {latestFiled:yyyy-MM-dd} — see the Filed column.",
                hasFirstFiled
                    ? "Each line but revenue as first filed takes its latest restatement, so filing dates differ."
                    : "Each line takes its latest restatement, so filing dates differ."
            );
        if (omitted > 0)
            notes.Add("Lines the company did not report are left out.");
        var calculated = CalculationNotes.For(
            printed,
            calculations,
            calculation => calculation.Basis,
            namesRows: true
        );
        var notConfirmed = NotedFigureNotes.For(
            printedNoted,
            figure => FactMarkdown.Cell(figure.Basis)
        );
        result.Append(notConfirmed.Table);
        result.Append(calculated.Table);

        return (
            result.ToString(),
            new FinancialStatementCapture(
                stock,
                statementType,
                FiscalYearLabel.For(selectedYear, stock),
                selectedPeriod,
                lines,
                notes
            )
            {
                CalculationNote = calculated.Card,
                NotedFigureNote = notConfirmed.Card,
            }
        );
    }

    // The line the issuer's operating costs continue (OperatingCostsContinuation), read off its
    // consolidated history of the three cost lines; null when it reports no operating costs.
    private async Task<string> OperatingCostsClaimant(
        StatementFactRepository knownFacts,
        EquityIssuer stock,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey
    )
    {
        if (
            OperatingCostsContinuation
                .ConceptIds(OperatingCostsContinuation.OperatingCostsAlias, conceptIdByKey)
                .Count == 0
        )
            return null;

        var costConceptIds = new[]
        {
            OperatingCostsContinuation.OperatingCostsAlias,
            OperatingCostsContinuation.OperatingExpensesAlias,
            OperatingCostsContinuation.TotalCostsAlias,
        }
            .SelectMany(alias => OperatingCostsContinuation.ConceptIds(alias, conceptIdByKey))
            .ToList();
        var facts = await knownFacts
            .GetConsolidatedByIssuerId(stock.Id)
            .Where(f => costConceptIds.Contains(f.FinancialConceptId))
            .ToListAsync();
        return OperatingCostsContinuation.Claimant(facts, conceptIdByKey);
    }

    // The concept ids of every statement line, so a balance-sheet period is offered wherever
    // its flows are stamped.
    private async Task<HashSet<Guid>> StatementConceptIds()
    {
        var lines = Enum.GetValues<FinancialStatementType>()
            .SelectMany(FinancialStatementConcepts.For)
            .ToList();
        var (taxonomies, tags) = StatementLineFacts.CollectConceptPairs(lines);
        return (
            await _financialConceptRepository
                .GetMatching(taxonomies, tags)
                .Select(c => c.Id)
                .ToListAsync()
        ).ToHashSet();
    }

    // availabilityConceptIds decides which periods may be selected; statementConceptIds is the
    // requested statement's own set, which alone says whether that statement was ingested at all;
    // when the two sets are equal the availability query has already proved it. Returns the
    // periods that match the request, newest first, and which of the issuer's six-month figures
    // are half-years (HalfYearReporting), read only where the request can show one. A period only
    // noted figures state is offered like any other: leaving it out would answer with an older one
    // and say nothing of it.
    private async Task<(
        List<(int FiscalYear, SecFiscalPeriod FiscalPeriod)> Candidates,
        HalfYearReporting HalfYears,
        string Error
    )> ResolveStatementPeriods(
        StatementFactRepository knownFacts,
        EquityIssuer stock,
        FinancialStatementType statementType,
        int? year,
        SecFiscalPeriod? requestedPeriod,
        IReadOnlySet<Guid> availabilityConceptIds,
        IReadOnlySet<Guid> statementConceptIds,
        NotedFigureRows noted
    )
    {
        var statementName = statementType.NameForHumans().ToLowerInvariant();
        // A period ending after its filing date is a schedule disclosure (expected amortization
        // tagged years ahead), which the importer now rejects; rows stored before that rule
        // must not become the default "latest" period either.
        var noFiledDate = default(DateOnly);
        var interimForms = _interimReportForms.All;
        var stampedPeriods = await knownFacts
            .GetConsolidatedByIssuerId(stock.Id)
            .Where(f =>
                availabilityConceptIds.Contains(f.FinancialConceptId)
                && (f.FiledDate == noFiledDate || f.PeriodEnd <= f.FiledDate)
                && (
                    f.PeriodType != FactPeriodType.Duration
                    || f.PeriodEnd >= f.PeriodStart
                        && f.PeriodEnd
                            <= f.PeriodStart.AddDays(StatementLineFacts.MaxSupportedDurationDays)
                )
            )
            .Select(f => new
            {
                f.FiscalYear,
                f.FiscalPeriod,
                MayHoldHalfYear = f.PeriodEnd
                    >= f.PeriodStart.AddDays(FiscalPeriodSpanDays.MinHalfYear)
                    && f.PeriodEnd <= f.PeriodStart.AddDays(FiscalPeriodSpanDays.MaxHalfYear)
                    && interimForms.Contains(f.Form),
            })
            .Distinct()
            .ToListAsync();
        var availablePeriods = stampedPeriods
            .Select(p => (p.FiscalYear, p.FiscalPeriod))
            .Concat(noted.Periods)
            .Distinct()
            .ToList();

        var statementIngested =
            availablePeriods.Count > 0
            && (
                !noted.IsEmpty
                || statementConceptIds.SetEquals(availabilityConceptIds)
                || await knownFacts
                    .GetConsolidatedByIssuerId(stock.Id)
                    .AnyAsync(f => statementConceptIds.Contains(f.FinancialConceptId))
            );
        if (!statementIngested)
        {
            // Distinguish "nothing ingested at all" from "nothing for THIS
            // statement" so the caller isn't told a covered company is absent.
            var hasAnyFacts = await knownFacts.GetConsolidatedByIssuerId(stock.Id).AnyAsync();
            if (hasAnyFacts)
                return (
                    null,
                    HalfYearReporting.None,
                    $"No {statementName} line items have been ingested for {EquityListingSymbol.Display(stock)}."
                );
            // An asOf read can hold nothing while later filings are stored.
            var hasLaterFacts = await _financialFactRepository
                .GetConsolidatedByIssuerId(stock.Id)
                .AnyAsync();
            return (
                null,
                HalfYearReporting.None,
                hasLaterFacts
                    ? $"No reported financial statements of {EquityListingSymbol.Display(stock)} held here were filed on or before the asOf date; later filings are held."
                    : NoStructuredFacts(stock)
            );
        }

        var halfYears =
            requestedPeriod
                is null
                    or SecFiscalPeriod.Q2
                    or SecFiscalPeriod.H1
                    or SecFiscalPeriod.H2
            && stampedPeriods.Any(p => p.MayHoldHalfYear && (year == null || p.FiscalYear == year))
                ? await HalfYearFacts.Load(
                    knownFacts,
                    _financialConceptRepository,
                    stock.Id,
                    _interimReportForms
                )
                : HalfYearReporting.None;
        var ordered = halfYears.OfferedPeriods(
            availablePeriods,
            stampedPeriods.Where(p => p.MayHoldHalfYear).Select(p => p.FiscalYear),
            secondHalves: requestedPeriod == SecFiscalPeriod.H2
        );

        // An explicit year/period must match exactly — never silently
        // substitute a different period's figures for financial data.
        var candidates = ordered
            .Where(p =>
                (year == null || p.FiscalYear == year)
                && (requestedPeriod == null || p.FiscalPeriod == requestedPeriod.Value)
            )
            .Select(p => (p.FiscalYear, p.FiscalPeriod))
            .ToList();
        // A fourth quarter usually sits inside the fiscal year's figures, so an explicit Q4 request
        // also tries each year that holds a full year but no Q4 stamp of its own.
        if (requestedPeriod == SecFiscalPeriod.Q4)
            candidates = candidates
                .Concat(
                    ordered
                        .Where(p =>
                            p.FiscalPeriod == SecFiscalPeriod.FullYear
                            && (year == null || p.FiscalYear == year)
                        )
                        .Select(p => (p.FiscalYear, FiscalPeriod: SecFiscalPeriod.Q4))
                )
                .Distinct()
                .OrderByDescending(p => p.FiscalYear)
                .ToList();

        if (candidates.Count == 0)
        {
            var latest = ordered[0];
            var wanted =
                $"{(year is { } stored ? FiscalYearLabel.For(stored, stock).ToString() : "the latest year")} "
                + $"{(requestedPeriod?.NameForHumans() ?? "period")}";
            return (
                null,
                halfYears,
                $"{EquityListingSymbol.Display(stock)} has no {statementName} data for {wanted}. Latest available: "
                    + $"FY{FiscalYearLabel.For(latest.FiscalYear, stock)} {latest.FiscalPeriod.NameForHumans()}."
            );
        }

        return (candidates, halfYears, null);
    }

    private static bool TryParseStatement(string value, out FinancialStatementType type)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "income":
            case "income-statement":
            case "incomestatement":
            case "is":
            case "p&l":
            case "pnl":
                type = FinancialStatementType.IncomeStatement;
                return true;
            case "balance":
            case "balance-sheet":
            case "balancesheet":
            case "bs":
                type = FinancialStatementType.BalanceSheet;
                return true;
            case "cashflow":
            case "cash-flow":
            case "cash flow":
            case "cf":
                type = FinancialStatementType.CashFlow;
                return true;
            default:
                type = default;
                return false;
        }
    }

    // The selected lines with each line a host states set to its figure for the fiscal year and the period end the
    // statement is anchored to; a line the host withholds for that period is left empty. The anchor is read off the
    // facts selected before, so the stated figure never moves the statement's period; undatedEnd is its end where
    // none of them dates it.
    internal static List<(
        StatementLine Line,
        FinancialConceptAliases.ConceptRef Concept,
        FinancialFact Fact
    )> StatedAnnualLines(
        Guid issuerId,
        int selectedYear,
        List<(
            StatementLine Line,
            FinancialConceptAliases.ConceptRef Concept,
            FinancialFact Fact
        )> selected,
        IReadOnlyDictionary<Guid, FinancialFact> latestByConcept,
        AnnualFactRows annual,
        DateOnly? undatedEnd = null
    )
    {
        var anchor = LatestDurationEnd(latestByConcept) ?? undatedEnd;
        return selected
            .Select(row =>
            {
                if (
                    FilerStatementLines.IsFilerLine(row.Line)
                    || AnnualFactsMetrics.OfAlias(row.Line.Alias) is not { } metric
                    || !annual.Overrides(issuerId, metric)
                )
                    return row;
                var stated = anchor is { } periodEnd
                    ? annual.InOwnReport(annual.For(issuerId, metric, selectedYear, periodEnd))
                    : null;
                return (row.Line, Concept: null, Fact: stated);
            })
            .ToList();
    }

    // The period end a flow statement is anchored to (StatementLineFacts.AnchorToLatestPeriodEnd).
    private static DateOnly? LatestDurationEnd(
        IReadOnlyDictionary<Guid, FinancialFact> latestByConcept
    ) =>
        latestByConcept
            .Values.Where(f => f.PeriodType == FactPeriodType.Duration)
            .Select(f => (DateOnly?)f.PeriodEnd)
            .Max();

    // The currency most of a statement's flows are in; null where it shows no amount of money.
    private static string CurrencyOfFlows(
        IReadOnlyDictionary<Guid, FinancialFact> latestByConcept
    ) =>
        latestByConcept
            .Values.Where(f =>
                f.PeriodType == FactPeriodType.Duration && CurrencyUnits.IsCurrency(f.Unit)
            )
            .GroupBy(f => f.Unit)
            .OrderByDescending(unit => unit.Count())
            .ThenBy(unit => unit.Key, StringComparer.Ordinal)
            .FirstOrDefault()
            ?.Key;

    // An issuer with no consolidated facts at all; GetFinancialFact says it in the same words.
    internal static string NoStructuredFacts(EquityIssuer stock) =>
        $"No reported financial statements are held for {EquityListingSymbol.Display(stock)}. "
        + "This is a gap in coverage, not a failed call: retrying gives the same answer, and it does not mean the company reports none.";

    // A defaulted request tries at most a year of periods before reporting the newest one's absence.
    private const int MaxDefaultPeriodAttempts = 5;

    // The shortest span a fiscal year can cover — 52 weeks on a 52/53-week
    // calendar, with headroom for short transition years.
    private const int MinAnnualSpanDays = 350;

    // The currently-reported fact for one concept within a single fiscal (year, period).
    // A 10-Q reports each flow line twice under that identity — the discrete quarter and
    // the fiscal year-to-date — and a balance-sheet line carries the period-end instant
    // alongside re-stated comparative instants from prior filings. Prefer the span that
    // matches the period's granularity (instants span zero days and always qualify), then
    // the instant ending latest so a comparative column never stands in for the current
    // one, then the latest restatement among same-ending candidates (#1546). Mirrors
    // FinancialStatementsHelper.PickCurrentlyReportedFact on the web surfaces; facts are
    // already consolidated-only here.
    internal static FinancialFact PickCurrentlyReportedFact(
        IEnumerable<FinancialFact> facts,
        SecFiscalPeriod fiscalPeriod
    ) => StatementLineFacts.PickCurrentlyReported(facts, fiscalPeriod);
}

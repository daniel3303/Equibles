using System.ComponentModel;
using System.Text;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Core.Contracts;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.BusinessLogic.Extensions;
using Equibles.Mcp;
using Equibles.Mcp.Helpers;
using Equibles.Media.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Helpers;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using DisplayTotals = System.Collections.Generic.Dictionary<
    (System.DateOnly PeriodEnd, string Unit),
    (decimal Value, System.Guid? DocumentId)
>;

namespace Equibles.Sec.FinancialFacts.Mcp.Tools;

// Selection rules (axes, reconciliation, cross-cut roll-up, member fold, rollup-member
// filter) live in RevenueBreakdownCore — the ONE lane shared with the commercial REST
// endpoint and portal, so the transports can never disagree on a company's member sets
// (EquiblesCommercial#7166). This class owns only the queries and the markdown rendering.
[McpServerToolType]
public class RevenueBreakdownTools
{
    private const int DefaultYears = 8;
    private const int MaxYearsCap = 12;

    private readonly FinancialFactRepository _financialFactRepository;
    private readonly FinancialConceptRepository _financialConceptRepository;
    private readonly EquityIssuerRepository _commonStockRepository;
    private readonly DocumentRepository _documents;
    private readonly McpToolRunner _runner;

    // Optional: without it, the consolidated revenue total row is the facts'.
    private readonly IAnnualFinancialFactsReader _annualFactsReader;
    private readonly RevenueTotalsOptIn _revenueTotalsOptIn;

    public RevenueBreakdownTools(
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        EquityIssuerRepository commonStockRepository,
        ErrorManager errorManager,
        ILogger<RevenueBreakdownTools> logger,
        DocumentRepository documents = null,
        IAnnualFinancialFactsReader annualFactsReader = null,
        RevenueTotalsOptIn revenueTotalsOptIn = null
    )
    {
        _revenueTotalsOptIn = revenueTotalsOptIn;
        _annualFactsReader = annualFactsReader;
        _financialFactRepository = financialFactRepository;
        _financialConceptRepository = financialConceptRepository;
        _commonStockRepository = commonStockRepository;
        _documents = documents;
        _runner = new McpToolRunner(logger, errorManager.AsMcpErrorReporter());
    }

    [McpServerTool(
        Name = "GetRevenueBreakdown",
        Title = "Revenue Breakdown by Segment",
        ReadOnly = true
    )]
    [Description(
        "Get a company's revenue disaggregated by business segment, geography and "
            + "product/service — plus operating income by segment when the issuer tags it, so "
            + "segment profitability and margins are answerable — from the dimensional XBRL "
            + "facts the issuer tags in its own "
            + "filings, on US GAAP or IFRS axes. Annual fiscal years only, latest restated "
            + "values in the reporting currency as filed (each table names it, never converted), "
            + "one table per axis the company reports; source values are never estimated, while "
            + "segment operating margin is derived as operating income divided by revenue for "
            + "the same member and exact period (a renamed member is one row under its newest "
            + "filed name). Rows within "
            + "one table can OVERLAP when the issuer tags several granularities on the same "
            + "axis (a parent segment alongside its components), so never sum rows to derive "
            + "total revenue — use the consolidated total row each table carries. For "
            + "consolidated figures use GetFinancialStatement or GetFinancialFact."
    )]
    public Task<string> GetRevenueBreakdown(
        [Description(
            "Stock ticker symbol (e.g., AAPL, MSFT); a listing on another exchange is MIC:TICKER (XPAR:AIR). A US listing's ID also works."
        )]
            string ticker,
        [Description("Most recent fiscal years to include (default 8, max 12)")]
            int maxYears = DefaultYears
    )
    {
        return _runner.Execute(
            async () =>
            {
                if (string.IsNullOrWhiteSpace(ticker))
                    return "A ticker symbol is required.";

                var (stock, stockError) =
                    await _commonStockRepository.ResolveIssuerIncludingDelisted(ticker);
                if (stockError != null)
                    return McpToolExecutor.MarkTickerResolutionError(ticker, stockError);

                // Load the revenue and segment-income families independently. A fresh or
                // restricted corpus can contain valid OperatingIncomeLoss segment facts before
                // any revenue-alias concept row exists; that must not suppress the income table.
                FinancialConceptAliases.TryResolve("revenue", out var conceptRefs);

                var taxonomies = conceptRefs.Select(r => r.Taxonomy).Distinct().ToList();
                var tags = conceptRefs.Select(r => r.Tag).ToList();
                // conceptId → position of its tag in the alias's ordered list;
                // the alias's primary tag wins when picking the consolidated
                // total to display (same rule as GetFinancialFact's pick).
                var priorityByPair = new Dictionary<(FactTaxonomy, string), int>();
                for (var i = 0; i < conceptRefs.Count; i++)
                    priorityByPair.TryAdd((conceptRefs[i].Taxonomy, conceptRefs[i].Tag), i);
                var conceptRows = await _financialConceptRepository
                    .GetMatching(taxonomies, tags)
                    .Select(c => new
                    {
                        c.Id,
                        c.Taxonomy,
                        c.Tag,
                    })
                    .ToListAsync();
                var priorityById = conceptRows
                    .Where(c => priorityByPair.ContainsKey((c.Taxonomy, c.Tag)))
                    .ToDictionary(c => c.Id, c => priorityByPair[(c.Taxonomy, c.Tag)]);
                var conceptIds = priorityById.Keys.ToList();

                var rows = await LoadSingleAxisRows(
                    stock,
                    conceptIds,
                    RevenueBreakdownCore.AllAxes,
                    priorityById
                );

                var reportedRevenueCount = rows.Count;

                // Consolidated (no-dimension) total revenue — the figure each axis's members
                // must add up to, used to detect a complete re-disaggregation so a member a
                // later filing drops doesn't linger (see RevenueBreakdownCore.ReconcileToTotal).
                // Several revenue concepts can be tagged (e.g. Revenues plus the ASC 606 tag),
                // so we keep one candidate total per (period, unit, concept) — latest-filed
                // wins — and the members need only reconcile to any one of them.
                var consolidationItems = await LoadSingleAxisRows(
                    stock,
                    conceptIds,
                    RevenueBreakdownCore.QualifierAxes,
                    priorityById,
                    segmentReconciliation: true
                );
                var (totals, displayTotals) = await LoadTotals(
                    stock,
                    conceptIds,
                    priorityById,
                    consolidationItems
                );
                // A host that states the issuer's annual revenue (IAnnualFinancialFactsReader) gives the total row
                // shown, and the overlap note reads that row; the candidates the members reconcile to stay the facts'.
                displayTotals = StatedRevenueTotals(
                    stock.Id,
                    displayTotals,
                    await AnnualFactRows.Read(_annualFactsReader, [stock])
                );

                // Filers can move a cut to TWO-dimensional tagging entirely (SoFi tags every
                // product fact product × segment from FY2023; XOM tags segments and
                // geographies only in cross-cuts after its 2022 reorganisation) — the
                // single-axis query rightly excludes those as cross-cuts, which froze the
                // axis at the last single-axis fiscal year. Roll the cross-cuts up per axis
                // family, only for periods with no single-axis cut; the core picks ONE
                // partner family per period against the consolidated totals so the same
                // revenue is never counted once per partner axis.
                var crossCuts = await LoadCrossCutRows(stock, conceptIds, priorityById);
                foreach (var family in RevenueBreakdownCore.AxisFamilies)
                {
                    rows.AddRange(
                        RevenueBreakdownCore.RollUpCrossCuts(crossCuts, family, rows, null, totals)
                    );
                }

                var years = Math.Clamp(maxYears, 1, MaxYearsCap);
                var segments = RevenueBreakdownCore.BuildAxisSeries(
                    rows,
                    RevenueBreakdownCore.SegmentAxes,
                    years,
                    null,
                    totals
                );
                var geography = RevenueBreakdownCore.BuildAxisSeries(
                    rows,
                    RevenueBreakdownCore.GeographyAxes,
                    years,
                    null,
                    totals
                );
                var products = RevenueBreakdownCore.BuildAxisSeries(
                    rows,
                    RevenueBreakdownCore.ProductAxes,
                    years,
                    null,
                    totals
                );
                var income = await LoadSegmentOperatingIncome(stock, years, segments);
                if (rows.Count == 0 && income.Series.Members.Count == 0)
                {
                    AnswerOutcome.Mark(AnswerOutcome.NoData, EquityListingSymbol.Display(stock));
                    return $"{EquityListingSymbol.Display(stock)} has no dimensional revenue or segment operating "
                        + "income tagging on record.";
                }

                // Margins only use filings already selected for the two segment tables.
                var readable = await ReadableDocuments(
                    stock,
                    Sources(segments, displayTotals)
                        .Concat(Sources(geography, displayTotals))
                        .Concat(Sources(products, displayTotals))
                        .Concat(Sources(income.Series, income.DisplayTotals))
                );
                var result = new StringBuilder();
                result.AppendLine(
                    $"Revenue breakdown for {EquityListingSymbol.Display(stock)} ({FactMarkdown.Cell(stock.Name)}) — "
                        + "annual fiscal years, latest restated values:"
                );
                if (rows.Count == 0)
                {
                    result.AppendLine(
                        "_No dimensional revenue tagging is on record; segment profitability "
                            + "below is shown only when the issuer separately tags it._"
                    );
                }
                else
                {
                    result.AppendLine(
                        "_Components are shown exactly as the issuer tags them: a renamed member "
                            + "appears as a new row, so '—' gaps can reflect renames or "
                            + "reclassifications rather than zero revenue._"
                    );
                    AppendAxis(
                        result,
                        "By segment",
                        rows,
                        RevenueBreakdownCore.SegmentAxes,
                        segments,
                        displayTotals,
                        readable
                    );
                    AppendAxis(
                        result,
                        "By geography",
                        rows,
                        RevenueBreakdownCore.GeographyAxes,
                        geography,
                        displayTotals,
                        readable
                    );
                    AppendAxis(
                        result,
                        "By product & service",
                        rows,
                        RevenueBreakdownCore.ProductAxes,
                        products,
                        displayTotals,
                        readable
                    );
                }

                if (income.Series.Members.Count > 0)
                {
                    AppendSegmentOperatingIncome(
                        result,
                        RevenueBreakdownCore.BuildSegmentMarginSeries(
                            segments,
                            income.Series,
                            rows.Take(reportedRevenueCount),
                            income.Rows
                        ),
                        income.Series,
                        income.Rows,
                        income.DisplayTotals,
                        readable
                    );
                }

                if (readable.Count > 0)
                    result.AppendLine(
                        "\n_Pass documentId to ReadDocumentLines or SearchDocument to read the source filing._"
                    );
                return result.ToString();
            },
            "GetRevenueBreakdown",
            $"ticker: {FactMarkdown.Clean(ticker)}",
            lead: ListingIdLead.For(_commonStockRepository, ticker)
        );
    }

    // Annual facts carrying exactly one dimension on a requested axis. Cross-cut facts
    // (e.g. segment × geography) are excluded — including them in a single-axis mix
    // would double-count the revenue they slice. The OperatingSegments qualifier is the
    // one allowed extra dimension: it tags the fact as a pure segment total without
    // slicing it.
    private async Task<List<DimensionalRevenueRow>> LoadSingleAxisRows(
        EquityIssuer stock,
        List<Guid> conceptIds,
        string[] axes,
        IReadOnlyDictionary<Guid, int> rankByConceptId = null,
        bool segmentReconciliation = false
    )
    {
        var members = _financialFactRepository.GetDimensionMembers();
        var facts = await _financialFactRepository
            .GetByIssuerId(stock.Id)
            .Where(f =>
                conceptIds.Contains(f.FinancialConceptId)
                && f.PeriodType == FactPeriodType.Duration
                && f.PeriodStart.AddDays(FiscalPeriodSpanDays.MinAnnual) <= f.PeriodEnd
                && f.PeriodStart.AddDays(FiscalPeriodSpanDays.MaxAnnual) >= f.PeriodEnd
                && f.DimensionsKey != ""
                && members.Count(d => d.DimensionSetKey == f.DimensionsKey && axes.Contains(d.Axis))
                    == 1
                && members
                    .Where(d => d.DimensionSetKey == f.DimensionsKey)
                    .All(d =>
                        segmentReconciliation
                            ? axes.Contains(d.Axis)
                                && !RevenueBreakdownCore.QualifierMembers.Contains(d.Member)
                            : axes.Contains(d.Axis)
                                || (
                                    RevenueBreakdownCore.QualifierAxes.Contains(d.Axis)
                                    && RevenueBreakdownCore.QualifierMembers.Contains(d.Member)
                                )
                    )
            )
            .Select(f => new
            {
                Qualified = members.Any(d =>
                    d.DimensionSetKey == f.DimensionsKey
                    && RevenueBreakdownCore.QualifierAxes.Contains(d.Axis)
                    && RevenueBreakdownCore.QualifierMembers.Contains(d.Member)
                ),
                Axis = members
                    .Where(d => d.DimensionSetKey == f.DimensionsKey && axes.Contains(d.Axis))
                    .Select(d => d.Axis)
                    .First(),
                Member = members
                    .Where(d => d.DimensionSetKey == f.DimensionsKey && axes.Contains(d.Axis))
                    .Select(d => d.Member)
                    .First(),
                f.PeriodEnd,
                f.Value,
                f.Unit,
                f.FiledDate,
                f.PeriodStart,
                f.FiscalYear,
                f.DocumentId,
                f.FinancialConceptId,
            })
            .ToListAsync();
        return facts
            .Select(f => new DimensionalRevenueRow(
                f.Axis,
                f.Member,
                f.PeriodEnd,
                f.Value,
                f.Unit,
                f.FiledDate,
                f.PeriodStart,
                f.FiscalYear,
                ConceptRank(rankByConceptId, f.FinancialConceptId)
            )
            {
                IsOperatingSegmentsQualified = f.Qualified,
                DocumentIds = f.DocumentId is Guid id && id != Guid.Empty ? [id] : null,
            })
            .ToList();
    }

    private static int ConceptRank(
        IReadOnlyDictionary<Guid, int> rankByConceptId,
        Guid conceptId
    ) => rankByConceptId != null && rankByConceptId.TryGetValue(conceptId, out var rank) ? rank : 0;

    // Annual facts carrying exactly TWO dimensions on known breakdown axes (a cross-cut
    // like product × segment), qualifier tolerated like the single-axis query.
    private async Task<List<CrossCutRevenueRow>> LoadCrossCutRows(
        EquityIssuer stock,
        List<Guid> conceptIds,
        IReadOnlyDictionary<Guid, int> rankByConceptId
    )
    {
        var members = _financialFactRepository.GetDimensionMembers();
        var facts = await _financialFactRepository
            .GetByIssuerId(stock.Id)
            .Where(f =>
                conceptIds.Contains(f.FinancialConceptId)
                && f.PeriodType == FactPeriodType.Duration
                && f.PeriodStart.AddDays(FiscalPeriodSpanDays.MinAnnual) <= f.PeriodEnd
                && f.PeriodStart.AddDays(FiscalPeriodSpanDays.MaxAnnual) >= f.PeriodEnd
                && f.DimensionsKey != ""
                && members.Count(d =>
                    d.DimensionSetKey == f.DimensionsKey
                    && RevenueBreakdownCore.AllAxes.Contains(d.Axis)
                ) == 2
                && members
                    .Where(d => d.DimensionSetKey == f.DimensionsKey)
                    .All(d =>
                        RevenueBreakdownCore.AllAxes.Contains(d.Axis)
                        || (
                            RevenueBreakdownCore.QualifierAxes.Contains(d.Axis)
                            && RevenueBreakdownCore.QualifierMembers.Contains(d.Member)
                        )
                    )
            )
            .Select(f => new
            {
                f.PeriodEnd,
                f.Value,
                f.Unit,
                f.FiledDate,
                f.PeriodStart,
                f.FiscalYear,
                f.DocumentId,
                f.FinancialConceptId,
                Qualified = members.Any(d =>
                    d.DimensionSetKey == f.DimensionsKey
                    && RevenueBreakdownCore.QualifierAxes.Contains(d.Axis)
                    && RevenueBreakdownCore.QualifierMembers.Contains(d.Member)
                ),
                Dims = members
                    .Where(d =>
                        d.DimensionSetKey == f.DimensionsKey
                        && RevenueBreakdownCore.AllAxes.Contains(d.Axis)
                    )
                    .Select(d => new { d.Axis, d.Member })
                    .ToList(),
            })
            .ToListAsync();
        return facts
            .Where(f => f.Dims.Count == 2)
            .Select(f => new CrossCutRevenueRow(
                f.Dims[0].Axis,
                f.Dims[0].Member,
                f.Dims[1].Axis,
                f.Dims[1].Member,
                f.PeriodEnd,
                f.Value,
                f.Unit,
                f.FiledDate,
                f.PeriodStart,
                f.FiscalYear,
                ConceptRank(rankByConceptId, f.FinancialConceptId)
            )
            {
                IsOperatingSegmentsQualified = f.Qualified,
                DocumentId = f.DocumentId,
            })
            .ToList();
    }

    // The profitability view of the segment cut: operating income tagged on the same
    // business-segment axis. Unallocated corporate costs mean segments rarely add up to
    // consolidated operating income, so this axis is rendered on its own reconciliation
    // (its own consolidated totals) and never mixed into the revenue tables above.
    private async Task<(
        AxisSeries Series,
        List<DimensionalRevenueRow> Rows,
        DisplayTotals DisplayTotals
    )> LoadSegmentOperatingIncome(EquityIssuer stock, int years, AxisSeries revenue)
    {
        if (!FinancialConceptAliases.TryResolve("operating-income", out var conceptRefs))
            return (new AxisSeries(null, [], []), [], []);

        var taxonomies = conceptRefs.Select(r => r.Taxonomy).Distinct().ToList();
        var tags = conceptRefs.Select(r => r.Tag).ToList();
        var conceptIds = await _financialConceptRepository
            .GetMatching(taxonomies, tags)
            .Select(c => c.Id)
            .ToListAsync();
        if (conceptIds.Count == 0)
            return (new AxisSeries(null, [], []), [], []);

        var rows = await LoadSingleAxisRows(stock, conceptIds, RevenueBreakdownCore.SegmentAxes);
        if (rows.Count == 0)
            return (new AxisSeries(null, [], []), [], []);

        var (totals, displayTotals) = await LoadTotals(stock, conceptIds);
        var series = RevenueBreakdownCore.BuildAxisSeries(
            rows,
            RevenueBreakdownCore.SegmentAxes,
            years,
            null,
            totals,
            selectBasis: false,
            namesFrom: revenue
        );
        return (series, rows, displayTotals);
    }

    private async Task<(RevenueBreakdownTotals Totals, DisplayTotals DisplayTotals)> LoadTotals(
        EquityIssuer stock,
        List<Guid> conceptIds,
        IReadOnlyDictionary<Guid, int> priorityById = null,
        List<DimensionalRevenueRow> segmentReconciliation = null
    )
    {
        var consolidated = await _financialFactRepository
            .GetConsolidatedByIssuerId(stock.Id)
            .Where(f =>
                conceptIds.Contains(f.FinancialConceptId)
                && f.PeriodType == FactPeriodType.Duration
                && f.PeriodStart.AddDays(FiscalPeriodSpanDays.MinAnnual) <= f.PeriodEnd
                && f.PeriodStart.AddDays(FiscalPeriodSpanDays.MaxAnnual) >= f.PeriodEnd
            )
            .Select(f => new
            {
                f.PeriodStart,
                f.PeriodEnd,
                f.Unit,
                f.FinancialConceptId,
                f.DocumentId,
                f.AccessionNumber,
                f.Id,
                f.Value,
                f.FiledDate,
            })
            .ToListAsync();
        // The year shown reads the total its filing proves where a part is tagged above it, the figure
        // GetFinancialFact shows (RevenueTotalProof).
        var proven =
            priorityById == null
                ? RevenueTotals.None
                : await RevenueTotalFacts.Load(
                    _revenueTotalsOptIn,
                    _financialFactRepository,
                    _financialConceptRepository,
                    [stock.Id]
                );

        var rows = consolidated
            .Select(f => new ConsolidatedRevenueRow(
                f.PeriodStart,
                f.PeriodEnd,
                f.Unit,
                f.Value,
                f.FiledDate,
                ConceptRank(priorityById, f.FinancialConceptId),
                f.FinancialConceptId,
                f.DocumentId,
                f.Id
            ))
            .ToList();
        var consolidatedById = consolidated.ToDictionary(f => f.Id);
        // Revenue prefers the primary alias, then filing date. Income uses filing date alone.
        var displayTotals = rows.GroupBy(f => (f.PeriodEnd, f.Unit))
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var winner = RevenueBreakdownTotals.Order(g).First();
                    // The proof key needs the accession and exact duration of the winning stored fact.
                    var source = consolidatedById[winner.FactId];
                    var filing = new RevenueFiling(
                        stock.Id,
                        source.AccessionNumber,
                        winner.Unit,
                        source.PeriodStart,
                        winner.PeriodEnd
                    );
                    // A total another filing proves is cited to that filing.
                    return proven.ReplacementFor(filing, winner.ConceptId) is { } other
                        ? (other.Value, other.DocumentId)
                        : (
                            proven.TotalFor(filing, winner.ConceptId) ?? winner.Value,
                            winner.DocumentId
                        );
                }
            );
        return (new RevenueBreakdownTotals(rows, segmentReconciliation), displayTotals);
    }

    // The consolidated revenue totals the tables show: each annual revenue figure the host states, by period end and
    // unit, the host's first where two share one (a stated figure may name no filing date); the facts' totals where it
    // states none. A year it withholds has no
    // total row cell.
    internal static DisplayTotals StatedRevenueTotals(
        Guid issuerId,
        DisplayTotals displayTotals,
        AnnualFactRows annual
    ) =>
        annual.Annual(issuerId, AnnualFactsMetric.Revenue) is { } stated
            ? stated
                .GroupBy(row => (row.PeriodEnd, row.Unit))
                .ToDictionary(
                    g => g.Key,
                    g =>
                    {
                        // The members are the year's own report's, and so is the total they add up to.
                        var row = annual.InOwnReport(g.First());
                        return (row.Value, row.DocumentId);
                    }
                )
            : displayTotals;

    private static IEnumerable<Guid> Sources(AxisSeries series, DisplayTotals totals) =>
        series
            .Members.SelectMany(m => m.DocumentIdsByPeriod)
            .SelectMany(ids => ids ?? [])
            .Concat(
                series.PeriodEnds.Select(p =>
                    totals.GetValueOrDefault((p, series.Unit)).DocumentId.GetValueOrDefault()
                )
            );

    private async Task<HashSet<Guid>> ReadableDocuments(
        EquityIssuer stock,
        IEnumerable<Guid> candidates
    )
    {
        var ids = candidates.Where(id => id != Guid.Empty).Distinct().ToArray();
        if (_documents == null || ids.Length == 0)
            return [];

        return await _documents
            .GetByIssuerId(stock.Id)
            .Where(d => ids.Contains(d.Id) && d.LineCount > 0)
            .Where(d =>
                d.Content.StorageProvider == StorageProvider.Database
                    ? d.Content.FileContent.Bytes.Length > 0
                    : d.Content.Size > 0 && !string.IsNullOrEmpty(d.Content.RelativePath)
            )
            .Select(d => d.Id)
            .ToHashSetAsync();
    }

    private static void AppendSegmentOperatingIncome(
        StringBuilder result,
        AxisSeries marginSeries,
        AxisSeries incomeSeries,
        List<DimensionalRevenueRow> rows,
        DisplayTotals displayTotals,
        HashSet<Guid> readable
    )
    {
        AppendAxis(
            result,
            "Segment operating income",
            rows,
            RevenueBreakdownCore.SegmentAxes,
            incomeSeries,
            displayTotals,
            readable,
            totalLabel: "Total operating income (consolidated)",
            checkOverlap: false
        );
        result.AppendLine(
            "_Segment operating income is tagged on the same business-segment axis as the revenue "
                + "facts; unallocated corporate costs mean the members need not add up to "
                + "consolidated operating income._"
        );

        if (marginSeries.Members.Count > 0)
        {
            AppendSeriesTable(result, "Segment operating margin", marginSeries, readable);
            result.AppendLine(
                "_Derived as segment operating income ÷ revenue × 100 only where the member and exact "
                    + "period match and revenue is positive; a renamed member is shown under its newest "
                    + "filed name, and income filed under the older name is matched there "
                    + "unless it conflicts; a margin is left blank when its two amounts come from filings "
                    + "of different dates and the older filing's own amounts give a margin a point or "
                    + "more away; missing cells are not estimated._"
            );
        }
    }

    // How far above the consolidated total a period's member sum must land before the
    // axis is flagged as carrying overlapping granularities. Looser than
    // ReconciliationTolerance so per-member rounding can never trip it; a genuine
    // parent-plus-components overlap overshoots by the whole parent.
    private const decimal OverlapNoteTolerance = 0.02m;

    private static void AppendAxis(
        StringBuilder result,
        string title,
        List<DimensionalRevenueRow> rows,
        string[] axes,
        AxisSeries series,
        DisplayTotals displayTotals,
        HashSet<Guid> readable,
        // The total row is labelled per axis: printing an operating-income total under
        // "Total revenue" would answer a revenue question with a profit figure.
        string totalLabel = "Total revenue (consolidated)",
        // The overlap warning below is a REVENUE rule — members that must add up to the
        // consolidated total. Segment operating income is not expected to add up (unallocated
        // corporate costs), so running it there fabricates a claim about the issuer's tagging.
        bool checkOverlap = true
    )
    {
        if (series.Members.Count == 0)
            return;

        AppendSeriesTable(result, title, series, readable);
        var (unit, periodEnds, members) = series;

        // The consolidated figure the members must be read against — lets a
        // consumer compute revenue shares and spot overlapping rows without a
        // second tool call. Costs nothing: the totals are already loaded.
        var totalCells = periodEnds
            .Select(p =>
                displayTotals.TryGetValue((p, unit), out var total)
                    ? FactMarkdown.Value(total.Value, unit)
                    : "—"
            )
            .ToList();
        if (totalCells.Any(c => c != "—"))
        {
            result.AppendLine($"| **{totalLabel}** | " + string.Join(" | ", totalCells) + " |");
            AppendSources(
                result,
                periodEnds.Select(p =>
                    displayTotals.GetValueOrDefault((p, unit)).DocumentId is Guid id
                        ? new[] { id }
                        : null
                ),
                readable
            );
        }

        // An issuer can tag a parent level alongside its components on the same
        // axis (XOM's Canada highlight inside Non-US; NVDA's Data Center next to
        // Compute/Networking). Those rows survive the disjoint-scheme collapse
        // because the schemes share or nest members, so the column sums to well
        // over consolidated revenue — say so rather than let a consumer
        // double-count.
        var overlaps = false;
        for (var i = 0; i < periodEnds.Count && !overlaps && checkOverlap; i++)
        {
            if (
                !displayTotals.TryGetValue((periodEnds[i], unit), out var total)
                || total.Value == 0m
            )
                continue;
            var memberSum = members.Sum(m => m.Values[i] ?? 0m);
            overlaps = memberSum - total.Value > Math.Abs(total.Value) * OverlapNoteTolerance;
        }
        if (overlaps)
            result.AppendLine(
                "\n_Rows on this axis overlap: the issuer tags more than one granularity "
                    + "(a parent component alongside its parts), so rows must NOT be summed — "
                    + "reconcile against the consolidated total row._"
            );

        // Older fiscal years beyond maxYears exist — say so instead of letting
        // the series read as the full history.
        var availableYears = rows.Where(r => axes.Contains(r.Axis) && r.Unit == unit)
            .Select(r => r.PeriodEnd)
            .Distinct()
            .Count();
        if (availableYears > periodEnds.Count)
            result.AppendLine(
                periodEnds.Count >= MaxYearsCap
                    ? $"\n_Showing the latest {periodEnds.Count} of {availableYears} fiscal "
                        + "years (the tool's maximum)._"
                    : $"\n_Showing the latest {periodEnds.Count} of {availableYears} fiscal "
                        + $"years — raise maxYears (max {MaxYearsCap}) to see more._"
            );
    }

    private static void AppendSeriesTable(
        StringBuilder result,
        string title,
        AxisSeries series,
        HashSet<Guid> readable
    )
    {
        result.AppendLine();
        result.AppendLine($"**{title}** ({FactMarkdown.Cell(series.Unit)}):");
        result.AppendLine();
        result.AppendLine(
            "| Component | "
                + string.Join(" | ", series.PeriodEnds.Select(p => $"{p:yyyy-MM-dd}"))
                + " |"
        );
        result.AppendLine("|-----------|" + string.Concat(series.PeriodEnds.Select(_ => "---:|")));
        foreach (var member in series.Members)
        {
            var cells = member.Values.Select(v =>
                v is decimal value ? FactMarkdown.Value(value, series.Unit) : "—"
            );
            result.AppendLine(
                $"| {FactMarkdown.Cell(member.Label)} | " + string.Join(" | ", cells) + " |"
            );
            AppendSources(result, member.DocumentIdsByPeriod, readable);
        }
    }

    private static void AppendSources(
        StringBuilder result,
        IEnumerable<Guid[]> sources,
        HashSet<Guid> readable
    )
    {
        var cells = sources
            .Select(ids => string.Join(", ", (ids ?? []).Where(readable.Contains)))
            .ToList();
        if (cells.Any(cell => cell.Length > 0))
            result.AppendLine(
                "| documentId | "
                    + string.Join(" | ", cells.Select(cell => cell.Length == 0 ? "—" : cell))
                    + " |"
            );
    }
}

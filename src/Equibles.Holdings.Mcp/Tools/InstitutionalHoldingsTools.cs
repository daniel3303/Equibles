using System.ComponentModel;
using System.Globalization;
using System.Numerics;
using System.Text;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.CommonStocks.Repositories.Models;
using Equibles.Core.Contracts;
using Equibles.Core.Extensions;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.BusinessLogic.Extensions;
using Equibles.Errors.Data.Models;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.BusinessLogic.Advisers;
using Equibles.Holdings.BusinessLogic.Contracts;
using Equibles.Holdings.BusinessLogic.FundOwnership;
using Equibles.Holdings.BusinessLogic.Intelligence;
using Equibles.Holdings.BusinessLogic.Intelligence.Benchmarks;
using Equibles.Holdings.BusinessLogic.Intelligence.Models;
using Equibles.Holdings.BusinessLogic.Models;
using Equibles.Holdings.BusinessLogic.Ownership;
using Equibles.Holdings.BusinessLogic.Ownership.Models;
using Equibles.Holdings.BusinessLogic.Signals;
using Equibles.Holdings.BusinessLogic.Signals.Models;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Mcp.Captures;
using Equibles.Holdings.Mcp.Helpers;
using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Extensions;
using Equibles.Holdings.Repositories.Models;
using Equibles.Mcp;
using Equibles.Mcp.Contracts;
using Equibles.Mcp.Extensions;
using Equibles.Mcp.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Equibles.Holdings.Mcp.Tools;

[McpServerToolType]
public class InstitutionalHoldingsTools
{
    private static readonly TimeSpan MarketActivityCacheDuration = TimeSpan.FromMinutes(30);

    private const string PublishedValueCaveat =
        "_Published values normally use report-date closing prices, may fall back to filer values, "
        + "and can be zero when unavailable._";

    private const string HolderTypeParameter =
        "Holder types to keep, as an array: adv (registered investment adviser), era (exempt reporting adviser), ia (other adviser), bank, ins (insurer), bd (broker-dealer), fund (registered fund), plan (benefit plan), nonus (non-US institution), hc (parent holding company or control person with no other type), unk (no deciding record), e.g. [\"bank\", \"ins\"]. Types come from regulatory records, never names. Omit for all";

    private const string StyleParameter =
        "Style bands to keep, as an array: idx (index-like), sys (systematic-like), conc (concentrated), divact (diversified active), unk (book too small or unvalued to band), e.g. [\"conc\"]. Measured from each holder's 13F book in the newest measured quarter on or before the report date; any filter leaves out holders not measured then. Omit for all";

    private const string StyleMeasuredWhen =
        "quarters are measured from the first covered 13F quarter, once each filing window closes";

    private static string HolderTypeNote(string column) =>
        $"_{column} comes from regulatory records (Form ADV rosters, the SEC filer profile, 13D/13G type codes, N-CEN), never from the name; Unknown means no record decides it, and a dash means not yet classified._";

    private static readonly string[] ValidActivityBuckets =
    [
        "top-buys",
        "top-sells",
        "new-positions",
        "sold-out-positions",
    ];

    private static readonly string[] ValidInstitutionActivityBuckets =
    [
        "initiated",
        "increased",
        "reduced",
        "exited",
    ];

    private static readonly string[] ValidMostHeldSorts =
    [
        "filers",
        "filersdelta",
        "filersdeltaasc",
        "value",
        "conviction",
        "crowding",
    ];

    private readonly InstitutionalHoldingRepository _holdingRepository;
    private readonly InstitutionalHolderRepository _holderRepository;
    private readonly EquityIssuerRepository _commonStockRepository;
    private readonly StockSplitRepository _stockSplitRepository;
    private readonly StockCombinedQuarterService _combinedQuarterService;
    private readonly HoldingsCorpusCoverage _corpusCoverage;
    private readonly IMemoryCache _memoryCache;
    private readonly MarketActivityShareRestater _marketActivityShareRestater;
    private readonly InstitutionPortfolioSummaryProvider _summaryProvider;
    private readonly HolderMixReader _holderMixReader;
    private readonly QuarterFilersReader _quarterFilers;
    private readonly FundOwnershipReader _fundOwnershipReader;
    private readonly McpToolRunner _runner;

    // Optional: a host that resolves a retired US ticker answers it after this tool's own miss, led by its note.
    private readonly IRetiredTickerSource _retiredTickers;

    // Injected as a sequence so the dependency stays optional: a deployment without a stated-strategy
    // source registers nothing and resolves an empty one.
    private readonly IHolderStrategyStatements _strategyStatements;

    // Optional so hand-built test instances keep working; DI always supplies them. Without them
    // the signal sorts and the portfolio's tenure and cost columns read as not computed.
    private readonly HolderSignalsReader _holderSignalsReader;
    private readonly HolderPositionFactsReader _positionFactsReader;
    private readonly HolderBeneficialOwnershipReader _holderBeneficialOwnershipReader;
    private readonly IInstitutionLinkBuilder _institutionLinkBuilder;

    private readonly HoldingNameResolver _holdingNames;

    // Optional: a host can supply verified names for the exact listings being shown.
    private readonly IListedProductNameSource _productNameSource;
    private readonly IDisplayNameSource _displayNameSource;
    private readonly RankedSecurityDirectory _rankedSecurities;

    public InstitutionalHoldingsTools(
        InstitutionalHoldingRepository holdingRepository,
        InstitutionalHolderRepository holderRepository,
        EquityIssuerRepository commonStockRepository,
        StockSplitRepository stockSplitRepository,
        StockCombinedQuarterService combinedQuarterService,
        ErrorManager errorManager,
        ILogger<InstitutionalHoldingsTools> logger,
        HoldingsCorpusCoverage corpusCoverage = null,
        IMemoryCache memoryCache = null,
        InstitutionPortfolioSummaryProvider summaryProvider = null,
        MarketActivityShareRestater marketActivityShareRestater = null,
        HolderMixReader holderMixReader = null,
        IEnumerable<IHolderStrategyStatements> strategyStatements = null,
        HolderSignalsReader holderSignalsReader = null,
        HolderPositionFactsReader positionFactsReader = null,
        FundOwnershipReader fundOwnershipReader = null,
        HolderBeneficialOwnershipReader holderBeneficialOwnershipReader = null,
        IInstitutionLinkBuilder institutionLinkBuilder = null,
        IRetiredTickerSource retiredTickers = null,
        FundSeriesRepository fundSeriesRepository = null,
        QuarterFilersReader quarterFilers = null,
        IListedProductNameSource productNameSource = null,
        RankedSecurityDirectory rankedSecurities = null,
        IDisplayNameSource displayNameSource = null
    )
    {
        _holdingNames = new HoldingNameResolver(commonStockRepository, fundSeriesRepository);
        _productNameSource = productNameSource;
        _displayNameSource = displayNameSource;
        _rankedSecurities =
            rankedSecurities
            ?? new RankedSecurityDirectory(
                commonStockRepository,
                holdingRepository,
                fundSeriesRepository
            );
        _quarterFilers = quarterFilers ?? new QuarterFilersReader(holdingRepository);
        _retiredTickers = retiredTickers;
        _strategyStatements = strategyStatements?.FirstOrDefault();
        _holderSignalsReader = holderSignalsReader;
        _positionFactsReader = positionFactsReader;
        _fundOwnershipReader = fundOwnershipReader;
        _institutionLinkBuilder = institutionLinkBuilder;
        _holdingRepository = holdingRepository;
        _holderRepository = holderRepository;
        _commonStockRepository = commonStockRepository;
        _stockSplitRepository = stockSplitRepository;
        _combinedQuarterService = combinedQuarterService;
        _corpusCoverage = corpusCoverage ?? HoldingsCorpusCoverage.Default;
        _memoryCache = memoryCache ?? new MemoryCache(new MemoryCacheOptions());
        _marketActivityShareRestater =
            marketActivityShareRestater
            ?? new MarketActivityShareRestater(_commonStockRepository, _stockSplitRepository);
        _summaryProvider =
            summaryProvider
            ?? new InstitutionPortfolioSummaryProvider(_holdingRepository, _memoryCache);
        _holderMixReader =
            holderMixReader
            ?? new HolderMixReader(
                _holdingRepository,
                _holderRepository,
                _stockSplitRepository,
                _combinedQuarterService,
                _corpusCoverage
            );
        _holderBeneficialOwnershipReader =
            holderBeneficialOwnershipReader
            ?? new HolderBeneficialOwnershipReader(
                _holdingRepository,
                _commonStockRepository,
                _stockSplitRepository
            );
        _runner = new McpToolRunner(logger, errorManager.AsMcpErrorReporter());
    }

    [McpServerTool(Name = "GetTopHolders", Title = "Top Institutional Holders", ReadOnly = true)]
    [Description(
        "Get the top institutional holders of a stock or ETF listing from SEC 13F-HR filings, ranked by shares held, with position value, holder CIK and percentage of the common shares 13F filers hold outright (not of shares outstanding). Values normally use report-date closing prices, may fall back to filer values, and can be zero when unavailable. During the newest quarter's filing window, non-ETF primary stocks carry non-filers' prior-quarter positions, marked as carried and valued at their own quarter's close; ETF listings stay as filed. Put/call rows are not ownership and state no percentage. A prior holder whose book is withheld under SEC confidential treatment is named below the list, unranked. Each holder shows its entity type from regulatory records (Form ADV, SEC filer profile, 13D/13G, N-CEN), filtered by holderTypes, and its style band measured from its filed book, filtered by styles."
    )]
    public Task<string> GetTopHolders(
        [Description("Stock or ETF ticker (AAPL, VOO), or a US listing's ID")] string ticker,
        [Description(
            "Quarter end, YYYY-MM-DD (default latest, or a delisted company's last quarter on or before the delisting); an off-quarter date reads the nearest report on or before it"
        )]
            string reportDate = null,
        [Description("Rows to return (default 20; clamped to 1-500)")] int maxResults = 20,
        [Description("Rows to skip, for paging")] int offset = 0,
        [Description(HolderTypeParameter)] string[] holderTypes = null,
        [Description(StyleParameter)] string[] styles = null
    )
    {
        RetiredTickerMatch retired = null;
        return _runner.Execute(
            async () =>
            {
                // The answer is read first: the read sets retired.
                var answer = await Read();
                return retired.Lead(answer);
            },
            "GetTopHolders",
            $"ticker: {ticker}, reportDate: {reportDate}, offset: {offset}, holderTypes: {JoinTokens(holderTypes)}, styles: {JoinTokens(styles)}",
            lead: ListingIdLead.For(_commonStockRepository, ticker)
        );

        async Task<string> Read()
        {
            var (typeFilter, typeFilterError) = HolderBucketTokens.ParseEntityTypes(holderTypes);
            if (typeFilterError != null)
                return typeFilterError;
            var (styleFilter, styleFilterError) = HolderBucketTokens.ParseStyles(styles);
            if (styleFilterError != null)
                return styleFilterError;

            var (stock, readTicker, stockError) =
                await _commonStockRepository.ResolveByTickerForHistory(ticker);
            if (stockError != null)
            {
                retired = await _retiredTickers.AfterMiss(
                    _commonStockRepository,
                    ticker,
                    RetiredTickerRead.Company
                );
                if (retired?.Stock == null)
                    return McpToolExecutor.MarkTickerResolutionError(
                        ticker,
                        retired?.Refusal ?? stockError
                    );
                (stock, readTicker) = (retired.Stock, retired.ReadTicker);
            }
            var requested = ticker;
            ticker = UsListingId.Printed(ticker, readTicker);

            var listedTicker = SecondaryTickerPolicy.ResolveListedTicker(stock, readTicker);
            var exactListingScope = SecondaryTickerPolicy.RequiresExactListingScope(
                stock,
                listedTicker
            );
            var line = HoldingsLineScope.Bounding(
                await _retiredTickers.LineOf(_commonStockRepository, requested),
                listedTicker,
                exactListingScope
            );

            var reportDates = exactListingScope
                ? await _holdingRepository.Get13FReportDatesByListingSnapshotBacked(
                    stock,
                    listedTicker
                )
                : await _holdingRepository.Get13FReportDatesByStockSnapshotBacked(stock);
            reportDates = HoldingsLineScope.Dates(line, reportDates);
            if (reportDates.Count == 0)
            {
                AnswerOutcome.Mark(AnswerOutcome.NoData, listedTicker);
                return $"No institutional holdings data available for {ticker}.";
            }

            var (targetDate, dateNote, dateError) = string.IsNullOrWhiteSpace(reportDate)
                ? CurrentReportDate(stock, reportDates, line)
                : ResolveReportDateStrict(reportDate, reportDates);
            if (dateError != null)
                return dateError;

            // Combined carry-forward is filer-wide. It can stabilize an operating company's
            // primary stock but would merge sibling ETF series, so ETFs stay exact/as-filed.
            var isPrimaryListing = string.Equals(
                listedTicker,
                UsEquityDirectory.MainLine(stock).Ticker,
                StringComparison.OrdinalIgnoreCase
            );
            var anchor =
                isPrimaryListing && !exactListingScope
                    ? await _combinedQuarterService.Resolve(stock)
                    : null;
            // The combined view merges two quarters, so both must be the line's.
            if (line != null && anchor is { IsCombined: true } && !HoldsBoth(line, anchor))
                anchor = null;
            var presentCombined = anchor is { IsCombined: true } && targetDate == anchor.ReportDate;
            var allHoldings =
                presentCombined
                    ? _holdingRepository.GetCombinedQuarterByStockWithHolder(
                        stock,
                        anchor.ReportDate,
                        RequirePreviousReportDate(anchor)
                    )
                : exactListingScope
                    ? _holdingRepository.Get13FByListingWithHolder(stock, listedTicker, targetDate)
                : _holdingRepository.Get13FByStockWithHolder(stock, targetDate);
            // Materialise one compact projection. Exact-listing split factors can change
            // both rank and denominator, so a separate raw aggregate/page query would scan
            // the combined-quarter view twice and could rank a sibling class incorrectly.
            var holdings = await allHoldings
                .Where(h => h.ShareType == ShareType.Shares)
                .AsNoTracking()
                .Select(h => new TopHolderRow
                {
                    Id = h.Id,
                    InstitutionalHolderId = h.InstitutionalHolderId,
                    InstitutionName = h.InstitutionalHolder.Name,
                    Cik = h.InstitutionalHolder.Cik,
                    Shares = h.Shares,
                    Value = h.Value,
                    ReportDate = h.ReportDate,
                    ListedTicker = h.ListedTicker,
                    OptionType = h.OptionType,
                    ShareType = h.ShareType,
                })
                .ToListAsync();
            if (holdings.Count == 0)
            {
                AnswerOutcome.Mark(AnswerOutcome.NoData, listedTicker);
                return $"No institutional holdings found for {ticker} as of {FormatDate(targetDate)}.";
            }

            var splits = HoldingsLineScope.Splits(
                line,
                await _stockSplitRepository
                    .GetEffectiveByStock(stock.Id, DateOnly.FromDateTime(DateTime.UtcNow))
                    .ToListAsync()
            );
            foreach (var holding in holdings)
            {
                var listing = holding.ListedTicker ?? UsEquityDirectory.MainLine(stock).Ticker;
                holding.Shares = SplitAdjustment.AdjustShareCount(
                    holding.Shares,
                    holding.ReportDate,
                    ShareCountSplitScope.ForListedSeries(
                        splits,
                        UsEquityDirectory.MainLine(stock).Ticker,
                        listing
                    )
                );
            }

            // Named beside the list: their positions are undisclosed, neither sold nor ranked.
            var withheld = HoldingsLineScope.Withheld(
                line,
                targetDate,
                await HoldingsComparisonCoverage.WithheldFilers(
                    _holdingRepository,
                    stock,
                    targetDate,
                    splits,
                    exactListingScope ? listedTicker : null
                )
            );

            // Totals and percentages stay over every institution; a filter only selects rows.
            var totals = HeldShareTotals.Of(holdings, h => h.Shares, h => h.OptionType);
            var totalValue = holdings.Sum(h => h.Value);
            if (typeFilter != null)
            {
                await LoadEntityTypes(holdings);
                holdings = holdings
                    .Where(h => typeFilter.Contains(h.EntityType ?? HolderEntityType.Unknown))
                    .ToList();
            }
            // One measured quarter for every row, so the column compares like with like.
            var styleAsOf = await _holderRepository.GetLatestMetricsReportDate(targetDate);
            if (styleFilter != null && styleAsOf == null)
                return $"No quarter on or before {FormatDate(targetDate)} is measured, so no holder can match a style filter; {StyleMeasuredWhen}.";
            if (styleFilter != null)
            {
                await LoadStyleBands(holdings, styleAsOf);
                holdings = holdings
                    .Where(h => h.StyleBand is { } band && styleFilter.Contains(band))
                    .ToList();
            }
            var totalInstitutions = holdings
                .Select(h => h.InstitutionalHolderId)
                .Distinct()
                .Count();
            var totalRows = holdings.Count;
            maxResults = McpLimit.Clamp(maxResults);
            offset = McpLimit.ClampOffset(offset);
            holdings = holdings
                .OrderByDescending(h => h.Shares)
                .ThenBy(h => h.Id)
                .Skip(offset)
                .Take(maxResults)
                .ToList();
            if (holdings.Count == 0 && offset > 0)
                return $"No results at offset {offset} - only {totalRows} holding rows exist; lower offset.";
            var filterDescription = DescribeTopHolderFilters(typeFilter, styleFilter);
            if (holdings.Count == 0)
                return $"No institutional holders of {ticker}{(filterDescription == null ? "" : $" with {filterDescription}")} as of {FormatDate(targetDate)}.";
            if (typeFilter == null)
                await LoadEntityTypes(holdings);
            if (styleFilter == null)
                await LoadStyleBands(holdings, styleAsOf);

            var carriedFrom = presentCombined ? RequirePreviousReportDate(anchor) : (DateOnly?)null;
            var withheldCarried = presentCombined
                ? await HoldingsComparisonCoverage.WithheldHolderIds(
                    _holdingRepository,
                    targetDate,
                    holdings
                        .Where(h => h.ReportDate != targetDate)
                        .Select(h => h.InstitutionalHolderId)
                        .Distinct()
                        .ToList()
                )
                : null;
            var company = CompanyNameOf(stock.Id, stock.Name);
            var names = await McpDisplayNames.Resolve(
                _displayNameSource,
                holdings
                    .Select(h => HolderNameOf(h.Cik, h.InstitutionName))
                    .Concat(CompanyHeadingRequest(stock, ticker))
            );
            var companyName = names.Name(company);
            McpResultCapture.Record(
                new TopHoldersCapture(
                    stock,
                    listedTicker,
                    exactListingScope,
                    targetDate,
                    carriedFrom,
                    reportDates,
                    totalInstitutions,
                    totalRows,
                    offset,
                    totals.TotalShares,
                    totalValue,
                    totals.CallShares,
                    totals.PutShares,
                    filterDescription,
                    styleAsOf,
                    holdings
                        .Select(h =>
                            new TopHoldersCaptureRow(
                                h.Id,
                                h.InstitutionalHolderId,
                                names.Name(HolderNameOf(h.Cik, h.InstitutionName)),
                                h.Cik,
                                h.Shares,
                                h.Value,
                                totals.PercentOfOutright(h.Shares, h.OptionType),
                                h.ReportDate,
                                h.ListedTicker,
                                h.OptionType,
                                h.ShareType,
                                h.EntityType,
                                h.StyleBand,
                                IsCarried(h, carriedFrom),
                                IsCarried(h, carriedFrom)
                                    && withheldCarried != null
                                    && withheldCarried.Contains(h.InstitutionalHolderId)
                            )
                            {
                                FiledName = h.InstitutionName,
                            }
                        )
                        .ToList(),
                    carriedFrom == null ? withheld : []
                )
                {
                    CompanyName = companyName,
                }
            );

            var table = RenderAdjustedTopHoldersTable(
                stock,
                ticker,
                targetDate,
                totalInstitutions,
                totals,
                totalValue,
                holdings,
                totalRows,
                offset,
                JoinNotes(dateNote, presentCombined ? CombinedViewNote(targetDate, anchor) : null),
                filterDescription,
                styleAsOf,
                carriedFrom,
                withheld,
                withheldCarried,
                _institutionLinkBuilder,
                names,
                companyName
            );
            var advisedNote = await AdvisedFundsNote(
                stock,
                listedTicker,
                exactListingScope,
                targetDate,
                holdings,
                line
            );
            return advisedNote == null ? table : $"{table.TrimEnd()}\n\n{advisedNote}\n";
        }
    }

    // The total counts option rows at their underlying share count, so the line says how much of it
    // is held outright, the percent column's denominator, whenever an option row is in it.
    private static string OptionShareComposition(HeldShareTotals totals)
    {
        return totals.CallShares == 0 && totals.PutShares == 0
            ? null
            : $" ({McpFormat.WholeNumber(totals.OutrightShares)} shares held outright; the total also counts calls on {McpFormat.WholeNumber(totals.CallShares)} and puts on {McpFormat.WholeNumber(totals.PutShares)} underlying shares)";
    }

    // The registered funds inside the shown filers' positions, a floor: only series whose sole
    // investment adviser is the filer or reports through it, counted for the same quarter.
    private async Task<string> AdvisedFundsNote(
        EquityIssuer stock,
        string listedTicker,
        bool exactListing,
        DateOnly reportDate,
        List<TopHolderRow> holdings,
        NamedUsLine line
    )
    {
        if (_fundOwnershipReader == null)
            return null;
        var holderIds = holdings
            .Where(holding => holding.OptionType == null)
            .Select(holding => holding.InstitutionalHolderId)
            .Distinct()
            .ToList();
        var advised = await _fundOwnershipReader.ReadAdvisedFundShares(
            stock,
            listedTicker,
            exactListing,
            reportDate,
            holderIds,
            line: line
        );
        if (advised.Count == 0)
            return null;
        var names = holdings
            .GroupBy(holding => holding.InstitutionalHolderId)
            .ToDictionary(group => group.Key, group => group.First().InstitutionName);
        var parts = holderIds
            .Where(advised.ContainsKey)
            .Select(holderId =>
            {
                var funds = advised[holderId];
                var index =
                    funds.IndexFundShares > 0
                        ? $", at least {McpFormat.WholeNumber(funds.IndexFundShares)} in index funds and index ETFs"
                        : "";
                return $"{MarkdownTable.EscapeCell(names[holderId])}: at least {McpFormat.WholeNumber(funds.FundShares)} of its {McpFormat.WholeNumber(funds.HolderShares)} shares{index} ({McpFormat.WholeNumber(funds.SeriesCount)} series)";
            })
            .ToList();
        return $"Registered funds inside these 13F positions, {FormatDate(reportDate)} (a floor from Form NPORT-P, counting only series whose sole investment adviser is the filer or reports through it, capped at the 13F position): {string.Join("; ", parts)}.";
    }

    private static string DescribeTopHolderFilters(
        IReadOnlySet<HolderEntityType> typeFilter,
        IReadOnlySet<HolderStyleBand> styleFilter
    )
    {
        var parts = new List<string>();
        if (typeFilter != null)
            parts.Add($"holder type {HolderBucketTokens.Describe(typeFilter)}");
        if (styleFilter != null)
            parts.Add($"style {HolderBucketTokens.Describe(styleFilter)}");
        return parts.Count == 0 ? null : string.Join(" and ", parts);
    }

    // Stamps each row with its holder's style band in the measured quarter, null when the
    // holder was not measured then or no quarter is measured.
    private async Task LoadStyleBands(List<TopHolderRow> holdings, DateOnly? measuredQuarter)
    {
        if (measuredQuarter is not { } quarter)
            return;
        var bands = await _holderRepository.GetStyleBands(
            holdings.Select(h => h.InstitutionalHolderId).Distinct().ToList(),
            quarter
        );
        foreach (var holding in holdings)
            holding.StyleBand = bands.TryGetValue(holding.InstitutionalHolderId, out var band)
                ? band
                : null;
    }

    // Stamps each row with its holder's entity type, null when the holder is not yet profiled.
    private async Task LoadEntityTypes(List<TopHolderRow> holdings)
    {
        var entityTypes = await _holderRepository.GetEntityTypes(
            holdings.Select(h => h.InstitutionalHolderId).Distinct().ToList()
        );
        foreach (var holding in holdings)
            holding.EntityType = entityTypes.TryGetValue(
                holding.InstitutionalHolderId,
                out var entityType
            )
                ? entityType
                : null;
    }

    private static string JoinTokens(string[] tokens) =>
        tokens == null ? "" : string.Join(",", tokens);

    // Joins the optional per-call annotation lines (report-date substitution, combined view,
    // name-match diagnostics) into one block, dropping the nulls, so render sites can pass a
    // single nullable note.
    private static string JoinNotes(params string[] notes)
    {
        var present = notes.Where(n => !string.IsNullOrEmpty(n)).ToList();
        return present.Count == 0 ? null : string.Join("\n", present);
    }

    // The one wording every combined-view tool output carries, so agents and users always see
    // WHY the newest quarter is presented as a merge of two filing sets.
    private static string CombinedViewNote(DateOnly targetDate, StockQuarterAnchor anchor) =>
        CombinedViewNote(targetDate, RequirePreviousReportDate(anchor));

    private static string CombinedViewNote(DateOnly targetDate, DateOnly carriedFrom) =>
        $"Note: the {FormatDate(targetDate)} filing window is still open (13Fs are due 45 days "
        + $"after quarter end, or the next business day). Combined view: funds that have not "
        + $"filed yet carry their {FormatDate(carriedFrom)} positions.";

    // With no date asked, the stock's current quarter answers: a delisted company's is its last
    // quarter before the delisting, not a later filing from a filer still reporting it.
    private static (DateOnly Date, string Note, string Error) CurrentReportDate(
        EquityIssuer stock,
        IReadOnlyList<DateOnly> reportDates,
        NamedUsLine line
    )
    {
        // A named line's dates are already its own, whatever became of the company's main line.
        if (line != null)
        {
            var last = reportDates.Max();
            var ended = line.Listing.Active ? null : line.Listing.DelistedOn;
            return (last, DelistedNote(line.Listing.Ticker, ended, last), null);
        }
        var date = StockCombinedQuarterService.UpToDelisting(stock, reportDates).Max();
        return (
            date,
            DelistedNote(
                UsEquityDirectory.MainLine(stock).Ticker,
                StockCombinedQuarterService.UsDelistingDate(stock),
                date
            ),
            null
        );
    }

    private static bool HoldsBoth(NamedUsLine line, StockQuarterAnchor anchor) =>
        line.Days.HoldsAlone(anchor.ReportDate)
        && line.Days.HoldsAlone(RequirePreviousReportDate(anchor));

    private static string DelistedNote(string ticker, DateOnly? delistedOn, DateOnly targetDate) =>
        delistedOn is { } on
            ? $"Note: {ticker} was delisted on {FormatDate(on)}; showing "
                + $"{FormatDate(targetDate)}{(targetDate <= on ? ", its last 13F quarter before the delisting" : "")}. "
                + "Pass reportDate to read another quarter."
            : null;

    private static DateOnly RequirePreviousReportDate(StockQuarterAnchor anchor) =>
        anchor.PreviousReportDate
        ?? throw new InvalidOperationException(
            "A combined-quarter anchor must include its previous report date."
        );

    // Stable pure rendering seam retained for the culture/date/zero-denominator contracts.
    // The request path above uses exact-listing adjusted rows because sibling classes can
    // have different split factors; this adapter preserves the former single-factor shape.
    private static string RenderTopHoldersTable(
        EquityIssuer stock,
        string ticker,
        DateOnly targetDate,
        int totalInstitutions,
        long totalSharesAll,
        long totalValueAll,
        List<InstitutionalHolding> holdings,
        decimal shareFactor,
        string combinedNote
    )
    {
        var adjustedTotalShares = SplitAdjustment.AdjustShareCount(totalSharesAll, shareFactor);
        var adjustedRows = holdings
            .Select(h => new TopHolderRow
            {
                Id = h.Id,
                InstitutionalHolderId = h.InstitutionalHolderId,
                InstitutionName = h.InstitutionalHolder?.Name ?? "Unknown",
                Shares = SplitAdjustment.AdjustShareCount(h.Shares, shareFactor),
                Value = h.Value,
                ReportDate = h.ReportDate,
                ListedTicker = h.ListedTicker,
                OptionType = h.OptionType,
                ShareType = h.ShareType,
            })
            .ToList();
        return RenderAdjustedTopHoldersTable(
            stock,
            ticker,
            targetDate,
            totalInstitutions,
            new HeldShareTotals(adjustedTotalShares, 0, 0),
            totalValueAll,
            adjustedRows,
            adjustedRows.Count,
            0,
            combinedNote
        );
    }

    private static DisplayNameRequest HolderNameOf(string cik, string name) =>
        new DisplayNameRequest.InstitutionalHolder(cik, name);

    private static DisplayNameRequest CompanyNameOf(Guid id, string name) =>
        new DisplayNameRequest.Company(id, name);

    private static IEnumerable<DisplayNameRequest> CompanyHeadingRequest(
        EquityIssuer stock,
        string ticker
    ) =>
        SecondaryTickerPolicy.RequiresExactListingScope(stock, ticker)
            ? []
            : [CompanyNameOf(stock.Id, stock.Name)];

    private static string StockListingLabel(
        EquityIssuer stock,
        string ticker,
        string companyName = null
    ) =>
        SecondaryTickerPolicy.RequiresExactListingScope(stock, ticker)
            ? ticker
            : $"{companyName ?? stock.Name} ({ticker})";

    private async Task<string> ResolveCompanyHeading(EquityIssuer stock, string ticker)
    {
        var names = await McpDisplayNames.Resolve(
            _displayNameSource,
            CompanyHeadingRequest(stock, ticker)
        );
        return names.Name(CompanyNameOf(stock.Id, stock.Name));
    }

    private async Task<string> ResolveHolderHeading(InstitutionalHolder holder)
    {
        var request = HolderNameOf(holder.Cik, holder.Name);
        var names = await McpDisplayNames.Resolve(_displayNameSource, [request]);
        return names.Name(request);
    }

    private static string RenderAdjustedTopHoldersTable(
        EquityIssuer stock,
        string ticker,
        DateOnly targetDate,
        int totalInstitutions,
        HeldShareTotals totals,
        long totalValueAll,
        List<TopHolderRow> holdings,
        int totalRows,
        int offset,
        string combinedNote,
        string filterDescription = null,
        DateOnly? styleAsOf = null,
        DateOnly? carriedFrom = null,
        IReadOnlyList<Equibles.Holdings.BusinessLogic.Models.HoldingsExcludedFiler> withheld = null,
        IReadOnlySet<Guid> withheldCarried = null,
        IInstitutionLinkBuilder institutionLinkBuilder = null,
        McpDisplayNames names = null,
        string companyName = null
    )
    {
        IReadOnlySet<Guid> withheldIds = withheldCarried ?? new HashSet<Guid>();
        var first = holdings.Count == 0 ? 0 : offset + 1;
        var last = offset + holdings.Count;
        var subtitle =
            filterDescription == null
                ? $"Showing rows {first}-{last} of {totalRows} across {totalInstitutions} institutions. Total: "
                : $"Showing rows {first}-{last} of {totalRows} from {filterDescription}, across {totalInstitutions} institutions. All institutions: ";
        subtitle +=
            $"{McpFormat.WholeNumber(totals.TotalShares)} shares, "
            + $"${FormatMillions(totalValueAll)}M value{OptionShareComposition(totals)}";
        if (combinedNote != null)
            subtitle = $"{subtitle}\n{combinedNote}";
        var links = holdings
            .Select(h => institutionLinkBuilder?.BuildInstitutionUrl(h.Cik, h.InstitutionName))
            .ToList();
        var withPage = links.Any(url => !string.IsNullOrEmpty(url));
        var result = MarkdownTable.Start(
            $"Top institutional holders of {StockListingLabel(stock, ticker, companyName)} as of {FormatDate(targetDate)}:",
            subtitle,
            "| # | Institution | CIK | Type | Shares | Value ($M) | % of common shares held by 13F filers | Holder Type | Style |"
                + (withPage ? " Page |" : ""),
            "|---|------------|-----|------|--------|-----------|-----------|-------------|-------|"
                + (withPage ? "------|" : "")
        );

        result.AppendNumberedRows(
            holdings,
            (rank, h) =>
            {
                var pct = totals.PercentOfOutright(h.Shares, h.OptionType);
                // A sibling-class row is a DIFFERENT security of the same issuer; the class
                // qualifies the type in place so single-class stocks pay no extra column.
                var positionType =
                    h.ListedTicker == null
                        ? PositionType(h.OptionType, h.ShareType)
                        : $"{PositionType(h.OptionType, h.ShareType)} ({h.ListedTicker})";
                // The combined view prices a carried row at its own quarter's close, so the row
                // says which quarter it is; unmarked, it reads as a position filed for targetDate.
                // A carried row of a filer that reported and withheld its book is not "not yet filed".
                var name = names?.Name(HolderNameOf(h.Cik, h.InstitutionName)) ?? h.InstitutionName;
                var cell = name == h.InstitutionName ? name : MarkdownTable.EscapeCell(name);
                var institution =
                    !IsCarried(h, carriedFrom) ? cell
                    : withheldIds.Contains(h.InstitutionalHolderId) ? $"{cell} \u2020"
                    : $"{cell} \\*";
                return $"| {offset + rank} | {institution} | "
                    + $"{MarkdownTable.EscapeCell(h.Cik, "—")} | "
                    + $"{positionType} | "
                    + $"{McpFormat.WholeNumber(h.Shares)} | "
                    + $"{FormatMillions(h.Value)} | "
                    + $"{(pct is { } share ? McpFormat.Invariant(share, "F2") + "%" : "—")} | "
                    + $"{HolderBucketTokens.Label(h.EntityType)} | "
                    + $"{HolderBucketTokens.StyleLabel(h.StyleBand)} |"
                    + (withPage ? $" {MarkdownTable.EscapeCell(links[rank - 1], "—")} |" : "");
            }
        );

        result.AppendLine();
        if (
            carriedFrom is { } withheldFrom
            && holdings.Any(h =>
                IsCarried(h, carriedFrom) && withheldIds.Contains(h.InstitutionalHolderId)
            )
        )
            result.AppendLine(
                $"\u2020 Withheld under confidential treatment: the filer reported {FormatDate(targetDate)} and its positions are not public yet. The row is its {FormatDate(withheldFrom)} position, the last it disclosed."
            );
        else if (withheld is { Count: > 0 } && carriedFrom == null)
        {
            result.AppendLine(
                $"Withheld under confidential treatment (the filer reported {FormatDate(targetDate)} and its positions are not public yet, usually for about a year; they are not sold, not ranked above and not in the totals):"
            );
            foreach (var filer in withheld)
            {
                var filerPage = institutionLinkBuilder?.BuildInstitutionUrl(filer.Cik, filer.Name);
                var pagePart = string.IsNullOrEmpty(filerPage) ? "" : $" Page: {filerPage}.";
                result.AppendLine(
                    $"- {filer.Name ?? "Unknown filer"} (CIK {filer.Cik ?? "unknown"}) last reported {McpFormat.WholeNumber(filer.Shares)} shares for {FormatDate(filer.DisclosedFor ?? HoldingsCorpusCoverage.PreviousQuarterEnd(targetDate))}.{pagePart}"
                );
            }
        }
        if (
            carriedFrom is { } carried
            && holdings.Any(h =>
                IsCarried(h, carriedFrom) && !withheldIds.Contains(h.InstitutionalHolderId)
            )
        )
            result.AppendLine(
                $"\\* Carried, not yet filed for the newest quarter: the row is the filer's {FormatDate(carried)} position, valued at that quarter's close. The total value above adds carried rows at the {FormatDate(carried)} close to filed rows at the {FormatDate(targetDate)} close."
            );
        result.AppendLine(
            "_% of common shares held by 13F filers = the row's common shares over all common shares 13F filers hold outright in the stock, not over shares outstanding. Shares underlying put and call rows are in neither side, so an option row states no percentage._"
        );
        result.AppendLine(HolderTypeNote("Holder Type"));
        result.AppendLine(StyleNote(styleAsOf, targetDate));
        result.AppendLine(
            "_Type: Common = shares held outright; Principal = a principal-denominated security. Put/Call = an option position reported at the "
                + "underlying's notional value. A PUT IS A BEARISH POSITION, so a large put line is a "
                + "holder betting against this stock, not accumulating it._"
        );

        var pagingNote = McpOutput.PagedTruncationNote(holdings.Count, totalRows, offset);
        if (pagingNote.Length > 0)
        {
            result.AppendLine();
            result.AppendLine(pagingNote);
        }

        return result.ToString();
    }

    private static bool IsCarried(TopHolderRow row, DateOnly? carriedFrom) =>
        carriedFrom is { } previous && row.ReportDate == previous;

    private sealed class TopHolderRow
    {
        public Guid Id { get; set; }
        public Guid InstitutionalHolderId { get; set; }
        public string InstitutionName { get; set; }
        public string Cik { get; set; }
        public long Shares { get; set; }
        public long Value { get; set; }
        public DateOnly ReportDate { get; set; }
        public string ListedTicker { get; set; }
        public OptionType? OptionType { get; set; }
        public ShareType ShareType { get; set; }
        public HolderEntityType? EntityType { get; set; }
        public HolderStyleBand? StyleBand { get; set; }
    }

    private static string StyleNote(DateOnly? styleAsOf, DateOnly targetDate) =>
        styleAsOf is { } asOf
            ? $"_Style is each holder's band measured from its filed 13F book for {FormatDate(asOf)}{(asOf == targetDate ? "" : ", the newest measured quarter")}, never the firm's own description; GetInstitutionStyleHistory shows the measurements, and a dash means not measured that quarter._"
            : $"_Style: no quarter on or before {FormatDate(targetDate)} is measured; {StyleMeasuredWhen}._";

    [McpServerTool(
        Name = "GetInstitutionalOwnershipHistory",
        Title = "Institutional Ownership History",
        ReadOnly = true
    )]
    [Description(
        "Get the historical trend of institutional (13F) ownership for a stock or ETF listing by quarter: total shares, position value and filer count. Totals count common-share positions only, not put, call or principal rows; the filer count includes every 13F filer reporting any position, options included. The total share change covers all filers; the like-for-like change covers only filers with a 13F in both quarters. Each quarter notes the filers and shares it excluded and names prior holders under SEC confidential treatment, so missing filings and identity changes are not trades. Values normally use report-date closing prices, may fall back to filer values, and can include zero when unavailable. While the newest quarter's filing window is open, non-ETF primary stocks use a provisional combined view; ETF listings stay as filed."
    )]
    public Task<string> GetInstitutionalOwnershipHistory(
        [Description("Stock or ETF ticker (AAPL, VOO), or a US listing's ID")] string ticker,
        [Description("Quarters to return (default 8; clamped to 1-500)")] int maxPeriods = 8
    )
    {
        RetiredTickerMatch retired = null;
        return _runner.Execute(
            async () =>
            {
                // The answer is read first: the read sets retired.
                var answer = await Read();
                return retired.Lead(answer);
            },
            "GetInstitutionalOwnershipHistory",
            $"ticker: {ticker}",
            lead: ListingIdLead.For(_commonStockRepository, ticker)
        );

        async Task<string> Read()
        {
            var (stock, readTicker, stockError) =
                await _commonStockRepository.ResolveByTickerForHistory(ticker);
            if (stockError != null)
            {
                retired = await _retiredTickers.AfterMiss(
                    _commonStockRepository,
                    ticker,
                    RetiredTickerRead.Company
                );
                if (retired?.Stock == null)
                    return McpToolExecutor.MarkTickerResolutionError(
                        ticker,
                        retired?.Refusal ?? stockError
                    );
                (stock, readTicker) = (retired.Stock, retired.ReadTicker);
            }
            var requested = ticker;
            ticker = UsListingId.Printed(ticker, readTicker);

            var listedTicker = SecondaryTickerPolicy.ResolveListedTicker(stock, readTicker);
            var exactListingScope = SecondaryTickerPolicy.RequiresExactListingScope(
                stock,
                listedTicker
            );
            var line = HoldingsLineScope.Bounding(
                await _retiredTickers.LineOf(_commonStockRepository, requested),
                listedTicker,
                exactListingScope
            );

            var activity = exactListingScope
                ? await _holdingRepository.GetListingActivityHistory(stock, listedTicker)
                : await _holdingRepository.GetStockActivitySnapshotsByStockSnapshotBacked(stock);
            if (line != null)
                activity = activity.Where(row => line.Days.HoldsAlone(row.ReportDate)).ToList();
            if (activity.All(row => row.CurrentFilerCount <= 0))
            {
                AnswerOutcome.Mark(AnswerOutcome.NoData, listedTicker);
                return $"No institutional holdings history available for {ticker}.";
            }

            var isPrimaryListing = string.Equals(
                listedTicker,
                UsEquityDirectory.MainLine(stock).Ticker,
                StringComparison.OrdinalIgnoreCase
            );
            var anchor =
                isPrimaryListing && !exactListingScope
                    ? await _combinedQuarterService.Resolve(stock)
                    : null;
            // The combined view merges two quarters, so both must be the line's.
            if (line != null && anchor is { IsCombined: true } && !HoldsBoth(line, anchor))
                anchor = null;
            if (anchor is { IsCombined: true })
            {
                var combined = await _holdingRepository.GetCombinedStockActivitySnapshotBacked(
                    stock,
                    anchor.ReportDate,
                    RequirePreviousReportDate(anchor)
                );
                if (combined == null)
                {
                    throw new InvalidOperationException(
                        $"Combined holdings activity is unavailable for {UsEquityDirectory.MainLine(stock).Ticker} on {anchor.ReportDate:yyyy-MM-dd}."
                    );
                }

                var index = activity.FindIndex(row => row.ReportDate == anchor.ReportDate);
                if (index >= 0)
                    activity[index] = combined;
                else
                    activity.Add(combined);
            }

            var selected = activity
                .Where(row => row.CurrentFilerCount > 0)
                .OrderByDescending(row => row.ReportDate)
                .Take(McpLimit.Clamp(maxPeriods))
                .OrderBy(row => row.ReportDate)
                .ToList();
            await _marketActivityShareRestater.RestateStockActivity(stock, selected, line: line);
            var splits = await _marketActivityShareRestater.EffectiveSplits(stock, line: line);
            var coverage = await HoldingsComparisonCoverage.History(
                _holdingRepository,
                stock,
                selected.Select(row => row.ReportDate).ToList(),
                splits,
                exactListingScope ? listedTicker : null,
                anchor is { IsCombined: true } ? anchor.ReportDate : null,
                readFilers: _quarterFilers.Read
            );
            var withheld = await HoldingsComparisonCoverage.WithheldFilersByQuarter(
                _holdingRepository,
                stock,
                selected
                    .Select(row => row.ReportDate)
                    // The combined row carries a withheld filer like any filer yet to file.
                    .Where(date => anchor is not { IsCombined: true } || date != anchor.ReportDate)
                    .ToList(),
                splits,
                exactListingScope ? listedTicker : null
            );
            if (line != null)
                withheld = withheld
                    .Select(quarter =>
                        (
                            quarter.Key,
                            Filers: HoldingsLineScope.Withheld(line, quarter.Key, quarter.Value)
                        )
                    )
                    .Where(quarter => quarter.Filers.Count > 0)
                    .ToDictionary(quarter => quarter.Key, quarter => quarter.Filers);
            return RenderOwnershipHistoryWithLinks(
                stock,
                ticker,
                selected,
                anchor,
                coverage,
                withheld,
                _institutionLinkBuilder,
                await ResolveCompanyHeading(stock, ticker)
            );
        }
    }

    // Names, per quarter, the holders whose 13F withholds its positions under
    // confidential treatment: the position is undisclosed, so it is neither a sale nor in the total.
    private static void AppendConfidentialFilers(
        StringBuilder result,
        IReadOnlyDictionary<
            DateOnly,
            IReadOnlyList<Equibles.Holdings.BusinessLogic.Models.HoldingsExcludedFiler>
        > withheld,
        IInstitutionLinkBuilder institutionLinkBuilder = null
    )
    {
        if (withheld.Count == 0)
            return;
        result.AppendLine();
        result.AppendLine(
            "Confidential treatment (the filer reported the quarter and withheld its positions; they are not sold and not in that quarter's totals until disclosed, usually about a year later):"
        );
        foreach (var quarter in withheld.OrderBy(entry => entry.Key))
        foreach (var filer in quarter.Value)
        {
            var filerPage = institutionLinkBuilder?.BuildInstitutionUrl(filer.Cik, filer.Name);
            var pagePart = string.IsNullOrEmpty(filerPage) ? "" : $" Page: {filerPage}.";
            result.AppendLine(
                $"- {FormatDate(quarter.Key)}: {filer.Name ?? "Unknown filer"} (CIK {filer.Cik ?? "unknown"}) last reported {McpFormat.WholeNumber(filer.Shares)} shares for {FormatDate(filer.DisclosedFor ?? HoldingsCorpusCoverage.PreviousQuarterEnd(quarter.Key))}.{pagePart}"
            );
        }
    }

    private static string RenderOwnershipHistory(
        EquityIssuer stock,
        string ticker,
        IReadOnlyList<StockQuarterlyActivity> activity,
        StockQuarterAnchor anchor,
        IReadOnlyDictionary<
            DateOnly,
            Equibles.Holdings.BusinessLogic.Models.HoldingsComparisonStatus
        > coverage,
        IReadOnlyDictionary<
            DateOnly,
            IReadOnlyList<Equibles.Holdings.BusinessLogic.Models.HoldingsExcludedFiler>
        > withheld
    ) => RenderOwnershipHistoryWithLinks(stock, ticker, activity, anchor, coverage, withheld, null);

    private static string RenderOwnershipHistoryWithLinks(
        EquityIssuer stock,
        string ticker,
        IReadOnlyList<StockQuarterlyActivity> activity,
        StockQuarterAnchor anchor,
        IReadOnlyDictionary<
            DateOnly,
            Equibles.Holdings.BusinessLogic.Models.HoldingsComparisonStatus
        > coverage,
        IReadOnlyDictionary<
            DateOnly,
            IReadOnlyList<Equibles.Holdings.BusinessLogic.Models.HoldingsExcludedFiler>
        > withheld,
        IInstitutionLinkBuilder institutionLinkBuilder,
        string companyName = null
    )
    {
        var result = MarkdownTable.Start(
            $"Institutional ownership history for {StockListingLabel(stock, ticker, companyName)}:",
            "| Report Date | Institutions | Total Shares | Total Value ($M) | Total share chg (all filers, vs prior quarter) | Like-for-like chg (filers in both quarters) |",
            "|------------|-------------|-------------|-----------------|--------|--------|"
        );

        var combinedRowShown = false;
        StockQuarterlyActivity previousRow = null;
        foreach (var row in activity)
        {
            var totalChange =
                previousRow == null ? "—"
                : previousRow.ReportDate
                != HoldingsCorpusCoverage.PreviousQuarterEnd(row.ReportDate)
                    ? "unavailable (gap)"
                : FormatShareChange(row.CurrentShares, previousRow.CurrentShares);
            previousRow = row;
            var isCombinedRow =
                anchor is { IsCombined: true } && row.ReportDate == anchor.ReportDate;
            combinedRowShown |= isCombinedRow;
            var comparison = coverage.GetValueOrDefault(row.ReportDate);
            var change = comparison switch
            {
                null => "—",
                { ConsecutiveQuarters: false } => "unavailable (gap)",
                _ => comparison.LikeForLike is (var current, var previous)
                    ? FormatShareChange(current, previous)
                    : "—",
            };

            result.AppendLine(
                $"| {FormatDate(row.ReportDate)}{(isCombinedRow ? " \\*" : "")} | {McpFormat.WholeNumber(row.CurrentFilerCount)} | {McpFormat.WholeNumber(row.CurrentShares)} | {FormatMillions(row.CurrentValue)} | {totalChange} | {change} |"
            );
        }

        foreach (
            var comparison in coverage.Values.Where(c => c.Note != null).OrderBy(c => c.ReportDate)
        )
            result.AppendLine($"{FormatDate(comparison.ReportDate)}: {comparison.Note}");

        AppendConfidentialFilers(result, withheld, institutionLinkBuilder);

        if (combinedRowShown)
        {
            result.AppendLine();
            result.AppendLine($"\\* {CombinedViewNote(anchor.ReportDate, anchor)}");
        }

        result.AppendLine();
        result.AppendLine(
            "_Total share chg is the change in the Total Shares column, so it also moves when a filer appears in only one of the quarters. Like-for-like chg is the change in split-adjusted shares across filers with an observed 13F in both quarters. Filers missing a 13F on one side (late or confidential filings, first filings, identity changes) are excluded from it as noted, because a missing filing is not a trade._"
        );
        result.AppendLine(
            "_Total Shares and Total Value count common-share positions only. Put, call and principal-denominated rows are left out of both: they state the shares under an option or a debt amount, not shares held._"
        );
        result.AppendLine(
            "_The Institutions column counts every 13F filer reporting any position in the issuer, including filers holding only options on it, so it can exceed the number of filers holding the listing's shares._"
        );
        result.AppendLine(PublishedValueCaveat);

        return result.ToString();
    }

    // Quarter-over-quarter share change. The three-section format is load-bearing: a negative
    // change that rounds to zero re-formats through the zero section as "0.0", where the
    // two-section "+0.0;-0.0" form emitted the garbled "-+0.0" (negative-zero double keeps its
    // sign when re-formatted through the positive section) — which hit almost every combined
    // current-quarter row, whose carried-forward share change is near-zero by construction.
    private static string FormatShareChange(long totalShares, long previousShares) =>
        previousShares > 0
            ? $"{McpFormat.Invariant((double)(totalShares - previousShares) / previousShares * 100, "+0.0;-0.0;0.0")}%"
            : "—";

    [McpServerTool(Name = "GetHolderMix", Title = "13F Holder Mix", ReadOnly = true)]
    [Description(
        "Who holds a stock or ETF listing, by kind of 13F filer, quarter by quarter: each bucket's share of 13F common shares, its like-for-like change, and new and exited filers. Split by holder type (regulatory records, never names), measured style, turnover, horizon, 13F book size, client base, private funds or location. Also gives the active holders' like-for-like change, which leaves index-like books out. The fundtype dimension instead splits registered funds' N-PORT positions by N-CEN fund type (index funds, index ETFs, active ETFs, active funds, unclassified) as a share of shares outstanding; fund positions sit inside their advisers' 13F reports, so never add them to 13F totals."
    )]
    public Task<string> GetHolderMix(
        [Description("Stock or ETF ticker (NVDA, VOO), or a US listing's ID")] string ticker,
        [Description(
            "Split holders by: type (holder type, default), style, turnover, horizon, aum (13F book size), client (client base), pf (private funds), country (filer location) or fundtype (registered funds by N-CEN fund type, from N-PORT)"
        )]
            string dimension = "type",
        [Description("Quarters to show, newest last (default 4; clamped to 1-12)")]
            int maxPeriods = HolderMixReader.DefaultPeriods
    )
    {
        RetiredTickerMatch retired = null;
        return _runner.Execute(
            async () =>
            {
                // The answer is read first: the read sets retired.
                var answer = await Read();
                return retired.Lead(answer);
            },
            "GetHolderMix",
            $"ticker: {ticker}, dimension: {dimension}, maxPeriods: {maxPeriods}",
            lead: ListingIdLead.For(_commonStockRepository, ticker)
        );

        async Task<string> Read()
        {
            var (parsed, fundType, dimensionError) = HolderBucketTokens.ParseHolderMixDimension(
                dimension
            );
            if (dimensionError != null)
                return dimensionError;
            var mixDimension = parsed ?? HolderMixDimension.EntityType;

            var (stock, readTicker, stockError) =
                await _commonStockRepository.ResolveByTickerForHistory(ticker);
            if (stockError != null)
            {
                retired = await _retiredTickers.AfterMiss(
                    _commonStockRepository,
                    ticker,
                    RetiredTickerRead.Company
                );
                if (retired?.Stock == null)
                    return McpToolExecutor.MarkTickerResolutionError(
                        ticker,
                        retired?.Refusal ?? stockError
                    );
                (stock, readTicker) = (retired.Stock, retired.ReadTicker);
            }
            var requested = ticker;
            ticker = UsListingId.Printed(ticker, readTicker);
            var line = await _retiredTickers.LineOf(_commonStockRepository, requested);
            if (fundType)
            {
                if (_fundOwnershipReader == null)
                    return "Registered-fund ownership by fund type is not available on this server.";
                var funds = await _fundOwnershipReader.ReadRecent(
                    stock,
                    readTicker,
                    maxPeriods,
                    line: line
                );
                return funds.Unavailable ?? RenderFundOwnership(stock, ticker, funds);
            }
            var history = await _holderMixReader.ReadRecent(
                stock,
                readTicker,
                maxPeriods,
                line: line
            );
            return history.Unavailable
                ?? RenderHolderMix(stock, ticker, mixDimension, history, await ResolveCompanyHeading(stock, ticker));
        }
    }

    private static string RenderHolderMix(
        EquityIssuer stock,
        string ticker,
        HolderMixDimension dimension,
        HolderMixHistory history,
        string companyName = null
    )
    {
        var quarters = history.Quarters;
        var latest = quarters[^1];
        var buckets = quarters
            .SelectMany(quarter => quarter.Dimensions[dimension])
            .Select(bucket => (bucket.Token, bucket.Label))
            .Distinct()
            .ToList();
        // Keep the latest quarter's bucket order, then any bucket only an earlier quarter has.
        var order = latest
            .Dimensions[dimension]
            .Select((bucket, index) => (bucket.Token, index))
            .ToDictionary(entry => entry.Token, entry => entry.index);
        buckets = buckets
            .OrderBy(bucket => order.GetValueOrDefault(bucket.Token, int.MaxValue))
            .ToList();

        string Column(HolderMixQuarter quarter) =>
            $"{FormatDate(quarter.ReportDate)}{(quarter.IsCombined ? " \\*" : "")}";
        var header =
            $"| {HolderBucketTokens.Label(dimension)} | {string.Join(" | ", quarters.Select(Column))} | Chg (like-for-like) | New | Exited | Filers |";
        var separator = $"|---|{string.Join("|", quarters.Select(_ => "---"))}|---|---|---|---|";
        var result = MarkdownTable.Start(
            $"Holder mix of {StockListingLabel(stock, ticker, companyName)} by {HolderBucketTokens.Label(dimension).ToLowerInvariant()}: each bucket's share of 13F common shares",
            header,
            separator
        );

        string Share(HolderMixQuarter quarter, string token)
        {
            var bucket = quarter.Dimensions[dimension].FirstOrDefault(b => b.Token == token);
            return quarter.Total.Shares > 0
                ? $"{FormatPercent((double)(bucket?.Shares ?? 0) / quarter.Total.Shares * 100)}%"
                : "—";
        }
        string Row(string label, Func<HolderMixQuarter, string> share, HolderMixBucket current) =>
            $"| {MarkdownTable.EscapeCell(label, "—")} | {string.Join(" | ", quarters.Select(share))} | {LikeForLikeChange(current)} | {McpFormat.WholeNumber(current?.NewFilers ?? 0)} | {McpFormat.WholeNumber(current?.ExitedFilers ?? 0)} | {McpFormat.WholeNumber(current?.Filers ?? 0)} |";

        foreach (var (token, label) in buckets)
            result.AppendLine(
                Row(
                    label,
                    quarter => Share(quarter, token),
                    latest.Dimensions[dimension].FirstOrDefault(bucket => bucket.Token == token)
                )
            );
        result.AppendLine(
            Row(
                latest.Total.Label,
                quarter => quarter.Total.Shares > 0 ? "100.0%" : "—",
                latest.Total
            )
        );

        result.AppendLine();
        result.AppendLine(
            $"{FormatDate(latest.ReportDate)}: {McpFormat.WholeNumber(latest.Total.Shares)} common shares worth ${FormatMillions(latest.Total.Value)}M across {McpFormat.WholeNumber(latest.Total.Filers)} filers; options are left out of the mix (calls on {McpFormat.WholeNumber(latest.Total.CallShares)} and puts on {McpFormat.WholeNumber(latest.Total.PutShares)} underlying shares)."
        );
        result.AppendLine(PublishedValueCaveat);
        var active = ActiveChange(latest);
        if (active != null)
            result.AppendLine(active);

        if (
            dimension
            is HolderMixDimension.Style
                or HolderMixDimension.Turnover
                or HolderMixDimension.Horizon
                or HolderMixDimension.BookSize
        )
            result.AppendLine(
                "Measured quarter per column: "
                    + string.Join(
                        ", ",
                        quarters.Select(quarter =>
                            $"{FormatDate(quarter.ReportDate)} reads {(quarter.MeasuredQuarter is { } measured ? FormatDate(measured) : "none")}"
                        )
                    )
                    + "."
            );

        // Only the latest quarter's change is shown, so only its exclusions are noted.
        var notes = new List<string>();
        if (latest.Comparison?.Note is { } note)
            notes.Add(note);
        if (latest.Total.ExcludedCurrentShares > 0 || latest.Total.ExcludedPreviousShares > 0)
            notes.Add(
                $"Common shares left out of the change: {McpFormat.WholeNumber(latest.Total.ExcludedCurrentShares)} this quarter, {McpFormat.WholeNumber(latest.Total.ExcludedPreviousShares)} the quarter before."
            );
        if (notes.Count > 0)
            result.AppendLine($"{FormatDate(latest.ReportDate)}: {string.Join(" ", notes)}");

        if (history.CarriedFrom is { } carriedFrom)
        {
            result.AppendLine();
            result.AppendLine($"\\* {CombinedViewNote(latest.ReportDate, carriedFrom)}");
        }

        result.AppendLine();
        result.AppendLine(
            $"_Shares are 13F common shares restated to today's split basis; options and principal amounts are left out. The change compares only filers with an observed 13F in both quarters and keeps each filer in its bucket of the later quarter on both sides; a filer that continues under a new CIK is compared through its successor. Holder type is each filer's current regulatory profile, never its name; client base and private funds come from the Form ADV roster current at the column's quarter end (rosters from December 2019, so an earlier column reads Unknown); style, turnover, horizon and book size are measured from each filer's 13F book in the newest measured quarter on or before the column, and Not measured means none was. Other dimensions: {HolderBucketTokens.HolderMixDimensionTokenList}._"
        );
        return result.ToString();
    }

    private static string RenderFundOwnership(
        EquityIssuer stock,
        string ticker,
        FundOwnershipHistory history
    )
    {
        var quarters = history.Quarters;
        var latest = history.Latest;
        if (quarters.All(quarter => quarter.Total.SeriesCount == 0))
            return $"No registered fund reported a share position in {ticker} on its Form NPORT-P in the computed quarters ({FormatDate(quarters[0].ReportDate)} to {FormatDate(latest.ReportDate)}).";
        var previous = quarters.Count > 1 ? quarters[^2] : null;
        var percent = quarters.All(quarter => quarter.Total.PercentOfOutstanding != null);

        string Cell(FundOwnershipBucketShare share) =>
            percent
                ? $"{McpFormat.Invariant(share.PercentOfOutstanding.Value, "F2")}%"
                : McpFormat.WholeNumber(share.Shares);
        // A quarter whose later split could not be attributed keeps its own quarter-end basis, so
        // a change across it would show the split as a fund buy or sale.
        var changeAcrossSplitBases =
            previous != null && (latest.SplitUnresolved || previous.SplitUnresolved);
        string Change(FundOwnershipBucketShare current, FundOwnershipBucketShare before) =>
            changeAcrossSplitBases ? "—"
            : before is { Shares: > 0 } ? FormatShareChange(current.Shares, before.Shares)
            : current.Shares > 0 && before != null ? "new"
            : "—";
        string Dates(FundOwnershipBucketShare share) =>
            share.OldestReportPeriod is { } oldest && share.NewestReportPeriod is { } newest
                ? oldest == newest
                    ? FormatDate(newest)
                    : $"{FormatDate(oldest)} to {FormatDate(newest)}"
                : "—";

        var header =
            $"| Fund type | {string.Join(" | ", quarters.Select(quarter => FormatDate(quarter.ReportDate)))} | Chg (QoQ) | Series | Report dates |";
        var separator = $"|---|{string.Join("|", quarters.Select(_ => "---"))}|---|---|---|";
        var result = MarkdownTable.Start(
            $"Registered-fund ownership of {StockListingLabel(stock, ticker)} by N-CEN fund type: each bucket's shares {(percent ? "as % of shares outstanding" : $"as share counts ({history.PercentUnavailable ?? "a split after a quarter end could not be attributed"})")}",
            header,
            separator
        );
        string Row(string label, Func<FundOwnershipQuarter, FundOwnershipBucketShare> pick) =>
            $"| {label} | {string.Join(" | ", quarters.Select(quarter => Cell(pick(quarter))))} | {Change(pick(latest), previous == null ? null : pick(previous))} | {McpFormat.WholeNumber(pick(latest).SeriesCount)} | {Dates(pick(latest))} |";
        foreach (var bucket in FundOwnershipBuckets.Ordered)
            result.AppendLine(Row(bucket.Label, quarter => quarter.Bucket(bucket.Value)));
        result.AppendLine(Row(latest.Total.Label, quarter => quarter.Total));

        result.AppendLine();
        var indexPart = latest.IndexPercentOfOutstanding is { } indexPercent
            ? $"; index funds and index ETFs hold {McpFormat.Invariant(indexPercent, "F2")}% of shares outstanding"
            : "";
        result.AppendLine(
            $"{FormatDate(latest.ReportDate)}: {McpFormat.WholeNumber(latest.Total.Shares)} shares worth ${FormatMillions(latest.Total.Value)}M as filed, across {McpFormat.WholeNumber(latest.Total.SeriesCount)} series{indexPart}."
        );
        var unclassified = latest.Bucket(FundOwnershipBucket.Unclassified);
        if (unclassified.Shares > 0 && latest.Total.Shares > 0)
            result.AppendLine(
                $"Unclassified holds {FormatPercent((double)unclassified.Shares / latest.Total.Shares * 100)}% of these fund shares: series with no Form N-CEN fund report on or before the quarter end, such as unit investment trusts (their N-CEN reports no fund type) and new series before their first N-CEN."
            );
        if (changeAcrossSplitBases)
            result.AppendLine(
                "Chg (QoQ) is not shown: the two latest quarters may not be on the same split basis."
            );
        if (quarters.Any(quarter => quarter.SplitUnresolved))
            result.AppendLine(
                "A split after a quarter end could not be attributed to this listing, so share counts stay on that quarter end's basis and no percentage of shares outstanding is given."
            );
        if (latest.Total.SplitUnresolvedShares > 0)
            result.AppendLine(
                $"{McpFormat.WholeNumber(latest.Total.SplitUnresolvedShares)} shares are kept as filed because a split between a fund's report date and the quarter end could not be attributed."
            );

        result.AppendLine();
        result.AppendLine(
            $"_Each series counts its latest Form NPORT-P with a portfolio date inside the calendar quarter, long share positions only, restated to today's split basis{(history.SharesOutstanding is { } outstanding ? $" and divided by today's {McpFormat.WholeNumber(outstanding)} shares outstanding" : "")}. Fund type is the series' latest Form N-CEN answer on or before the quarter end, never its name: an index fund checked the Index Fund box (a fund seeking only a multiple or the inverse of an index is not counted as one), and an ETF checked the ETF box or lists on an exchange. Value is as each fund filed it at its own report date. Registered funds hold their positions inside their advisers' 13F reports, so these shares are never added to 13F totals. Other dimensions: {HolderBucketTokens.MixDimensionTokenList}._"
        );
        return result.ToString();
    }

    // Like-for-like change of the latest quarter's bucket; a dash without a comparison.
    private static string LikeForLikeChange(HolderMixBucket bucket) =>
        bucket is { LikeForLikeCurrent: { } current, LikeForLikePrevious: { } previous }
            ? previous > 0
                ? FormatShareChange(current, previous)
                : current > 0
                    ? "new"
                    : "—"
            : "—";

    // The like-for-like change of the books measured as actively managed, beside the index-like
    // books', from the latest quarter's style buckets.
    private static string ActiveChange(HolderMixQuarter quarter)
    {
        if (
            quarter.MeasuredQuarter is not { } measured
            || HolderMixCalculator.ActiveHolders(quarter)
                is not {
                    LikeForLikeCurrent: { } activeCurrent,
                    LikeForLikePrevious: { } activePrevious
                }
        )
            return null;
        var index = quarter
            .Dimensions[HolderMixDimension.Style]
            .FirstOrDefault(bucket =>
                bucket.Token == HolderBucketTokens.StyleToken(HolderStyleBand.IndexLike)
            );
        var indexPart = index is { LikeForLikePrevious: > 0 and var indexPrevious }
            ? $"; index-like books {FormatShareChange(index.LikeForLikeCurrent ?? 0, indexPrevious)}"
            : "";
        return $"Active holders (books measured systematic-like, concentrated or diversified active in {FormatDate(measured)}): {FormatShareChange(activeCurrent, activePrevious)} like-for-like, {McpFormat.WholeNumber(activePrevious)} to {McpFormat.WholeNumber(activeCurrent)} shares{indexPart}.";
    }

    [McpServerTool(
        Name = "GetInstitutionPortfolio",
        Title = "Institution Portfolio (13F)",
        ReadOnly = true
    )]
    [Description(
        "View one institutional investor's stock positions from an SEC 13F-HR filing, largest value first: share counts, value, percent of tracked 13F value, and position count. Values normally use report-date closing prices, may fall back to filer values, and can be zero when unavailable. Covers tracked U.S.-listed common stocks and related put/call positions only; check position type before treating options as ownership. Use SearchInstitutions first when the name is ambiguous. The answer names the 13F filing behind the quarter: its SEC filing date and when it was loaded."
    )]
    public Task<string> GetInstitutionPortfolio(
        [Description(
            "Institution name or CIK; a unique partial name resolves, an ambiguous one returns candidate CIKs"
        )]
            string institutionName,
        [Description(
            "Quarter end, YYYY-MM-DD (default the filer's latest); an off-quarter date reads the nearest report on or before it"
        )]
            string reportDate = null,
        [Description("Holdings to return (default 20; clamped to 1-500)")] int maxResults = 20,
        [Description(
            "Holdings to skip, for paging (max 100000). Stop at the answer's total, or when a page has fewer rows than maxResults (capped at 500)"
        )]
            int offset = 0
    )
    {
        return _runner.Execute(
            async () =>
            {
                var (holder, matchNote, holderError) = await ResolveHolderByName(institutionName);
                if (holderError != null)
                    return holderError;

                var reportDates = await _holdingRepository.Get13FReportDatesByHolderSnapshotBacked(
                    holder
                );
                if (reportDates.Count == 0)
                    return WithInstitutionPage($"No holdings data for {holder.Name}.", holder);

                var (targetDate, dateNote, dateError) = await ResolveHolderReportDate(
                    holder,
                    reportDate,
                    reportDates
                );
                if (dateError != null)
                    return WithInstitutionPage(dateError, holder);

                var allHoldings = _holdingRepository.Get13FByHolderWithStock(holder, targetDate);

                // One grouped round trip for the three header scalars — this is the same table
                // whose non-index-only scans once drained a connection pool, so the extra
                // per-call queries matter. The unvalued count shares the header's distinct-security
                // basis (a filer's option and share rows must not double-count), and its
                // predicate must catch every cohort of $0 rows: still pending, marked
                // unknowable, AND rows the old retry ladder abandoned with neither flag set —
                // those carry only the filer's own FiledValue as the tell. Counting just the
                // flagged rows once reported "1 unvalued position" for a filer with 94 of its 96
                // positions at $0 — the same dishonesty this disclosure exists to remove. A
                // position is one security: issuer plus listed ticker, since a multi-series
                // trust files every fund under one issuer.
                var summary = await allHoldings
                    .GroupBy(h => new { h.EquityIssuerId, h.ListedTicker })
                    .Select(g => new
                    {
                        Rows = g.Count(),
                        Value = g.Sum(h => h.Value),
                        UnvaluedRows = g.Count(h =>
                            h.Value == 0L
                            && (h.ValuePending || h.ValueUnavailable || h.FiledValue > 0)
                        ),
                    })
                    .GroupBy(position => 1)
                    .Select(g => new
                    {
                        // Rows and Positions differ: a security held as shares AND as
                        // puts/calls is one distinct position spread over several holding
                        // rows, and the table below renders ROWS — quoting the distinct
                        // count as its denominator once produced "top 39 of 35".
                        Rows = g.Sum(position => position.Rows),
                        Positions = g.Count(),
                        Value = g.Sum(position => position.Value),
                        Unvalued = g.Count(position => position.UnvaluedRows > 0),
                    })
                    .FirstOrDefaultAsync();
                var totalRows = summary?.Rows ?? 0;
                var totalPositions = summary?.Positions ?? 0;
                var totalValue = summary?.Value ?? 0L;
                var unvaluedPositions = summary?.Unvalued ?? 0;

                // What the filer itself declared for the quarter, from the latest filing's cover
                // page — so the answer can say "7 of the 8 declared positions" instead of
                // presenting the tracked subset as the whole filing. Null on rows ingested
                // before declared totals were captured; the renderer then says only "tracked".
                // 13F only: a Schedule 13D/G dated on the quarter end and filed later declares no
                // portfolio totals and would hide the 13F's declaration.
                var declaringFiling = await _holdingRepository
                    .GetFilingsByHolder(holder, targetDate)
                    .Where(f => f.FilingType == FilingType.Form13F)
                    .OrderByDescending(f => f.FilingDate)
                    .ThenByDescending(f => f.AccessionNumber)
                    .FirstOrDefaultAsync();

                offset = McpLimit.ClampOffset(offset);
                // Values tie (equal-sized lines, $0 unvalued rows), so the ordering ends on
                // the row id — an offset over a partial order would silently repeat or skip
                // rows between pages.
                var holdings = await allHoldings
                    .OrderByDescending(h => h.Value)
                    .ThenBy(h => h.EquityIssuerId)
                    .ThenBy(h => h.Id)
                    .Skip(offset)
                    .Take(McpLimit.Clamp(maxResults))
                    .ToListAsync();

                if (holdings.Count == 0 && offset > 0)
                    return WithInstitutionPage(
                        $"No results at offset {offset} - only {totalRows} holding rows on file for {holder.Name} as of {FormatDate(targetDate)}; lower offset.",
                        holder
                    );
                if (holdings.Count == 0)
                    return WithInstitutionPage(
                        $"No holdings found for {holder.Name} as of {FormatDate(targetDate)}.",
                        holder
                    );

                // 13F holdings are shown on today's split basis across the platform (matching the
                // web and GetTopHolders), so restate each position's share count by its own
                // stock's post-report-date splits. Value is a paired per-holding dollar figure
                // and stays as reported.
                var splitsByStock = await LoadSplitsByStock(holdings.Select(h => h.EquityIssuerId));
                var positionFacts =
                    _positionFactsReader == null
                        ? []
                        : await _positionFactsReader.Read(
                            holder,
                            targetDate,
                            holdings
                                .Where(h => h.ShareType == ShareType.Shares && h.OptionType == null)
                                .Select(h => new HolderSecurityKey(
                                    h.EquityIssuerId,
                                    h.ListedTicker
                                ))
                                .ToList()
                        );

                var holdingNames = await ResolveHoldingNames(holdings.Select(HoldingNameKey));
                var holderRequest = HolderNameOf(holder.Cik, holder.Name);
                var names = await McpDisplayNames.Resolve(
                    _displayNameSource,
                    holdings
                        .Where(h => IsIssuerHoldingName(h, holdingNames))
                        .Select(h => CompanyNameOf(h.EquityIssuerId, h.Issuer.Name))
                        .Append(holderRequest)
                );
                string HoldingName(InstitutionalHolding holding) =>
                    DisplayHoldingName(holding, holdingNames, names);

                McpResultCapture.Record(
                    new InstitutionPortfolioCapture(
                        holder,
                        targetDate,
                        reportDates,
                        offset,
                        totalRows,
                        totalPositions,
                        totalValue,
                        unvaluedPositions,
                        declaringFiling?.DeclaredPositionCount,
                        declaringFiling?.DeclaredTotalValue,
                        holdings
                            .Select(h =>
                            {
                                var (listedTicker, shares, percent, facts) = PortfolioRowFigures(
                                    h,
                                    targetDate,
                                    splitsByStock,
                                    positionFacts,
                                    totalValue
                                );
                                return new InstitutionPortfolioCaptureRow(
                                    h.Id,
                                    h.EquityIssuerId,
                                    listedTicker,
                                    UsEquityDirectory.MainLine(h.Issuer)?.Ticker,
                                    HoldingName(h),
                                    h.OptionType,
                                    h.ShareType,
                                    shares,
                                    h.Value,
                                    percent,
                                    facts?.HeldQuarters,
                                    facts?.HeldSinceCoverageStart == true,
                                    facts?.CostStatus,
                                    RestatedCostPerShare(facts, h.Shares, shares)
                                )
                                {
                                    FiledIssuerName = h.Issuer?.Name,
                                };
                            })
                            .ToList()
                    )
                    {
                        HolderName = names.Name(holderRequest),
                    }
                );

                return RenderInstitutionPortfolioWithLinks(
                    holder,
                    targetDate,
                    holdings,
                    splitsByStock,
                    positionFacts,
                    offset,
                    totalRows,
                    totalPositions,
                    totalValue,
                    unvaluedPositions,
                    declaringFiling,
                    JoinNotes(matchNote, dateNote),
                    _institutionLinkBuilder,
                    HoldingName,
                    names
                );
            },
            "GetInstitutionPortfolio",
            $"institution: {institutionName}, offset: {offset}"
        );
    }

    private static string ListedTickerOf(InstitutionalHolding holding) =>
        holding.ListedTicker ?? UsEquityDirectory.MainLine(holding.Issuer)?.Ticker;

    private static HolderSecurityKey HoldingNameKey(InstitutionalHolding holding) =>
        new(holding.EquityIssuerId, holding.ListedTicker);

    private Task<IReadOnlyDictionary<HolderSecurityKey, string>> ResolveHoldingNames(
        IEnumerable<HolderSecurityKey> holdings
    ) =>
        _holdingNames.Resolve(
            holdings,
            _productNameSource == null ? null : _productNameSource.ResolveExchangeTraded
        );

    // HoldingNameResolver returns the issuer spelling for ordinary shares and a product or
    // series name for a proved fund. A null is an unproved fund, which must stay unnamed.
    private static bool IsIssuerHoldingName(
        InstitutionalHolding holding,
        IReadOnlyDictionary<HolderSecurityKey, string> holdingNames
    ) =>
        holding.Issuer != null
        && holdingNames.GetValueOrDefault(HoldingNameKey(holding)) is { } resolved
        && resolved == holding.Issuer.Name;

    private static string DisplayHoldingName(
        InstitutionalHolding holding,
        IReadOnlyDictionary<HolderSecurityKey, string> holdingNames,
        McpDisplayNames names
    )
    {
        var resolved = holdingNames.GetValueOrDefault(HoldingNameKey(holding));
        return IsIssuerHoldingName(holding, holdingNames)
            ? names?.Name(CompanyNameOf(holding.EquityIssuerId, holding.Issuer.Name)) ?? resolved
            : resolved;
    }

    private async Task<IReadOnlyDictionary<Guid, string>> LoadIssuerFiledNames(
        IEnumerable<Guid> issuerIds
    )
    {
        var ids = issuerIds.Distinct().ToArray();
        if (ids.Length == 0)
            return new Dictionary<Guid, string>();
        return await _commonStockRepository
            .GetIssuerRows()
            .Where(issuer => ids.Contains(issuer.Id))
            .Select(issuer => new { issuer.Id, issuer.Name })
            .ToDictionaryAsync(issuer => issuer.Id, issuer => issuer.Name);
    }

    private async Task<McpDisplayNames> NameOverlapRows(
        IReadOnlyCollection<FundOverlapRow> rows,
        IEnumerable<InstitutionalHolder> holders
    )
    {
        var holdingNames = await ResolveHoldingNames(
            rows.Select(row => new HolderSecurityKey(row.CommonStockId, row.ListedTicker))
        );
        if (_displayNameSource == null)
        {
            foreach (var row in rows)
                row.Name = holdingNames[new HolderSecurityKey(row.CommonStockId, row.ListedTicker)];
            return await McpDisplayNames.Resolve(null, []);
        }
        var issuerNames = await LoadIssuerFiledNames(rows.Select(row => row.CommonStockId));
        var companies = rows
            .Select(row =>
            {
                var resolved = holdingNames[
                    new HolderSecurityKey(row.CommonStockId, row.ListedTicker)
                ];
                var filed = issuerNames.GetValueOrDefault(row.CommonStockId);
                return (Row: row, Resolved: resolved, Filed: filed);
            })
            .ToList();
        var names = await McpDisplayNames.Resolve(
            _displayNameSource,
            companies
                .Where(item => item.Resolved != null && item.Resolved == item.Filed)
                .Select(item => CompanyNameOf(item.Row.CommonStockId, item.Filed))
                .Concat(holders.Select(holder => HolderNameOf(holder.Cik, holder.Name)))
        );
        foreach (var item in companies)
            item.Row.Name =
                item.Resolved != null && item.Resolved == item.Filed
                    ? names.Name(CompanyNameOf(item.Row.CommonStockId, item.Filed))
                    : item.Resolved;
        return names;
    }

    private async Task<string> NamePositionChanges(
        IReadOnlyCollection<StockPositionChange> rows,
        InstitutionalHolder holder
    )
    {
        var holdingNames = await ResolveHoldingNames(rows.Select(ActivityNameKey));
        var request = HolderNameOf(holder.Cik, holder.Name);
        if (_displayNameSource == null)
        {
            foreach (var row in rows)
                row.Name = holdingNames.GetValueOrDefault(ActivityNameKey(row));
            return holder.Name;
        }
        var names = await McpDisplayNames.Resolve(
            _displayNameSource,
            rows.Where(row =>
                    holdingNames.GetValueOrDefault(ActivityNameKey(row)) is { } resolved
                    && resolved == row.Name
                )
                .Select(row => CompanyNameOf(row.CommonStockId, row.Name))
                .Append(request)
        );
        foreach (var row in rows)
        {
            var resolved = holdingNames.GetValueOrDefault(ActivityNameKey(row));
            row.Name =
                resolved != null && resolved == row.Name
                    ? names.Name(CompanyNameOf(row.CommonStockId, row.Name))
                    : resolved;
        }
        return names.Name(request);
    }

    // The figures one portfolio row prints, shared by the answer and its card capture.
    private static (
        string ListedTicker,
        long Shares,
        double Percent,
        HolderPositionFacts Facts
    ) PortfolioRowFigures(
        InstitutionalHolding h,
        DateOnly targetDate,
        IReadOnlyDictionary<Guid, List<StockSplit>> splitsByStock,
        IReadOnlyDictionary<HolderSecurityKey, HolderPositionFacts> positionFacts,
        long totalValue
    )
    {
        // The exact listing held: a GOOG position must not render as GOOGL, and a
        // sibling ETF split must not rescale this row.
        var listedTicker = ListedTickerOf(h);
        var shares =
            h.ShareType == ShareType.Principal
                ? h.Shares
                : SplitAdjustment.AdjustShareCount(
                    h.Shares,
                    targetDate,
                    ShareCountSplitScope.ForListedSeries(
                        SplitsFor(splitsByStock, h.EquityIssuerId),
                        UsEquityDirectory.MainLine(h.Issuer)?.Ticker,
                        listedTicker
                    )
                );
        var facts =
            h.ShareType == ShareType.Shares && h.OptionType == null
                ? positionFacts.GetValueOrDefault(
                    new HolderSecurityKey(h.EquityIssuerId, h.ListedTicker)
                )
                : null;
        return (listedTicker, shares, Percentage.Of(h.Value, totalValue), facts);
    }

    private static string RenderInstitutionPortfolio(
        InstitutionalHolder holder,
        DateOnly targetDate,
        List<InstitutionalHolding> holdings,
        IReadOnlyDictionary<Guid, List<StockSplit>> splitsByStock,
        IReadOnlyDictionary<HolderSecurityKey, HolderPositionFacts> positionFacts,
        int offset,
        int totalRows,
        int totalPositions,
        long totalValue,
        int unvaluedPositions,
        InstitutionalFiling declaringFiling,
        string notes
    ) =>
        RenderInstitutionPortfolioWithLinks(
            holder,
            targetDate,
            holdings,
            splitsByStock,
            positionFacts,
            offset,
            totalRows,
            totalPositions,
            totalValue,
            unvaluedPositions,
            declaringFiling,
            notes,
            null,
            holding => holding.Issuer?.Name
        );

    private static string RenderInstitutionPortfolioWithLinks(
        InstitutionalHolder holder,
        DateOnly targetDate,
        List<InstitutionalHolding> holdings,
        IReadOnlyDictionary<Guid, List<StockSplit>> splitsByStock,
        IReadOnlyDictionary<HolderSecurityKey, HolderPositionFacts> positionFacts,
        int offset,
        int totalRows,
        int totalPositions,
        long totalValue,
        int unvaluedPositions,
        InstitutionalFiling declaringFiling,
        string notes,
        IInstitutionLinkBuilder institutionLinkBuilder,
        Func<InstitutionalHolding, string> holdingName,
        McpDisplayNames names = null
    )
    {
        // The table renders holding ROWS, so the coverage line counts rows — quoting the
        // distinct-stock count as the denominator once produced "top 39 of 35" for a filer
        // whose stocks appear as separate share and option rows.
        var subtitle =
            $"Showing holding rows {offset + 1}-{offset + holdings.Count} of {McpFormat.WholeNumber(totalRows)}, "
            + $"largest value first ({McpFormat.WholeNumber(totalPositions)} distinct tracked stocks — a stock "
            + "held as shares and as options appears as separate rows). "
            + $"Tracked 13F value: ${FormatMillions(totalValue)}M";

        // The filer's own cover-page declaration, when captured, makes the coverage exact: the
        // reader learns how many positions the filing carries in total and what they are worth,
        // so a tracked subset can never read as the whole filing. The declared-vs-tracked gap has
        // TWO causes and blaming coverage for both once hid real top holdings — unvalued rows are
        // named separately below.
        if (
            declaringFiling
            is { DeclaredPositionCount: not null }
                or { DeclaredTotalValue: not null }
        )
        {
            var declaredParts = new List<string>();
            if (declaringFiling.DeclaredPositionCount is { } declaredCount)
                declaredParts.Add($"{McpFormat.WholeNumber(declaredCount)} positions");
            if (declaringFiling.DeclaredTotalValue is { } declaredValue)
                declaredParts.Add($"${FormatMillions(declaredValue)}M");
            // Unvalued rows are TRACKED — already inside the tracked position count — so they
            // explain none of the position-count gap; they explain part of the VALUE gap only.
            subtitle +=
                $" The filing itself declares {string.Join(" totalling ", declaredParts)}; "
                + (
                    unvaluedPositions > 0
                        ? "the position difference is security types outside this platform's "
                            + "coverage, and the value difference also reflects the unvalued "
                            + "positions noted below."
                        : "the difference is security types outside this platform's coverage."
                );
        }

        // Rows at $0 are not "no position" — they are tracked positions with no derivable dollar
        // value yet. Say so, or the total and every percentage read as the whole story.
        if (unvaluedPositions > 0)
        {
            subtitle +=
                $" NOTE: {McpFormat.WholeNumber(unvaluedPositions)} tracked position(s) have no "
                + "derivable value and count as $0 in the total above, so the total and the "
                + "percentages understate the filing.";
        }
        if (notes != null)
            subtitle = $"{subtitle}\n{notes}";
        var holderPage = institutionLinkBuilder?.BuildInstitutionUrl(holder.Cik, holder.Name);
        if (!string.IsNullOrEmpty(holderPage))
            subtitle = $"Page: {holderPage}\n{subtitle}";

        var result = MarkdownTable.Start(
            $"Portfolio of {names?.Name(HolderNameOf(holder.Cik, holder.Name)) ?? holder.Name} (CIK: {holder.Cik}) as of {FormatDate(targetDate)}:",
            subtitle,
            "| # | Ticker | Company | Type | Shares | Value ($M) | % of Portfolio | Held (qtrs) | Est. cost/share |",
            "|---|--------|---------|------|--------|-----------|----------------|-------------|-----------------|"
        );

        result.AppendNumberedRows(
            holdings,
            (rank, h) =>
            {
                var (listedTicker, shares, pct, facts) = PortfolioRowFigures(
                    h,
                    targetDate,
                    splitsByStock,
                    positionFacts,
                    totalValue
                );
                // Rank is the ABSOLUTE position in the value-ranked rows, so page two
                // continues 21, 22, … instead of restarting at 1.
                return $"| {offset + rank} | {listedTicker ?? "—"} | {MarkdownTable.EscapeCell(holdingName(h), "—")} | "
                    + $"{PositionType(h.OptionType, h.ShareType)} | "
                    + $"{McpFormat.WholeNumber(shares)} | "
                    + $"{FormatMillions(h.Value)} | "
                    + $"{FormatPercent(pct)}% | "
                    + $"{HeldQuartersCell(facts)} | "
                    + $"{EstimatedCostCell(facts, h.Shares, shares)} |";
            }
        );

        result.AppendLine();
        result.AppendLine(
            "_Held (qtrs): consecutive quarters the filer has reported the position, a + when it was already held when coverage starts. "
                + "Est. cost/share is ESTIMATED, never filed: each buy is costed at the quarter's average price and sells keep the cost, "
                + "restated onto today's share basis like the Shares column; 'before history' means it was already held when the filer's "
                + "comparable history starts, 'unpriced' that a buy had no trusted price._"
        );

        // A 13F reports option positions beside common stock, and a put is a bet AGAINST the
        // issuer. Without this the table reads as a long book: Scion's Q3 2025 filing shows a
        // 5,000,000-share Palantir line at 67% of the portfolio, which is a put — Burry was short
        // Palantir, and every surface that omitted the distinction reported the opposite.
        result.AppendLine();
        result.AppendLine(
            "_Type: Common = shares held outright; Principal = a principal-denominated security. Put/Call = an option position, reported at the "
                + "notional value of the underlying shares, not the premium paid. A PUT IS A BEARISH "
                + "POSITION — the filer profits if the stock falls. Option notional is included in the "
                + "portfolio total and the percentages above, exactly as the filer reported it._"
        );
        result.AppendLine(
            "_Coverage: totals span the U.S.-listed common stock (and its put/call positions) "
                + "this platform tracks. A 13F can also report security types outside that "
                + "coverage — preferred shares, bonds, warrants, untracked share classes — so the "
                + "filing's own declared total can exceed the figure above._"
        );
        AppendConfidentialTreatmentWarning(result, holder, "portfolio");

        var pagedNote = McpOutput.PagedTruncationNote(holdings.Count, totalRows, offset);
        if (pagedNote.Length > 0)
        {
            result.AppendLine();
            result.AppendLine(pagedNote);
        }

        return result.ToString();
    }

    // How a 13F line should be described to a reader: the security type, not the activity bucket.
    private static string PositionType(OptionType? optionType, ShareType shareType) =>
        HoldingInstrument.Label(optionType, shareType);

    [McpServerTool(
        Name = "SearchInstitutions",
        Title = "Search Institutional Investors",
        ReadOnly = true
    )]
    [Description(
        "Search the tracked 13F filer set by institution name or SEC CIK. Every word must match, or any word when none does; brand aliases such as Fidelity, Vanguard and BlackRock find their current flagship CIK. Recently active filers come first, largest first, with latest report date, tracked 13F value and position count, so same-name filers can be compared before calling an institution tool, which never discards an unmatched word. Values use report-date closing prices, may fall back to filer values, and can be zero when unvalued. Each result shows its entity type from regulatory records, filtered by holderTypes."
    )]
    public Task<string> SearchInstitutions(
        [Description("Institution name, partial name or SEC CIK number")] string query,
        [Description("Institutions to return (default 10; clamped to 1-500)")] int maxResults = 10,
        [Description(HolderTypeParameter)] string[] holderTypes = null
    )
    {
        return _runner.Execute(
            async () =>
            {
                var (typeFilter, typeFilterError) = HolderBucketTokens.ParseEntityTypes(
                    holderTypes
                );
                if (typeFilterError != null)
                    return typeFilterError;
                maxResults = McpLimit.Clamp(maxResults);
                var filtered =
                    typeFilter == null
                        ? ""
                        : $" with holder type {HolderBucketTokens.Describe(typeFilter)}";

                var totalMatches = await _holderRepository
                    .OfEntityTypes(_holderRepository.SearchNameOrCik(query), typeFilter)
                    .CountAsync();
                if (totalMatches == 0)
                    return $"No match for '{query}'{filtered} in the tracked 13F filer set. This result describes only tracked filers.";

                var holders = await _holderRepository.SearchNameOrCikLargestFirstWithStats(
                    query,
                    typeFilter,
                    maxResults
                );
                var entityTypes = await _holderRepository.GetEntityTypes(
                    holders.Select(h => h.Holder.Id).ToList()
                );
                var names = await McpDisplayNames.Resolve(
                    _displayNameSource,
                    holders.Select(h => HolderNameOf(h.Holder.Cik, h.Holder.Name))
                );

                return RenderSearchInstitutions(
                    query,
                    filtered,
                    holders,
                    entityTypes,
                    totalMatches,
                    _institutionLinkBuilder,
                    names
                );
            },
            "SearchInstitutions",
            $"query: {query}, holderTypes: {JoinTokens(holderTypes)}"
        );
    }

    internal static string RenderSearchInstitutions(
        string query,
        string filtered,
        IReadOnlyList<InstitutionalHolderSearchMatch> holders,
        IReadOnlyDictionary<Guid, HolderEntityType> entityTypes,
        int totalMatches,
        IInstitutionLinkBuilder institutionLinkBuilder = null,
        McpDisplayNames names = null
    )
    {
        var links = holders
            .Select(h => institutionLinkBuilder?.BuildInstitutionUrl(h.Holder.Cik, h.Holder.Name))
            .ToList();
        var withPage = links.Any(url => !string.IsNullOrEmpty(url));
        var rowsWithLinks = holders
            .Select((holder, index) => (Match: holder, Page: links[index]))
            .ToList();

        var table = MarkdownTable.Render(
            rowsWithLinks,
            $"No match for '{query}' in the tracked 13F filer set. This result describes only tracked filers.",
            $"Institutions matching '{query}'{filtered} (largest recently-active 13F filers first):",
            "| Institution | CIK | Latest Report | Tracked 13F Value | Positions | City | State/Country | Holder Type |"
                + (withPage ? " Page |" : ""),
            "|------------|-----|---------------|--------------|-----------|------|--------------|-------------|"
                + (withPage ? "------|" : ""),
            row =>
            {
                var holder = row.Match.Holder;
                var name = names?.Name(HolderNameOf(holder.Cik, holder.Name)) ?? holder.Name;
                return $"| {MarkdownTable.EscapeCell(name, "—")} | {MarkdownTable.EscapeCell(holder.Cik, "—")} | {FormatOptionalDate(row.Match.LatestReportDate)} | {FormatOptionalDollars(row.Match.ReportedAum)} | {FormatOptionalCount(row.Match.PositionCount)} | {MarkdownTable.EscapeCell(OrDash(holder.City), "—")} | {MarkdownTable.EscapeCell(OrDash(EdgarStateCodes.Decode(holder.StateOrCountry)), "—")} | {HolderBucketTokens.Label(entityTypes.TryGetValue(holder.Id, out var entityType) ? entityType : null)} |"
                    + (withPage ? $" {MarkdownTable.EscapeCell(row.Page, "—")} |" : "");
            }
        );

        var truncation = McpOutput.TruncationNote(holders.Count, totalMatches);
        var notes = new List<string> { HolderTypeNote("Holder Type") };
        if (truncation.Length > 0)
            notes.Add(truncation);
        if (totalMatches > 1)
        {
            notes.Add(
                "_Separate SEC CIKs can represent current, predecessor, or otherwise distinct registrants. An older CIK may carry the longer history; compare Latest Report and use the exact CIK in institution-scoped tools._"
            );
        }

        return notes.Count == 0 ? table : $"{table}\n{string.Join("\n", notes)}";
    }

    // Empty strings occur in the location columns alongside NULLs (importer stores what EDGAR
    // sends), so a bare null-coalesce still rendered blank cells instead of the placeholder.
    private static string OrDash(string value) => string.IsNullOrWhiteSpace(value) ? "—" : value;

    private static string FormatOptionalDate(DateOnly? value) =>
        value == null ? "—" : McpFormat.Invariant(value.Value, "yyyy-MM-dd");

    private static string FormatOptionalDollars(long? value) =>
        value == null ? "—" : $"${McpFormat.WholeNumber(value.Value)}";

    private static string FormatOptionalCount(int? value) =>
        value == null ? "—" : McpFormat.WholeNumber(value.Value);

    [McpServerTool(
        Name = "GetTopInstitutionalBuyersSellers",
        Title = "Top Institutional Buyers and Sellers",
        ReadOnly = true
    )]
    [Description(
        "Lists which institutions added or trimmed a stock in a quarter: the biggest absolute share additions (Top Buyers) and reductions (Top Sellers) versus the previous 13F report date. New positions (Δ = full position) and sold-out positions (Δ = −prior position) require 13F filings in both quarters, so a missing filing is never a full-position buy or sale. A filer that continues under one new CIK is compared through that successor, one split across several is left out; the output counts the filers and shares left out and names the largest. While the newest quarter's filing window is open, results cover only the funds that have already filed (noted in the output). Use this to surface the most actionable quarterly signal from 13F filings. Share changes count common shares only; an option position is not a buy or a sale."
    )]
    public Task<string> GetTopInstitutionalBuyersSellers(
        [Description("Stock or ETF ticker (AAPL, VOO), or a US listing's ID")] string ticker,
        [Description(
            "Quarter end, YYYY-MM-DD (default latest, or a delisted company's last quarter on or before the delisting); an off-quarter date reads the nearest report on or before it"
        )]
            string reportDate = null,
        [Description("Buyers and sellers to return, per section (default 10; clamped to 1-500)")]
            int maxResults = 10
    )
    {
        RetiredTickerMatch retired = null;
        return _runner.Execute(
            async () =>
            {
                // The answer is read first: the read sets retired.
                var answer = await Read();
                return retired.Lead(answer);
            },
            "GetTopInstitutionalBuyersSellers",
            $"ticker: {ticker}",
            lead: ListingIdLead.For(_commonStockRepository, ticker)
        );

        async Task<string> Read()
        {
            maxResults = McpLimit.Clamp(maxResults);

            var (stock, readTicker, stockError) =
                await _commonStockRepository.ResolveByTickerForHistory(ticker);
            if (stockError != null)
            {
                retired = await _retiredTickers.AfterMiss(
                    _commonStockRepository,
                    ticker,
                    RetiredTickerRead.Company
                );
                if (retired?.Stock == null)
                    return McpToolExecutor.MarkTickerResolutionError(
                        ticker,
                        retired?.Refusal ?? stockError
                    );
                (stock, readTicker) = (retired.Stock, retired.ReadTicker);
            }
            var requested = ticker;
            ticker = UsListingId.Printed(ticker, readTicker);

            var listedTicker = SecondaryTickerPolicy.ResolveListedTicker(stock, readTicker);
            var exactListingScope = SecondaryTickerPolicy.RequiresExactListingScope(
                stock,
                listedTicker
            );
            var line = HoldingsLineScope.Bounding(
                await _retiredTickers.LineOf(_commonStockRepository, requested),
                listedTicker,
                exactListingScope
            );

            var reportDates = exactListingScope
                ? await _holdingRepository.Get13FReportDatesByListingSnapshotBacked(
                    stock,
                    listedTicker
                )
                : await _holdingRepository.Get13FReportDatesByStockSnapshotBacked(stock);
            reportDates = HoldingsLineScope.Dates(line, reportDates);
            if (reportDates.Count == 0)
            {
                AnswerOutcome.Mark(AnswerOutcome.NoData, listedTicker);
                return $"No institutional holdings data available for {ticker}.";
            }

            var (targetDate, dateNote, dateError) = string.IsNullOrWhiteSpace(reportDate)
                ? CurrentReportDate(stock, reportDates, line)
                : ResolveReportDateStrict(reportDate, reportDates);
            if (dateError != null)
                return dateError;

            var previousDate = GetPriorReportDate(reportDates, targetDate);
            var activity = await (
                exactListingScope
                    ? _holdingRepository.Get13FHolderActivityByListing(
                        stock,
                        listedTicker,
                        targetDate,
                        previousDate
                    )
                    : _holdingRepository.Get13FHolderActivityByStock(
                        stock,
                        targetDate,
                        previousDate
                    )
            ).ToListAsync();

            // A previous holder with no current row only PROVES an exit when it filed a
            // 13F for the target quarter elsewhere. While the filing window is open the
            // missing row usually means "hasn't filed yet"; on closed quarters it usually
            // means the filer stopped filing under that CIK (entity migration,
            // deregistration) — Vanguard's CIK move would otherwise rank as a 2.3B-share
            // NVDA seller. Both cases restrict the comparison to REPORTERS: the quarter's
            // filers plus previous holders who filed elsewhere (proven exits).
            var windowOpen =
                previousDate.HasValue
                && targetDate == reportDates[0]
                && CombinedQuarterHelper.IsFilingWindowOpen(targetDate);
            var comparison = previousDate.HasValue
                ? await HoldingsComparisonCoverage.Activity(
                    _holdingRepository,
                    activity,
                    targetDate,
                    previousDate.Value,
                    readFilers: _quarterFilers.Read
                )
                : null;

            // Restate each quarter's share counts onto today's split basis (the two
            // quarters sit on different bases if a split fell between them) so Δ Shares
            // and the Prior → New column reflect a real position change, not the split.
            // Δ Value is a dollar figure and is split-invariant — leave the stored value.
            var splits = HoldingsLineScope.Splits(
                line,
                await _stockSplitRepository
                    .GetEffectiveByStock(stock.Id, DateOnly.FromDateTime(DateTime.UtcNow))
                    .ToListAsync()
            );
            decimal ShareFactor(DateOnly asOf, string listedTicker) =>
                SplitAdjustment.ShareCountFactor(
                    asOf,
                    ShareCountSplitScope.ForListedSeries(
                        splits,
                        UsEquityDirectory.MainLine(stock).Ticker,
                        listedTicker ?? UsEquityDirectory.MainLine(stock).Ticker
                    )
                );
            long AdjustShares(long shares, DateOnly asOf, string listedTicker) =>
                SplitAdjustment.AdjustShareCount(shares, ShareFactor(asOf, listedTicker));

            // A filer continued by one successor under a new CIK is compared through it.
            var movers = activity
                .GroupBy(row =>
                    comparison?.ComparisonKey(row.InstitutionalHolderId)
                    ?? row.InstitutionalHolderId
                )
                .Where(g => comparison != null && comparison.CanCompareHolder(g.Key))
                .Select(g =>
                {
                    var currentShares = g.Sum(row =>
                        AdjustShares(row.CurrentShares, targetDate, row.ListedTicker)
                    );
                    var previousShares = g.Sum(row =>
                        AdjustShares(
                            row.PreviousShares,
                            previousDate ?? targetDate,
                            row.ListedTicker
                        )
                    );
                    return (
                        Id: g.Key,
                        CurrentShares: currentShares,
                        PreviousShares: previousShares,
                        DeltaShares: currentShares - previousShares,
                        DeltaValue: g.Sum(row => row.CurrentValue - row.PreviousValue)
                    );
                })
                .ToList();

            var topBuyers = movers
                .Where(m => m.DeltaShares > 0)
                .OrderByDescending(m => m.DeltaShares)
                .Take(maxResults)
                .ToList();
            var topSellers = movers
                .Where(m => m.DeltaShares < 0)
                .OrderBy(m => m.DeltaShares)
                .Take(maxResults)
                .ToList();

            // The note names the largest filers left out, so their shares use the same
            // restatement as the ranked movers.
            if (comparison != null)
                comparison = comparison with
                {
                    ExcludedFilers = activity
                        .GroupBy(row => row.InstitutionalHolderId)
                        .Where(g =>
                            comparison.MissingPreviousFilers.Contains(g.Key)
                            || comparison.MissingCurrentFilers.Contains(g.Key)
                        )
                        .Select(g => new HoldingsExcludedFiler(
                            g.Key,
                            null,
                            comparison.MissingPreviousFilers.Contains(g.Key)
                                ? g.Sum(row =>
                                    AdjustShares(row.CurrentShares, targetDate, row.ListedTicker)
                                )
                                : g.Sum(row =>
                                    AdjustShares(
                                        row.PreviousShares,
                                        previousDate ?? targetDate,
                                        row.ListedTicker
                                    )
                                )
                        ))
                        .ToList(),
                };

            var topHolderIds = topBuyers
                .Select(m => m.Id)
                .Concat(topSellers.Select(m => m.Id))
                .Concat(
                    comparison?.LargestExcludedFilers.Select(f => f.InstitutionalHolderId) ?? []
                )
                .Distinct()
                .ToList();
            var holders = await _holderRepository
                .GetAll()
                .Where(h => topHolderIds.Contains(h.Id))
                .Select(h => new
                {
                    h.Id,
                    h.Name,
                    h.Cik,
                })
                .ToDictionaryAsync(h => h.Id);
            if (comparison != null)
                comparison = comparison with
                {
                    ExcludedFilers = comparison
                        .ExcludedFilers.Select(f =>
                            f with
                            {
                                Name = holders.GetValueOrDefault(f.InstitutionalHolderId)?.Name,
                            }
                        )
                        .ToList(),
                };

            if (topBuyers.Count == 0 && topSellers.Count == 0)
                return $"No comparable quarter-over-quarter movement found for {StockListingLabel(stock, ticker)} as of {FormatDate(targetDate)}. {(comparison == null ? "No prior quarter is available." : comparison.Note)}";

            DisplayNameRequest HolderRequest(Guid id) =>
                holders.TryGetValue(id, out var holder)
                    ? HolderNameOf(holder.Cik, holder.Name)
                    : HolderNameOf(null, "Unknown");
            var names = await McpDisplayNames.Resolve(
                _displayNameSource,
                topBuyers.Select(m => HolderRequest(m.Id))
                    .Concat(topSellers.Select(m => HolderRequest(m.Id)))
                    .Concat(CompanyHeadingRequest(stock, ticker))
            );
            var companyName = names.Name(CompanyNameOf(stock.Id, stock.Name));
            string HolderName(Guid id) => names.Name(HolderRequest(id));

            // Flag first-time filers among whole-position buyers: a filer whose FIRST 13F
            // is the target quarter shows its entire book as "new positions", which is
            // often the receiving entity of a CIK migration rather than fresh buying.
            var firstTimeFilerIds = new HashSet<Guid>();
            var newPositionBuyerIds = topBuyers
                .Where(m => m.PreviousShares == 0)
                .Select(m => m.Id)
                .ToList();
            if (newPositionBuyerIds.Count > 0)
            {
                firstTimeFilerIds = (
                    await _holdingRepository
                        .GetEarliest13FReportDates(newPositionBuyerIds)
                        .ToListAsync()
                )
                    .Where(kv => kv.Value == targetDate)
                    .Select(kv => kv.Key)
                    .ToHashSet();
            }

            // A successor compared with the filers it continues is named with them.
            string Remark(Guid id, bool buyer) =>
                comparison?.ContinuedFrom(id) is { } predecessors ? $"continues {predecessors}"
                : buyer && firstTimeFilerIds.Contains(id) ? "first 13F this quarter"
                : null;
            string RowName(Guid id, bool buyer)
            {
                var name = HolderName(id);
                var cell = name == HolderRequest(id).FiledName ? name : MarkdownTable.EscapeCell(name);
                return Remark(id, buyer) is { } remark ? $"{cell} ({remark})" : cell;
            }
            var buyerRows = topBuyers
                .Select(m =>
                    (
                        m.Id,
                        Name: RowName(m.Id, buyer: true),
                        m.CurrentShares,
                        m.PreviousShares,
                        m.DeltaShares,
                        m.DeltaValue
                    )
                )
                .ToList();
            var sellerRows = topSellers
                .Select(m =>
                    (
                        m.Id,
                        Name: RowName(m.Id, buyer: false),
                        m.CurrentShares,
                        m.PreviousShares,
                        m.DeltaShares,
                        m.DeltaValue
                    )
                )
                .ToList();

            // Over every filer the ranking draws from, so the counts stand beside the same
            // exclusions. A reverse or fractional split restates a count to a rounded share,
            // so a holder that did nothing can read one share up or down: the counts are
            // stated only when both quarters restate by whole multiples.
            var restatesExactly = activity
                .Select(row => row.ListedTicker)
                .Distinct()
                .All(series =>
                {
                    // Whole to today, and whole between the quarters: a later split can make
                    // the earlier quarter's factor whole again without undoing its rounding.
                    var current = ShareFactor(targetDate, series);
                    var previous = ShareFactor(previousDate ?? targetDate, series);
                    return current % 1m == 0m && previous / current % 1m == 0m;
                });
            var counts = restatesExactly
                ? new InstitutionalActivityCounts(
                    movers.Count(m => m.DeltaShares > 0),
                    movers.Count(m => m.DeltaShares > 0 && m.PreviousShares == 0),
                    movers.Count(m => m.DeltaShares < 0),
                    movers.Count(m => m.DeltaShares < 0 && m.CurrentShares == 0)
                )
                : null;
            InstitutionalActivityCaptureRow Captured(
                (
                    Guid Id,
                    string Name,
                    long CurrentShares,
                    long PreviousShares,
                    long DeltaShares,
                    long DeltaValue
                ) row,
                bool buyer
            ) =>
                new(
                    row.Id,
                    HolderName(row.Id),
                    Remark(row.Id, buyer),
                    holders.GetValueOrDefault(row.Id)?.Cik,
                    row.PreviousShares,
                    row.CurrentShares,
                    row.DeltaShares,
                    row.DeltaValue
                )
                {
                    FiledName = HolderRequest(row.Id).FiledName,
                };
            // A ranked mover implies a comparison, which carries the prior quarter.
            if (comparison != null)
                McpResultCapture.Record(
                    new InstitutionalActivityCapture(
                        stock,
                        listedTicker,
                        exactListingScope,
                        targetDate,
                        comparison.PreviousReportDate,
                        reportDates,
                        maxResults,
                        windowOpen,
                        counts,
                        buyerRows.Select(row => Captured(row, buyer: true)).ToList(),
                        sellerRows.Select(row => Captured(row, buyer: false)).ToList(),
                        comparison
                    )
                    {
                        CompanyName = companyName,
                    }
                );

            var comparisonNote =
                windowOpen
                    ? $"Note: the {FormatDate(targetDate)} filing window is still open — "
                        + "movement requires observed filings in both compared quarters."
                : previousDate.HasValue
                    ? $"Note: buyers and sellers require observed 13F filings in both compared quarters — "
                        + "funds that stopped filing under this CIK are excluded unless their filings tie them to a successor whose 13F book matches theirs."
                : null;

            string HolderPage(Guid id) =>
                holders.TryGetValue(id, out var holder)
                    ? _institutionLinkBuilder?.BuildInstitutionUrl(holder.Cik, holder.Name)
                    : null;

            return RenderBuyersSellersTableWithLinks(
                stock,
                ticker,
                targetDate,
                previousDate,
                buyerRows
                    .Select(row =>
                        (
                            row.Name,
                            Page: HolderPage(row.Id),
                            row.CurrentShares,
                            row.PreviousShares,
                            row.DeltaShares,
                            row.DeltaValue
                        )
                    )
                    .ToList(),
                sellerRows
                    .Select(row =>
                        (
                            row.Name,
                            Page: HolderPage(row.Id),
                            row.CurrentShares,
                            row.PreviousShares,
                            row.DeltaShares,
                            row.DeltaValue
                        )
                    )
                    .ToList(),
                JoinNotes(
                    JoinNotes(dateNote, comparisonNote),
                    comparison?.Note,
                    counts == null
                        ? null
                        : $"Among the filers compared, {McpFormat.WholeNumber(counts.Adding)} added shares ({McpFormat.WholeNumber(counts.NewPositions)} new {(counts.NewPositions == 1 ? "position" : "positions")}) and {McpFormat.WholeNumber(counts.Cutting)} cut ({McpFormat.WholeNumber(counts.SoldOut)} sold out)."
                ),
                companyName
            );
        }
    }

    private static string RenderBuyersSellersTable(
        EquityIssuer stock,
        string ticker,
        DateOnly targetDate,
        DateOnly? previousDate,
        IReadOnlyList<(
            string Name,
            long CurrentShares,
            long PreviousShares,
            long DeltaShares,
            long DeltaValue
        )> topBuyers,
        IReadOnlyList<(
            string Name,
            long CurrentShares,
            long PreviousShares,
            long DeltaShares,
            long DeltaValue
        )> topSellers,
        string windowNote
    ) =>
        RenderBuyersSellersTableWithLinks(
            stock,
            ticker,
            targetDate,
            previousDate,
            topBuyers
                .Select(r =>
                    (
                        r.Name,
                        Page: string.Empty,
                        r.CurrentShares,
                        r.PreviousShares,
                        r.DeltaShares,
                        r.DeltaValue
                    )
                )
                .ToList(),
            topSellers
                .Select(r =>
                    (
                        r.Name,
                        Page: string.Empty,
                        r.CurrentShares,
                        r.PreviousShares,
                        r.DeltaShares,
                        r.DeltaValue
                    )
                )
                .ToList(),
            windowNote
        );

    private static string RenderBuyersSellersTableWithLinks(
        EquityIssuer stock,
        string ticker,
        DateOnly targetDate,
        DateOnly? previousDate,
        IReadOnlyList<(
            string Name,
            string Page,
            long CurrentShares,
            long PreviousShares,
            long DeltaShares,
            long DeltaValue
        )> topBuyers,
        IReadOnlyList<(
            string Name,
            string Page,
            long CurrentShares,
            long PreviousShares,
            long DeltaShares,
            long DeltaValue
        )> topSellers,
        string windowNote,
        string companyName = null
    )
    {
        var result = new StringBuilder();
        result.AppendLine(
            $"Top buyers and sellers of {StockListingLabel(stock, ticker, companyName)} as of {FormatDate(targetDate)}"
        );
        if (previousDate.HasValue)
            result.AppendLine(PriorQuarterSubtitle(previousDate.Value));
        if (windowNote != null)
            result.AppendLine(windowNote);
        result.AppendLine();

        AppendMoverSection(result, "## Top Buyers", "_No buyers this quarter._", topBuyers);
        result.AppendLine();
        AppendMoverSection(result, "## Top Sellers", "_No sellers this quarter._", topSellers);

        result.AppendLine();
        result.AppendLine(
            "_Δ Position Value is the change in published position value. Values normally use report-date closing prices, may fall back to filer values, and can be zero when unavailable; the change includes price movement, so a seller can show a positive Δ when the stock rose during the quarter._"
        );

        return result.ToString();

        static void AppendMoverSection(
            StringBuilder sb,
            string heading,
            string emptyMessage,
            IReadOnlyList<(
                string Name,
                string Page,
                long CurrentShares,
                long PreviousShares,
                long DeltaShares,
                long DeltaValue
            )> rows
        )
        {
            sb.AppendLine(heading);
            if (rows.Count == 0)
            {
                sb.AppendLine(emptyMessage);
                return;
            }
            var withPage = rows.Any(r => !string.IsNullOrEmpty(r.Page));
            sb.AppendNumberedTable(
                "| # | Institution | Δ Shares | Δ Position Value ($M) | Prior → New Shares |"
                    + (withPage ? " Page |" : ""),
                "|---|-------------|---------|-------------|------------------|"
                    + (withPage ? "------|" : ""),
                rows,
                (rank, m) =>
                    $"| {rank} | {m.Name} | {FormatSignedShares(m.DeltaShares)} | {FormatSignedMillions(m.DeltaValue)} | {McpFormat.WholeNumber(m.PreviousShares)} → {McpFormat.WholeNumber(m.CurrentShares)} |"
                    + (withPage ? $" {MarkdownTable.EscapeCell(m.Page, "—")} |" : "")
            );
        }
    }

    // A row can establish an entry or exit even when it contributes nothing to either delta.
    private const string MarketActivityFilerScope =
        "Each ETF ranks on its own, a company's share classes together, and entries and exits count a filer once per row. "
        + "Any 13F row counts, including options, principal amounts and zero-quantity rows.";

    [McpServerTool(
        Name = "GetMarketWide13FActivity",
        Title = "Market-Wide 13F Activity",
        ReadOnly = true
    )]
    [Description(
        "Get the market-wide 13F leaderboards for a quarter versus the prior quarter. All buckets count only filers with a 13F in both quarters. "
            + "Use new-positions or sold-out-positions to rank stocks and ETFs by how many filers started or stopped reporting them. "
            + MarketActivityFilerScope
            + " Use top-buys or top-sells to rank by Δ Value. Δ Shares and Δ Value cover common shares only. "
            + "Δ Value is the change in position value and includes price movement on held shares, so use Δ Shares to read the position change itself. Values normally use report-date closing prices, may fall back to filer values, and can be zero when unavailable. The first complete 13F quarter is published; comparisons that cross it are refused."
    )]
    public Task<string> GetMarketWide13FActivity(
        [Description("top-buys, top-sells, new-positions or sold-out-positions")] string bucket,
        [Description(
            "Quarter end, YYYY-MM-DD (default latest); an off-quarter date reads the nearest report on or before it"
        )]
            string reportDate = null,
        [Description("Stocks to return (default 20; clamped to 1-500)")] int maxResults = 20
    )
    {
        return _runner.Execute(
            async () =>
            {
                var normalizedBucket = (bucket ?? string.Empty).Trim().ToLowerInvariant();
                if (!ValidActivityBuckets.Contains(normalizedBucket))
                    return $"Unknown bucket. Use one of: {string.Join(", ", ValidActivityBuckets)}.";

                maxResults = McpLimit.Clamp(maxResults);

                var (targetDate, previousDate, windowOpen, dateNote, coverage, error) =
                    await ResolveMarketActivityDates(reportDate);
                if (error != null)
                    return error;

                if (!coverage.IsWithinCoverage || !coverage.ComparisonAvailable)
                {
                    return $"Market-wide 13F {normalizedBucket} for {FormatDate(targetDate)}\n"
                        + $"_No ranking is available. {coverage.ComparisonUnavailableReason}_";
                }

                var comparisonDate = previousDate.Value;

                // Headline + comparison subtitle.
                var result = new StringBuilder();
                result.AppendLine(
                    $"Market-wide 13F **{normalizedBucket}** for {FormatDate(targetDate)}"
                );
                result.AppendLine(PriorQuarterSubtitle(comparisonDate));
                result.AppendLine(
                    $"Complete 13F coverage begins {FormatDate(coverage.CoverageStartDate)}"
                );
                if (dateNote != null)
                    result.AppendLine(dateNote);
                if (windowOpen)
                    result.AppendLine(
                        $"Note: the {FormatDate(targetDate)} filing window is still open — "
                            + $"combined view: funds that have not filed yet carry their {FormatDate(comparisonDate)} positions."
                    );
                result.AppendLine();

                if (normalizedBucket is "top-buys" or "top-sells")
                {
                    return await RenderMarketActivityMovers(
                        normalizedBucket,
                        targetDate,
                        comparisonDate,
                        windowOpen,
                        maxResults,
                        result
                    );
                }
                else
                {
                    return await RenderMarketActivityChurn(
                        normalizedBucket,
                        targetDate,
                        comparisonDate,
                        windowOpen,
                        maxResults,
                        result
                    );
                }
            },
            "GetMarketWide13FActivity",
            $"bucket: {bucket}"
        );
    }

    private async Task<(
        DateOnly Target,
        DateOnly? Previous,
        bool WindowOpen,
        string Note,
        HoldingsCorpusStatus Coverage,
        string Error
    )> ResolveMarketActivityDates(string reportDate)
    {
        // 13F-only: the prior entry must be the prior QUARTER. The all-filings list now
        // carries daily 13D/G event dates, which would make "previous" the prior day and
        // compare a quarter-end portfolio against a single-day stake. Served from the
        // repository's process-wide cache — the live DISTINCT scan measures ~28s against a
        // 30s command timeout, so resolving off it cold timed out every first call.
        var (reportDates, pending) = await _holdingRepository.Get13FRankingQuarters();
        var pendingNote = pending is { } unranked
            ? $"The ranking for {FormatDate(unranked)} is not computed yet: the quarter's first 13Fs have only just arrived."
            : null;
        if (reportDates.Count == 0)
            return (
                default,
                null,
                false,
                null,
                null,
                pendingNote ?? "No 13F holdings data available."
            );
        var asked = TryParseReportDate(reportDate, out var parsed) ? parsed : (DateOnly?)null;
        if (pendingNote != null && asked == pending)
            return (
                default,
                null,
                false,
                null,
                null,
                $"{pendingNote} The newest quarter available is {FormatDate(reportDates[0])}."
            );

        var (targetDate, note, error) = ResolveReportDateStrict(reportDate, reportDates);
        if (error != null)
            return (default, null, false, null, null, error);
        if (pendingNote != null && (asked == null || asked > pending))
            note = JoinNotes(note, $"Note: {pendingNote}");

        var targetIndex = IndexOfDate(reportDates, targetDate);
        if (targetIndex >= reportDates.Count - 1)
        {
            var coverageWithoutPrior = _corpusCoverage.Evaluate(targetDate, null);
            return (targetDate, null, false, note, coverageWithoutPrior, null);
        }

        // While the newest quarter's filing window is open its leaderboards must use the
        // combined queries, or every fund that has not filed yet reads as a mass seller.
        var previousDate = reportDates[targetIndex + 1];
        var windowOpen = targetIndex == 0 && CombinedQuarterHelper.IsFilingWindowOpen(targetDate);
        return (
            targetDate,
            previousDate,
            windowOpen,
            note,
            _corpusCoverage.Evaluate(targetDate, previousDate),
            null
        );
    }

    private static int IndexOfDate(IReadOnlyList<DateOnly> dates, DateOnly target)
    {
        for (var i = 0; i < dates.Count; i++)
        {
            if (dates[i] == target)
                return i;
        }
        return -1;
    }

    // The market-wide surfaces rank one security at a time (GetMarketRanking): the stored rows for a
    // closed quarter or the open window's lane, a live computation only where nobody ranked yet.
    // The previous quarter is null for the first one on record.
    private async Task<MarketRanking> LoadMarketRanking(
        DateOnly targetDate,
        DateOnly? previousDate,
        bool windowOpen
    )
    {
        var cached = await GetMarketAggregateCached(
            "ranking",
            targetDate,
            previousDate,
            windowOpen,
            () => _holdingRepository.GetMarketRanking(targetDate, previousDate, windowOpen)
        );
        return await _rankedSecurities.Current(cached);
    }

    // Only resolved 13F quarter dates reach this key builder, so the process-wide lock set grows
    // by a bounded handful of keys per calendar quarter rather than by arbitrary request input.
    private static string MarketActivityCacheKey(
        string source,
        DateOnly targetDate,
        DateOnly? previousDate,
        bool windowOpen
    ) =>
        $"holdings:{source}:{(windowOpen ? "combined" : "closed")}:"
        + $"{targetDate.ToString("O", CultureInfo.InvariantCulture)}:"
        + previousDate?.ToString("O", CultureInfo.InvariantCulture);

    private sealed record VersionedMarketCacheEntry<T>(MarketRankingVersion Version, T Value);

    private async Task<T> GetMarketAggregateCached<T>(
        string source,
        DateOnly targetDate,
        DateOnly? previousDate,
        bool windowOpen,
        Func<Task<T>> factory
    )
    {
        var key = MarketActivityCacheKey(source, targetDate, previousDate, windowOpen);
        var state = await _holdingRepository.GetMarketRankingState(
            targetDate,
            previousDate,
            windowOpen
        );
        if (!state.CanCache)
        {
            _memoryCache.Remove(key);
            // A dirty quarter bypasses the process cache, but still reads the bounded snapshot.
            // Falling back to the holdings corpus here would put the 7-30s aggregates back on
            // every request for the drain's one-hour ingest cooldown. The read computes live only
            // for a quarter that was never ranked.
            return await factory();
        }

        var version = state.Version;
        if (
            _memoryCache.TryGetValue(key, out VersionedMarketCacheEntry<T> existing)
            && existing.Version == version
        )
            return existing.Value;

        _memoryCache.Remove(key);
        var cached = await _memoryCache.GetOrCreateSafeAsync(
            key,
            MarketActivityCacheDuration,
            async () => new VersionedMarketCacheEntry<T>(version, await factory())
        );
        var latestState = await _holdingRepository.GetMarketRankingState(
            targetDate,
            previousDate,
            windowOpen
        );
        if (latestState.CanCache && latestState.Version == cached.Version)
            return cached.Value;

        // A refresh can land between the first version read and the single-flight factory.
        // Re-read the version after the factory so that newly built stale entries are evicted
        // before this caller can observe them.
        _memoryCache.Remove(key);
        return await factory();
    }

    private static MarketWideStockActivity CloneActivity(MarketWideStockActivity activity) =>
        new()
        {
            CommonStockId = activity.CommonStockId,
            EquityListingId = activity.EquityListingId,
            ProductTicker = activity.ProductTicker,
            CurrentShares = activity.CurrentShares,
            PreviousShares = activity.PreviousShares,
            CurrentValue = activity.CurrentValue,
            PreviousValue = activity.PreviousValue,
            UnmatchedCurrentShares = activity.UnmatchedCurrentShares,
            UnmatchedPreviousShares = activity.UnmatchedPreviousShares,
            UnmatchedCurrentValue = activity.UnmatchedCurrentValue,
            UnmatchedPreviousValue = activity.UnmatchedPreviousValue,
            CurrentFilerCount = activity.CurrentFilerCount,
            PreviousFilerCount = activity.PreviousFilerCount,
            ListingShares = activity.ListingShares,
            ReusedSymbols = activity.ReusedSymbols,
            SharesUnavailable = activity.SharesUnavailable,
        };

    private async Task<string> RenderMarketActivityMovers(
        string normalizedBucket,
        DateOnly targetDate,
        DateOnly previousDate,
        bool windowOpen,
        int maxResults,
        StringBuilder result
    )
    {
        // Materialize the whole quarter's activity, then restate each stock's share counts onto
        // today's split basis BEFORE bucketing and the Δ Shares column. A split between the two
        // report dates sits the quarters on different bases, so a flat position would otherwise
        // read as a phantom buyer/seller. Δ Value is a dollar figure and is split-invariant (it
        // drives the ordering). The restatement is per-stock, so it cannot translate to SQL.
        // While the filing window is open the combined variant carries non-filers forward at a
        // zero delta, so only real reported moves rank. Restatement writes into the rows, so it
        // works on copies: the cached ranking must not take a second request's factors.
        var ranking = await LoadMarketRanking(targetDate, previousDate, windowOpen);
        var activity = ranking.Activity.Select(CloneActivity).ToList();
        await _marketActivityShareRestater.RestateMarketActivity(
            activity,
            targetDate,
            previousDate
        );

        var movers = activity.Where(a => a.DeltaShares != 0);
        var rows =
            normalizedBucket == "top-buys"
                ? movers.TopBuyers().Take(maxResults).ToList()
                : movers.TopSellers().Take(maxResults).ToList();
        if (rows.Count == 0)
            return result + "_No stocks or ETFs moved in this direction this quarter._";

        var labels = await LoadRankedLabels(rows.Select(r => r.Security));

        result.AppendNumberedTable(
            "| # | Ticker | Company | Δ Shares | Δ Value ($M) |",
            "|---|--------|---------|---------|-------------|",
            rows,
            (rank, r) =>
            {
                var (ticker, name) = RankedCells(labels, r.Security);
                return $"| {rank} | {ticker} | {name} | {FormatSignedShares(r.DeltaShares)} | {FormatSignedMillions(r.DeltaValue)} |";
            }
        );
        result.AppendLine();
        result.AppendLine(DeltaValueCaveat);
        return result.ToString();
    }

    private async Task<IReadOnlyDictionary<RankedSecurity, RankedSecurityLabel>> LoadRankedLabels(
        IEnumerable<RankedSecurity> securities
    )
    {
        var labels = await _rankedSecurities.Label(
            securities,
            _productNameSource == null
                ? null
                : listingIds => _productNameSource.ResolveExchangeTraded(listingIds)
        );
        if (_displayNameSource == null)
            return labels;
        var names = await McpDisplayNames.Resolve(
            _displayNameSource,
            labels
                .Where(pair => pair.Key.EquityListingId == null)
                .Select(pair => CompanyNameOf(pair.Key.EquityIssuerId, pair.Value.Name))
        );
        return labels.ToDictionary(
            pair => pair.Key,
            pair => pair.Key.EquityListingId == null
                ? pair.Value with
                {
                    Name = names.Name(CompanyNameOf(pair.Key.EquityIssuerId, pair.Value.Name)),
                }
                : pair.Value
        );
    }

    // A product nothing names shows a dash, never its trust's name.
    private static (string Ticker, string Name) RankedCells(
        IReadOnlyDictionary<RankedSecurity, RankedSecurityLabel> labels,
        RankedSecurity security
    )
    {
        var label = labels.GetValueOrDefault(security);
        return (label?.Ticker ?? "-", MarkdownTable.EscapeCell(label?.Name, "-"));
    }

    // Δ Value is the change in published position value, so it moves with the stock's own price on
    // positions merely held through the quarter. The provenance note is load-bearing because a published
    // value can instead use the filer's value or zero when report-date valuation is unavailable.
    private const string DeltaValueCaveat =
        "_Δ Value is the change in published position value. Values normally use report-date closing prices, "
        + "may fall back to filer values, and can be zero when unavailable; the change includes price movement, "
        + "not just net buying or selling — read Δ Shares for the position change itself. Both deltas count only "
        + "filers that reported a 13F for both quarters: a first-time filer's book is not a buy, and a filer that "
        + "has not filed, or withheld its positions under confidential treatment, has not sold._";

    private async Task<string> RenderMarketActivityChurn(
        string normalizedBucket,
        DateOnly targetDate,
        DateOnly previousDate,
        bool windowOpen,
        int maxResults,
        StringBuilder result
    )
    {
        // Combined while the window is open: the plain variant counts every fund that has not
        // filed yet as "exited", so sold-out-positions would rank by non-filers, not exits.
        var churn = (await LoadMarketRanking(targetDate, previousDate, windowOpen)).Churn;
        var rows = (
            normalizedBucket == "new-positions"
                ? churn.NewPositions().Take(maxResults)
                : churn.SoldOutPositions().Take(maxResults)
        ).ToList();
        if (rows.Count == 0)
            return result + "_No stocks or ETFs in this bucket this quarter._";

        var labels = await LoadRankedLabels(rows.Select(r => r.Security));

        var label = normalizedBucket == "new-positions" ? "# Filers Initiated" : "# Filers Exited";
        result.AppendNumberedTable(
            $"| # | Ticker | Company | {label} |",
            "|---|--------|---------|-------------|",
            rows,
            (rank, r) =>
            {
                var (ticker, name) = RankedCells(labels, r.Security);
                var count =
                    normalizedBucket == "new-positions" ? r.NewFilerCount : r.SoldOutFilerCount;
                // Format with InvariantCulture so the MCP markdown does not fork the
                // separators by host locale (e.g. de-DE would render 1.000).
                var countCell = McpFormat.WholeNumber(count);
                return $"| {rank} | {ticker} | {name} | {countCell} |";
            }
        );
        result.AppendLine();
        result.AppendLine(
            $"_{MarketActivityFilerScope} This count can exceed the number of filers holding at least one common share in a single listing._"
        );
        result.AppendLine(
            normalizedBucket == "new-positions"
                ? "_Counts only filers that reported a 13F for the prior quarter too: a first-time filer's book, or a return after a gap, is not a new position._"
                : "_Counts only filers that reported a 13F for this quarter too: a filer that has not filed, or withheld its positions under confidential treatment, has not sold._"
        );
        return result.ToString();
    }

    [McpServerTool(Name = "GetMostHeldStocks", Title = "Most Widely Held Stocks", ReadOnly = true)]
    [Description(
        "Rank stocks and ETFs by institutional 13F breadth for a quarter: by filer count (default), its quarterly change, total position value, conviction (filers holding it among their ten largest positions) or crowding (high-turnover and private-fund adviser shares as % of shares outstanding), the last two among those 10+ filers hold and for the newest closed quarter measured (an open or unmeasured quarter snaps to it, noted). Each ETF ranks on its own, share classes together, a filer once per row. Includes Δ filers, total value, Δ value and share of the 13F universe. Values use report-date closing prices, may fall back to filer values, and can be zero when unvalued. Rankings before the first complete quarter, and changes across it, are unavailable. Sold-out names are in GetMarketWide13FActivity. During the newest quarter's open filing window, non-filers carry prior-quarter positions (noted in output)."
    )]
    public Task<string> GetMostHeldStocks(
        [Description(
            "Quarter end, YYYY-MM-DD (default latest); an off-quarter date reads the nearest report on or before it"
        )]
            string reportDate = null,
        [Description(
            "filers (default, number of 13F filers), filersDelta (largest quarterly rise in filers), filersDeltaAsc (largest fall), value (total position value), conviction (filers holding it in their ten largest positions) or crowding (high-turnover and private-fund adviser shares as % of shares outstanding)"
        )]
            string sort = "filers",
        [Description("Stocks to return (default 25; clamped to 1-500)")] int maxResults = 25
    )
    {
        return _runner.Execute(
            async () =>
            {
                var normalizedSort = (sort ?? "filers").Trim().ToLowerInvariant();
                if (!ValidMostHeldSorts.Contains(normalizedSort))
                    return McpOutput.InvalidArgument(
                        "sort",
                        sort,
                        string.Join(", ", ValidMostHeldSorts)
                    );
                if (normalizedSort is "conviction" or "crowding")
                    return await RenderSignalsRanking(
                        reportDate,
                        normalizedSort == "crowding"
                            ? StockSignalsSort.Crowding
                            : StockSignalsSort.Conviction,
                        McpLimit.Clamp(maxResults)
                    );

                var (targetDate, previousDate, windowOpen, dateNote, coverage, error) =
                    await ResolveMarketActivityDates(reportDate);
                if (error != null)
                    return error;

                if (!coverage.IsWithinCoverage)
                {
                    return $"Most-held 13F ranking for {FormatDate(targetDate)} is unavailable. "
                        + coverage.ComparisonUnavailableReason;
                }

                var deltaSort = normalizedSort is "filersdelta" or "filersdeltaasc";
                if (deltaSort && !coverage.ComparisonAvailable)
                {
                    return $"Sort '{normalizedSort}' is unavailable for {FormatDate(targetDate)}. "
                        + coverage.ComparisonUnavailableReason
                        + " Use 'filers' or 'value' for the current-quarter ranking.";
                }

                var queryPreviousDate =
                    previousDate ?? HoldingsCorpusCoverage.PreviousQuarterEnd(targetDate);

                // Combined while the window is open — the as-filed ranking would order the
                // whole market by which funds happened to file early.
                var held = (
                    await LoadMarketRanking(targetDate, previousDate, windowOpen)
                ).Activity.Where(a => a.CurrentFilerCount > 0);
                var ranking = normalizedSort switch
                {
                    "filersdelta" => held.OrderByDescending(a =>
                            a.CurrentFilerCount - a.PreviousFilerCount
                        )
                        .ThenByDescending(a => a.CurrentFilerCount)
                        .ThenByDescending(a => a.CurrentValue)
                        .ThenBy(a => a.CommonStockId)
                        .ThenBy(a => a.EquityListingId),
                    "filersdeltaasc" => held.OrderBy(a =>
                            a.CurrentFilerCount - a.PreviousFilerCount
                        )
                        .ThenByDescending(a => a.CurrentFilerCount)
                        .ThenByDescending(a => a.CurrentValue)
                        .ThenBy(a => a.CommonStockId)
                        .ThenBy(a => a.EquityListingId),
                    "value" => held.OrderByDescending(a => a.CurrentValue)
                        .ThenByDescending(a => a.CurrentFilerCount)
                        .ThenBy(a => a.CommonStockId)
                        .ThenBy(a => a.EquityListingId),
                    _ => held.OrderByDescending(a => a.CurrentFilerCount)
                        .ThenByDescending(a => a.CurrentValue)
                        .ThenBy(a => a.CommonStockId)
                        .ThenBy(a => a.EquityListingId),
                };
                var rows = ranking.Take(McpLimit.Clamp(maxResults)).ToList();
                if (rows.Count == 0)
                    return $"No stocks or ETFs were held by 13F filers as of {FormatDate(targetDate)}.";

                var universeFilers = await GetMarketAggregateCached(
                    "universe-filers",
                    targetDate,
                    previousDate,
                    windowOpen,
                    () =>
                        _holdingRepository.Get13FUniverseFilerCount(
                            targetDate,
                            queryPreviousDate,
                            windowOpen
                        )
                );
                var labels = await LoadRankedLabels(rows.Select(r => r.Security));

                var table = RenderMostHeldStocksTable(
                    targetDate,
                    previousDate,
                    normalizedSort,
                    universeFilers,
                    coverage.ComparisonAvailable,
                    rows,
                    labels
                );
                var trailingNotes = JoinNotes(
                    dateNote,
                    $"Coverage: complete 13F data begins {FormatDate(coverage.CoverageStartDate)}.",
                    coverage.ComparisonAvailable
                        ? null
                        : $"Note: {coverage.ComparisonUnavailableReason} Delta columns are shown as —.",
                    windowOpen
                        ? $"Note: the {FormatDate(targetDate)} filing window is still open — "
                            + "funds that have not filed yet carry their prior-quarter positions."
                        : null
                );
                return trailingNotes == null ? table : $"{table}\n{trailingNotes}";
            },
            "GetMostHeldStocks",
            $"sort: {sort}, max: {maxResults}"
        );
    }

    // Conviction and crowding come from the holder-intelligence signals, measured only for closed
    // quarters; a requested quarter not measured yet snaps to the newest measured one before it.
    private async Task<string> RenderSignalsRanking(
        string reportDate,
        StockSignalsSort sort,
        int maxResults
    )
    {
        var quarters = _holderSignalsReader == null ? [] : await _holderSignalsReader.Quarters();
        if (quarters.Count == 0)
            return "Conviction and crowding rankings are not computed yet; the 13F holder-intelligence rebuild has not published a quarter with them.";
        var (targetDate, dateNote, dateError) = ResolveReportDateStrict(reportDate, quarters);
        if (dateError != null)
            return dateError;
        var rows = await _holderSignalsReader.RankQuarter(targetDate, sort);
        if (rows.Count == 0)
            return $"No stocks have holder signals for {FormatDate(targetDate)}.";
        var shown = rows.Take(maxResults).ToList();
        var labels = await LoadRankedLabels(
            shown.Where(row => row.EquityListingId != null).Select(row => row.Security)
        );
        var names = await McpDisplayNames.Resolve(
            _displayNameSource,
            shown
                .Where(row => row.EquityListingId == null)
                .Select(row => CompanyNameOf(row.Security.EquityIssuerId, row.Name))
        );
        var label = sort == StockSignalsSort.Crowding ? "crowding" : "conviction";
        var result = new StringBuilder();
        result.AppendLine(
            $"Most-held 13F stocks and ETFs as of {FormatDate(targetDate)}, sorted by {label}"
        );
        result.AppendLine(
            sort == StockSignalsSort.Crowding
                ? $"{McpFormat.WholeNumber(rows.Count)} primary listings held by at least {StockHolderSignalsCalculator.MinimumRankedFilers} filers, with a current single-class share count; crowding is shares held by high-turnover filers and private-fund advisers over shares outstanding"
                : $"{McpFormat.WholeNumber(rows.Count)} primary listings held by at least {StockHolderSignalsCalculator.MinimumRankedFilers} filers; conviction holders are filers with the issuer among their ten largest positions, so a fund of a trust with other ranked funds is left out"
        );
        result.AppendLine();
        result.AppendNumberedTable(
            "| # | Ticker | Company | # Filers | Conviction holders | % of filers | Crowding (% of shares out) | Crowding percentile | Private-fund advisers (% of shares out) | Total $ Value ($M) |",
            "|---|--------|---------|----------|--------------------|-------------|----------------------------|---------------------|-----------------------------------------|--------------------|",
            shown,
            (rank, row) =>
            {
                var signals = row.Signals;
                var (ticker, name) =
                    row.EquityListingId == null
                        ? (row.Ticker, MarkdownTable.EscapeCell(names.Name(CompanyNameOf(row.Security.EquityIssuerId, row.Name))))
                        : RankedCells(labels, row.Security);
                return $"| {rank} | {ticker} | {name} | "
                    + $"{McpFormat.WholeNumber(signals.Filers)} | "
                    + $"{McpFormat.WholeNumber(signals.ConvictionHolders)} | "
                    + $"{SignalPercent(StockHolderSignalsMath.ConvictionShare(signals))} | "
                    + $"{SignalPercent(StockHolderSignalsMath.Crowding(signals))} | "
                    + $"{(signals.CrowdingPercentile is { } percentile ? McpFormat.Invariant(percentile, "F0") : "—")} | "
                    + $"{SignalPercent(StockHolderSignalsMath.PrivateFundOwnership(signals))} | "
                    + $"{FormatMillions(signals.Value)} |";
            }
        );
        var latest = quarters[0];
        var notes = JoinNotes(
            dateNote,
            targetDate == latest
                ? null
                : $"Note: the newest measured quarter is {FormatDate(latest)}.",
            "Note: measured once the quarter's filing window closes, from each filer's own 13F; shares outstanding is the issuer's reported count of common shares dated on or before the quarter end, and a multi-class or foreign issuer, a count more than two quarters old or one below the 13F shares held shows no percentage."
        );
        return notes == null ? result.ToString() : $"{result}\n{notes}";
    }

    private static string SignalPercent(decimal? fraction) =>
        fraction is { } value ? McpFormat.Invariant(value * 100, "F2") + "%" : "—";

    private static string HeldQuartersCell(HolderPositionFacts facts) =>
        facts?.HeldQuarters is { } quarters
            ? McpFormat.WholeNumber(quarters) + (facts.HeldSinceCoverageStart ? "+" : "")
            : "—";

    // The slot is on the quarter's filing basis; the Shares column is restated onto today's, so
    // the cost per share moves by the inverse of the same factor.
    private static decimal? RestatedCostPerShare(
        HolderPositionFacts facts,
        long filedShares,
        long restatedShares
    ) =>
        facts is { CostStatus: HolderCostStatus.Estimated, EstimatedCostPerShare: { } cost }
        && filedShares > 0
        && restatedShares > 0
            ? cost * filedShares / restatedShares
            : null;

    private static string EstimatedCostCell(
        HolderPositionFacts facts,
        long filedShares,
        long restatedShares
    ) =>
        facts?.CostStatus switch
        {
            HolderCostStatus.Estimated
                when RestatedCostPerShare(facts, filedShares, restatedShares) is { } cost => "$"
                + McpFormat.Price(cost),
            HolderCostStatus.UnknownEntry => "before history",
            HolderCostStatus.Unpriced => "unpriced",
            _ => "—",
        };

    private static string RenderMostHeldStocksTable(
        DateOnly targetDate,
        DateOnly? previousDate,
        string sort,
        int universeFilers,
        bool comparisonAvailable,
        List<MarketWideStockActivity> rows,
        IReadOnlyDictionary<RankedSecurity, RankedSecurityLabel> labels
    )
    {
        var result = new StringBuilder();
        result.AppendLine($"Most-held 13F stocks and ETFs as of {FormatDate(targetDate)}");
        var comparisonNote =
            comparisonAvailable && previousDate.HasValue
                ? PriorQuarterSubtitle(previousDate.Value)
                : "No prior report quarter is available within complete coverage";
        result.AppendLine(
            $"{comparisonNote} · {McpFormat.WholeNumber(universeFilers)} filers in the 13F universe"
        );
        result.AppendLine($"Sorted by: {sort}");
        result.AppendLine();
        result.AppendNumberedTable(
            "| # | Ticker | Company | # Filers | Δ Filers (QoQ) | Total $ Value ($M) | Δ $ Value ($M) | % of 13F Universe |",
            "|---|--------|---------|----------|----------------|--------------------|----------------|-------------------|",
            rows,
            (rank, r) =>
            {
                var (ticker, name) = RankedCells(labels, r.Security);
                var pct = Percentage.Of(r.CurrentFilerCount, universeFilers);
                var deltaFilers = comparisonAvailable
                    ? FormatSignedShares(r.CurrentFilerCount - r.PreviousFilerCount)
                    : "—";
                // The change in value held by every filer, as the web ranking shows; the movers'
                // DeltaValue counts only filers with a 13F in both quarters.
                var deltaValue = comparisonAvailable
                    ? FormatSignedMillions(r.CurrentValue - r.PreviousValue)
                    : "—";
                return $"| {rank} | {ticker} | {name} | {McpFormat.WholeNumber(r.CurrentFilerCount)} | {deltaFilers} | {FormatMillions(r.CurrentValue)} | {deltaValue} | {FormatPercent(pct)}% |";
            }
        );
        return result.ToString();
    }

    [McpServerTool(
        Name = "GetInstitutionSummary",
        Title = "Institution Portfolio Summary",
        ReadOnly = true
    )]
    [Description(
        "Get the portfolio summary of an institutional 13F filer: tracked 13F value (not total firm AUM), position count, top-10 / top-25 concentration, QoQ turnover, latest and prior report dates and quarters tracked. Then its profile from regulatory records: entity type and the record that decided it, Form ADV adviser facts (regulatory assets, client base, private funds, LEI) with roster history and dated Schedule D private funds, registered funds it advises, the parent 13F filer that reports its holdings, and earlier or later CIKs; any strategy its own filed brochure states (quoted, dated, linked); and its measured style, turnover and horizon bands. Values use report-date closing prices, may fall back to filer values, and can be zero when unvalued. Find exact CIKs with SearchInstitutions."
    )]
    public Task<string> GetInstitutionSummary(
        [Description(
            "Institution name or CIK; a unique partial name resolves, an ambiguous one returns candidate CIKs"
        )]
            string institutionName,
        [Description(
            "Quarter end, YYYY-MM-DD (default the filer's latest); an off-quarter date reads the nearest report on or before it"
        )]
            string reportDate = null
    )
    {
        return _runner.Execute(
            async () =>
            {
                var (holder, reportDates, targetDate, notes, error) =
                    await ResolveHolderAndTargetDate(institutionName, reportDate);
                if (error != null)
                    return error;

                var previousDate = GetPriorReportDate(reportDates, targetDate);
                var summary = await _summaryProvider.Get(
                    holder,
                    targetDate,
                    previousDate,
                    reportDates.Count
                );
                var profile = await _holderRepository
                    .GetProfile(holder)
                    .AsNoTracking()
                    .FirstOrDefaultAsync();
                var adviserHistory = profile?.AdviserCrd is { } adviserCrd
                    ? RenderAdviserHistory(
                        adviserCrd,
                        AdviserHistory.Changes(
                            await AdviserHistory.Timeline(_holderRepository, adviserCrd)
                        ),
                        await AdviserHistory.LatestPrivateFundFiling(_holderRepository, adviserCrd)
                    )
                    : "";
                var links = await LoadHolderLinks(holder);
                var reportingParent = await LoadReportingParent(holder);
                var style = await _holderRepository
                    .GetQuarterlyMetrics(holder)
                    .Where(metrics => metrics.ReportDate <= targetDate)
                    .OrderByDescending(metrics => metrics.ReportDate)
                    .AsNoTracking()
                    .FirstOrDefaultAsync();
                var statedStrategy =
                    _strategyStatements == null ? null : await _strategyStatements.Get(holder);

                return RenderInstitutionSummaryWithLinks(
                        holder,
                        targetDate,
                        previousDate,
                        summary,
                        notes,
                        profile,
                        links,
                        reportingParent,
                        _institutionLinkBuilder,
                        await ResolveHolderHeading(holder)
                    )
                    + adviserHistory
                    + RenderStatedStrategy(statedStrategy)
                    + RenderStyleBlock(style, targetDate);
            },
            "GetInstitutionSummary",
            $"institution: {institutionName}"
        );
    }

    [McpServerTool(
        Name = "GetInstitutionBeneficialOwnership",
        Title = "Institution 13D and 13G Stakes",
        ReadOnly = true
    )]
    [Description(
        "Get the Schedule 13D and 13G stakes a named institution has disclosed: its latest filing on each listed security with the event and filing dates, accession, shares (on today's split basis), percent of class, change since its previous filing on it, a 13D's Item 4 purpose where described, and a status: current; unconfirmed (no filing in 24 months; the stake stays in force until amended, so it is kept and never assumed sold); below 5% (the final amendment that ends the duty to amend, not necessarily the holding); exited (no shares); or security retired (no longer trades in the US). Current and unconfirmed stakes list by default; includeHistory adds the rest. These are event-dated 5% stakes, not a quarter-end portfolio: GetInstitutionPortfolio covers the 13F book. Find exact CIKs with SearchInstitutions; a filer of only 13D or 13G resolves too."
    )]
    public Task<string> GetInstitutionBeneficialOwnership(
        [Description(
            "Institution name or CIK; a unique partial name resolves, an ambiguous one returns candidate CIKs"
        )]
            string institutionName,
        [Description(
            "Also list stakes below 5%, exited, or on securities that no longer trade (default false)"
        )]
            bool includeHistory = false,
        [Description("Stakes to return (default 20; clamped to 1-500)")] int maxResults = 20,
        [Description("Stakes to skip, for paging")] int offset = 0
    )
    {
        return _runner.Execute(
            async () =>
            {
                var (holder, _, error) = await ResolveHolderByName(institutionName);
                if (error != null)
                    return error;
                var stakes = await _holderBeneficialOwnershipReader.Read(holder);
                var shown = includeHistory
                    ? stakes
                    : stakes.Where(stake => Schedule13DGStatus.IsHeld(stake.Status)).ToList();
                var hidden = stakes.Count - shown.Count;
                var filer = $"{MarkdownTable.EscapeCell(holder.Name, "—")} (CIK {holder.Cik})";
                var filerPage = _institutionLinkBuilder?.BuildInstitutionUrl(
                    holder.Cik,
                    holder.Name
                );
                if (shown.Count == 0)
                {
                    var empty =
                        hidden > 0
                            ? $"No current Schedule 13D or 13G stake for {filer}. {HiddenNote(hidden)}"
                            : $"No Schedule 13D or 13G filings on record for {filer}.";
                    return string.IsNullOrEmpty(filerPage) ? empty : $"{empty}\nPage: {filerPage}";
                }
                maxResults = McpLimit.Clamp(maxResults);
                offset = McpLimit.ClampOffset(offset);
                var page = shown.Skip(offset).Take(maxResults).ToList();
                if (page.Count == 0)
                    return McpOutput.PagedTruncationNote(0, shown.Count, offset);
                return RenderInstitutionBeneficialOwnership(
                    filer,
                    shown.Count,
                    hidden,
                    includeHistory,
                    page,
                    offset,
                    filerPage
                );
            },
            "GetInstitutionBeneficialOwnership",
            $"institution: {institutionName}, includeHistory: {includeHistory}, maxResults: {maxResults}, offset: {offset}"
        );
    }

    private static string HiddenNote(int hidden) =>
        $"{McpFormat.WholeNumber(hidden)} {(hidden == 1 ? "stake" : "stakes")} reported below 5%, exited or on a retired security {(hidden == 1 ? "is" : "are")} listed with includeHistory=true.";

    private static string RenderInstitutionBeneficialOwnership(
        string filer,
        int total,
        int hidden,
        bool includeHistory,
        List<HolderBeneficialOwnershipStake> page,
        int offset,
        string filerPage = null
    )
    {
        var result = new StringBuilder();
        result.AppendLine($"## Schedule 13D and 13G stakes of {filer}");
        if (!string.IsNullOrEmpty(filerPage))
            result.AppendLine($"Page: {filerPage}");
        result.AppendLine(
            $"{McpFormat.WholeNumber(total)} {(total == 1 ? "stake" : "stakes")}"
                + (includeHistory ? "" : " held at or above 5%")
                + ", each on the filer's latest 13D or 13G for the security, newest event first; shares restated onto today's split basis."
                + (hidden > 0 ? " " + HiddenNote(hidden) : "")
        );
        result.AppendLine();
        result.AppendLine(
            "| # | Ticker | Company | Schedule | Event date | Filed | Shares | % of class | Change | Status | Accession |"
        );
        result.AppendLine(
            "|---|--------|---------|----------|------------|-------|--------|------------|--------|--------|-----------|"
        );
        var rank = offset;
        var purposes = new List<string>();
        foreach (var stake in page)
        {
            rank++;
            var ticker =
                stake.CurrentTicker != null
                && !string.Equals(stake.CurrentTicker, stake.Ticker, StringComparison.Ordinal)
                    ? $"{stake.Ticker} (now {stake.CurrentTicker})"
                    : stake.Ticker ?? "—";
            var change = stake.ChangeShares is { } delta
                ? $"{(delta > 0 ? "+" : "")}{McpFormat.WholeNumber(delta)} since {FormatDate(stake.PriorEventDate!.Value)}"
                : "—";
            var shares =
                McpFormat.WholeNumber(stake.Shares) + (stake.SplitUnresolved ? " (as filed)" : "");
            result.AppendLine(
                $"| {rank} | {ticker} | {MarkdownTable.EscapeCell(stake.IssuerName, "—")} | "
                    + $"{StockOwnershipTools.FormLabel(stake.FilingType, stake.IsAmendment)}{StockOwnershipTools.RuleText(stake.Rules)} | "
                    + $"{FormatDate(stake.EventDate)} | {FormatDate(stake.FilingDate)} | {shares} | "
                    + $"{(stake.PercentOfClass is { } percent ? McpFormat.Invariant(percent, "0.##") + "%" : "—")} | {change} | "
                    + $"{StockOwnershipTools.StatusText(stake.Status, stake.EventDate, stake.DelistedOn)} | {stake.AccessionNumber ?? "—"} |"
            );
            if (stake.Purpose != null)
                purposes.Add($"- {stake.Ticker}: {stake.Purpose.Summary}");
        }
        if (purposes.Count > 0)
        {
            result.AppendLine();
            result.AppendLine("Purpose (Item 4) stated on the 13D:");
            foreach (var purpose in purposes)
                result.AppendLine(purpose);
        }
        result.AppendLine();
        result.AppendLine(
            "_A 13D or 13G stays in force until its filer amends it: a stake with no filing in 24 months is kept and labelled unconfirmed, never assumed sold; an amendment reporting under 5% ends the filer's duty to amend, not necessarily the holding. These are event-dated stakes, not a quarter-end portfolio; GetInstitutionPortfolio covers the 13F book._"
        );
        result.Append(McpOutput.PagedTruncationNote(page.Count, total, offset));
        return result.ToString().TrimEnd();
    }

    private Task<List<HolderLinkRow>> LoadHolderLinks(InstitutionalHolder holder) =>
        _holderRepository
            .GetSuccessions(holder)
            .AsNoTracking()
            .Select(succession => new HolderLinkRow
            {
                ContinuesHere = succession.SuccessorHolderId == holder.Id,
                PredecessorName = succession.PredecessorHolder.Name,
                PredecessorCik = succession.PredecessorHolder.Cik,
                SuccessorName = succession.SuccessorHolder.Name,
                SuccessorCik = succession.SuccessorHolder.Cik,
                PredecessorLastReportDate = succession.PredecessorLastReportDate,
                SuccessorFirstReportDate = succession.SuccessorFirstReportDate,
            })
            .ToListAsync();

    // The firm's own description from the documents it filed, kept apart from the measured bands.
    internal const int AdviserHistoryRows = 12;

    // The adviser's roster history as visible changes, newest first, then its newest Schedule D
    // private funds with their filing date; SEC's bulk archive of those ends with 2024 filings.
    internal static string RenderAdviserHistory(
        int crd,
        IReadOnlyList<AdviserFacts> changes,
        FormAdvPrivateFundFiling scheduleD
    )
    {
        if (changes.Count == 0 && scheduleD == null)
            return "";
        var result = new StringBuilder();
        if (changes.Count > 0)
        {
            result.AppendLine();
            result.AppendLine(
                $"**Form ADV history** (CRD {crd}; each row is a run of monthly rosters with the same figures, newest first):"
            );
            result.AppendLine();
            result.AppendLine(
                "| Rosters | Roster | Regulatory assets | Client base | Pooled vehicles | Private funds |"
            );
            result.AppendLine(
                "|---------|--------|-------------------|-------------|-----------------|---------------|"
            );
            foreach (var facts in changes.Take(AdviserHistoryRows))
                result.AppendLine(
                    $"| {FormatDate(facts.Since)} to {FormatDate(facts.Until)} | {facts.Registration.NameForHumans()} | {(facts.RegulatoryAum is { } aum ? $"${McpFormat.WholeNumber(aum)}" : "—")} | {(facts.ClientBase == HolderClientBase.Unknown ? "—" : $"{facts.ClientBase.NameForHumans()}{(facts.ClientBaseAumShare is { } share ? $" {McpFormat.Invariant(share * 100, "F1")}%" : "")}")} | {(facts.PooledVehicleAumShare is { } pooled ? $"{McpFormat.Invariant(pooled * 100, "F1")}%" : "—")} | {RosterPrivateFunds(facts)} |"
                );
            if (changes.Count > AdviserHistoryRows)
                result.AppendLine(
                    $"_{changes.Count - AdviserHistoryRows} earlier changes not shown._"
                );
            result.AppendLine("_The history starts with SEC's December 2019 roster._");
        }
        if (scheduleD != null)
        {
            result.AppendLine();
            result.AppendLine(
                $"**Private funds on Schedule D 7.B.(1)**, as filed {FormatDate(scheduleD.FiledOn)} (SEC's bulk Form ADV archive ends with 2024 filings): {ScheduleDFunds(scheduleD)}"
            );
        }
        return result.ToString();
    }

    private static string RosterPrivateFunds(AdviserFacts facts) =>
        facts.AdvisesPrivateFunds switch
        {
            false => "None reported",
            null => "—",
            true => facts.PrivateFundCount is { } count
                ? $"{McpFormat.WholeNumber(count)} funds{(facts.PrivateFundGrossAssets is { } gross ? $", ${McpFormat.WholeNumber(gross)} gross assets" : "")}"
                : "Advises private funds",
        };

    private static string ScheduleDFunds(FormAdvPrivateFundFiling filing)
    {
        if (filing.FundCount == 0)
            return "no private funds listed.";
        var byType = ScheduleDFundType
            .Of(filing)
            .Select(type =>
                $"{type.Type.NameForHumans()} ${McpFormat.WholeNumber(type.GrossAssets)} ({McpFormat.WholeNumber(type.Count)})"
            );
        return $"{McpFormat.WholeNumber(filing.FundCount)} funds, ${McpFormat.WholeNumber(filing.GrossAssets)} gross assets; {string.Join(", ", byType)}.";
    }

    private static string RenderStatedStrategy(IReadOnlyList<HolderStatedStrategy> strategies)
    {
        var result = new StringBuilder();
        foreach (var strategy in strategies ?? [])
        {
            if (strategy.Statements.Count == 0)
                continue;
            result.AppendLine();
            result.AppendLine(
                $"**Stated strategy ({strategy.SourceName}, {FormatDate(strategy.AsOf)})** (the firm's own description; it never decides the holder type or style bands):"
            );
            result.AppendLine();
            foreach (var statement in strategy.Statements)
                result.AppendLine($"- {statement.Category}: \"{OneLine(statement.Quote)}\"");
            if (!string.IsNullOrWhiteSpace(strategy.SourceUrl))
            {
                result.AppendLine();
                result.AppendLine($"_Source: {strategy.SourceUrl}_");
            }
        }
        return result.ToString();
    }

    private static string OneLine(string text) =>
        string.Join(' ', (text ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries));

    // The 13F filer the stored parent links name as reporting this holder's holdings, if any.
    private async Task<ReportingParentRow> LoadReportingParent(InstitutionalHolder holder)
    {
        if (CikNormalizer.Canonicalize(holder.Cik) is not { } cik)
            return null;
        var parentCik = await _holderRepository
            .GetRollups([cik])
            .AsNoTracking()
            .Select(rollup => rollup.ReportingParentCik)
            .FirstOrDefaultAsync();
        if (parentCik == null || parentCik == cik)
            return null;
        var parent = await _holderRepository.GetByCik(parentCik);
        return new ReportingParentRow(parent?.Cik ?? parentCik, parent?.Name, parent != null);
    }

    // The holder's bands in the newest measured quarter on or before the summary's quarter.
    private static string RenderStyleBlock(HolderQuarterlyMetrics style, DateOnly targetDate)
    {
        var result = new StringBuilder();
        result.AppendLine();
        if (style == null)
        {
            result.AppendLine("**Style** (measured from the filed 13F book):");
            result.AppendLine(
                $"_No quarter on or before {FormatDate(targetDate)} is measured; {StyleMeasuredWhen}._"
            );
            return result.ToString();
        }
        result.AppendLine(
            $"**Style** (measured from the filed 13F book for {FormatDate(style.ReportDate)}{(style.ReportDate == targetDate ? "" : ", the newest measured quarter")}, never the firm's own description):"
        );
        result.AppendLine();
        result.AppendLine("| Band | Measurement |");
        result.AppendLine("|------|-------------|");
        result.AppendLine($"| Style | {HolderStyleDescriptions.Style(style)} |");
        result.AppendLine($"| Turnover | {HolderStyleDescriptions.Turnover(style)} |");
        result.AppendLine($"| Horizon | {HolderStyleDescriptions.Horizon(style)} |");
        if (HolderStyleDescriptions.BenchmarkSummary(style) is { } benchmark)
            result.AppendLine($"| Benchmark | {benchmark} |");
        result.AppendLine();
        result.AppendLine(
            "_GetInstitutionStyleHistory shows these measurements for every quarter, with the thresholds._"
        );
        return result.ToString();
    }

    [McpServerTool(
        Name = "GetInstitutionStyleHistory",
        Title = "Institution Style History",
        ReadOnly = true
    )]
    [Description(
        "Get an institutional 13F filer's portfolio style quarter by quarter, measured from its filed common-share book: style band (index-like, systematic-like, concentrated, diversified active), turnover band, holding-horizon band, and the measurements behind them (equity value, stock count, active share against every 13F filer's combined book and the closest benchmark, sector active share, top 10 weight, effective positions, trailing annual turnover, value-weighted holding period). The newest quarter adds active share against each benchmark: S&P 500, S&P MidCap 400, S&P SmallCap 600, Russell 1000, Russell 2000, Nasdaq-100 and Dow Jones Industrial Average. Bands are measurements with stated thresholds, never the firm's own description. Closed quarters only, once the filing window closes."
    )]
    public Task<string> GetInstitutionStyleHistory(
        [Description(
            "Institution name or CIK; a unique partial name resolves, an ambiguous one returns candidate CIKs"
        )]
            string institutionName,
        [Description("Measured quarters to return, newest first (default 8; clamped to 1-40)")]
            int maxPeriods = 8
    )
    {
        return _runner.Execute(
            async () =>
            {
                var (holder, reportDates, _, notes, error) = await ResolveHolderAndTargetDate(
                    institutionName,
                    null,
                    nameFiling: false
                );
                if (error != null)
                    return error;

                var periods = Math.Clamp(maxPeriods, 1, MaxStylePeriods);
                var rows = await _holderRepository
                    .GetQuarterlyMetrics(holder)
                    .OrderByDescending(metrics => metrics.ReportDate)
                    .Take(periods)
                    .AsNoTracking()
                    .ToListAsync();
                var links = await LoadHolderLinks(holder);
                var latestBenchmarks =
                    rows.Count == 0
                        ? []
                        : await _holderRepository
                            .GetQuarterlyBenchmarkActiveShares(holder)
                            .Where(row => row.ReportDate == rows[0].ReportDate)
                            .AsNoTracking()
                            .ToListAsync();
                return RenderStyleHistory(
                    holder,
                    reportDates[0],
                    rows,
                    latestBenchmarks,
                    notes,
                    links,
                    _institutionLinkBuilder,
                    await ResolveHolderHeading(holder)
                );
            },
            "GetInstitutionStyleHistory",
            $"institution: {institutionName}, maxPeriods: {maxPeriods}"
        );
    }

    private const int MaxStylePeriods = 40;

    private static string RenderStyleHistory(
        InstitutionalHolder holder,
        DateOnly latestReportDate,
        IReadOnlyList<HolderQuarterlyMetrics> rows,
        IReadOnlyList<HolderQuarterlyBenchmarkActiveShare> latestBenchmarks,
        string notes,
        IReadOnlyList<HolderLinkRow> links,
        IInstitutionLinkBuilder institutionLinkBuilder = null,
        string holderName = null
    )
    {
        var result = new StringBuilder();
        var holderPage = institutionLinkBuilder?.BuildInstitutionUrl(holder.Cik, holder.Name);
        if (rows.Count == 0)
        {
            result.AppendLine(
                $"No style measurements for **{holderName ?? holder.Name}** (CIK {holder.Cik}); {StyleMeasuredWhen}."
            );
            if (!string.IsNullOrEmpty(holderPage))
                result.AppendLine($"Page: {holderPage}");
            if (notes != null)
                result.AppendLine(notes);
            AppendStyleLinkNotes(result, links, institutionLinkBuilder);
            return result.ToString();
        }

        var latest = rows[0];
        result.AppendLine(
            $"Style history of **{holderName ?? holder.Name}** (CIK {holder.Cik}), {rows.Count} measured {(rows.Count == 1 ? "quarter" : "quarters")} through {FormatDate(latest.ReportDate)}"
        );
        if (!string.IsNullOrEmpty(holderPage))
            result.AppendLine($"Page: {holderPage}");
        if (notes != null)
            result.AppendLine(notes);
        if (latestReportDate > latest.ReportDate)
            result.AppendLine(
                $"Note: its {FormatDate(latestReportDate)} 13F is not measured yet; {StyleMeasuredWhen}."
            );
        result.AppendLine();
        result.AppendLine(
            "| Quarter | Style | Turnover | Horizon | Equity value ($M) | Stocks | Active share (13F book) | Closest benchmark | Sector active share | Top 10 weight | Effective positions | Annual turnover | Holding period (qtrs) |"
        );
        result.AppendLine(
            "|---------|-------|----------|---------|-------------------|--------|-------------------------|-------------------|---------------------|---------------|---------------------|-----------------|-----------------------|"
        );
        foreach (var row in rows)
            result.AppendLine(
                $"| {FormatDate(row.ReportDate)} | {StyleCell(row)} | {row.TurnoverBand.NameForHumans()} | {row.HorizonBand.NameForHumans()} | "
                    + $"{FormatMillions(row.EquityAum)} | {McpFormat.WholeNumber(row.StockCount)} | "
                    + $"{FractionCell(row.AggregateActiveShare)} | {ClosestBenchmarkCell(row)} | "
                    + $"{FractionCell(row.SectorActiveShare)} | {FractionCell(row.TopTenWeight)} | "
                    + $"{DecimalCell(row.EffectivePositions)} | {FractionCell(row.TrailingAnnualTurnover)} | "
                    + $"{DecimalCell(row.ValueWeightedTenureQuarters)} |"
            );

        result.AppendLine();
        result.AppendLine($"**Latest quarter, {FormatDate(latest.ReportDate)}:**");
        result.AppendLine($"- {HolderStyleDescriptions.Style(latest)}");
        result.AppendLine($"- {HolderStyleDescriptions.Turnover(latest)}");
        result.AppendLine($"- {HolderStyleDescriptions.Horizon(latest)}");
        if (HolderStyleDescriptions.BenchmarkSummary(latest) is { } closest)
            result.AppendLine($"- {closest}");
        AppendBenchmarkTable(result, latest.ReportDate, latestBenchmarks);
        result.AppendLine();
        result.AppendLine($"_{HolderStyleDescriptions.Methodology}_");
        AppendStyleLinkNotes(result, links, institutionLinkBuilder);
        return result.ToString();
    }

    // The newest quarter's active share against every benchmark, closest first.
    private static void AppendBenchmarkTable(
        StringBuilder result,
        DateOnly reportDate,
        IReadOnlyList<HolderQuarterlyBenchmarkActiveShare> benchmarks
    )
    {
        if (benchmarks.Count == 0)
            return;
        result.AppendLine();
        result.AppendLine(
            $"**Active share by benchmark, {FormatDate(reportDate)}** (measured over the benchmark names matched to tracked stocks; overlap is the benchmark's weight in names the filer holds; coverage is the share of the benchmark's weight matched, and one under {(int)(HolderBenchmark.DefaultMinimumCoverage * 100)}% is never the closest):"
        );
        result.AppendLine();
        result.AppendLine("| Benchmark | As of | Active share | Overlap | Coverage |");
        result.AppendLine("|-----------|-------|--------------|---------|----------|");
        foreach (
            var row in benchmarks
                .OrderBy(row => row.ActiveShare)
                .ThenBy(row => HolderBenchmarkCatalog.Order(row.BenchmarkKey))
        )
            result.AppendLine(
                $"| {BenchmarkLabel(row.BenchmarkKey)} | {FormatDate(row.BenchmarkAsOf)} | {FractionCell(row.ActiveShare)} | {FractionCell(row.Overlap)} | {FractionCell(row.Coverage)} |"
            );
    }

    private static string BenchmarkLabel(string key) =>
        key == HolderBenchmarkCatalog.Aggregate
            ? "13F combined book"
            : HolderBenchmarkCatalog.Name(key) ?? key;

    // The closest benchmark with the book's active share against it and, for a published index,
    // the date its weights are as of.
    private static string ClosestBenchmarkCell(HolderQuarterlyMetrics row)
    {
        if (row is not { ClosestBenchmark: { } key, ClosestActiveShare: { } activeShare })
            return "—";
        if (key == HolderBenchmarkCatalog.Aggregate)
            return $"{BenchmarkLabel(key)} {FractionCell(activeShare)}";
        var name = MarkdownTable.EscapeCell(row.ClosestBenchmarkName ?? BenchmarkLabel(key), "—");
        var asOf = row.ClosestBenchmarkAsOf is { } date ? $" ({FormatDate(date)})" : "";
        return $"{name} {FractionCell(activeShare)}{asOf}";
    }

    // An index-like band names the measurement that placed it, since two different tests can.
    private static string StyleCell(HolderQuarterlyMetrics row) =>
        row.StyleBand == HolderStyleBand.IndexLike
            ? $"{HolderBucketTokens.StyleLabel(row.StyleBand)} ({row.IndexLikeEvidence.NameForHumans().ToLowerInvariant()})"
            : HolderBucketTokens.StyleLabel(row.StyleBand);

    private static string FractionCell(decimal? fraction) =>
        fraction is { } value ? $"{FormatPercent(value * 100)}%" : "—";

    private static string DecimalCell(decimal? value) =>
        value is { } number ? FormatPercent(number) : "—";

    // Measurements stay with the CIK that filed them, so a CIK change splits the history.
    private static void AppendStyleLinkNotes(
        StringBuilder result,
        IReadOnlyList<HolderLinkRow> links,
        IInstitutionLinkBuilder institutionLinkBuilder = null
    )
    {
        foreach (var link in links.OrderBy(link => link.SuccessorFirstReportDate))
        {
            var page = link.ContinuesHere
                ? institutionLinkBuilder?.BuildInstitutionUrl(
                    link.PredecessorCik,
                    link.PredecessorName
                )
                : institutionLinkBuilder?.BuildInstitutionUrl(
                    link.SuccessorCik,
                    link.SuccessorName
                );
            var pageSuffix = string.IsNullOrEmpty(page) ? "" : $" Page: {page}.";
            result.AppendLine(
                link.ContinuesHere
                    ? $"_Quarters through {FormatDate(link.PredecessorLastReportDate)} were filed under {link.PredecessorName} (CIK {link.PredecessorCik}); pass that CIK for its earlier style history.{pageSuffix}_"
                    : $"_From {FormatDate(link.SuccessorFirstReportDate)} these 13F reports continue under {link.SuccessorName} (CIK {link.SuccessorCik}); pass that CIK for later quarters.{pageSuffix}_"
            );
        }
    }

    private static string RenderInstitutionSummary(
        InstitutionalHolder holder,
        DateOnly targetDate,
        DateOnly? previousDate,
        InstitutionPortfolioSummary summary,
        string notes = null,
        InstitutionalHolderProfile profile = null,
        IReadOnlyList<HolderLinkRow> links = null,
        ReportingParentRow reportingParent = null
    ) =>
        RenderInstitutionSummaryWithLinks(
            holder,
            targetDate,
            previousDate,
            summary,
            notes,
            profile,
            links,
            reportingParent,
            null
        );

    private static string RenderInstitutionSummaryWithLinks(
        InstitutionalHolder holder,
        DateOnly targetDate,
        DateOnly? previousDate,
        InstitutionPortfolioSummary summary,
        string notes,
        InstitutionalHolderProfile profile,
        IReadOnlyList<HolderLinkRow> links,
        ReportingParentRow reportingParent,
        IInstitutionLinkBuilder institutionLinkBuilder,
        string holderName = null
    )
    {
        var result = new StringBuilder();
        result.AppendLine($"Portfolio summary — **{holderName ?? holder.Name}** as of {FormatDate(targetDate)}");
        if (previousDate.HasValue)
            result.AppendLine(PriorQuarterSubtitle(previousDate.Value));
        if (notes != null)
            result.AppendLine(notes);
        result.AppendLine();
        result.AppendLine("| Metric | Value |");
        result.AppendLine("|--------|-------|");
        // The CIK is how a caller chains this fund into every other institution route, and
        // a name-resolved lookup has no other way to learn it.
        result.AppendLine($"| CIK | {holder.Cik} |");
        var holderPage = institutionLinkBuilder?.BuildInstitutionUrl(holder.Cik, holder.Name);
        if (!string.IsNullOrEmpty(holderPage))
            result.AppendLine($"| Page | {MarkdownTable.EscapeCell(holderPage)} |");
        result.AppendLine($"| Tracked 13F value | ${McpFormat.WholeNumber(summary.ReportedAum)} |");
        result.AppendLine($"| # Positions | {McpFormat.WholeNumber(summary.PositionCount)} |");
        result.AppendLine(
            $"| Top 10 concentration | {FormatPercent(summary.Top10ConcentrationPercent)}% |"
        );
        result.AppendLine(
            $"| Top 25 concentration | {FormatPercent(summary.Top25ConcentrationPercent)}% |"
        );
        result.AppendLine($"| QoQ turnover | {FormatPercent(summary.QoQTurnoverPercent)}% |");
        result.AppendLine($"| Quarters tracked | {summary.QuartersReported} |");
        result.AppendLine();
        result.AppendLine(
            "_Tracked 13F value is the published value of positions this platform tracks — normally based on report-date closing prices, with filer-value fallback; an unavailable valuation can contribute zero. It excludes cash, bonds, non-U.S. holdings, short stock, and untracked securities, and is NOT the firm's total assets under management. It includes the notional value of reported put and call positions, so an option-heavy filer can show a value far larger than the equity it owns._"
        );
        result.AppendLine(
            "_Quarters tracked counts the 13F quarters in this database, not the filer's full filing history._"
        );
        result.AppendLine(
            "_QoQ turnover = (Σ |Δ shares × current price proxy|) / (2 × tracked 13F value), where the per-share price proxy is the current quarter's Value / Shares._"
        );
        // The style measurements count issuers on the common-share book, so the two blocks can differ.
        result.AppendLine(
            "_# Positions and the top 10 / top 25 concentration count each listed share class as its own position and include option notional. The style measurements count issuers on the common-share book (share classes of one company are one stock, options are left out), so their stock count and top 10 weight can differ from these._"
        );

        AppendHolderProfile(result, profile, links ?? [], reportingParent, institutionLinkBuilder);
        AppendConfidentialTreatmentWarning(result, holder, "portfolio");

        return result.ToString();
    }

    // The holder's classification and the records behind it, the 13F filer that reports its
    // holdings, and the CIKs its 13F reports continue from or under.
    private static void AppendHolderProfile(
        StringBuilder result,
        InstitutionalHolderProfile profile,
        IReadOnlyList<HolderLinkRow> links,
        ReportingParentRow reportingParent,
        IInstitutionLinkBuilder institutionLinkBuilder = null
    )
    {
        result.AppendLine();
        result.AppendLine("**Holder profile** (regulatory records, never the name):");
        if (profile == null)
            result.AppendLine("_Not yet classified; profiles refresh with each 13F import cycle._");
        if (profile == null && links.Count == 0 && reportingParent == null)
            return;
        result.AppendLine();
        result.AppendLine("| Field | Value |");
        result.AppendLine("|-------|-------|");
        if (profile != null)
            AppendProfileRows(result, profile);
        if (reportingParent != null)
        {
            var parentPage = reportingParent.HasStoredHolder
                ? institutionLinkBuilder?.BuildInstitutionUrl(
                    reportingParent.Cik,
                    reportingParent.Name
                )
                : null;
            var parentPageSuffix = string.IsNullOrEmpty(parentPage)
                ? ""
                : $", Page: {MarkdownTable.EscapeCell(parentPage)}";
            result.AppendLine(
                $"| Parent | {(reportingParent.Name == null ? $"CIK {reportingParent.Cik}" : $"{reportingParent.Name} ({reportingParent.Cik})")}, whose 13F filings report this filer's holdings{parentPageSuffix} |"
            );
        }
        foreach (
            var link in links
                .OrderBy(link => link.SuccessorFirstReportDate)
                .ThenBy(link => link.ContinuesHere ? link.PredecessorCik : link.SuccessorCik)
        )
        {
            var linkPage = link.ContinuesHere
                ? institutionLinkBuilder?.BuildInstitutionUrl(
                    link.PredecessorCik,
                    link.PredecessorName
                )
                : institutionLinkBuilder?.BuildInstitutionUrl(
                    link.SuccessorCik,
                    link.SuccessorName
                );
            var linkPageSuffix = string.IsNullOrEmpty(linkPage)
                ? ""
                : $", Page: {MarkdownTable.EscapeCell(linkPage)}";
            result.AppendLine(
                link.ContinuesHere
                    ? $"| Earlier CIK | {link.PredecessorName} ({link.PredecessorCik}), last 13F {FormatDate(link.PredecessorLastReportDate)}, continued here from {FormatDate(link.SuccessorFirstReportDate)}{linkPageSuffix} |"
                    : $"| Later CIK | {link.SuccessorName} ({link.SuccessorCik}) continues these 13F reports from {FormatDate(link.SuccessorFirstReportDate)}{linkPageSuffix} |"
            );
        }
    }

    private static void AppendProfileRows(StringBuilder result, InstitutionalHolderProfile profile)
    {
        result.AppendLine($"| Holder type | {EntityTypeEvidence(profile)} |");
        if (profile.HasConflictingEvidence)
            result.AppendLine(
                "| Conflicting evidence | Current records imply more than one type; the first in precedence decides |"
            );
        if (profile.AdviserCrd is { } crd)
            result.AppendLine(
                $"| Form ADV adviser | CRD {crd}{AsOf(profile.AdviserAsOf)}{(profile.RegulatoryAum is { } aum ? $", ${McpFormat.WholeNumber(aum)} regulatory assets" : "")} |"
            );
        if (profile.ClientBase != HolderClientBase.Unknown)
            result.AppendLine(
                $"| Client base | {profile.ClientBase.NameForHumans()}{Share(profile.ClientBaseAumShare)} |"
            );
        if (profile.PooledVehicleAumShare is { } pooled)
            result.AppendLine(
                $"| Pooled investment vehicles | {McpFormat.Invariant(pooled * 100, "F1")}% of regulatory assets |"
            );
        if (profile.AdvisesPrivateFunds is { } advisesPrivateFunds)
            result.AppendLine(
                $"| Private funds | {(advisesPrivateFunds ? PrivateFunds(profile) : "None reported")} |"
            );
        if (profile.AdvisedSeriesCount > 0)
            result.AppendLine(
                $"| Registered funds advised | {McpFormat.WholeNumber(profile.AdvisedSeriesCount)} series ({McpFormat.WholeNumber(profile.IndexSeriesCount)} index, {McpFormat.WholeNumber(profile.EtfSeriesCount)} ETF){(profile.AdvisedNetAssets is { } net ? $", ${McpFormat.WholeNumber((long)net)} net assets" : "")}{AsOf(profile.AdvisedSeriesAsOf, "N-CEN")} |"
            );
        if (!string.IsNullOrEmpty(profile.Lei))
            result.AppendLine($"| LEI | {profile.Lei} |");
        if (!string.IsNullOrEmpty(profile.Sic))
            result.AppendLine($"| SIC code | {profile.Sic} |");
    }

    private static string EntityTypeEvidence(InstitutionalHolderProfile profile)
    {
        if (profile.EntityTypeSource is not { } source)
            return "Unknown (no regulatory record decides a type)";
        var key = source switch
        {
            HolderEvidenceSource.FormAdvRoster => $"CRD {profile.EntityTypeSourceKey}",
            HolderEvidenceSource.SecFilerProfile =>
                $"CIK {profile.EntityTypeSourceKey}{(string.IsNullOrEmpty(profile.Sic) ? "" : $", SIC {profile.Sic}")}",
            _ => $"accession {profile.EntityTypeSourceKey}",
        };
        return $"{profile.EntityType.NameForHumans()} ({source.NameForHumans()}, {key}{AsOf(profile.EntityTypeAsOf)})";
    }

    private static string PrivateFunds(InstitutionalHolderProfile profile)
    {
        var parts = new List<string>();
        if (profile.PrivateFundCount is { } count)
            parts.Add($"{McpFormat.WholeNumber(count)} funds");
        if (profile.PrivateFundFocus == PrivateFundFocus.Mixed)
            parts.Add("no fund type more than half");
        else if (profile.PrivateFundFocus != PrivateFundFocus.None)
            parts.Add($"mostly {profile.PrivateFundFocus.NameForHumans().ToLowerInvariant()}");
        if (profile.PrivateFundGrossAssets is { } gross)
            parts.Add($"${McpFormat.WholeNumber(gross)} gross assets");
        return parts.Count == 0 ? "Yes" : string.Join(", ", parts);
    }

    private static string Share(decimal? share) =>
        share is { } value
            ? $" ({McpFormat.Invariant(value * 100, "F1")}% of regulatory assets)"
            : "";

    private static string AsOf(DateOnly? date, string source = null) =>
        date is { } value
            ? $", {(source == null ? "" : $"{source} ")}as of {FormatDate(value)}"
            : "";

    private sealed record ReportingParentRow(string Cik, string Name, bool HasStoredHolder = true);

    private sealed class HolderLinkRow
    {
        /// <summary>True when the summarised holder is the successor: its reports continue here.</summary>
        public bool ContinuesHere { get; init; }
        public string PredecessorName { get; init; }
        public string PredecessorCik { get; init; }
        public string SuccessorName { get; init; }
        public string SuccessorCik { get; init; }
        public DateOnly PredecessorLastReportDate { get; init; }
        public DateOnly SuccessorFirstReportDate { get; init; }
    }

    private static string RenderSectorAllocationTable(
        InstitutionalHolder holder,
        DateOnly targetDate,
        List<IndustryAllocationSlice> slices,
        string groupLabel = "Industry",
        string notes = null
    ) => RenderSectorAllocationTableWithLinks(holder, targetDate, slices, groupLabel, notes, null);

    private static string RenderSectorAllocationTableWithLinks(
        InstitutionalHolder holder,
        DateOnly targetDate,
        List<IndustryAllocationSlice> slices,
        string groupLabel,
        string notes,
        IInstitutionLinkBuilder institutionLinkBuilder,
        string holderName = null
    )
    {
        var result = new StringBuilder();
        result.AppendLine($"Sector allocation — **{holderName ?? holder.Name}** as of {FormatDate(targetDate)}");
        var holderPage = institutionLinkBuilder?.BuildInstitutionUrl(holder.Cik, holder.Name);
        if (!string.IsNullOrEmpty(holderPage))
            result.AppendLine($"Page: {holderPage}");
        if (notes != null)
            result.AppendLine(notes);
        result.AppendLine();
        if (slices.Count == 0)
        {
            // The filer may still report option or principal rows, which the allocation leaves out.
            result.AppendLine(
                "_No common-share positions reported for the selected quarter; option and "
                    + "principal rows are not part of the allocation._"
            );
            return result.ToString();
        }

        result.AppendNumberedTable(
            $"| # | {groupLabel} | # Positions | Value ($M) | % of Portfolio |",
            "|---|----------|-------------|------------|----------------|",
            slices,
            (rank, s) =>
                $"| {rank} | {s.IndustryName} | {McpFormat.WholeNumber(s.PositionCount)} | {FormatMillions(s.TotalValue)} | {FormatPercent(s.PercentOfPortfolio)}% |"
        );

        result.AppendLine();
        result.AppendLine(
            $"Total: {McpFormat.WholeNumber(slices.Sum(s => s.PositionCount))} positions, "
                + $"${FormatMillions(slices.Sum(s => s.TotalValue))}M 13F value. "
                + "_Common-share positions only: option and principal rows are left out, so "
                + "percentages are of the 13F-reported long U.S. equity book._"
        );
        result.AppendLine(PublishedValueCaveat);

        AppendConfidentialTreatmentWarning(result, holder, "allocation");

        return result.ToString();
    }

    [McpServerTool(
        Name = "GetInstitutionSectorAllocation",
        Title = "Institution Sector Allocation",
        ReadOnly = true
    )]
    [Description(
        "Get an institution's 13F portfolio allocation for a quarter (default latest) by industry (default) or sector, largest % of portfolio first; stocks without a classification share one 'Unclassified' row at the end. Values normally use report-date closing prices, may fall back to filer values, and can be zero when unavailable. Find exact CIKs with SearchInstitutions."
    )]
    public Task<string> GetInstitutionSectorAllocation(
        [Description(
            "Institution name or CIK; a unique partial name resolves, an ambiguous one returns candidate CIKs"
        )]
            string institutionName,
        [Description(
            "Quarter end, YYYY-MM-DD (default the filer's latest); an off-quarter date reads the nearest report on or before it"
        )]
            string reportDate = null,
        [Description("industry (default, fine-grained) or sector (broad)")]
            string groupBy = "industry"
    )
    {
        return _runner.Execute(
            async () =>
            {
                var normalizedGroupBy = (groupBy ?? "industry").Trim().ToLowerInvariant();
                if (normalizedGroupBy is not ("industry" or "sector"))
                    return McpOutput.InvalidArgument("groupBy", groupBy, "industry, sector");

                var (holder, _, targetDate, notes, error) = await ResolveHolderAndTargetDate(
                    institutionName,
                    reportDate
                );
                if (error != null)
                    return error;

                var holdings = await _holdingRepository
                    .Get13FByHolder(holder, targetDate)
                    .Include(h => h.Issuer)
                        .ThenInclude(s => s.Industry)
                            .ThenInclude(i => i.Sector)
                    .ToListAsync();
                var slices =
                    normalizedGroupBy == "sector"
                        ? IndustryAllocationCalculator.CalculateBySector(holdings)
                        : IndustryAllocationCalculator.Calculate(holdings);

                return RenderSectorAllocationTableWithLinks(
                    holder,
                    targetDate,
                    slices,
                    normalizedGroupBy == "sector" ? "Sector" : "Industry",
                    notes,
                    _institutionLinkBuilder,
                    await ResolveHolderHeading(holder)
                );
            },
            "GetInstitutionSectorAllocation",
            $"institution: {institutionName}"
        );
    }

    [McpServerTool(
        Name = "GetInstitutionQuarterlyActivity",
        Title = "Institution Quarterly Activity",
        ReadOnly = true
    )]
    [Description(
        "What an institution did in a quarter: Initiated / Increased / Reduced / Exited stocks versus the prior quarter, one section each, largest absolute Δ value first (Δ Value includes price movement, not just trading). Common shares, put/call positions and principal amounts are separate rows labelled by Type. The answer names the 13F filing behind the quarter: its SEC filing date and when it was loaded."
    )]
    public Task<string> GetInstitutionQuarterlyActivity(
        [Description(
            "Institution name or CIK; a unique partial name resolves, an ambiguous one returns candidate CIKs"
        )]
            string institutionName,
        [Description(
            "Quarter end, YYYY-MM-DD (default the filer's latest); an off-quarter date reads the nearest report on or before it"
        )]
            string reportDate = null,
        [Description("initiated, increased, reduced or exited; omit for all four")]
            string bucket = null,
        [Description("Stocks to return per bucket (default 20; clamped to 1-500)")]
            int maxResults = 20
    )
    {
        return _runner.Execute(
            async () =>
            {
                var normalizedBucket = bucket?.Trim().ToLowerInvariant();
                if (
                    !string.IsNullOrEmpty(normalizedBucket)
                    && !ValidInstitutionActivityBuckets.Contains(normalizedBucket)
                )
                    return "Unknown bucket. Use one of: initiated, increased, reduced, exited (or omit).";

                maxResults = McpLimit.Clamp(maxResults);

                var (holder, matchNote, holderError) = await ResolveHolderByName(institutionName);
                if (holderError != null)
                    return holderError;

                var reportDates = await _holdingRepository.Get13FReportDatesByHolderSnapshotBacked(
                    holder
                );
                if (reportDates.Count < 2)
                    return WithInstitutionPage(
                        $"{holder.Name} has fewer than two reported quarters — no diff available.",
                        holder
                    );

                var (targetDate, dateNote, dateError) = await ResolveHolderReportDate(
                    holder,
                    reportDate,
                    reportDates
                );
                if (dateError != null)
                    return WithInstitutionPage(dateError, holder);
                var priorDate = GetPriorReportDate(reportDates, targetDate);
                if (priorDate == null)
                    return WithInstitutionPage(
                        $"{FormatDate(targetDate)} is the oldest reported quarter for {holder.Name} — no prior to compare against.",
                        holder
                    );

                var currentHoldings = await LoadHoldingsByHolderWithStock(holder, targetDate);
                var previousHoldings = await LoadHoldingsByHolderWithStock(holder, priorDate.Value);
                var grouped = HolderQuarterlyActivityCalculator.Group(
                    currentHoldings,
                    previousHoldings
                );

                // Restate every diffed position onto today's split basis before the buckets are
                // read. When a split falls between the two quarters they sit on different bases,
                // so a flat holding would otherwise land in Increased/Reduced as a phantom move.
                // Initiated/Exited are defined by a zero side that restatement preserves; only
                // the Increased/Reduced/Unchanged split can flip, so re-bucket those. Δ Value is
                // split-invariant and drives the ordering — left untouched.
                await RestateAndRebucketQuarterlyActivity(grouped, targetDate, priorDate.Value);
                var page = PageActivity(grouped, normalizedBucket, maxResults);
                var holderName = await NamePositionChanges(
                    page.SelectMany(section => section.Rows).ToList(),
                    holder
                );

                return RenderQuarterlyActivityWithLinks(
                    holder,
                    targetDate,
                    priorDate.Value,
                    page,
                    JoinNotes(matchNote, dateNote),
                    _institutionLinkBuilder,
                    holderName
                );
            },
            "GetInstitutionQuarterlyActivity",
            $"institution: {institutionName}"
        );
    }

    private static HolderSecurityKey ActivityNameKey(StockPositionChange row) =>
        new(row.CommonStockId, row.ListedTicker ?? row.PrimaryTicker);

    private static string RenderQuarterlyActivity(
        InstitutionalHolder holder,
        DateOnly targetDate,
        DateOnly priorDate,
        Dictionary<StockPositionChangeType, List<StockPositionChange>> grouped,
        string normalizedBucket,
        int maxResults,
        string notes = null
    ) =>
        RenderQuarterlyActivityWithLinks(
            holder,
            targetDate,
            priorDate,
            PageActivity(grouped, normalizedBucket, maxResults),
            notes,
            null
        );

    private static List<(string Label, List<StockPositionChange> Rows, int Total)> PageActivity(
        Dictionary<StockPositionChangeType, List<StockPositionChange>> grouped,
        string normalizedBucket,
        int maxResults
    )
    {
        var sections = new (StockPositionChangeType Type, string Label)[]
        {
            (StockPositionChangeType.Initiated, "Initiated"),
            (StockPositionChangeType.Increased, "Increased"),
            (StockPositionChangeType.Reduced, "Reduced"),
            (StockPositionChangeType.Exited, "Exited"),
        };
        return sections
            .Where(s =>
                string.IsNullOrEmpty(normalizedBucket)
                || s.Label.ToLowerInvariant() == normalizedBucket
            )
            .Select(section =>
            {
                var rows = grouped[section.Type];
                return (
                    section.Label,
                    rows.OrderByDescending(row => Math.Abs(row.DeltaValue))
                        .Take(maxResults)
                        .ToList(),
                    rows.Count
                );
            })
            .ToList();
    }

    private static string RenderQuarterlyActivityWithLinks(
        InstitutionalHolder holder,
        DateOnly targetDate,
        DateOnly priorDate,
        IReadOnlyList<(string Label, List<StockPositionChange> Rows, int Total)> page,
        string notes,
        IInstitutionLinkBuilder institutionLinkBuilder,
        string holderName = null
    )
    {
        var result = new StringBuilder();
        result.AppendLine($"Quarterly activity — **{holderName ?? holder.Name}** as of {FormatDate(targetDate)}");
        var holderPage = institutionLinkBuilder?.BuildInstitutionUrl(holder.Cik, holder.Name);
        if (!string.IsNullOrEmpty(holderPage))
            result.AppendLine($"Page: {holderPage}");
        result.AppendLine(PriorQuarterSubtitle(priorDate));
        if (notes != null)
            result.AppendLine(notes);
        result.AppendLine();

        var rendered = 0;
        foreach (var section in page)
            if (AppendActivitySection(result, section.Label, section.Rows, section.Total))
                rendered++;

        if (rendered == 0)
        {
            result.AppendLine("_No matching buckets._");
            AppendConfidentialTreatmentWarning(result, holder, "activity");
            return result.ToString();
        }

        result.AppendLine(
            "_Δ Value is the change in published position value. Values normally use report-date closing prices, may fall back to filer values, and can be zero when unavailable; the change includes price movement, not just trading — it also drives the per-bucket ordering._"
        );
        AppendConfidentialTreatmentWarning(result, holder, "activity");
        return result.ToString();
    }

    // Omitted positions surface later in a 13F-HR/A, so a reader must not take the filed table as complete.
    private static void AppendConfidentialTreatmentWarning(
        StringBuilder result,
        InstitutionalHolder holder,
        string subject
    )
    {
        if (!holder.ConfidentialTreatmentRequested)
            return;
        result.AppendLine();
        result.AppendLine(
            "⚠️ **Confidential Treatment** — This manager has requested confidential treatment for one or more investments in the most recent 13F filing. "
                + $"The {subject} shown may be incomplete."
        );
    }

    private static bool AppendActivitySection(
        StringBuilder result,
        string label,
        List<StockPositionChange> rows,
        int bucketTotal
    )
    {
        // The heading carries the bucket's real size when maxResults trims it, so a capped
        // list is never mistaken for "the fund initiated exactly N positions".
        result.AppendLine(
            rows.Count < bucketTotal
                ? $"## {label} (top {rows.Count} of {bucketTotal} by |Δ value|)"
                : $"## {label}"
        );
        if (rows.Count == 0)
        {
            result.AppendLine("_No stocks in this bucket this quarter._");
            result.AppendLine();
            return false;
        }
        result.AppendNumberedTable(
            "| # | Ticker | Company | Type | Prior | New | Δ Shares | Δ Value ($M) |",
            "|---|--------|---------|------|-------|-----|---------|-------------|",
            rows,
            (rank, r) =>
                $"| {rank} | {r.Ticker} | {MarkdownTable.EscapeCell(r.Name, "—")} | {r.Instrument} | {McpFormat.WholeNumber(r.PreviousShares)} | {McpFormat.WholeNumber(r.CurrentShares)} | {FormatSignedShares(r.DeltaShares)} | {FormatSignedMillions(r.DeltaValue)} |"
        );
        result.AppendLine();
        return true;
    }

    [McpServerTool(
        Name = "CompareInstitutionPortfolios",
        Title = "Portfolio Overlap Between Institutions",
        ReadOnly = true
    )]
    [Description(
        "Compare two institutions' 13F portfolios on their latest common report date: Jaccard and dollar-weighted overlap, portfolio totals, and shared or unique positions. Counts common shares only, not puts, calls or principal amounts. Values normally use report-date closing prices, may fall back to filer values, and can be zero when unavailable. Find names with SearchInstitutions. For mutual-fund or ETF NPORT portfolios, use GetFundProfile."
    )]
    public Task<string> CompareInstitutionPortfolios(
        [Description(
            "First institution name or CIK; a unique partial name resolves, an ambiguous one returns candidates"
        )]
            string institutionName1,
        [Description("Second institution name or CIK, resolved the same way")]
            string institutionName2,
        [Description(
            "Quarter end, YYYY-MM-DD (default latest common quarter); an off-quarter date reads the nearest common report on or before it"
        )]
            string reportDate = null,
        [Description("Stocks to return (default 30; clamped to 1-500)")] int maxResults = 30
    )
    {
        return _runner.Execute(
            async () =>
            {
                maxResults = McpLimit.Clamp(maxResults);

                var (holder1, matchNote1, holder1Error) = await ResolveHolderByName(
                    institutionName1
                );
                if (holder1Error != null)
                    return holder1Error;
                var (holder2, matchNote2, holder2Error) = await ResolveHolderByName(
                    institutionName2
                );
                if (holder2Error != null)
                    return holder2Error;

                var (selected, dateNote, error) = await ResolveCommonReportDate(
                    holder1,
                    holder2,
                    reportDate
                );
                if (error != null)
                    return error;

                var holdings1 = await LoadHoldingsByHolderWithStock(holder1, selected);
                var holdings2 = await LoadHoldingsByHolderWithStock(holder2, selected);
                var overlap = FundOverlapCalculator.Calculate(
                    [
                        (holder1, (IReadOnlyList<InstitutionalHolding>)holdings1),
                        (holder2, (IReadOnlyList<InstitutionalHolding>)holdings2),
                    ],
                    selected,
                    includeNames: false
                );

                var names = await NameOverlapRows(
                    overlap.Rows.Take(maxResults).ToList(),
                    [holder1, holder2]
                );

                return RenderOverlapTableWithLinks(
                    holder1,
                    holder2,
                    selected,
                    overlap,
                    maxResults,
                    JoinNotes(matchNote1, matchNote2, dateNote),
                    _institutionLinkBuilder,
                    names
                );
            },
            "CompareInstitutionPortfolios",
            $"institutions: {institutionName1}, {institutionName2}"
        );
    }

    private async Task<(DateOnly Selected, string Note, string Error)> ResolveCommonReportDate(
        InstitutionalHolder holder1,
        InstitutionalHolder holder2,
        string reportDate
    )
    {
        var common = await ComputeCommonReportDates([holder1, holder2]);
        if (common.Count == 0)
            return (
                default,
                null,
                WithInstitutionPages(
                    $"{holder1.Name} and {holder2.Name} share no common report dates.",
                    [holder1, holder2]
                )
            );

        var (selected, note, error) = ResolveReportDateStrict(reportDate, common);
        return error != null
            ? (default, null, WithInstitutionPages(error, [holder1, holder2]))
            : (selected, note, null);
    }

    private async Task<List<DateOnly>> ComputeCommonReportDates(IList<InstitutionalHolder> holders)
    {
        var perHolder = new List<List<DateOnly>>(holders.Count);
        foreach (var holder in holders)
            perHolder.Add(await _holdingRepository.Get13FReportDatesByHolderSnapshotBacked(holder));

        return perHolder
            .Skip(1)
            .Aggregate((IEnumerable<DateOnly>)perHolder[0], (acc, next) => acc.Intersect(next))
            .OrderByDescending(d => d)
            .ToList();
    }

    private static string RenderOverlapTable(
        InstitutionalHolder holder1,
        InstitutionalHolder holder2,
        DateOnly selected,
        FundOverlapResult overlap,
        int maxResults,
        string notes = null
    ) => RenderOverlapTableWithLinks(holder1, holder2, selected, overlap, maxResults, notes, null);

    private static string RenderOverlapTableWithLinks(
        InstitutionalHolder holder1,
        InstitutionalHolder holder2,
        DateOnly selected,
        FundOverlapResult overlap,
        int maxResults,
        string notes,
        IInstitutionLinkBuilder institutionLinkBuilder,
        McpDisplayNames names = null
    )
    {
        var title =
            $"Portfolio overlap — **{names?.Name(HolderNameOf(holder1.Cik, holder1.Name)) ?? holder1.Name}** vs **{names?.Name(HolderNameOf(holder2.Cik, holder2.Name)) ?? holder2.Name}** as of {FormatDate(selected)}";
        var page1 = institutionLinkBuilder?.BuildInstitutionUrl(holder1.Cik, holder1.Name);
        var page2 = institutionLinkBuilder?.BuildInstitutionUrl(holder2.Cik, holder2.Name);
        if (!string.IsNullOrEmpty(page1))
            title = $"{title}\nPage (A): {page1}";
        if (!string.IsNullOrEmpty(page2))
            title = $"{title}\nPage (B): {page2}";
        if (notes != null)
            title = $"{title}\n{notes}";
        var result = MarkdownTable.Start(title, "| Metric | Value |", "|--------|-------|");
        // Per-fund position counts + totals make a gross size mismatch (or a wrong-entity
        // match) legible before the reader interprets a near-zero overlap percentage.
        for (var i = 0; i < overlap.Funds.Count; i++)
        {
            var fund = overlap.Funds[i];
            var name = names?.Name(HolderNameOf(fund.HolderCik, fund.HolderName)) ?? fund.HolderName;
            result.AppendLine(
                $"| {(char)('A' + i)}: {(name == fund.HolderName ? name : MarkdownTable.EscapeCell(name))} | {McpFormat.WholeNumber(fund.PositionCount)} positions, ${FormatMillions(fund.TotalValue)}M |"
            );
        }
        result.AppendLine(
            $"| Union positions | {McpFormat.WholeNumber(overlap.UnionPositionCount)} |"
        );
        result.AppendLine(
            $"| Shared positions | {McpFormat.WholeNumber(overlap.IntersectionPositionCount)} |"
        );
        result.AppendLine(
            $"| Jaccard similarity | {FormatPercent(overlap.JaccardSimilarityPercent)}% |"
        );
        result.AppendLine(
            $"| $-weighted overlap | {FormatPercent(overlap.DollarWeightedOverlapPercent)}% |"
        );
        result.AppendLine();

        if (overlap.Rows.Count == 0)
        {
            result.AppendLine("_Neither fund reports any positions for this date._");
            return result.ToString();
        }

        var rendered = overlap.Rows.Take(maxResults).ToList();
        result.AppendNumberedTable(
            "| # | Ticker | Company | A Shares | A % | B Shares | B % | Combined ($M) |",
            "|---|--------|---------|---------|-----|---------|-----|---------------|",
            rendered,
            (rank, row) =>
            {
                var a = row.Slices[0];
                var b = row.Slices[1];
                return $"| {rank} | {row.Ticker} | {MarkdownTable.EscapeCell(row.Name, "—")} | {(a.Shares > 0 ? McpFormat.WholeNumber(a.Shares) : "—")} | {(a.Value > 0 ? FormatPercent(a.PercentOfPortfolio) + "%" : "—")} | {(b.Shares > 0 ? McpFormat.WholeNumber(b.Shares) : "—")} | {(b.Value > 0 ? FormatPercent(b.PercentOfPortfolio) + "%" : "—")} | {FormatMillions(row.CombinedValue)} |";
            }
        );

        result.AppendLine();
        result.AppendLine(
            "_$-weighted overlap = shared dollars (the smaller of the two funds' values per stock) as a share of union dollars (the larger per stock)._"
        );
        result.AppendLine(PublishedValueCaveat);
        var truncation = McpOutput.TruncationNote(rendered.Count, overlap.Rows.Count);
        if (truncation.Length > 0)
            result.AppendLine(truncation);

        return result.ToString();
    }

    [McpServerTool(
        Name = "GetInstitutionConsensusHoldings",
        Title = "Consensus Holdings Across Institutions",
        ReadOnly = true
    )]
    [Description(
        "Combine 2-25 institutions' 13F portfolios on their latest common report date, ranking stocks by holder count, then combined value. Counts common shares only, not puts, calls or principal amounts. Values normally use report-date closing prices, may fall back to filer values, and can be zero when unavailable. Set minInstitutions to 2 or more for positions shared by multiple filers."
    )]
    public Task<string> GetInstitutionConsensusHoldings(
        [Description(
            "2-25 institution names or CIKs. Unique partial names and verified aliases resolve; an ambiguous one returns candidate CIKs"
        )]
            string[] institutionNames,
        [Description(
            "Quarter end, YYYY-MM-DD (default latest common quarter); an off-quarter date reads the nearest common report on or before it"
        )]
            string reportDate = null,
        [Description(
            "How many of the institutions must hold a stock (default 1; 2 or more for shared positions)"
        )]
            int minInstitutions = 1,
        [Description("Stocks to return (default 30; clamped to 1-500)")] int maxResults = 30
    )
    {
        return _runner.Execute(
            async () =>
            {
                var names = (institutionNames ?? [])
                    .Select(name => name?.Trim())
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (names.Count < 2)
                    return "Pass at least two institution names or CIKs in the institutionNames array.";
                if (names.Count > 25)
                    return "At most 25 institutions can be combined.";

                var holders = new List<InstitutionalHolder>();
                var missing = new List<string>();
                var ambiguous = new List<string>();
                foreach (var name in names)
                {
                    var resolution = await _holderRepository.ResolveNameOrCik(name);
                    if (resolution.Selected != null)
                        holders.Add(resolution.Selected.Holder);
                    else if (resolution.Candidates.Count == 0)
                        missing.Add(name);
                    else
                        ambiguous.Add(
                            $"'{name}': {FormatResolutionCandidates(resolution.Candidates, _institutionLinkBuilder)}"
                        );
                }

                if (ambiguous.Count > 0)
                    return "Ambiguous institution input — no consensus was calculated. "
                        + string.Join("; ", ambiguous)
                        + ". Pass the intended SEC CIK or an exact filed name.";
                if (holders.Count < 2)
                    return WithInstitutionPages(
                        $"Could not resolve enough institutions. Missing: {string.Join(", ", missing)}.",
                        holders
                    );

                // Two inputs can resolve to the same exact filer (for example a brand alias
                // and its CIK). Combining the duplicate would double every combined value.
                holders = holders.DistinctBy(h => h.Id).ToList();
                if (holders.Count < 2)
                    return WithInstitutionPage(
                        $"The supplied names all resolve to the same institution — {holders[0].Name} (CIK {holders[0].Cik}). Pass at least two distinct institutions.",
                        holders[0]
                    );

                var common = await ComputeCommonReportDates(holders);
                if (common.Count == 0)
                    return WithInstitutionPages(
                        "The selected institutions share no common report dates.",
                        holders
                    );

                var (selected, dateNote, dateError) = ResolveReportDateStrict(reportDate, common);
                if (dateError != null)
                    return WithInstitutionPages(dateError, holders);

                maxResults = McpLimit.Clamp(maxResults);

                var perFund =
                    new List<(
                        InstitutionalHolder Holder,
                        IReadOnlyList<InstitutionalHolding> Holdings
                    )>();
                foreach (var holder in holders)
                {
                    var holdings = await LoadHoldingsByHolderWithStock(holder, selected);
                    perFund.Add((holder, holdings));
                }
                var overlap = FundOverlapCalculator.Calculate(
                    perFund,
                    selected,
                    includeNames: false
                );

                var matchingRows = overlap
                    .Rows.Select(r => (Row: r, HeldBy: r.HeldByCount))
                    .Where(x => x.HeldBy >= Math.Max(1, minInstitutions))
                    .OrderByDescending(x => x.HeldBy)
                    .ThenByDescending(x => x.Row.CombinedValue)
                    .ToList();
                var rowsWithConsensus = matchingRows.Take(maxResults).ToList();
                var displayNames = await NameOverlapRows(
                    rowsWithConsensus.Select(x => x.Row).ToList(),
                    holders
                );

                return RenderConsensusHoldingsTableWithLinks(
                    holders,
                    missing,
                    selected,
                    rowsWithConsensus,
                    matchingRows.Count,
                    dateNote,
                    _institutionLinkBuilder,
                    displayNames
                );
            },
            "GetInstitutionConsensusHoldings",
            $"institutions: {string.Join(",", institutionNames ?? [])}"
        );
    }

    public Task<string> GetInstitutionConsensusHoldings(
        string institutionNames,
        string reportDate = null,
        int minFunds = 1,
        int maxResults = 30
    ) =>
        GetInstitutionConsensusHoldings(
            institutionNames?.Split(
                [',', ';'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            ),
            reportDate,
            minFunds,
            maxResults
        );

    private static string RenderConsensusHoldingsTable(
        List<InstitutionalHolder> holders,
        List<string> missing,
        DateOnly selected,
        List<(FundOverlapRow Row, int HeldBy)> rowsWithConsensus,
        int totalMatchingRows = -1,
        string notes = null
    ) =>
        RenderConsensusHoldingsTableWithLinks(
            holders,
            missing,
            selected,
            rowsWithConsensus,
            totalMatchingRows,
            notes,
            null
        );

    private static string RenderConsensusHoldingsTableWithLinks(
        List<InstitutionalHolder> holders,
        List<string> missing,
        DateOnly selected,
        List<(FundOverlapRow Row, int HeldBy)> rowsWithConsensus,
        int totalMatchingRows,
        string notes,
        IInstitutionLinkBuilder institutionLinkBuilder,
        McpDisplayNames names = null
    )
    {
        var result = new StringBuilder();
        result.AppendLine(
            $"Consensus holdings — **{holders.Count} institutions** as of {FormatDate(selected)}"
        );
        if (missing.Count > 0)
            result.AppendLine($"_Could not resolve: {string.Join(", ", missing)}._");
        if (notes != null)
            result.AppendLine(notes);
        result.AppendLine();
        result.AppendLine("Institutions:");
        foreach (var h in holders)
        {
            var page = institutionLinkBuilder?.BuildInstitutionUrl(h.Cik, h.Name);
            var pagePart = string.IsNullOrEmpty(page) ? "" : $" — Page: {page}";
            var name = names?.Name(HolderNameOf(h.Cik, h.Name)) ?? h.Name;
            result.AppendLine($"- {name} (CIK {h.Cik}){pagePart}");
        }
        result.AppendLine();

        if (rowsWithConsensus.Count == 0)
            return result + "_No stocks meet the minInstitutions threshold._";

        result.AppendNumberedTable(
            "| # | Ticker | Company | # Institutions | Combined ($M) |",
            "|---|--------|---------|---------|---------------|",
            rowsWithConsensus,
            (rank, x) =>
                $"| {rank} | {x.Row.Ticker} | {MarkdownTable.EscapeCell(x.Row.Name, "—")} | {x.HeldBy}/{holders.Count} | {McpFormat.Invariant(x.Row.CombinedValue / 1_000_000m, "N1")} |"
        );

        result.AppendLine();
        result.AppendLine(PublishedValueCaveat);

        var truncation = McpOutput.TruncationNote(
            rowsWithConsensus.Count,
            totalMatchingRows < 0 ? rowsWithConsensus.Count : totalMatchingRows
        );
        if (truncation.Length > 0)
        {
            result.AppendLine();
            result.AppendLine(truncation);
        }
        return result.ToString();
    }

    private async Task<(
        InstitutionalHolder Holder,
        string MatchNote,
        string Error
    )> ResolveHolderByName(string name)
    {
        var resolution = await _holderRepository.ResolveNameOrCik(name);
        if (resolution.Selected != null)
            return (resolution.Selected.Holder, null, null);
        if (resolution.Candidates.Count == 0)
            return (
                null,
                null,
                $"No match for '{name}' in the tracked 13F filer set. Use SearchInstitutions to inspect the tracked set."
            );

        return (
            null,
            null,
            $"'{name}' is ambiguous in the tracked 13F filer set: {FormatResolutionCandidates(resolution.Candidates, _institutionLinkBuilder)}. Pass the intended SEC CIK or an exact filed name."
        );
    }

    internal static string FormatResolutionCandidates(
        IReadOnlyList<InstitutionalHolderSearchMatch> candidates,
        IInstitutionLinkBuilder institutionLinkBuilder = null
    ) =>
        string.Join(
            "; ",
            candidates.Select(c =>
            {
                var page = institutionLinkBuilder?.BuildInstitutionUrl(c.Holder.Cik, c.Holder.Name);
                var pageSuffix = string.IsNullOrEmpty(page) ? "" : $", page {page}";
                return $"{MarkdownTable.EscapeCell(c.Holder.Name, "—")} (CIK {c.Holder.Cik}, latest {FormatOptionalDate(c.LatestReportDate)}, tracked 13F value {FormatOptionalDollars(c.ReportedAum)}, positions {FormatOptionalCount(c.PositionCount)}{pageSuffix})";
            })
        );

    // 13F-only: a Schedule 13D/G stake whose event date coincides with a 13F quarter end
    // shares the holdings table and would double-count the position in every per-holder
    // portfolio composition built on this load (consensus, overlap, quarterly activity) —
    // the holder-side twin of GH-4449.
    private Task<List<InstitutionalHolding>> LoadHoldingsByHolderWithStock(
        InstitutionalHolder holder,
        DateOnly reportDate
    ) => _holdingRepository.Get13FByHolderWithStock(holder, reportDate).ToListAsync();

    // Batch-loads the splits for a set of stocks once, grouped by stock, so cross-sectional
    // tools can restate each row's share counts onto today's basis without an N+1 query.
    private async Task<Dictionary<Guid, List<StockSplit>>> LoadSplitsByStock(
        IEnumerable<Guid> stockIds
    )
    {
        var ids = stockIds.Distinct().ToList();
        if (ids.Count == 0)
            return new Dictionary<Guid, List<StockSplit>>();

        var splits = await _stockSplitRepository
            .GetEffective(DateOnly.FromDateTime(DateTime.UtcNow))
            .Where(s => ids.Contains(s.EquityIssuerId))
            .ToListAsync();
        return splits.GroupBy(s => s.EquityIssuerId).ToDictionary(g => g.Key, g => g.ToList());
    }

    // A stock with no splits restates by factor 1 (no-op), so an absent key returns an empty set.
    private static IReadOnlyList<StockSplit> SplitsFor(
        IReadOnlyDictionary<Guid, List<StockSplit>> splitsByStock,
        Guid stockId
    ) => splitsByStock.TryGetValue(stockId, out var splits) ? splits : [];

    // Restates the quarterly-activity diff onto today's split basis, then re-classifies the
    // movement buckets from the restated counts. A zero side is preserved by restatement, so
    // Initiated/Exited stay put; only Increased/Reduced/Unchanged can flip.
    //
    // MIRROR: the commercial repo's ALVIS runtime carries a deliberate, test-pinned copy of
    // this logic (Equibles.Agent.BusinessLogic.QuarterlyActivitySplitRestater) because this
    // method is private and the host references the tool modules, not the reverse. A change
    // to the rebucketing contract here must be mirrored there in the same change.
    private async Task RestateAndRebucketQuarterlyActivity(
        Dictionary<StockPositionChangeType, List<StockPositionChange>> grouped,
        DateOnly currentDate,
        DateOnly previousDate
    )
    {
        var splitsByStock = await LoadSplitsByStock(
            grouped.Values.SelectMany(rows => rows).Select(r => r.CommonStockId)
        );

        foreach (var rows in grouped.Values)
        {
            foreach (var r in rows)
            {
                // Principal amounts are filed dollars, never shares; a split cannot restate them.
                if (r.ShareType == ShareType.Principal)
                    continue;
                var loadedSplits = SplitsFor(splitsByStock, r.CommonStockId);
                var splits = string.IsNullOrWhiteSpace(r.PrimaryTicker)
                    ? loadedSplits
                    : ShareCountSplitScope.ForListedSeries(
                        loadedSplits,
                        r.PrimaryTicker,
                        r.ListedTicker ?? r.PrimaryTicker
                    );
                r.CurrentShares = SplitAdjustment.AdjustShareCount(
                    r.CurrentShares,
                    currentDate,
                    splits
                );
                r.PreviousShares = SplitAdjustment.AdjustShareCount(
                    r.PreviousShares,
                    previousDate,
                    splits
                );
            }
        }

        var movement = new List<StockPositionChange>();
        movement.AddRange(grouped[StockPositionChangeType.Increased]);
        movement.AddRange(grouped[StockPositionChangeType.Reduced]);
        movement.AddRange(grouped[StockPositionChangeType.Unchanged]);
        grouped[StockPositionChangeType.Increased] = [];
        grouped[StockPositionChangeType.Reduced] = [];
        grouped[StockPositionChangeType.Unchanged] = [];

        foreach (var r in movement)
        {
            var type =
                r.CurrentShares == r.PreviousShares ? StockPositionChangeType.Unchanged
                : r.CurrentShares > r.PreviousShares ? StockPositionChangeType.Increased
                : StockPositionChangeType.Reduced;
            r.ChangeType = type;
            grouped[type].Add(r);
        }
    }

    // Raw dollar values rendered in $millions with an explicit leading +/- sign.
    // `+` for positive deltas; N0 already emits `-` for negatives.
    private static string FormatSignedShares<T>(T value)
        where T : INumber<T> => (value > T.Zero ? "+" : "") + McpFormat.WholeNumber(value);

    // Signed $millions with one decimal place, invariant culture (matches FormatMillions
    // and the rest of this file; MCP markdown must not fork the separators by host locale).
    private static string FormatSignedMillions(decimal value) =>
        McpFormat.Invariant(value / 1_000_000m, "+#,##0.0;-#,##0.0;0.0");

    // Raw dollar values rendered in $millions with one decimal place, invariant culture.
    private static string FormatMillions(decimal value) =>
        McpFormat.Invariant(value / 1_000_000m, "N1");

    // Percentages rendered with one decimal place in invariant culture; callers append the
    // literal `%`. Keeps the separator stable across host locales like the other helpers.
    private static string FormatPercent<T>(T value)
        where T : INumber<T> => McpFormat.Invariant(value, "F1");

    // yyyy-MM-dd dates rendered in invariant culture so the MCP markdown stays Gregorian ISO
    // regardless of the host calendar/locale (LLMs consume these dates as ISO).
    private static string FormatDate(DateOnly date) => McpFormat.Invariant(date, "yyyy-MM-dd");

    // The "vs prior quarter <date>" comparison subtitle is rendered identically across the
    // quarter-over-quarter tables; centralise the wording so the headers stay in sync.
    private static string PriorQuarterSubtitle(DateOnly previousDate) =>
        $"vs prior quarter {FormatDate(previousDate)}";

    private async Task<(
        InstitutionalHolder Holder,
        List<DateOnly> ReportDates,
        DateOnly TargetDate,
        string Notes,
        string Error
    )> ResolveHolderAndTargetDate(string institutionName, string reportDate, bool nameFiling = true)
    {
        var (holder, matchNote, holderError) = await ResolveHolderByName(institutionName);
        if (holderError != null)
            return (null, null, default, null, holderError);

        var reportDates = await _holdingRepository.Get13FReportDatesByHolderSnapshotBacked(holder);
        if (reportDates.Count == 0)
            return (
                holder,
                null,
                default,
                null,
                WithInstitutionPage($"No 13F holdings reported by {holder.Name}.", holder)
            );

        var (targetDate, dateNote, dateError) = nameFiling
            ? await ResolveHolderReportDate(holder, reportDate, reportDates)
            : ResolveReportDateStrict(reportDate, reportDates);
        if (dateError != null)
            return (holder, reportDates, default, null, WithInstitutionPage(dateError, holder));

        return (holder, reportDates, targetDate, JoinNotes(matchNote, dateNote), null);
    }

    private string WithInstitutionPage(string message, InstitutionalHolder holder)
    {
        var page = _institutionLinkBuilder?.BuildInstitutionUrl(holder.Cik, holder.Name);
        return string.IsNullOrEmpty(page) ? message : $"{message}\nPage: {page}";
    }

    private string WithInstitutionPages(string message, IEnumerable<InstitutionalHolder> holders)
    {
        if (_institutionLinkBuilder == null)
            return message;
        var lines = holders
            .Select(holder =>
            {
                var page = _institutionLinkBuilder.BuildInstitutionUrl(holder.Cik, holder.Name);
                return string.IsNullOrEmpty(page) ? null : $"{holder.Name} — Page: {page}";
            })
            .Where(line => line != null)
            .ToList();
        return lines.Count == 0 ? message : $"{message}\n{string.Join("\n", lines)}";
    }

    // The strict rule for one filer's quarter: a quarter end the filer has no 13F for says so
    // instead of "not a 13F report date", and the note names the filing behind the quarter shown.
    private async Task<(DateOnly Date, string Note, string Error)> ResolveHolderReportDate(
        InstitutionalHolder holder,
        string reportDate,
        IReadOnlyList<DateOnly> reportDates
    )
    {
        var (targetDate, dateNote, dateError) = ResolveReportDateStrict(reportDate, reportDates);
        if (dateError != null)
            return (default, null, dateError);

        if (dateNote != null && TryParseReportDate(reportDate, out var requested))
            dateNote =
                HolderFilingNotes.MissingQuarter(holder.Name, requested, targetDate, reportDates)
                ?? dateNote;
        var filings = await _holdingRepository
            .GetFilingsByHolder(holder, targetDate)
            .AsNoTracking()
            .ToListAsync();
        return (
            targetDate,
            JoinNotes(dateNote, HolderFilingNotes.Filings(targetDate, filings)),
            null
        );
    }

    private static bool TryParseReportDate(string input, out DateOnly result)
    {
        result = default;
        return !string.IsNullOrEmpty(input)
            && DateOnly.TryParse(
                input,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out result
            );
    }

    // Strict report-date resolution shared by every reportDate-taking holdings tool. The old
    // helper fell back to validDates[0] (the latest quarter) for ANY bad input, so an LLM
    // asking for a historical quarter could receive current data and present it as historical
    // with no tell beyond the as-of header. Contract (validDates is newest-first):
    // - null/blank         → the latest date, no note (the documented default);
    // - exact match        → that date;
    // - parseable off-list → the nearest report date at or before it (standard as-of
    //                        semantics), with a Note stating the substitution;
    // - unparseable, or a date older than the tracked history → a one-line Error listing the
    //                        available dates. Never a silent fallback.
    private static (DateOnly Date, string Note, string Error) ResolveReportDateStrict(
        string input,
        IReadOnlyList<DateOnly> validDates
    )
    {
        if (string.IsNullOrWhiteSpace(input))
            return (validDates[0], null, null);

        if (!TryParseReportDate(input, out var parsed))
            return (
                default,
                null,
                $"Could not parse reportDate '{input}'. Use YYYY-MM-DD; available report dates: {FormatAvailableDates(validDates)}."
            );

        if (validDates.Contains(parsed))
            return (parsed, null, null);

        foreach (var candidate in validDates)
        {
            if (candidate <= parsed)
                return (
                    candidate,
                    $"Note: {FormatDate(parsed)} is not a 13F report date — showing the nearest report on or before it, {FormatDate(candidate)}. Available: {FormatAvailableDates(validDates)}.",
                    null
                );
        }

        return (
            default,
            null,
            $"No 13F report on or before {FormatDate(parsed)}. Available report dates: {FormatAvailableDates(validDates)}."
        );
    }

    private static string FormatAvailableDates(IReadOnlyList<DateOnly> validDates) =>
        string.Join(", ", validDates.Take(5).Select(FormatDate))
        + (validDates.Count > 5 ? ", …" : "");

    // Report-date lists are newest-first, so the prior quarter sits at the next index.
    // Returns null when the target is absent from the list or is already the oldest quarter.
    private static DateOnly? GetPriorReportDate(List<DateOnly> reportDates, DateOnly targetDate)
    {
        var index = reportDates.IndexOf(targetDate);
        if (index < 0 || index >= reportDates.Count - 1)
            return null;
        return reportDates[index + 1];
    }

    // Thin forwarder so existing reflection-based normalization tests still find the method.
    private Task<(EquityIssuer Stock, string Error)> ResolveStockByTicker(string ticker) =>
        _commonStockRepository.ResolveByTicker(ticker);
}

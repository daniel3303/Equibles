using System.Linq.Expressions;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Data.Models.Taxonomies;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.Data;
using Equibles.Holdings.Data;
using Equibles.Holdings.Data.Extensions;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories.Extensions;
using Equibles.Holdings.Repositories.Models;
using Equibles.Sec.FinancialFacts.Data.Registrations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Repositories;

public class InstitutionalHoldingRepository : BaseRepository<InstitutionalHolding>
{
    public InstitutionalHoldingRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public Task<HashSet<Guid>> GetUnprovenCurrentCommonListings(
        Guid issuerId,
        CancellationToken cancellationToken
    ) => UsLineTitle.LoadUnprovenCurrentCommonListings(DbContext, [issuerId], cancellationToken);

    public IQueryable<LateCusipPosition> GetAppliedLatePositions() =>
        DbContext
            .Set<LateCusipPosition>()
            .Where(p =>
                p.IsApplied
                && p.SupersededBy != p.AccessionNumber
                && p.Reason != LatePositionReason.Reference
            );

    // 13F-only filter shared by the per-stock and per-holder 13F surfaces. Schedule 13D/G rows
    // live in this same table (distinguished by FilingType); excluding them keeps a filer's 13F
    // holding and its 13D/G stake from both rendering and double-counting ownership (GH-4449).
    private static readonly Expression<Func<InstitutionalHolding, bool>> Is13F = h =>
        h.FilingType == FilingType.Form13F;

    /// <summary>
    /// The titles of class 13F filers gave each (issuer, CUSIP) pair, upper-cased, with the distinct
    /// filers behind each, over the pair's newest <paramref name="newestPositions"/> positions. The
    /// two lists pair up by position, and every CUSIP is upper case.
    /// </summary>
    public Task<List<ClassTitleFilers>> Get13FClassTitles(
        IReadOnlyCollection<Guid> issuerIds,
        IReadOnlyCollection<string> cusips,
        int newestPositions,
        CancellationToken cancellationToken
    )
    {
        // Each pair is its own index lookup. One join over all pairs reads whole issuers, and a mega
        // cap's full history alone takes most of a minute, hence the limit.
        var issuers = issuerIds.ToArray();
        var numbers = cusips.ToArray();
        return DbContext
            .Database.SqlQuery<ClassTitleFilers>(
                $"""
                SELECT pair.issuer AS "EquityIssuerId", pair.cusip AS "Cusip", title."Title", title."Filers"
                FROM unnest({issuers}::uuid[], {numbers}::text[]) AS pair(issuer, cusip)
                CROSS JOIN LATERAL (
                    SELECT upper(btrim(coalesce(position."TitleOfClass", ''))) AS "Title",
                        count(DISTINCT position."InstitutionalHolderId")::int AS "Filers"
                    FROM (
                        SELECT "TitleOfClass", "InstitutionalHolderId"
                        FROM "InstitutionalHolding"
                        WHERE "EquityIssuerId" = pair.issuer AND upper("Cusip") = pair.cusip
                            AND "FilingType" = {(int)FilingType.Form13F}
                        ORDER BY "ReportDate" DESC LIMIT {newestPositions}
                    ) AS position
                    GROUP BY 1
                ) AS title
                """
            )
            .ToListAsync(cancellationToken);
    }

    public IQueryable<InstitutionalHolding> GetByStock(EquityIssuer stock, DateOnly reportDate)
    {
        return GetAll().Where(h => h.EquityIssuerId == stock.Id && h.ReportDate == reportDate);
    }

    // Same stock/date filter as GetByStock, with the InstitutionalHolder navigation eagerly
    // loaded for callers that read holder fields (name) while aggregating or rendering rows.
    public IQueryable<InstitutionalHolding> GetByStockWithHolder(
        EquityIssuer stock,
        DateOnly reportDate
    )
    {
        return GetByStock(stock, reportDate).Include(h => h.InstitutionalHolder);
    }

    // 13F-only holdings of one stock at a quarter end. Mirrors Get13FByHolder: a holder can
    // file a Schedule 13D/G whose daily event ReportDate coincides with a 13F quarter end and
    // shares this table, so a per-stock institutional-holders list must exclude it or the
    // filer's 13F holding and its 13D/G stake both render as separate rows, double-counting
    // the filer's ownership (GH-4449).
    public IQueryable<InstitutionalHolding> Get13FByStock(EquityIssuer stock, DateOnly reportDate)
    {
        return GetByStock(stock, reportDate).Where(Is13F);
    }

    /// <summary>
    /// Exact listed security at a quarter end. Primary-listing rows historically store null;
    /// secondary ETF and share-class rows carry ListedTicker from the filed CUSIP resolution.
    /// </summary>
    public IQueryable<InstitutionalHolding> Get13FByListing(
        EquityIssuer stock,
        string listedTicker,
        DateOnly reportDate
    ) => Get13FHistoryByListing(stock, listedTicker).Where(h => h.ReportDate == reportDate);

    public IQueryable<InstitutionalHolding> Get13FByListingWithHolder(
        EquityIssuer stock,
        string listedTicker,
        DateOnly reportDate
    ) => Get13FByListing(stock, listedTicker, reportDate).Include(h => h.InstitutionalHolder);

    /// <summary>
    /// One listed security's 13F common-share rows at the given quarter ends, each with its filer,
    /// read inside the positions index one stored label at a time: a single predicate for the
    /// primary listing's two labels made the planner walk every sibling series of a fund trust.
    /// </summary>
    public IQueryable<ListingSharePosition> Get13FSharePositionsByListing(
        EquityIssuer stock,
        string listedTicker,
        IReadOnlyCollection<DateOnly> reportDates
    ) =>
        ListingLabels(stock, listedTicker)
            .Select(rows =>
                CommonShareRows(rows, reportDates)
                    .Select(h => new ListingSharePosition
                    {
                        InstitutionalHolderId = h.InstitutionalHolderId,
                        ReportDate = h.ReportDate,
                        ListedTicker = h.ListedTicker,
                        Shares = h.Shares,
                        Value = h.Value,
                        Unvalued = h.ValuePending || h.ValueUnavailable,
                        FilingDate = h.FilingDate,
                        AccessionNumber = h.AccessionNumber,
                        HolderCik = h.InstitutionalHolder.Cik,
                        HolderName = h.InstitutionalHolder.Name,
                        HolderStateOrCountry = h.InstitutionalHolder.StateOrCountry,
                    })
            )
            .Aggregate((all, label) => all.Concat(label));

    /// <summary>
    /// A content hash of every withheld 13F book at the given quarters, which the holder list's 13F
    /// lane reads beside the positions; the positions themselves are versioned by the change log.
    /// </summary>
    public Task<decimal> GetWithheldBooksHash(
        IReadOnlyCollection<DateOnly> reportDates,
        CancellationToken cancellationToken = default
    ) =>
        DbContext
            .Set<Form13FConfidentialFiling>()
            .Where(f => reportDates.Contains(f.ReportDate) && f.DisclosedPositionCount == 0)
            .SumAsync(
                f =>
                    (decimal)
                        HoldingsDbFunctions.HashText(
                            f.AccessionNumber + "|" + f.FilerCik + "|" + f.ReportDate.DayNumber,
                            0
                        ),
                cancellationToken
            );

    /// <summary>
    /// A content hash of every filer's 13F filings at the given quarters, read inside the quarter's
    /// filings index: whether and what each filer reported, which decides who the holder list
    /// compares. Unchanged rewrites of a rollup leave it as it was.
    /// </summary>
    public Task<decimal> GetQuarterFilingsHash(
        IReadOnlyCollection<DateOnly> reportDates,
        CancellationToken cancellationToken = default
    ) =>
        DbContext
            .Set<InstitutionalFiling>()
            .Where(f => f.FilingType == FilingType.Form13F && reportDates.Contains(f.ReportDate))
            .SumAsync(
                f =>
                    (decimal)
                        HoldingsDbFunctions.HashText(
                            f.AccessionNumber
                                + "|"
                                + f.InstitutionalHolderId
                                + "|"
                                + f.ReportDate.DayNumber
                                + "|"
                                + f.PositionCount
                                + "|"
                                + (f.IsAmendment ? "a" : "")
                                + (f.DeclaredTotalValue == 0 ? "z" : ""),
                            0
                        ),
                cancellationToken
            );

    // One exact listing's 13F rows, a query per stored label, as Get13FHistoryByListing scopes
    // them: the primary listing's rows carry no label or the presentation ticker, a secondary
    // listing's its own ticker.
    private IQueryable<InstitutionalHolding>[] ListingLabels(
        EquityIssuer stock,
        string listedTicker
    )
    {
        var rows = GetAll().Where(Is13F).Where(h => h.EquityIssuerId == stock.Id);
        var presentation = UsEquityDirectory.MainLine(stock).Ticker;
        return string.Equals(listedTicker, presentation, StringComparison.OrdinalIgnoreCase)
            ?
            [
                rows.Where(h => h.ListedTicker == null),
                rows.Where(h => h.ListedTicker == presentation),
            ]
            : [rows.Where(h => h.ListedTicker == listedTicker)];
    }

    // The common-share rows, option legs and principal amounts left out, at the given quarters:
    // the positions index's own filter, so a read of them stays inside it.
    private static IQueryable<InstitutionalHolding> CommonShareRows(
        IQueryable<InstitutionalHolding> rows,
        IReadOnlyCollection<DateOnly> reportDates
    ) =>
        rows.Where(h =>
            reportDates.Contains(h.ReportDate)
            && h.ShareType == ShareType.Shares
            && h.OptionType == null
        );

    /// <summary>
    /// Every filer's 13F common-share positions in these issuers at a quarter end, summed per
    /// listing, without put/call or principal legs: the peer holdings shareholder targeting reads.
    /// A row without a share count is left out, as the filer's book (<c>EquityAum</c>) these
    /// values are weighed against leaves it out.
    /// </summary>
    public IQueryable<HolderListingValue> Get13FListingValuesAt(
        IReadOnlyCollection<Guid> issuerIds,
        DateOnly reportDate
    ) =>
        GetAll()
            .Where(Is13F)
            .Where(h =>
                issuerIds.Contains(h.EquityIssuerId)
                && h.ReportDate == reportDate
                && h.ShareType == ShareType.Shares
                && h.OptionType == null
                && h.Shares > 0
            )
            .GroupBy(h => new
            {
                h.InstitutionalHolderId,
                h.EquityIssuerId,
                h.ListedTicker,
            })
            .Select(g => new HolderListingValue
            {
                InstitutionalHolderId = g.Key.InstitutionalHolderId,
                EquityIssuerId = g.Key.EquityIssuerId,
                ListedTicker = g.Key.ListedTicker,
                Shares = g.Sum(h => h.Shares),
                Value = g.Sum(h => h.Value),
            });

    /// <summary>
    /// Distinct 13F filers with a positive common-share position in <paramref name="issuerId"/>
    /// at <paramref name="reportDate"/>, read inside the covering positions index instead of the
    /// presence table's heap.
    /// </summary>
    public IQueryable<Guid> Get13FCommonShareHolderIdsAt(Guid issuerId, DateOnly reportDate) =>
        GetAll()
            .Where(Is13F)
            .Where(h =>
                h.EquityIssuerId == issuerId
                && h.ReportDate == reportDate
                && h.ShareType == ShareType.Shares
                && h.OptionType == null
                && h.Shares > 0
            )
            .Select(h => h.InstitutionalHolderId)
            .Distinct();

    // Same stock/date 13F-only filter as Get13FByStock, with the InstitutionalHolder navigation
    // eagerly loaded for callers that render holder fields while aggregating rows.
    public IQueryable<InstitutionalHolding> Get13FByStockWithHolder(
        EquityIssuer stock,
        DateOnly reportDate
    )
    {
        return Get13FByStock(stock, reportDate).Include(h => h.InstitutionalHolder);
    }

    // Lightweight two-quarter holder/listing projection for the per-stock movers surface. The prior
    // implementation materialised every holding entity and holder navigation from both quarters
    // before grouping in memory; popular stocks turned that into thousands of wide rows per call.
    public IQueryable<HolderStockActivity> Get13FHolderActivityByStock(
        EquityIssuer stock,
        DateOnly currentReportDate,
        DateOnly? previousReportDate
    )
    {
        return GetAll()
            .Where(Is13F)
            .Where(h => h.EquityIssuerId == stock.Id)
            .Where(h =>
                h.ReportDate == currentReportDate
                || (previousReportDate.HasValue && h.ReportDate == previousReportDate.Value)
            )
            .AsActivityLegs()
            .GroupBy(h => new { h.InstitutionalHolderId, h.ListedTicker })
            .Select(g => new HolderStockActivity
            {
                InstitutionalHolderId = g.Key.InstitutionalHolderId,
                ListedTicker = g.Key.ListedTicker,
                CurrentShares = g.Sum(h => h.ReportDate == currentReportDate ? h.Shares : 0L),
                PreviousShares = g.Sum(h =>
                    previousReportDate.HasValue && h.ReportDate == previousReportDate.Value
                        ? h.Shares
                        : 0L
                ),
                CurrentValue = g.Sum(h => h.ReportDate == currentReportDate ? h.Value : 0L),
                PreviousValue = g.Sum(h =>
                    previousReportDate.HasValue && h.ReportDate == previousReportDate.Value
                        ? h.Value
                        : 0L
                ),
                CurrentPositionCount = g.Count(h => h.ReportDate == currentReportDate),
                PreviousPositionCount = g.Count(h =>
                    previousReportDate.HasValue && h.ReportDate == previousReportDate.Value
                ),
            });
    }

    public IQueryable<HolderStockActivity> Get13FHolderActivityByListing(
        EquityIssuer stock,
        string listedTicker,
        DateOnly currentReportDate,
        DateOnly? previousReportDate
    )
    {
        return Get13FHistoryByListing(stock, listedTicker)
            .Where(h =>
                h.ReportDate == currentReportDate
                || (previousReportDate.HasValue && h.ReportDate == previousReportDate.Value)
            )
            .AsActivityLegs()
            .GroupBy(h => h.InstitutionalHolderId)
            .Select(g => new HolderStockActivity
            {
                InstitutionalHolderId = g.Key,
                ListedTicker = listedTicker,
                CurrentShares = g.Sum(h => h.ReportDate == currentReportDate ? h.Shares : 0L),
                PreviousShares = g.Sum(h =>
                    previousReportDate.HasValue && h.ReportDate == previousReportDate.Value
                        ? h.Shares
                        : 0L
                ),
                CurrentValue = g.Sum(h => h.ReportDate == currentReportDate ? h.Value : 0L),
                PreviousValue = g.Sum(h =>
                    previousReportDate.HasValue && h.ReportDate == previousReportDate.Value
                        ? h.Value
                        : 0L
                ),
                CurrentPositionCount = g.Count(h => h.ReportDate == currentReportDate),
                PreviousPositionCount = g.Count(h =>
                    previousReportDate.HasValue && h.ReportDate == previousReportDate.Value
                ),
            });
    }

    public IQueryable<InstitutionalHolding> GetByHolder(
        InstitutionalHolder holder,
        DateOnly reportDate
    )
    {
        return GetAll()
            .Where(h => h.InstitutionalHolderId == holder.Id && h.ReportDate == reportDate);
    }

    // Reference-only includes for UsEquityDirectory.MainLine so callers do not lazy-load
    // presentation rows per issuer; Securities is omitted to keep a single SQL query.
    private static IQueryable<InstitutionalHolding> WithIssuerPresentation(
        IQueryable<InstitutionalHolding> query
    ) =>
        query
            .Include(h => h.Issuer)
                .ThenInclude(i => i.Presentation)
                    .ThenInclude(p => p.Listing)
            .Include(h => h.Issuer)
                .ThenInclude(i => i.Presentation)
                    .ThenInclude(p => p.PreviousListing);

    // Same holder/date filter as GetByHolder, with the issuer and its presentation listings
    // eagerly loaded for callers that read stock fields (ticker/name) while projecting or rendering rows.
    public IQueryable<InstitutionalHolding> GetByHolderWithStock(
        InstitutionalHolder holder,
        DateOnly reportDate
    )
    {
        return WithIssuerPresentation(GetByHolder(holder, reportDate));
    }

    // 13F-only holdings for one holder at a quarter end. A holder can file a Schedule 13D/G
    // whose event ReportDate coincides with a 13F quarter end; that stake shares this table
    // but is not part of the 13F portfolio, so a portfolio summary (reported AUM, sector
    // allocation) must exclude it or the single disclosed position double-counts the AUM.
    public IQueryable<InstitutionalHolding> Get13FByHolder(
        InstitutionalHolder holder,
        DateOnly reportDate
    )
    {
        return GetByHolder(holder, reportDate).Where(Is13F);
    }

    // Same holder/date 13F-only filter as Get13FByHolder, with the issuer and its presentation
    // listings eagerly loaded for callers that render stock fields (ticker/name) per position.
    public IQueryable<InstitutionalHolding> Get13FByHolderWithStock(
        InstitutionalHolder holder,
        DateOnly reportDate
    )
    {
        return WithIssuerPresentation(Get13FByHolder(holder, reportDate));
    }

    // Get13FByHolderWithStock for several holders in one query, for callers that compare funds'
    // portfolios at the same quarter end; group the rows by InstitutionalHolderId.
    public IQueryable<InstitutionalHolding> Get13FByHoldersWithStock(
        IReadOnlyCollection<InstitutionalHolder> holders,
        DateOnly reportDate
    )
    {
        var holderIds = holders.Select(h => h.Id).ToList();
        return WithIssuerPresentation(
            GetAll()
                .Where(h =>
                    holderIds.Contains(h.InstitutionalHolderId) && h.ReportDate == reportDate
                )
                .Where(Is13F)
        );
    }

    // Minimal per-security projection for portfolio-summary maths. Loading thousands of full
    // tracked holding entities for two quarters made a cold summary proportional to the raw
    // filing row count even though concentration and turnover only use these fields.
    public IQueryable<InstitutionPortfolioPosition> Get13FPositionAggregatesByHolder(
        InstitutionalHolder holder,
        DateOnly reportDate
    )
    {
        return Get13FByHolder(holder, reportDate)
            .GroupBy(h => new { h.EquityIssuerId, h.ListedTicker })
            .Select(g => new InstitutionPortfolioPosition
            {
                CommonStockId = g.Key.EquityIssuerId,
                ListedTicker = g.Key.ListedTicker,
                Shares = g.Sum(h => h.Shares),
                Value = g.Sum(h => h.Value),
            });
    }

    public IQueryable<InstitutionalHolding> GetLatestByStock(EquityIssuer stock)
    {
        var latestDates = GetAll()
            .Where(h => h.EquityIssuerId == stock.Id)
            .GroupBy(h => h.InstitutionalHolderId)
            .Select(g => new { HolderId = g.Key, LatestDate = g.Max(h => h.ReportDate) });

        return from h in GetAll()
            join ld in latestDates
                on new { HolderId = h.InstitutionalHolderId, Date = h.ReportDate } equals new
                {
                    HolderId = ld.HolderId,
                    Date = ld.LatestDate,
                }
            where h.EquityIssuerId == stock.Id
            select h;
    }

    public IQueryable<InstitutionalHolding> GetHistoryByStock(EquityIssuer stock)
    {
        return GetAll().Where(h => h.EquityIssuerId == stock.Id);
    }

    // 13F-only history of one stock's institutional holders. Schedule 13D/G rows carry a daily
    // event date, not a quarter end, and describe a single disclosed stake; an ownership-trend
    // or report-date series for the stock must exclude them or a 13D/G event date pollutes the
    // quarter axis and its share count inflates the per-quarter total (GH-4449).
    public IQueryable<InstitutionalHolding> Get13FHistoryByStock(EquityIssuer stock)
    {
        return GetHistoryByStock(stock).Where(Is13F);
    }

    public IQueryable<InstitutionalHolding> Get13FHistoryByListing(
        EquityIssuer stock,
        string listedTicker
    )
    {
        var isPrimary = string.Equals(
            listedTicker,
            UsEquityDirectory.MainLine(stock).Ticker,
            StringComparison.OrdinalIgnoreCase
        );
        return GetAll()
            .Where(Is13F)
            .Where(h => h.EquityIssuerId == stock.Id)
            .Where(h =>
                isPrimary
                    ? h.ListedTicker == null
                        || h.ListedTicker == UsEquityDirectory.MainLine(stock).Ticker
                    : h.ListedTicker == listedTicker
            );
    }

    /// <summary>
    /// Every Schedule 13D and 13G row of the exact listed security, left-joined to its cover-page
    /// filing by accession (the detail sync fills filings newest first, so some have none). A
    /// primary listing reads rows with no listed ticker or its own.
    /// </summary>
    public IQueryable<Schedule13DGPosition> GetSchedule13DGHistoryByListing(
        EquityIssuer stock,
        string listedTicker
    )
    {
        var isPrimary = string.Equals(
            listedTicker,
            UsEquityDirectory.MainLine(stock).Ticker,
            StringComparison.OrdinalIgnoreCase
        );
        var primaryTicker = UsEquityDirectory.MainLine(stock).Ticker;
        var rows = GetAll()
            .Where(h =>
                h.FilingType == FilingType.Schedule13D || h.FilingType == FilingType.Schedule13G
            )
            .Where(h => h.EquityIssuerId == stock.Id)
            .Where(h =>
                isPrimary
                    ? h.ListedTicker == null || h.ListedTicker == primaryTicker
                    : h.ListedTicker == listedTicker
            );
        return from h in rows
            join f in DbContext.Set<BeneficialOwnershipFiling>()
                on h.AccessionNumber equals f.AccessionNumber
                into filings
            from f in filings.DefaultIfEmpty()
            select new Schedule13DGPosition
            {
                HoldingId = h.Id,
                InstitutionalHolderId = h.InstitutionalHolderId,
                HolderCik = h.InstitutionalHolder.Cik,
                HolderName = h.InstitutionalHolder.Name,
                HolderStateOrCountry = h.InstitutionalHolder.StateOrCountry,
                FilingType = h.FilingType,
                EventDate = h.ReportDate,
                FilingDate = h.FilingDate,
                AccessionNumber = h.AccessionNumber,
                IsAmendment = h.IsAmendment,
                Shares = h.Shares,
                PercentOfClass = h.PercentOfClass,
                ListedTicker = h.ListedTicker,
                HasCoverPage = f != null,
                Rules = f == null ? Schedule13GRules.None : f.Rules,
                FilingPersonTypes = f == null ? ReportingPersonTypes.None : f.FilingPersonTypes,
            };
    }

    /// <summary>
    /// Each filer's latest Schedule 13D or 13G for the exact listed security, by event date, then
    /// filing date, then accession, with the filer's previous one as the prior position. A stock
    /// carries at most a few hundred such rows, so they are ranked in memory. With <paramref name="days"/>, only
    /// filings on days the listing alone held the ticker are ranked.
    /// </summary>
    public async Task<List<Schedule13DGPosition>> GetSchedule13DGByListing(
        EquityIssuer stock,
        string listedTicker,
        CancellationToken cancellationToken = default,
        UsListingDays days = null
    )
    {
        var history = GetSchedule13DGHistoryByListing(stock, listedTicker);
        if (days != null)
            history = days.OwnAlone(history, row => row.EventDate);
        var rows = await history.AsNoTracking().ToListAsync(cancellationToken);
        return LatestWithPrior(rows, row => row.InstitutionalHolderId);
    }

    /// <summary>
    /// Every Schedule 13D and 13G row one filer holds, in any issuer, left-joined to its cover-page
    /// filing as <see cref="GetSchedule13DGHistoryByListing"/> is, with the issuer's name and
    /// presentation line. Retired and merged issuers stay in: the stake was real when filed.
    /// </summary>
    public IQueryable<Schedule13DGPosition> GetSchedule13DGHistoryByHolder(
        InstitutionalHolder holder
    )
    {
        var rows = GetAll()
            .Where(h =>
                h.FilingType == FilingType.Schedule13D || h.FilingType == FilingType.Schedule13G
            )
            .Where(h => h.InstitutionalHolderId == holder.Id);
        return from h in rows
            join f in DbContext.Set<BeneficialOwnershipFiling>()
                on h.AccessionNumber equals f.AccessionNumber
                into filings
            from f in filings.DefaultIfEmpty()
            select new Schedule13DGPosition
            {
                HoldingId = h.Id,
                InstitutionalHolderId = h.InstitutionalHolderId,
                HolderCik = h.InstitutionalHolder.Cik,
                HolderName = h.InstitutionalHolder.Name,
                HolderStateOrCountry = h.InstitutionalHolder.StateOrCountry,
                FilingType = h.FilingType,
                EventDate = h.ReportDate,
                FilingDate = h.FilingDate,
                AccessionNumber = h.AccessionNumber,
                IsAmendment = h.IsAmendment,
                Shares = h.Shares,
                PercentOfClass = h.PercentOfClass,
                ListedTicker = h.ListedTicker,
                HasCoverPage = f != null,
                Rules = f == null ? Schedule13GRules.None : f.Rules,
                FilingPersonTypes = f == null ? ReportingPersonTypes.None : f.FilingPersonTypes,
                EquityIssuerId = h.EquityIssuerId,
                IssuerName = h.Issuer.Name,
                PresentationTicker =
                    h.Issuer.Presentation != null
                        ? UsEquityDirectory.MainLine(h.Issuer).Ticker
                        : null,
                ListedTickerActive =
                    h.ListedTicker == null
                    || h.Issuer.Securities.Any(security =>
                        security.Listings.Any(listing =>
                            listing.Ticker == h.ListedTicker
                            && listing.MarketCountryCode == "US"
                            && listing.Active
                        )
                    ),
                IssuerListed =
                    h.Issuer.Presentation != null
                    && UsEquityDirectory.MainLine(h.Issuer).MarketCountryCode == "US"
                    && UsEquityDirectory.MainLine(h.Issuer).Active,
                DelistedOn =
                    h.Issuer.Presentation != null
                        ? UsEquityDirectory.MainLine(h.Issuer).DelistedOn
                        : null,
            };
    }

    /// <summary>
    /// One filer's latest Schedule 13D or 13G on each listed security it ever disclosed, ranked
    /// as <see cref="GetSchedule13DGByListing"/> ranks a listing's filers, with its previous filing
    /// on that security as the prior position. A retired class or unit folds into the issuer's
    /// presentation line: a SPAC's class converts at the merger and the filer's exit amendment
    /// lands on the successor's common stock, which is the same stake, not a second one. Two
    /// classes that both trade stay separate securities. The largest index managers hold a few
    /// thousand such rows, ranked in memory.
    /// </summary>
    public async Task<List<Schedule13DGPosition>> GetSchedule13DGByHolder(
        InstitutionalHolder holder,
        CancellationToken cancellationToken = default
    )
    {
        var rows = await GetSchedule13DGHistoryByHolder(holder)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        return LatestWithPrior(rows, row => (row.EquityIssuerId, SecurityKey(row)));
    }

    // The per-listing read treats a null ListedTicker and the presentation ticker as one security
    // (a row filed before a class became the presentation line keeps its ticker); a retired class
    // folds into the presentation line too. Any other active class is its own security.
    private static string SecurityKey(Schedule13DGPosition row) =>
        row.ListedTicker == null
        || string.Equals(row.ListedTicker, row.PresentationTicker, StringComparison.Ordinal)
        || !row.ListedTickerActive
            ? null
            : row.ListedTicker;

    /// <summary>
    /// Each filer that ever reported a Schedule 13D or 13G stake at or above the reporting
    /// threshold, with its newest such filing date: the cheap proxy a sitemap uses to list filers
    /// whose stake pages have something to show. The exact status of each stake is read per filer.
    /// </summary>
    public IQueryable<Schedule13DGHolderActivity> GetSchedule13DGHolderActivity() =>
        GetAll()
            .Where(h =>
                (h.FilingType == FilingType.Schedule13D || h.FilingType == FilingType.Schedule13G)
                && h.Shares > 0
                && h.PercentOfClass >= 5
            )
            .GroupBy(h => h.InstitutionalHolderId)
            .Select(group => new Schedule13DGHolderActivity
            {
                InstitutionalHolderId = group.Key,
                LastFilingDate = group.Max(h => h.FilingDate),
            });

    // The latest row per key by event date, filing date, accession and row id, carrying the next
    // older row's shares and date as the prior position.
    private static List<Schedule13DGPosition> LatestWithPrior<TKey>(
        IEnumerable<Schedule13DGPosition> rows,
        Func<Schedule13DGPosition, TKey> key
    ) =>
        rows.GroupBy(key)
            .Select(group =>
            {
                var ordered = group
                    .OrderByDescending(row => row.EventDate)
                    .ThenByDescending(row => row.FilingDate)
                    .ThenByDescending(row => row.AccessionNumber, StringComparer.Ordinal)
                    .ThenByDescending(row => row.HoldingId)
                    .ToList();
                var latest = ordered[0];
                if (ordered.Count > 1)
                {
                    latest.PriorShares = ordered[1].Shares;
                    latest.PriorEventDate = ordered[1].EventDate;
                    latest.PriorFilingType = ordered[1].FilingType;
                }
                return latest;
            })
            .ToList();

    /// <summary>The reporting persons of these Schedule 13D and 13G accessions, in filed order.</summary>
    public IQueryable<BeneficialOwnershipReportingPerson> GetBeneficialOwnershipPersons(
        IReadOnlyCollection<string> accessionNumbers
    ) =>
        DbContext
            .Set<BeneficialOwnershipReportingPerson>()
            .Where(person => accessionNumbers.Contains(person.Filing.AccessionNumber));

    public IQueryable<InstitutionalHolding> GetHistoryByHolder(InstitutionalHolder holder)
    {
        return GetAll().Where(h => h.InstitutionalHolderId == holder.Id);
    }

    // 13F-only view of one holder's history. Schedule 13D/G rows share this table but
    // describe a single stake at an event date, not a portfolio at a quarter end, so
    // portfolio reconstruction (fund scoring, backtests, the smart-money index) must
    // exclude them or a later 13D/G filing replaces the fund's real portfolio.
    public IQueryable<InstitutionalHolding> Get13FHistoryByHolder(InstitutionalHolder holder)
    {
        return GetHistoryByHolder(holder).Where(Is13F);
    }

    // Latest dates first — callers consistently treat index 0 as the newest filing window.
    public IQueryable<DateOnly> GetAvailableReportDates() =>
        GetAll().DistinctReportDatesDescending();

    // Market-wide 13F-only report dates, newest first. Schedule 13D/G rows carry a daily
    // event date, not a quarter end (see Get13FHistoryByHolder); including them makes the
    // "prior" entry the prior day, so a quarter-over-quarter comparison silently degrades
    // into quarter-vs-single-day. Market-wide activity pages resolve their comparison
    // window off this list, so it must stay 13F-only.
    public IQueryable<DateOnly> Get13FAvailableReportDates() =>
        DbContext is null
            ? GetAll().Where(Is13F).DistinctReportDatesDescending()
            : InstitutionalHoldingReportDateQueries
                .Get13FReportDates(DbContext)
                .OrderByDescending(d => d);

    // Snapshot dates are the published generation's date spine. Only a fresh/unbackfilled
    // database falls back to the live date seeks, cached below until snapshots exist.
    private static readonly TimeSpan ReportDatesCacheTtl = TimeSpan.FromHours(1);
    private static readonly object ReportDatesCacheLock = new();
    private static readonly Dictionary<
        string,
        (List<DateOnly> Dates, DateTime LoadedUtc)
    > Cached13FReportDates = new();

    // Drops every cached 13F report-date list. Test fixtures that truncate and re-seed the
    // SAME database between tests (Respawn) must call this from their reset, or a list cached
    // by one test leaks into the next.
    public static void ResetProcessWideCaches()
    {
        lock (ReportDatesCacheLock)
        {
            Cached13FReportDates.Clear();
        }
    }

    // Returns a defensive copy so no caller can mutate a shared cached list.
    public async Task<List<DateOnly>> Get13FAvailableReportDatesCached(
        CancellationToken cancellationToken = default
    )
    {
        var latestLiveDate = await GetAll()
            .Where(Is13F)
            .OrderByDescending(h => h.ReportDate)
            .Select(h => (DateOnly?)h.ReportDate)
            .FirstOrDefaultAsync(cancellationToken);
        var emptyDates = await Zero13FRestatements()
            .Select(f => f.ReportDate)
            .Distinct()
            .ToListAsync(cancellationToken);
        if (emptyDates.Count > 0 && (latestLiveDate == null || emptyDates.Max() > latestLiveDate))
            latestLiveDate = emptyDates.Max();
        if (latestLiveDate is not { } latest)
            return [];

        var snapshotDates = await DbContext
            .Set<AumQuarterlySnapshot>()
            .Where(s => s.ReportDate <= latest)
            .Select(s => s.ReportDate)
            .OrderByDescending(date => date)
            .ToListAsync(cancellationToken);
        if (snapshotDates.Count > 0)
        {
            // Aggregate refresh follows ingestion. Keep the just-opened quarter selectable
            // during that short lag without falling back to the corpus-wide DISTINCT.
            if (latest > snapshotDates[0])
                snapshotDates.Insert(0, latest);
            return snapshotDates
                .Concat(emptyDates)
                .Distinct()
                .OrderByDescending(date => date)
                .ToList();
        }

        // GetConnectionString throws on non-relational providers (the EF InMemory tests),
        // which also want no cross-instance caching — so they bypass the cache entirely.
        var cacheKey = DbContext.Database.IsRelational()
            ? DbContext.Database.GetConnectionString()
            : null;
        if (cacheKey != null)
        {
            lock (ReportDatesCacheLock)
            {
                if (
                    Cached13FReportDates.TryGetValue(cacheKey, out var entry)
                    && DateTime.UtcNow - entry.LoadedUtc < ReportDatesCacheTtl
                )
                    return entry
                        .Dates.Concat(emptyDates)
                        .Distinct()
                        .OrderByDescending(date => date)
                        .ToList();
            }
        }

        // Fresh databases have no aggregate spine yet. Preserve the exact live fallback with
        // extra timeout headroom until the first snapshot rebuild completes.
        ExtendCommandTimeoutForMarketWideAggregates();
        var dates = await Get13FAvailableReportDates().ToListAsync(cancellationToken);

        // An empty list is not cached: it only occurs before the first 13F import, and
        // caching it would blank the market-wide surfaces for a full TTL after data lands.
        if (cacheKey == null || dates.Count == 0)
            return dates;

        lock (ReportDatesCacheLock)
        {
            Cached13FReportDates[cacheKey] = (new List<DateOnly>(dates), DateTime.UtcNow);
        }
        return dates;
    }

    // Latest dates first — see GetAvailableReportDates for the ordering contract.
    public IQueryable<DateOnly> GetReportDatesByStock(EquityIssuer stock) =>
        GetHistoryByStock(stock).DistinctReportDatesDescending();

    // Latest 13F quarter-end dates first for one stock — see Get13FHistoryByStock for why
    // 13D/G event dates are excluded. The per-stock holders surfaces resolve their target and
    // comparison quarters off this list, so it must stay 13F-only (GH-4449).
    public IQueryable<DateOnly> Get13FReportDatesByStock(EquityIssuer stock) =>
        Get13FHistoryByStock(stock).DistinctReportDatesDescending();

    public IQueryable<DateOnly> Get13FReportDatesByListing(
        EquityIssuer stock,
        string listedTicker
    ) => Get13FHistoryByListing(stock, listedTicker).DistinctReportDatesDescending();

    public async Task<List<DateOnly>> Get13FReportDatesByListingSnapshotBacked(
        EquityIssuer stock,
        string listedTicker,
        CancellationToken cancellationToken = default
    )
    {
        if (
            string.Equals(
                listedTicker,
                UsEquityDirectory.MainLine(stock).Ticker,
                StringComparison.OrdinalIgnoreCase
            ) && !SecondaryTickerPolicy.IsExchangeTradedListing(stock, listedTicker)
        )
            return await Get13FReportDatesByStockSnapshotBacked(stock, cancellationToken);

        // Exact listings (ETF series, sibling classes) read their own snapshot rows under the
        // stock spine's rules: bounded by the listing's newest live 13F date, which is kept
        // while the refresh lags. A quarter whose row predates the figures is resolved live.
        var latestLiveDate = await GetLatest13FReportDateByListing(
            stock,
            listedTicker,
            cancellationToken
        );
        if (latestLiveDate is not { } latest)
            return [];
        var rows = await GetListingActivitySnapshots(stock, listedTicker)
            .AsNoTracking()
            .Where(row => row.ReportDate <= latest)
            .Select(row => new { row.ReportDate, row.CurrentFilerCount })
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
            return await Get13FReportDatesByListing(stock, listedTicker)
                .ToListAsync(cancellationToken);
        var dates = rows.Where(row => row.CurrentFilerCount > 0)
            .Select(row => row.ReportDate)
            .ToHashSet();
        var unresolved = rows.Where(row => row.CurrentFilerCount == null)
            .Select(row => row.ReportDate)
            .ToList();
        if (unresolved.Count > 0)
            dates.UnionWith(
                await Get13FHistoryByListing(stock, listedTicker)
                    .Where(h => unresolved.Contains(h.ReportDate))
                    .Select(h => h.ReportDate)
                    .Distinct()
                    .ToListAsync(cancellationToken)
            );
        dates.Add(latest);
        return dates.OrderByDescending(date => date).ToList();
    }

    // The newest quarter among one listing's live 13F rows, null when it has none. A primary
    // listing's rows sit under no ticker or its own, and each label is one seek of the listing
    // index. Rows with no ticker are sorted by the ticker before the quarter: a null test fixes no
    // value the planner can drop from the index order, so a sort by quarter alone walked the
    // issuer's quarters instead, through every sibling series of a trust.
    public async Task<DateOnly?> GetLatest13FReportDateByListing(
        EquityIssuer stock,
        string listedTicker,
        CancellationToken cancellationToken = default
    )
    {
        var presentationTicker = UsEquityDirectory.MainLine(stock).Ticker;
        var isPrimary = string.Equals(
            listedTicker,
            presentationTicker,
            StringComparison.OrdinalIgnoreCase
        );
        var label = isPrimary ? presentationTicker : listedTicker;
        var rows = GetAll().Where(Is13F).Where(h => h.EquityIssuerId == stock.Id);
        var labelled = rows.Where(h => h.ListedTicker == label)
            .OrderByDescending(h => h.ReportDate)
            .Select(h => (DateOnly?)h.ReportDate)
            .Take(1);
        if (!isPrimary)
            return await labelled.FirstOrDefaultAsync(cancellationToken);
        var unlabelled = rows.Where(h => h.ListedTicker == null)
            .OrderByDescending(h => h.ListedTicker)
            .ThenByDescending(h => h.ReportDate)
            .Select(h => (DateOnly?)h.ReportDate)
            .Take(1);
        return (await labelled.Concat(unlabelled).ToListAsync(cancellationToken)).Max();
    }

    // Closed-quarter snapshot rows of one exact listing. The primary listing's rows are keyed
    // by the presentation ticker, which absorbs legacy null labels, so the requested spelling
    // is normalised the same way Get13FHistoryByListing scopes the live rows.
    public IQueryable<StockQuarterlyListingActivity> GetListingActivitySnapshots(
        EquityIssuer stock,
        string listedTicker
    )
    {
        var seriesTicker = string.Equals(
            listedTicker,
            UsEquityDirectory.MainLine(stock).Ticker,
            StringComparison.OrdinalIgnoreCase
        )
            ? UsEquityDirectory.MainLine(stock).Ticker
            : listedTicker;
        return DbContext
            .Set<StockQuarterlyListingActivity>()
            .Where(row =>
                row.EquityIssuerId == stock.Id
                && !row.IsCombined
                && row.PriceSeriesTicker == seriesTicker
            );
    }

    // Closed-quarter listing snapshot rows for one stock across all of its listed tickers.
    // Single-listing issuers can read issuer-wide concentration directly from this row instead
    // of grouping twelve quarters of holdings; multi-class quarters carry multiple positive
    // listing rows and fall back to live grouping.
    public IQueryable<StockQuarterlyListingActivity> GetListingActivitySnapshots(
        EquityIssuer stock
    ) =>
        DbContext
            .Set<StockQuarterlyListingActivity>()
            .Where(row => row.EquityIssuerId == stock.Id && !row.IsCombined);

    // Snapshot-backed twin for request paths. The live DISTINCT above scans every historical
    // position for a heavily held stock; under ingest pressure that scan exhausted the 30-second
    // command timeout on NVDA, MU and MPWR. StockQuarterlyActivity already materialises exactly
    // one 13F row per (stock, quarter), so rows with current holders are the authoritative cheap
    // date spine once present. Sold-out rows remain in the snapshot to describe the exit but cannot
    // be offered as a holdings quarter because they intentionally have no current positions.
    //
    // The newest live holding is checked separately because aggregate refresh follows ingestion:
    // during that short lag, prepend the new quarter instead of serving a stale selector. A stock
    // with no snapshot rows falls back to the live query so a newly listed company never loses its
    // prior quarters while the aggregate backfill catches up.
    public async Task<List<DateOnly>> Get13FReportDatesByStockSnapshotBacked(
        EquityIssuer stock,
        CancellationToken cancellationToken = default
    )
    {
        var latestLiveDate = await Get13FHistoryByStock(stock)
            .OrderByDescending(h => h.ReportDate)
            .Select(h => (DateOnly?)h.ReportDate)
            .FirstOrDefaultAsync(cancellationToken);
        if (latestLiveDate is not { } latest)
        {
            return [];
        }

        var dates = await DbContext
            .Set<StockQuarterlyActivity>()
            .Where(s =>
                s.EquityIssuerId == stock.Id && s.CurrentFilerCount > 0 && s.ReportDate <= latest
            )
            .OrderByDescending(s => s.ReportDate)
            .Select(s => s.ReportDate)
            .ToListAsync(cancellationToken);

        if (dates.Count == 0)
        {
            return await Get13FReportDatesByStock(stock).ToListAsync(cancellationToken);
        }

        if (latest > dates[0])
        {
            dates.Insert(0, latest);
        }

        return dates;
    }

    // Latest dates first — see GetAvailableReportDates for the ordering contract.
    public IQueryable<DateOnly> GetReportDatesByHolder(InstitutionalHolder holder) =>
        GetHistoryByHolder(holder).DistinctReportDatesDescending();

    // Latest 13F quarter-end dates first — see Get13FHistoryByHolder for why 13D/G
    // event dates are excluded.
    public IQueryable<DateOnly> Get13FReportDatesByHolder(InstitutionalHolder holder) =>
        Get13FHistoryByHolder(holder)
            .Select(h => h.ReportDate)
            .Union(
                Zero13FRestatements()
                    .Where(f => f.InstitutionalHolderId == holder.Id)
                    .Select(f => f.ReportDate)
            )
            .OrderByDescending(date => date);

    private IQueryable<InstitutionalFiling> Zero13FRestatements() =>
        DbContext.Set<InstitutionalFiling>().Zero13FRestatements();

    // Request-path twin of Get13FReportDatesByHolder. A large filer can carry thousands of
    // positions per quarter, so DISTINCT over its full history turns a one-row-per-quarter
    // lookup into a multi-second cold scan. HolderQuarterlySnapshot is maintained in the same
    // dirty-quarter transaction as the market aggregates. The newest live row bounds stale
    // snapshots and is prepended while the refresh worker trails ingestion.
    public async Task<List<DateOnly>> Get13FReportDatesByHolderSnapshotBacked(
        InstitutionalHolder holder,
        CancellationToken cancellationToken = default
    )
    {
        var latestLiveDate = await Get13FHistoryByHolder(holder)
            .OrderByDescending(h => h.ReportDate)
            .Select(h => (DateOnly?)h.ReportDate)
            .FirstOrDefaultAsync(cancellationToken);
        var zeroDates = await Zero13FRestatements()
            .Where(f => f.InstitutionalHolderId == holder.Id)
            .Select(f => f.ReportDate)
            .ToListAsync(cancellationToken);
        if (zeroDates.Count > 0 && (latestLiveDate == null || zeroDates.Max() > latestLiveDate))
            latestLiveDate = zeroDates.Max();
        if (latestLiveDate is not { } latest)
            return [];

        var dates = await DbContext
            .Set<HolderQuarterlySnapshot>()
            .Where(s => s.InstitutionalHolderId == holder.Id && s.ReportDate <= latest)
            .OrderByDescending(s => s.ReportDate)
            .Select(s => s.ReportDate)
            .ToListAsync(cancellationToken);
        if (dates.Count == 0)
            return await Get13FReportDatesByHolder(holder).ToListAsync(cancellationToken);

        if (latest > dates[0])
            dates.Insert(0, latest);
        return dates.Concat(zeroDates).Distinct().OrderByDescending(date => date).ToList();
    }

    public IQueryable<HolderQuarterlySnapshot> GetHolderQuarterlySnapshots(
        InstitutionalHolder holder
    ) => DbContext.Set<HolderQuarterlySnapshot>().Where(s => s.InstitutionalHolderId == holder.Id);

    // Snapshot-first holder trend source. A holder with no materialized rows can exist on a
    // fresh database or during the first aggregate refresh, so only that missing holder falls
    // back to a holder-scoped GROUP BY. Existing snapshot slices remain authoritative while
    // dirty and never trigger the expensive live path.
    public async Task<List<HolderQuarterlySnapshot>> GetHolderQuarterlySnapshotsSnapshotBacked(
        IReadOnlyCollection<Guid> holderIds,
        CancellationToken cancellationToken = default
    )
    {
        if (holderIds.Count == 0)
            return [];

        var snapshots = await DbContext
            .Set<HolderQuarterlySnapshot>()
            .AsNoTracking()
            .Where(s => holderIds.Contains(s.InstitutionalHolderId))
            .ToListAsync(cancellationToken);
        var coveredHolderIds = snapshots.Select(s => s.InstitutionalHolderId).ToHashSet();
        var missingHolderIds = holderIds.Where(id => !coveredHolderIds.Contains(id)).ToList();
        if (missingHolderIds.Count == 0)
            return snapshots;

        var live = await GetAll()
            .Where(Is13F)
            .Where(h => missingHolderIds.Contains(h.InstitutionalHolderId))
            .GroupBy(h => new { h.InstitutionalHolderId, h.ReportDate })
            .Select(g => new
            {
                g.Key.InstitutionalHolderId,
                g.Key.ReportDate,
                FilingDate = g.Max(h => h.FilingDate),
                Aum = g.Sum(h => h.Value),
                PositionCount = g.Count(),
                StockCount = g.Select(h => h.EquityIssuerId).Distinct().Count(),
            })
            .ToListAsync(cancellationToken);
        snapshots.AddRange(
            live.Select(row => new HolderQuarterlySnapshot
            {
                InstitutionalHolderId = row.InstitutionalHolderId,
                ReportDate = row.ReportDate,
                FilingDate = row.FilingDate,
                Aum = row.Aum,
                PositionCount = row.PositionCount,
                StockCount = row.StockCount,
            })
        );
        return snapshots;
    }

    public Task<List<HolderQuarterlySnapshot>> GetHolderQuarterlySnapshotsSnapshotBacked(
        InstitutionalHolder holder,
        CancellationToken cancellationToken = default
    ) => GetHolderQuarterlySnapshotsSnapshotBacked([holder.Id], cancellationToken);

    // Version stamp for process-local market-aggregate caches. DirtyAt is stamped by a consumer
    // after an import commits its rollups and publishes over the bus, and cleared only after every
    // quarter snapshot has rebuilt, so callers bypass the process cache from then until the
    // refresh, while still serving the bounded existing snapshot; between the commit and that
    // stamp the quarter still reads clean. ComputedAt changes on every completed rebuild and
    // invalidates the fixed cache key without an inter-process signal.
    public async Task<HoldingsSnapshotState> GetMarketActivitySnapshotState(
        DateOnly reportDate,
        DateOnly previousReportDate,
        bool combined,
        CancellationToken cancellationToken = default
    )
    {
        var dates = new[] { reportDate, previousReportDate };
        var dirty = await DbContext
            .Set<AumQuarterlySnapshot>()
            .AnyAsync(s => dates.Contains(s.ReportDate) && s.DirtyAt != null, cancellationToken);
        var computedAt = combined
            ? await DbContext
                .Set<StockQuarterlyActivityCombined>()
                .Where(s => s.ReportDate == reportDate)
                .Select(s => (DateTime?)s.ComputedAt)
                .MaxAsync(cancellationToken)
            : await DbContext
                .Set<StockQuarterlyActivity>()
                .Where(s => s.ReportDate == reportDate)
                .Select(s => (DateTime?)s.ComputedAt)
                .MaxAsync(cancellationToken);
        return new HoldingsSnapshotState(dirty, computedAt);
    }

    // Per-holder counterpart used by InstitutionPortfolioSummaryProvider. Both quarter stamps
    // participate because turnover reads current and prior positions; a rebuild of either side
    // must produce a new cache identity.
    public async Task<HolderSummarySnapshotState> GetHolderSummarySnapshotState(
        Guid holderId,
        DateOnly currentReportDate,
        DateOnly? previousReportDate,
        CancellationToken cancellationToken = default
    )
    {
        var dates = previousReportDate is { } previous
            ? new[] { currentReportDate, previous }
            : new[] { currentReportDate };
        var dirty = await DbContext
            .Set<AumQuarterlySnapshot>()
            .AnyAsync(s => dates.Contains(s.ReportDate) && s.DirtyAt != null, cancellationToken);
        var versions = await DbContext
            .Set<HolderQuarterlySnapshot>()
            .Where(s => s.InstitutionalHolderId == holderId && dates.Contains(s.ReportDate))
            .Select(s => new { s.ReportDate, s.ComputedAt })
            .ToListAsync(cancellationToken);
        return new HolderSummarySnapshotState(
            dirty,
            versions
                .Where(s => s.ReportDate == currentReportDate)
                .Select(s => (DateTime?)s.ComputedAt)
                .SingleOrDefault(),
            previousReportDate is { } prior
                ? versions
                    .Where(s => s.ReportDate == prior)
                    .Select(s => (DateTime?)s.ComputedAt)
                    .SingleOrDefault()
                : null
        );
    }

    public IQueryable<InstitutionalHolding> GetByAccessionNumber(string accessionNumber)
    {
        return GetAll().Where(h => h.AccessionNumber == accessionNumber);
    }

    // The market-wide two-quarter aggregates built on BothQuarters / GetCombinedQuarter
    // cost up to ~30s cold — the GROUP BY scans two quarters of holdings (~3.4M rows)
    // and the churn / combined forms add correlated NOT-EXISTS probes — which sits
    // exactly at Npgsql's default 30s command timeout, so a cache miss intermittently
    // dies mid-stream with "Timeout during reading attempt". Closed quarters read the
    // StockQuarterlyActivity snapshots instead. These live queries remain only as the
    // fresh-database fallback while the matching closed or combined snapshot is empty.
    // Raising the scope's timeout when such a fallback is composed gives it headroom;
    // the DbContext is scoped, so the raise lives and dies with the current request, and
    // an already-higher caller value (e.g. the snapshot rebuild worker's) is kept.
    private static readonly TimeSpan MarketWideAggregateCommandTimeout = TimeSpan.FromSeconds(120);

    private void ExtendCommandTimeoutForMarketWideAggregates()
    {
        // Non-relational providers (the EF InMemory tests) have no command timeout.
        if (!DbContext.Database.IsRelational())
            return;
        var current = DbContext.Database.GetCommandTimeout();
        if (current == null || current < MarketWideAggregateCommandTimeout.TotalSeconds)
            DbContext.Database.SetCommandTimeout(MarketWideAggregateCommandTimeout);
    }

    // The two-quarter comparison window shared by every per-stock activity / churn /
    // double-down aggregate: both report dates are pulled in a single round trip and
    // each caller applies its own GROUP BY downstream. 13F-only: a Schedule 13D/G event
    // row whose date coincides with a quarter end would otherwise inflate the quarter's
    // totals and double-count the filer (GH-4449).
    private IQueryable<InstitutionalHolding> BothQuarters(DateOnly current, DateOnly previous)
    {
        ExtendCommandTimeoutForMarketWideAggregates();
        return GetAll()
            .Where(Is13F)
            .Where(holding => UsEquityDirectory.MainLine(holding.Issuer).Active)
            .Where(h => h.ReportDate == current || h.ReportDate == previous);
    }

    // Per-stock aggregation of 13F activity across two quarters: totals, filer counts,
    // and the derived deltas drive the Top Buys / Top Sells leaderboards. New /
    // Sold-out filer-count metrics live in GetQuarterlyNewSoldOutPositions — they need
    // a set-difference between (stock, holder) pairs across the two quarters and don't
    // fit cleanly inside this single GROUP BY.
    // Both quarters are filtered in a single round trip; the conditional Sum / nested
    // Distinct().Count() forms translate server-side in EF Core. The unmatched sums carry the
    // positions of filers without a 13F for the other quarter, which the deltas leave out.
    public IQueryable<MarketWideStockActivity> GetQuarterlyActivity(
        DateOnly current,
        DateOnly previous
    )
    {
        var comparedCurrent = DbContext.Compared13FHolderIds(current, previous);
        var comparedPrevious = DbContext.Compared13FHolderIds(previous, current);
        return BothQuarters(current, previous)
            .AsActivityLegs()
            .GroupBy(h => h.EquityIssuerId)
            .Select(g => new MarketWideStockActivity
            {
                CommonStockId = g.Key,
                CurrentShares = g.Sum(h => h.ReportDate == current ? h.Shares : 0L),
                PreviousShares = g.Sum(h => h.ReportDate == previous ? h.Shares : 0L),
                CurrentValue = g.Sum(h => h.ReportDate == current ? h.Value : 0L),
                PreviousValue = g.Sum(h => h.ReportDate == previous ? h.Value : 0L),
                UnmatchedCurrentShares = g.Sum(h =>
                    h.ReportDate == current && !comparedCurrent.Contains(h.InstitutionalHolderId)
                        ? h.Shares
                        : 0L
                ),
                UnmatchedPreviousShares = g.Sum(h =>
                    h.ReportDate == previous && !comparedPrevious.Contains(h.InstitutionalHolderId)
                        ? h.Shares
                        : 0L
                ),
                UnmatchedCurrentValue = g.Sum(h =>
                    h.ReportDate == current && !comparedCurrent.Contains(h.InstitutionalHolderId)
                        ? h.Value
                        : 0L
                ),
                UnmatchedPreviousValue = g.Sum(h =>
                    h.ReportDate == previous && !comparedPrevious.Contains(h.InstitutionalHolderId)
                        ? h.Value
                        : 0L
                ),
                CurrentFilerCount = g.Where(h => h.ReportDate == current)
                    .Select(h => h.InstitutionalHolderId)
                    .Distinct()
                    .Count(),
                PreviousFilerCount = g.Where(h => h.ReportDate == previous)
                    .Select(h => h.InstitutionalHolderId)
                    .Distinct()
                    .Count(),
            });
    }

    // Per-stock breadth across two 13F quarters: the same aggregates as
    // GetQuarterlyActivity but with sold-out stocks (CurrentFilerCount == 0)
    // filtered out, so the "most held" ranking is a list of currently-held
    // names. The caller decides the order (typically CurrentFilerCount desc);
    // the % of 13F universe is derived against
    // GetUniqueFilerCount(currentReportDate).
    public IQueryable<MarketWideStockActivity> GetMostHeld(DateOnly current, DateOnly previous) =>
        GetQuarterlyActivity(current, previous).Where(a => a.CurrentFilerCount > 0);

    // Total distinct 13F filers reporting on a given quarter — the denominator
    // for the "% of 13F universe" column on the most-held page. 13F-only: a filer whose
    // only row on the quarter end is a Schedule 13D/G event is not part of the 13F
    // universe and must not inflate the denominator (GH-4449).
    public IQueryable<Guid> GetUniqueFilerIds(DateOnly reportDate)
    {
        return GetAll()
            .Where(Is13F)
            .Where(h => h.ReportDate == reportDate)
            .Select(h => h.InstitutionalHolderId)
            .Union(
                Zero13FRestatements()
                    .Where(f => f.ReportDate == reportDate)
                    .Select(f => f.InstitutionalHolderId)
            );
    }

    // The filers whose reportDate positions the buy and sell movers compare against
    // comparedDate (Compared13FHolderIds), for callers that sum the movers themselves.
    public IQueryable<Guid> GetCompared13FHolderIds(DateOnly reportDate, DateOnly comparedDate) =>
        DbContext.Compared13FHolderIds(reportDate, comparedDate);

    // Snapshot-first denominator for public most-held rankings. Closed-quarter AUM snapshots
    // already materialise the exact 13F filer universe, avoiding a corpus-wide DISTINCT that
    // measured tens of seconds and could hit the command timeout. A positive dirty snapshot is
    // served uncached until its rebuild lands; only a missing/zero stub falls back to the exact
    // count. During an open filing window, the matching combined activity snapshot proves that
    // the bounded holder-quarter slices are available; their distinct union is the exact
    // carry-forward universe. Only a genuinely empty snapshot falls back to the live corpus.
    public async Task<int> Get13FUniverseFilerCount(
        DateOnly current,
        DateOnly previous,
        bool combined,
        CancellationToken cancellationToken = default
    )
    {
        if (combined)
        {
            var hasCombinedSnapshot = await DbContext
                .Set<StockQuarterlyActivityCombined>()
                .AsNoTracking()
                .AnyAsync(s => s.ReportDate == current, cancellationToken);
            if (hasCombinedSnapshot)
            {
                return await DbContext
                    .Set<HolderQuarterlySnapshot>()
                    .AsNoTracking()
                    .Where(s => s.ReportDate == current || s.ReportDate == previous)
                    .Select(s => s.InstitutionalHolderId)
                    .Distinct()
                    .CountAsync(cancellationToken);
            }
        }
        else
        {
            var snapshot = await DbContext
                .Set<AumQuarterlySnapshot>()
                .AsNoTracking()
                .Where(s => s.ReportDate == current)
                .Select(s => (int?)s.FilerCount)
                .SingleOrDefaultAsync(cancellationToken);
            if (snapshot is > 0)
                return snapshot.Value;
        }

        return await GetUniqueFilerIds(current, previous, combined).CountAsync(cancellationToken);
    }

    // Earliest 13F quarter each of the given holders appears on — the "is this the
    // filer's first 13F?" test behind the new-filer annotation on the buyers/sellers
    // table. A brand-new filer entity (often a CIK migration of an existing manager)
    // shows its whole book as a "buy"; flagging first-time filers lets the consumer
    // tell a genuinely new position from a filer-identity artifact.
    // One seek per holder on (InstitutionalHolderId, ReportDate): grouping the holders' rows instead
    // read every 13F position the largest filers ever reported (millions of rows, past the API's
    // statement timeout) to keep one date each.
    public IQueryable<KeyValuePair<Guid, DateOnly>> GetEarliest13FReportDates(
        IReadOnlyCollection<Guid> holderIds
    )
    {
        var holdings = GetAll().Where(Is13F);
        return DbContext
            .Set<InstitutionalHolder>()
            .Where(holder => holderIds.Contains(holder.Id))
            .Select(holder => new
            {
                holder.Id,
                First = holdings
                    .Where(h => h.InstitutionalHolderId == holder.Id)
                    .Min(h => (DateOnly?)h.ReportDate),
            })
            .Where(row => row.First != null)
            .Select(row => new KeyValuePair<Guid, DateOnly>(row.Id, row.First.Value));
    }

    // Per-stock churn between two 13F quarters: how many filers initiated a position
    // (in current, not in prior) and how many exited (in prior, not in current).
    // Implemented as two NOT-EXISTS subqueries against the same table — EF Core
    // translates the `!DbContext.Set<>().Any(...)` form to a SQL `NOT EXISTS` clause.
    // A missing position proves an entry or exit only when its filer reported a 13F for the
    // other quarter, so only filers of both quarters count: a first-time filer's book is no buy
    // and a confidential quarter is no sale.
    public IQueryable<MarketWideStockChurn> GetQuarterlyNewSoldOutPositions(
        DateOnly current,
        DateOnly previous
    )
    {
        var filedCurrent = DbContext.Filed13FHolderIds(current);
        var filedPrevious = DbContext.Filed13FHolderIds(previous);
        return BothQuarters(current, previous)
            // One OR per side keeps each filer set a hashed subplan (see IssuerChurnQueries).
            .Where(h =>
                (h.ReportDate == current || filedCurrent.Contains(h.InstitutionalHolderId))
                && (h.ReportDate == previous || filedPrevious.Contains(h.InstitutionalHolderId))
            )
            .GroupBy(h => h.EquityIssuerId)
            .Select(g => new MarketWideStockChurn
            {
                CommonStockId = g.Key,
                NewFilerCount = g.Where(h =>
                        h.ReportDate == current
                        && !DbContext
                            .Set<InstitutionalHolding>()
                            .Any(p =>
                                p.ReportDate == previous
                                && p.FilingType == FilingType.Form13F
                                && p.EquityIssuerId == h.EquityIssuerId
                                && p.InstitutionalHolderId == h.InstitutionalHolderId
                            )
                    )
                    .Select(h => h.InstitutionalHolderId)
                    .Distinct()
                    .Count(),
                SoldOutFilerCount = g.Where(h =>
                        h.ReportDate == previous
                        && !DbContext
                            .Set<InstitutionalHolding>()
                            .Any(c =>
                                c.ReportDate == current
                                && c.FilingType == FilingType.Form13F
                                && c.EquityIssuerId == h.EquityIssuerId
                                && c.InstitutionalHolderId == h.InstitutionalHolderId
                            )
                    )
                    .Select(h => h.InstitutionalHolderId)
                    .Distinct()
                    .Count(),
            });
    }

    // Precomputed per-stock activity + churn for a quarter, maintained by
    // HoldingsAggregateRefreshService, for readers that ask about whole issuers. A
    // market-wide ranking reads GetMarketRanking.
    public IQueryable<StockQuarterlyActivity> GetStockActivitySnapshots(DateOnly reportDate) =>
        DbContext
            .Set<StockQuarterlyActivity>()
            .Where(snapshot =>
                snapshot.ReportDate == reportDate
                && DbContext
                    .Set<EquityIssuer>()
                    .Any(stock =>
                        stock.Id == snapshot.EquityIssuerId
                        && UsEquityDirectory.MainLine(stock).Active
                    )
            );

    // The newest stored quarter's rows of active listings, found through the ReportDate index,
    // for a caller that wants a widely held listing without reading any position.
    public IQueryable<StockQuarterlyActivity> GetNewestStockActivitySnapshots() =>
        DbContext
            .Set<StockQuarterlyActivity>()
            .Where(snapshot =>
                snapshot.ReportDate
                    == DbContext.Set<StockQuarterlyActivity>().Max(newest => newest.ReportDate)
                && DbContext
                    .Set<EquityIssuer>()
                    .Any(stock =>
                        stock.Id == snapshot.EquityIssuerId
                        && UsEquityDirectory.MainLine(stock).Active
                    )
            );

    public IQueryable<StockQuarterlyActivity> GetStockActivitySnapshotsByStock(
        EquityIssuer stock
    ) => DbContext.Set<StockQuarterlyActivity>().Where(s => s.EquityIssuerId == stock.Id);

    // Snapshot-first stock trend source. The newest live row bounds stale snapshot history and
    // is appended while refresh lags; the stock-scoped live GROUP BY remains bootstrap-only.
    public async Task<List<StockQuarterlyActivity>> GetStockActivitySnapshotsByStockSnapshotBacked(
        EquityIssuer stock,
        CancellationToken cancellationToken = default
    )
    {
        var latestLiveDate = await Get13FHistoryByStock(stock)
            .OrderByDescending(h => h.ReportDate)
            .Select(h => (DateOnly?)h.ReportDate)
            .FirstOrDefaultAsync(cancellationToken);
        return latestLiveDate is { } latest
            ? await GetStockActivitySnapshotsByStockSnapshotBacked(stock, latest, cancellationToken)
            : [];
    }

    // The same trend for a caller that already read the stock's dates: latest is the first of
    // Get13FReportDatesByStockSnapshotBacked, which is always the newest live row's.
    public async Task<List<StockQuarterlyActivity>> GetStockActivitySnapshotsByStockSnapshotBacked(
        EquityIssuer stock,
        DateOnly latest,
        CancellationToken cancellationToken = default
    )
    {
        var snapshots = await GetStockActivitySnapshotsByStock(stock)
            .Where(s => s.ReportDate <= latest)
            .AsNoTracking()
            .OrderBy(s => s.ReportDate)
            .ToListAsync(cancellationToken);
        if (snapshots.Count == 0)
            return await GetLiveStockActivity(stock, cancellationToken);

        var snapshotDates = snapshots.Select(row => row.ReportDate).ToArray();
        var listingRows = await DbContext
            .Set<StockQuarterlyListingActivity>()
            .AsNoTracking()
            .Where(row =>
                row.EquityIssuerId == stock.Id
                && !row.IsCombined
                && snapshotDates.Contains(row.ReportDate)
            )
            .ToListAsync(cancellationToken);
        var listingByDate = listingRows
            .GroupBy(row => row.ReportDate)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<StockQuarterlyListingActivity>)group.ToList()
            );
        if (
            snapshots.Any(row =>
                !listingByDate.TryGetValue(row.ReportDate, out var listings)
                || listings.Any(listing => listing.ComputedAt != row.ComputedAt)
            )
        )
            return await GetLiveStockActivity(stock, cancellationToken);

        foreach (var snapshot in snapshots)
            snapshot.ListingShares = listingByDate[snapshot.ReportDate];
        if (latest > snapshots[^1].ReportDate)
        {
            snapshots.Add(await GetLiveStockActivityPoint(stock, latest, cancellationToken));
        }
        return snapshots;
    }

    // Snapshot-first exact-listing trend: quarters with filers come from the listing's snapshot
    // rows, bounded by its newest live 13F date. That date while the refresh lags, and any
    // quarter whose row predates the figures, is aggregated live for that quarter alone.
    public async Task<List<StockQuarterlyActivity>> GetListingActivityHistory(
        EquityIssuer stock,
        string listedTicker,
        CancellationToken cancellationToken = default
    )
    {
        var latestLiveDate = await GetLatest13FReportDateByListing(
            stock,
            listedTicker,
            cancellationToken
        );
        if (latestLiveDate is not { } latest)
            return [];

        var rows = await GetListingActivitySnapshots(stock, listedTicker)
            .AsNoTracking()
            .Where(row => row.ReportDate <= latest)
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
            return await GetListingActivityHistoryLive(stock, listedTicker, cancellationToken);

        var points = rows.Where(row => row.CurrentFilerCount > 0 && row.CurrentValue != null)
            .Select(row => new ListingQuarterPoint(
                row.ReportDate,
                row.CurrentShares,
                row.CurrentValue!.Value,
                row.CurrentFilerCount!.Value
            ))
            .ToList();
        var liveDates = rows.Where(row => row.CurrentFilerCount == null || row.CurrentValue == null)
            .Select(row => row.ReportDate)
            .ToList();
        if (points.All(point => point.ReportDate != latest) && !liveDates.Contains(latest))
            liveDates.Add(latest);
        if (liveDates.Count > 0)
            points.AddRange(
                await LoadListingQuarterPoints(
                    Get13FHistoryByListing(stock, listedTicker)
                        .Where(holding => liveDates.Contains(holding.ReportDate)),
                    cancellationToken
                )
            );
        return BuildListingHistory(
            stock,
            listedTicker,
            points.OrderBy(point => point.ReportDate).ToList()
        );
    }

    private async Task<List<StockQuarterlyActivity>> GetListingActivityHistoryLive(
        EquityIssuer stock,
        string listedTicker,
        CancellationToken cancellationToken
    ) =>
        BuildListingHistory(
            stock,
            listedTicker,
            await LoadListingQuarterPoints(
                Get13FHistoryByListing(stock, listedTicker),
                cancellationToken
            )
        );

    private sealed record ListingQuarterPoint(
        DateOnly ReportDate,
        long Shares,
        long Value,
        int FilerCount
    );

    private static async Task<List<ListingQuarterPoint>> LoadListingQuarterPoints(
        IQueryable<InstitutionalHolding> holdings,
        CancellationToken cancellationToken
    )
    {
        var aggregates = await holdings
            .AsActivityLegs()
            .GroupBy(holding => holding.ReportDate)
            .Select(group => new
            {
                ReportDate = group.Key,
                Shares = group.Sum(holding => holding.Shares),
                Value = group.Sum(holding => holding.Value),
                FilerCount = group
                    .Select(holding => holding.InstitutionalHolderId)
                    .Distinct()
                    .Count(),
            })
            .OrderBy(row => row.ReportDate)
            .ToListAsync(cancellationToken);
        return aggregates
            .Select(row => new ListingQuarterPoint(
                row.ReportDate,
                row.Shares,
                row.Value,
                row.FilerCount
            ))
            .ToList();
    }

    private static List<StockQuarterlyActivity> BuildListingHistory(
        EquityIssuer stock,
        string listedTicker,
        List<ListingQuarterPoint> aggregates
    )
    {
        var result = new List<StockQuarterlyActivity>(aggregates.Count);
        for (var index = 0; index < aggregates.Count; index++)
        {
            var current = aggregates[index];
            var previous = index > 0 ? aggregates[index - 1] : null;
            result.Add(
                new StockQuarterlyActivity
                {
                    EquityIssuerId = stock.Id,
                    ReportDate = current.ReportDate,
                    PreviousReportDate = previous?.ReportDate,
                    CurrentShares = current.Shares,
                    PreviousShares = previous?.Shares ?? 0,
                    CurrentValue = current.Value,
                    PreviousValue = previous?.Value ?? 0,
                    CurrentFilerCount = current.FilerCount,
                    PreviousFilerCount = previous?.FilerCount ?? 0,
                    ListingShares =
                    [
                        new StockQuarterlyListingActivity
                        {
                            EquityIssuerId = stock.Id,
                            ReportDate = current.ReportDate,
                            IsCombined = false,
                            PriceSeriesTicker = listedTicker,
                            CurrentShares = current.Shares,
                            PreviousShares = previous?.Shares ?? 0,
                        },
                    ],
                }
            );
        }

        return result;
    }

    // Snapshot-first open-window point for one stock. Ownership-history surfaces replace only
    // their newest as-filed row with this combined view, so they never loop over raw holdings by
    // quarter. The exact-listing rows are version-checked with the stock row before split
    // restatement; a missing generation falls back only to this stock's two-quarter aggregate.
    public async Task<StockQuarterlyActivity> GetCombinedStockActivitySnapshotBacked(
        EquityIssuer stock,
        DateOnly currentReportDate,
        DateOnly previousReportDate,
        CancellationToken cancellationToken = default
    )
    {
        var snapshot = await GetStockActivitySnapshotsCombined(currentReportDate)
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.EquityIssuerId == stock.Id, cancellationToken);
        if (snapshot != null)
        {
            var listingShares = await GetStockListingActivitySnapshots(
                    currentReportDate,
                    combined: true
                )
                .AsNoTracking()
                .Where(row => row.EquityIssuerId == stock.Id)
                .ToListAsync(cancellationToken);
            if (
                listingShares.Count > 0
                && listingShares.All(row => row.ComputedAt == snapshot.ComputedAt)
            )
            {
                return ToStockActivity(snapshot, listingShares);
            }
        }

        var current = await Get13FByStock(stock, currentReportDate)
            .AsNoTracking()
            .AsActivityLegs()
            .Select(row => new { row.InstitutionalHolderId, row.Value })
            .ToListAsync(cancellationToken);
        var previous = await Get13FByStock(stock, previousReportDate)
            .AsNoTracking()
            .AsActivityLegs()
            .Select(row => new { row.InstitutionalHolderId, row.Value })
            .ToListAsync(cancellationToken);
        if (current.Count == 0 && previous.Count == 0)
            return null;

        var currentHolders = current.Select(row => row.InstitutionalHolderId).ToHashSet();
        var previousHolders = previous.Select(row => row.InstitutionalHolderId).ToHashSet();
        var filedPreviousHolders =
            previousHolders.Count == 0
                ? new HashSet<Guid>()
                : (
                    await GetFiledHolderIdsAmong(currentReportDate, previousHolders)
                        .ToListAsync(cancellationToken)
                ).ToHashSet();
        var carried = previous
            .Where(row => !filedPreviousHolders.Contains(row.InstitutionalHolderId))
            .ToList();
        // A missing prior position proves an entry only for a filer that reported that quarter.
        var newcomers = currentHolders.Where(id => !previousHolders.Contains(id)).ToList();
        var entrants =
            newcomers.Count == 0
                ? []
                : await GetFiledHolderIdsAmong(previousReportDate, newcomers)
                    .ToListAsync(cancellationToken);

        var liveListingShares = await GetLiveListingShareActivity(
            currentReportDate,
            previousReportDate,
            combined: true,
            [stock.Id],
            cancellationToken
        );
        if (liveListingShares.Count == 0)
        {
            throw new InvalidOperationException(
                $"Cannot load combined holdings activity for {UsEquityDirectory.MainLine(stock).Ticker} without listing-share rows."
            );
        }

        return new StockQuarterlyActivity
        {
            EquityIssuerId = stock.Id,
            ReportDate = currentReportDate,
            PreviousReportDate = previousReportDate,
            CurrentShares = liveListingShares.Sum(row => row.CurrentShares),
            PreviousShares = liveListingShares.Sum(row => row.PreviousShares),
            CurrentValue = current.Sum(row => row.Value) + carried.Sum(row => row.Value),
            PreviousValue = previous.Sum(row => row.Value),
            CurrentFilerCount = currentHolders
                .Union(carried.Select(row => row.InstitutionalHolderId))
                .Count(),
            PreviousFilerCount = previousHolders.Count,
            NewFilerCount = entrants.Count,
            SoldOutFilerCount = filedPreviousHolders.Count(id => !currentHolders.Contains(id)),
            ListingShares = liveListingShares,
        };
    }

    private static StockQuarterlyActivity ToStockActivity(
        StockQuarterlyActivityCombined snapshot,
        IReadOnlyList<StockQuarterlyListingActivity> listingShares
    ) =>
        new()
        {
            EquityIssuerId = snapshot.EquityIssuerId,
            ReportDate = snapshot.ReportDate,
            PreviousReportDate = snapshot.PreviousReportDate,
            CurrentShares = snapshot.CurrentShares,
            PreviousShares = snapshot.PreviousShares,
            CurrentValue = snapshot.CurrentValue,
            PreviousValue = snapshot.PreviousValue,
            UnmatchedCurrentShares = snapshot.UnmatchedCurrentShares,
            UnmatchedPreviousShares = snapshot.UnmatchedPreviousShares,
            UnmatchedCurrentValue = snapshot.UnmatchedCurrentValue,
            UnmatchedPreviousValue = snapshot.UnmatchedPreviousValue,
            CurrentFilerCount = snapshot.CurrentFilerCount,
            PreviousFilerCount = snapshot.PreviousFilerCount,
            NewFilerCount = snapshot.NewFilerCount,
            SoldOutFilerCount = snapshot.SoldOutFilerCount,
            ComputedAt = snapshot.ComputedAt,
            ListingShares = listingShares,
        };

    // Refresh-lag fallback for one just-opened quarter. Its comparison is bounded to that
    // quarter and the immediately preceding live quarter instead of regrouping the stock's
    // entire filing history whenever the aggregate worker trails ingestion.
    private async Task<StockQuarterlyActivity> GetLiveStockActivityPoint(
        EquityIssuer stock,
        DateOnly currentReportDate,
        CancellationToken cancellationToken
    )
    {
        var previousReportDate = await Get13FHistoryByStock(stock)
            .Where(holding => holding.ReportDate < currentReportDate)
            .OrderByDescending(holding => holding.ReportDate)
            .Select(holding => (DateOnly?)holding.ReportDate)
            .FirstOrDefaultAsync(cancellationToken);
        var activity = await Get13FHolderActivityByStock(
                stock,
                currentReportDate,
                previousReportDate
            )
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var currentHolders = activity
            .Where(row => row.CurrentPositionCount > 0)
            .Select(row => row.InstitutionalHolderId)
            .ToHashSet();
        var previousHolders = activity
            .Where(row => row.PreviousPositionCount > 0)
            .Select(row => row.InstitutionalHolderId)
            .ToHashSet();
        // A missing position proves an entry or exit only for a filer that reported the other
        // quarter; a stock's first quarter compares against the calendar quarter before.
        var newcomers = currentHolders.Except(previousHolders).ToList();
        var entrants =
            newcomers.Count == 0
                ? []
                : await GetFiledHolderIdsAmong(
                        previousReportDate
                            ?? currentReportDate.AddDays(1).AddMonths(-3).AddDays(-1),
                        newcomers
                    )
                    .ToListAsync(cancellationToken);
        var leavers = previousHolders.Except(currentHolders).ToList();
        var exits =
            leavers.Count == 0
                ? []
                : await GetFiledHolderIdsAmong(currentReportDate, leavers)
                    .ToListAsync(cancellationToken);
        var listingShares = activity
            .GroupBy(row => row.ListedTicker ?? UsEquityDirectory.MainLine(stock).Ticker)
            .Select(group => new StockQuarterlyListingActivity
            {
                EquityIssuerId = stock.Id,
                ReportDate = currentReportDate,
                IsCombined = false,
                PriceSeriesTicker = group.Key,
                CurrentShares = group.Sum(row => row.CurrentShares),
                PreviousShares = group.Sum(row => row.PreviousShares),
            })
            .ToList();
        return new StockQuarterlyActivity
        {
            EquityIssuerId = stock.Id,
            ReportDate = currentReportDate,
            PreviousReportDate = previousReportDate,
            CurrentShares = activity.Sum(row => row.CurrentShares),
            PreviousShares = activity.Sum(row => row.PreviousShares),
            CurrentValue = activity.Sum(row => row.CurrentValue),
            PreviousValue = activity.Sum(row => row.PreviousValue),
            CurrentFilerCount = currentHolders.Count,
            PreviousFilerCount = previousHolders.Count,
            NewFilerCount = entrants.Count,
            SoldOutFilerCount = exits.Count,
            ListingShares = listingShares,
        };
    }

    private async Task<List<StockQuarterlyActivity>> GetLiveStockActivity(
        EquityIssuer stock,
        CancellationToken cancellationToken
    )
    {
        var aggregates = await Get13FHistoryByStock(stock)
            .AsActivityLegs()
            .GroupBy(holding => holding.ReportDate)
            .Select(group => new
            {
                ReportDate = group.Key,
                Shares = group.Sum(holding => holding.Shares),
                Value = group.Sum(holding => holding.Value),
                FilerCount = group
                    .Select(holding => holding.InstitutionalHolderId)
                    .Distinct()
                    .Count(),
            })
            .OrderBy(row => row.ReportDate)
            .ToListAsync(cancellationToken);
        var exact = await Get13FHistoryByStock(stock)
            .AsActivityLegs()
            // A primary-listing holding can be stored either with a null ListedTicker (legacy
            // meaning "the stock's primary ticker") or with that ticker stated explicitly. Coalesce
            // before grouping so the two identities sum into one series instead of colliding when
            // the result is materialised as a ticker dictionary.
            .GroupBy(holding => new
            {
                holding.ReportDate,
                PriceSeriesTicker = holding.ListedTicker
                    ?? UsEquityDirectory.MainLine(stock).Ticker,
            })
            .Select(group => new
            {
                group.Key.ReportDate,
                group.Key.PriceSeriesTicker,
                Shares = group.Sum(holding => holding.Shares),
            })
            .ToListAsync(cancellationToken);
        var exactByDate = exact
            .GroupBy(row => row.ReportDate)
            .ToDictionary(
                group => group.Key,
                group => group.ToDictionary(row => row.PriceSeriesTicker, row => row.Shares)
            );

        var result = new List<StockQuarterlyActivity>(aggregates.Count);
        for (var index = 0; index < aggregates.Count; index++)
        {
            var current = aggregates[index];
            var previous = index > 0 ? aggregates[index - 1] : null;
            var currentSeries = exactByDate[current.ReportDate];
            var previousSeries = previous is null
                ? new Dictionary<string, long>()
                : exactByDate[previous.ReportDate];
            var listingShares = currentSeries
                .Keys.Union(previousSeries.Keys)
                .Select(ticker => new StockQuarterlyListingActivity
                {
                    EquityIssuerId = stock.Id,
                    ReportDate = current.ReportDate,
                    IsCombined = false,
                    PriceSeriesTicker = ticker,
                    CurrentShares = currentSeries.GetValueOrDefault(ticker),
                    PreviousShares = previousSeries.GetValueOrDefault(ticker),
                })
                .ToList();
            result.Add(
                new StockQuarterlyActivity
                {
                    EquityIssuerId = stock.Id,
                    ReportDate = current.ReportDate,
                    PreviousReportDate = previous?.ReportDate,
                    CurrentShares = current.Shares,
                    PreviousShares = previous?.Shares ?? 0,
                    CurrentValue = current.Value,
                    PreviousValue = previous?.Value ?? 0,
                    CurrentFilerCount = current.FilerCount,
                    PreviousFilerCount = previous?.FilerCount ?? 0,
                    ListingShares = listingShares,
                }
            );
        }
        return result;
    }

    // Combined-lane twin for the open filing window: the same per-stock figures with
    // non-filers carried forward at their prior-quarter positions, materialised by
    // HoldingsAggregateRefreshService while the window is open and deleted when it
    // closes. May be EMPTY during the transition (window just opened, first rebuild
    // not yet drained) — consumers must fall back to the live combined aggregation
    // when no rows match.
    public IQueryable<StockQuarterlyActivityCombined> GetStockActivitySnapshotsCombined(
        DateOnly reportDate
    ) =>
        DbContext
            .Set<StockQuarterlyActivityCombined>()
            .Where(snapshot =>
                snapshot.ReportDate == reportDate
                && DbContext
                    .Set<EquityIssuer>()
                    .Any(stock =>
                        stock.Id == snapshot.EquityIssuerId
                        && UsEquityDirectory.MainLine(stock).Active
                    )
            );

    public IQueryable<StockQuarterlyListingActivity> GetStockListingActivitySnapshots(
        DateOnly reportDate,
        bool combined
    ) =>
        DbContext
            .Set<StockQuarterlyListingActivity>()
            .Where(row => row.ReportDate == reportDate && row.IsCombined == combined);

    // Loads one complete materialized market generation. Listing-share rows are part of the
    // snapshot contract: an older deployment can leave the new breakdown table empty while the
    // stock-level rows already exist, in which case callers must use the exact live fallback
    // until the one-time backfill publishes both tables atomically.
    public async Task<List<MarketWideStockActivity>> GetMarketActivitySnapshots(
        DateOnly reportDate,
        bool combined,
        CancellationToken cancellationToken = default
    )
    {
        List<MarketWideStockActivity> activity;
        Dictionary<Guid, DateTime> versions;
        if (combined)
        {
            var rows = await GetStockActivitySnapshotsCombined(reportDate)
                .AsNoTracking()
                .ToListAsync(cancellationToken);
            activity = rows.Select(row => row.ToActivity()).ToList();
            versions = rows.ToDictionary(row => row.EquityIssuerId, row => row.ComputedAt);
        }
        else
        {
            var rows = await GetStockActivitySnapshots(reportDate)
                .AsNoTracking()
                .ToListAsync(cancellationToken);
            activity = rows.Select(row => row.ToActivity()).ToList();
            versions = rows.ToDictionary(row => row.EquityIssuerId, row => row.ComputedAt);
        }
        if (activity.Count == 0)
            return [];

        var listingRows = await GetStockListingActivitySnapshots(reportDate, combined)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var byStock = listingRows
            .GroupBy(row => row.EquityIssuerId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<StockQuarterlyListingActivity>)group.ToList()
            );
        if (
            activity.Any(row =>
                !byStock.TryGetValue(row.CommonStockId, out var listings)
                || listings.Any(listing => listing.ComputedAt != versions[row.CommonStockId])
            )
        )
            return [];

        foreach (var row in activity)
            row.ListingShares = byStock[row.CommonStockId];
        return activity;
    }

    // Snapshot-first complete market activity. Both the stock aggregate and exact-listing
    // breakdown are read under one repeatable snapshot; if either materialized slice is absent
    // (fresh database or additive-migration backfill), the same transaction supplies the bounded
    // two-quarter live fallback without mixing concurrent filing imports between statements.
    public async Task<List<MarketWideStockActivity>> GetMarketActivitySnapshotBacked(
        DateOnly current,
        DateOnly previous,
        bool combined,
        CancellationToken cancellationToken = default
    )
    {
        async Task<List<MarketWideStockActivity>> Load(CancellationToken operationCancellationToken)
        {
            var snapshot = await GetMarketActivitySnapshots(
                current,
                combined,
                operationCancellationToken
            );
            if (snapshot.Count > 0)
                return snapshot;

            var activity = await GetQuarterlyActivity(current, previous, combined)
                .ToListAsync(operationCancellationToken);
            var listings = await GetLiveListingShareActivity(
                current,
                previous,
                combined,
                activity.Select(row => row.CommonStockId).ToArray(),
                operationCancellationToken
            );
            var byStock = listings
                .GroupBy(row => row.EquityIssuerId)
                .ToDictionary(
                    group => group.Key,
                    group => (IReadOnlyList<StockQuarterlyListingActivity>)group.ToList()
                );
            if (activity.Any(row => !byStock.ContainsKey(row.CommonStockId)))
                return [];
            foreach (var row in activity)
                row.ListingShares = byStock[row.CommonStockId];
            return activity;
        }

        return await InOneSnapshot(Load, cancellationToken);
    }

    // Several statements over one repeatable snapshot, so no filing import lands between them.
    private async Task<T> InOneSnapshot<T>(
        Func<CancellationToken, Task<T>> read,
        CancellationToken cancellationToken
    )
    {
        if (!DbContext.Database.IsRelational() || DbContext.Database.CurrentTransaction != null)
            return await read(cancellationToken);

        var strategy = DbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(
            async operationCancellationToken =>
            {
                await using var transaction = await DbContext.Database.BeginTransactionAsync(
                    System.Data.IsolationLevel.RepeatableRead,
                    operationCancellationToken
                );
                var result = await read(operationCancellationToken);
                await transaction.CommitAsync(operationCancellationToken);
                return result;
            },
            cancellationToken
        );
    }

    /// <summary>
    /// The quarters a market-wide ranking answers for. A new quarter joins with its first import,
    /// and the worker ranks it only after its cooldown, about an hour later: computing the open
    /// window live meanwhile takes longer than a request lives, so until then the quarter is
    /// <see cref="MarketRankingQuarters.Pending"/>. Closed quarters nobody ranked stay available,
    /// since <see cref="GetMarketRanking"/> computes them.
    /// </summary>
    public async Task<MarketRankingQuarters> Get13FRankingQuarters(
        CancellationToken cancellationToken = default
    )
    {
        var dates = await Get13FAvailableReportDatesCached(cancellationToken);
        if (dates.Count == 0 || !CombinedQuarterHelper.IsFilingWindowOpen(dates[0]))
            return new MarketRankingQuarters(dates, null);
        // Its first pass writes both lanes and this mark in one transaction.
        var newest = dates[0];
        var isRanked = await DbContext
            .Set<AumQuarterlySnapshot>()
            .AnyAsync(
                quarter => quarter.ReportDate == newest && quarter.RankedAt != null,
                cancellationToken
            );
        return isRanked
            ? new MarketRankingQuarters(dates, null)
            : new MarketRankingQuarters(dates.Skip(1).ToList(), newest);
    }

    /// <summary>
    /// The stored rows of one quarter's ranking, one per exchange-traded product and one for each
    /// issuer's other lines. Empty as well for a quarter not ranked yet; a market-wide surface
    /// reads <see cref="GetMarketRanking"/>.
    /// </summary>
    public IQueryable<StockQuarterlyRankingActivity> Get13FRankingRows(
        DateOnly reportDate,
        bool combined
    ) =>
        DbContext
            .Set<StockQuarterlyRankingActivity>()
            .Where(row => row.ReportDate == reportDate && row.IsCombined == combined);

    /// <summary>
    /// How many exchange-traded products each of these issuers has ever listed, by the rule that
    /// ranks them. Ended ones count: a trust's name or count is not its last fund's.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, int>> Get13FProductCounts(
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken = default
    ) =>
        await DbContext
            .ProductListings()
            .Where(listing => issuerIds.Contains(listing.Security.EquityIssuerId))
            .GroupBy(listing => listing.Security.EquityIssuerId)
            .Select(issuer => new
            {
                issuer.Key,
                Products = issuer.Select(listing => listing.EquitySecurityId).Distinct().Count(),
            })
            .ToDictionaryAsync(issuer => issuer.Key, issuer => issuer.Products, cancellationToken);

    /// <summary>
    /// The market-wide 13F ranking of a quarter against an earlier one, one security at a time:
    /// each exchange-traded product on its own, an issuer's other lines together, each filer once
    /// per row. The stored rows answer for the quarter pair they compare; a quarter not ranked yet,
    /// an open window whose lane is empty and any other pair are computed live into the same rows,
    /// never taken from the issuer rows. It holds every security ranked at the time: who still
    /// ranks is the caller's to check against the current directory. A caller picks its quarters
    /// from <see cref="Get13FRankingQuarters"/>.
    /// </summary>
    /// <param name="previous">Null when no earlier 13F quarter is on record.</param>
    public Task<MarketRanking> GetMarketRanking(
        DateOnly current,
        DateOnly? previous,
        bool combined,
        CancellationToken cancellationToken = default
    ) =>
        InOneSnapshot(
            async operationCancellationToken =>
                await ReadStoredRanking(current, previous, combined, operationCancellationToken)
                ?? await ComputeRanking(current, previous, combined, operationCancellationToken),
            cancellationToken
        );

    // Null when the stored rows cannot answer for this pair.
    private async Task<MarketRanking> ReadStoredRanking(
        DateOnly current,
        DateOnly? previous,
        bool combined,
        CancellationToken cancellationToken
    )
    {
        if (
            !combined
            && !await DbContext
                .Set<AumQuarterlySnapshot>()
                .AnyAsync(
                    quarter => quarter.ReportDate == current && quarter.RankedAt != null,
                    cancellationToken
                )
        )
            return null;

        // The rows compare with the quarter that came right before when they were written. One that
        // arrived in between since leaves them naming a pair whose earlier side nothing rebuilds
        // them for, so the pair must also be adjacent now.
        if (previous != await PreviousQuarterOnRecord(current, combined, cancellationToken))
            return null;
        var rows = await Get13FRankingRows(current, combined)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
            return combined ? null : new MarketRanking([], []);
        if (rows.Any(row => row.PreviousReportDate != previous))
            return null;

        return MarketRankingAssembly.ToRanking(
            rows,
            await GetStockListingActivitySnapshots(current, combined)
                .AsNoTracking()
                .ToListAsync(cancellationToken),
            await DbContext.LoadProductSymbols(cancellationToken),
            await ReusedListingSymbols.LoadCompanySymbols(DbContext, cancellationToken)
        );
    }

    // The quarter the worker compares with today, by the rule of each of its lanes.
    private Task<DateOnly?> PreviousQuarterOnRecord(
        DateOnly current,
        bool combined,
        CancellationToken cancellationToken
    ) =>
        (
            combined
                ? InstitutionalHoldingReportDateQueries.Get13FReportDates(DbContext)
                : GetAll().Where(Is13F).Select(holding => holding.ReportDate)
        )
            .Where(date => date < current)
            .OrderByDescending(date => date)
            .Select(date => (DateOnly?)date)
            .FirstOrDefaultAsync(cancellationToken);

    private async Task<MarketRanking> ComputeRanking(
        DateOnly current,
        DateOnly? previous,
        bool combined,
        CancellationToken cancellationToken
    )
    {
        // No row carries the default date, so without an earlier quarter every comparison is empty.
        var compared = previous.GetValueOrDefault();
        var issuers = await GetQuarterlyActivity(current, compared, combined)
            .ToListAsync(cancellationToken);
        var churn = await (
            combined
                ? GetQuarterlyNewSoldOutPositionsCombined(current, compared)
                : DbContext.IssuerChurn(current, compared)
        ).ToDictionaryAsync(row => row.CommonStockId, cancellationToken);
        var listings = await GetLiveListingShareActivity(
            current,
            compared,
            combined,
            issuers.Select(row => row.CommonStockId).ToArray(),
            cancellationToken
        );
        var computedAt = DateTime.UtcNow;
        foreach (var listing in listings)
            listing.ComputedAt = computedAt;
        if (combined)
            MarketRankingAssembly.TakeListingTotals(issuers, listings);
        var products = await DbContext.LoadProductActivity(
            current,
            compared,
            combined,
            cancellationToken
        );
        return MarketRankingAssembly.ToRanking(
            MarketRankingAssembly.Rank(
                issuers.Select(row => (row, churn.GetValueOrDefault(row.CommonStockId))),
                listings,
                products,
                current,
                previous,
                combined,
                computedAt
            ),
            listings,
            products.Symbols,
            await ReusedListingSymbols.LoadCompanySymbols(DbContext, cancellationToken)
        );
    }

    /// <summary>
    /// The generation <see cref="GetMarketRanking"/> would read, for process-local caches. A
    /// change of the directory alone does not move it, so a cached ranking is still checked
    /// against the current directory.
    /// </summary>
    public async Task<MarketRankingState> GetMarketRankingState(
        DateOnly current,
        DateOnly? previous,
        bool combined,
        CancellationToken cancellationToken = default
    )
    {
        var quarters = await DbContext
            .Set<AumQuarterlySnapshot>()
            .Where(quarter => quarter.ReportDate == current || quarter.ReportDate == previous)
            .Select(quarter => new
            {
                quarter.ReportDate,
                quarter.DirtyAt,
                quarter.RankedAt,
            })
            .ToListAsync(cancellationToken);
        var computedAt = await Get13FRankingRows(current, combined)
            .MaxAsync(row => (DateTime?)row.ComputedAt, cancellationToken);
        return new MarketRankingState(
            quarters.Any(quarter => quarter.DirtyAt != null),
            new MarketRankingVersion(
                combined,
                computedAt,
                quarters.FirstOrDefault(quarter => quarter.ReportDate == current)?.RankedAt,
                quarters.FirstOrDefault(quarter => quarter.ReportDate == previous)?.RankedAt
            )
        );
    }

    // Exact listing grain for the rare live fallback while a snapshot generation is absent.
    // The query remains bounded to the requested quarter pair; normal request traffic reads the
    // much smaller StockQuarterlyListingActivity table instead.
    public async Task<List<StockQuarterlyListingActivity>> GetLiveListingShareActivity(
        DateOnly current,
        DateOnly previous,
        bool combined,
        IReadOnlyCollection<Guid> commonStockIds,
        CancellationToken cancellationToken = default
    )
    {
        if (commonStockIds.Count == 0)
            return [];

        if (!combined)
        {
            var comparedCurrent = DbContext.Compared13FHolderIds(current, previous);
            var comparedPrevious = DbContext.Compared13FHolderIds(previous, current);
            return await GetAll()
                .Where(Is13F)
                .Where(holding =>
                    commonStockIds.Contains(holding.EquityIssuerId)
                    && (holding.ReportDate == current || holding.ReportDate == previous)
                )
                .AsActivityLegs()
                .Join(
                    DbContext.Set<EquityIssuer>(),
                    holding => holding.EquityIssuerId,
                    stock => stock.Id,
                    (holding, stock) =>
                        new { Holding = holding, Ticker = UsEquityDirectory.MainLine(stock).Ticker }
                )
                .GroupBy(row => new
                {
                    row.Holding.EquityIssuerId,
                    PriceSeriesTicker = row.Holding.ListedTicker ?? row.Ticker,
                })
                .Select(group => new StockQuarterlyListingActivity
                {
                    EquityIssuerId = group.Key.EquityIssuerId,
                    ReportDate = current,
                    IsCombined = false,
                    PriceSeriesTicker = group.Key.PriceSeriesTicker,
                    CurrentShares = group.Sum(row =>
                        row.Holding.ReportDate == current ? row.Holding.Shares : 0L
                    ),
                    PreviousShares = group.Sum(row =>
                        row.Holding.ReportDate == previous ? row.Holding.Shares : 0L
                    ),
                    UnmatchedCurrentShares = group.Sum(row =>
                        row.Holding.ReportDate == current
                        && !comparedCurrent.Contains(row.Holding.InstitutionalHolderId)
                            ? row.Holding.Shares
                            : 0L
                    ),
                    UnmatchedPreviousShares = group.Sum(row =>
                        row.Holding.ReportDate == previous
                        && !comparedPrevious.Contains(row.Holding.InstitutionalHolderId)
                            ? row.Holding.Shares
                            : 0L
                    ),
                })
                .ToListAsync(cancellationToken);
        }

        // Unmatched current shares follow GetQuarterlyActivityCombined: a filed row of a filer
        // without a previous 13F, or a moved predecessor's carried row.
        var comparedCurrentCombined = DbContext.Compared13FHolderIds(current, previous);
        var movedPredecessors = DbContext
            .ComparableSuccessionsAcross(current, previous)
            .Select(succession => succession.PredecessorHolderId);
        var currentRows = await GetCombinedQuarter(current, previous)
            .Where(holding => commonStockIds.Contains(holding.EquityIssuerId))
            .AsActivityLegs()
            .Join(
                DbContext.Set<EquityIssuer>(),
                holding => holding.EquityIssuerId,
                stock => stock.Id,
                (holding, stock) =>
                    new { Holding = holding, Ticker = UsEquityDirectory.MainLine(stock).Ticker }
            )
            .GroupBy(row => new
            {
                row.Holding.EquityIssuerId,
                PrimaryTicker = row.Ticker,
                PriceSeriesTicker = row.Holding.ListedTicker ?? row.Ticker,
                SourceReportDate = row.Holding.ReportDate,
            })
            .Select(group => new
            {
                group.Key.EquityIssuerId,
                group.Key.PrimaryTicker,
                group.Key.PriceSeriesTicker,
                group.Key.SourceReportDate,
                Shares = group.Sum(row => row.Holding.Shares),
                UnmatchedShares = group.Sum(row =>
                    (
                        row.Holding.ReportDate == current
                        && !comparedCurrentCombined.Contains(row.Holding.InstitutionalHolderId)
                    )
                    || (
                        row.Holding.ReportDate == previous
                        && movedPredecessors.Contains(row.Holding.InstitutionalHolderId)
                    )
                        ? row.Holding.Shares
                        : 0L
                ),
            })
            .ToListAsync(cancellationToken);
        var previousRows = await GetAll()
            .Where(Is13F)
            .Where(holding =>
                commonStockIds.Contains(holding.EquityIssuerId) && holding.ReportDate == previous
            )
            .AsActivityLegs()
            .Join(
                DbContext.Set<EquityIssuer>(),
                holding => holding.EquityIssuerId,
                stock => stock.Id,
                (holding, stock) =>
                    new { Holding = holding, Ticker = UsEquityDirectory.MainLine(stock).Ticker }
            )
            .GroupBy(row => new
            {
                row.Holding.EquityIssuerId,
                PrimaryTicker = row.Ticker,
                PriceSeriesTicker = row.Holding.ListedTicker ?? row.Ticker,
            })
            .Select(group => new
            {
                group.Key.EquityIssuerId,
                group.Key.PrimaryTicker,
                group.Key.PriceSeriesTicker,
                Shares = group.Sum(row => row.Holding.Shares),
            })
            .ToListAsync(cancellationToken);
        var splitsByStock = (
            await StockSplitQueries
                .ForIssuers(DbContext, commonStockIds)
                .AsNoTracking()
                .ToListAsync(cancellationToken)
        )
            .GroupBy(split => split.EquityIssuerId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<StockSplit>)group.ToList());
        // A symbol the issuer gave to another security keeps the carried positions of both, and a
        // split moves only its own security's: those are read again with their CUSIPs.
        var reused = await ReusedListingSymbols.Load(
            DbContext,
            splitsByStock
                .Where(issuer =>
                    issuer.Value.Any(split =>
                        split.EffectiveDate > previous && split.EffectiveDate <= current
                    )
                )
                .Select(issuer => issuer.Key)
                .ToHashSet(),
            cancellationToken
        );
        var carriedUnderReused = (
            await LoadCarriedUnderReusedSymbols(current, previous, reused, cancellationToken)
        ).ToLookup(row => (row.EquityIssuerId, row.PriceSeriesTicker));
        // Each source quarter's shares restated onto the current basis, the total and its
        // unmatched part alike.
        var currentLookup = currentRows
            .GroupBy(row => new
            {
                row.EquityIssuerId,
                row.PrimaryTicker,
                row.PriceSeriesTicker,
            })
            .ToDictionary(
                group => (group.Key.EquityIssuerId, group.Key.PriceSeriesTicker),
                group =>
                {
                    var (issuerId, ticker) = (
                        group.Key.EquityIssuerId,
                        group.Key.PriceSeriesTicker
                    );
                    var parts = reused.Contains(issuerId, ticker)
                        ? group
                            .Where(row => row.SourceReportDate == current)
                            .Select(row => new CountedShares(
                                current,
                                null,
                                row.Shares,
                                row.UnmatchedShares
                            ))
                            .Concat(
                                carriedUnderReused[(issuerId, ticker)]
                                    .GroupBy(row =>
                                        reused.SecurityOf(issuerId, ticker, row.Cusip, previous)
                                    )
                                    .Select(security => new CountedShares(
                                        previous,
                                        security.Key,
                                        security.Sum(row => row.Shares),
                                        security.Sum(row => row.UnmatchedShares)
                                    ))
                            )
                        : group.Select(row => new CountedShares(
                            row.SourceReportDate,
                            null,
                            row.Shares,
                            row.UnmatchedShares
                        ));
                    var restated = parts
                        .Select(part =>
                        {
                            var scoped = reused.ShareCountSplits(
                                splitsByStock.GetValueOrDefault(issuerId) ?? [],
                                issuerId,
                                group.Key.PrimaryTicker,
                                ticker,
                                part.SecurityId
                            );
                            long Restate(long shares) =>
                                RestateShareCountBetween(
                                    shares,
                                    part.SourceReportDate,
                                    current,
                                    scoped
                                );
                            return (
                                Shares: Restate(part.Shares),
                                Unmatched: Restate(part.UnmatchedShares)
                            );
                        })
                        .ToList();
                    return (
                        Shares: restated.Sum(part => part.Shares),
                        Unmatched: restated.Sum(part => part.Unmatched)
                    );
                }
            );
        var previousLookup = previousRows.ToDictionary(
            row => (row.EquityIssuerId, row.PriceSeriesTicker),
            row => row.Shares
        );
        return currentLookup
            .Keys.Union(previousLookup.Keys)
            .Select(key => new StockQuarterlyListingActivity
            {
                EquityIssuerId = key.EquityIssuerId,
                ReportDate = current,
                IsCombined = true,
                PriceSeriesTicker = key.PriceSeriesTicker,
                CurrentShares = currentLookup.GetValueOrDefault(key).Shares,
                PreviousShares = previousLookup.GetValueOrDefault(key),
                UnmatchedCurrentShares = currentLookup.GetValueOrDefault(key).Unmatched,
            })
            .ToList();
    }

    // The rows GetLiveListingShareActivity carries under a symbol more than one security has held,
    // by filed CUSIP, which tells the securities apart.
    private async Task<List<CarriedCusipShares>> LoadCarriedUnderReusedSymbols(
        DateOnly current,
        DateOnly previous,
        ReusedListingSymbols reused,
        CancellationToken cancellationToken
    )
    {
        if (reused.Symbols.Count == 0)
            return [];

        var issuerIds = reused.Symbols.Select(symbol => symbol.EquityIssuerId).Distinct().ToList();
        var tickers = reused.Symbols.Select(symbol => symbol.Ticker).Distinct().ToList();
        var movedPredecessors = DbContext
            .ComparableSuccessionsAcross(current, previous)
            .Select(succession => succession.PredecessorHolderId);
        return await GetCombinedQuarter(current, previous)
            .Where(holding =>
                holding.ReportDate == previous && issuerIds.Contains(holding.EquityIssuerId)
            )
            .AsActivityLegs()
            .Join(
                DbContext.Set<EquityIssuer>(),
                holding => holding.EquityIssuerId,
                stock => stock.Id,
                (holding, stock) =>
                    new
                    {
                        Holding = holding,
                        Ticker = holding.ListedTicker ?? UsEquityDirectory.MainLine(stock).Ticker,
                    }
            )
            .Where(row => tickers.Contains(row.Ticker))
            .GroupBy(row => new
            {
                row.Holding.EquityIssuerId,
                row.Ticker,
                row.Holding.Cusip,
            })
            .Select(group => new CarriedCusipShares(
                group.Key.EquityIssuerId,
                group.Key.Ticker,
                group.Key.Cusip,
                group.Sum(row => row.Holding.Shares),
                group.Sum(row =>
                    movedPredecessors.Contains(row.Holding.InstitutionalHolderId)
                        ? row.Holding.Shares
                        : 0L
                )
            ))
            .ToListAsync(cancellationToken);
    }

    // Shares of one split history: the security is named only where the symbol does not name it.
    private readonly record struct CountedShares(
        DateOnly SourceReportDate,
        Guid? SecurityId,
        long Shares,
        long UnmatchedShares
    );

    private record CarriedCusipShares(
        Guid EquityIssuerId,
        string PriceSeriesTicker,
        string Cusip,
        long Shares,
        long UnmatchedShares
    );

    // Splits already scoped to the counted security (ReusedListingSymbols.ShareCountSplits).
    internal static long RestateShareCountBetween(
        long shares,
        DateOnly sourceReportDate,
        DateOnly targetReportDate,
        IReadOnlyList<StockSplit> scoped
    )
    {
        if (sourceReportDate >= targetReportDate || scoped.Count == 0)
            return shares;

        var sourceFactor = SplitAdjustment.ShareCountFactor(sourceReportDate, scoped);
        var targetFactor = SplitAdjustment.ShareCountFactor(targetReportDate, scoped);
        return targetFactor == 0m
            ? shares
            : SplitAdjustment.AdjustShareCount(shares, sourceFactor / targetFactor);
    }

    // Double-down report: per-(holder, security) positions where the share-count
    // increase from the prior quarter exceeds a given percentage threshold,
    // ranked by conviction (largest % increase first). Joins holder + stock
    // for display names so the caller doesn't need a second round trip.
    public IQueryable<DoubleDownPosition> GetDoubleDownPositions(
        DateOnly current,
        DateOnly previous,
        double minPctIncrease
    ) => ProjectDoubleDownPositions(DoubleDownAggregates(current, previous, null), minPctIncrease);

    private IQueryable<DoubleDownAggregate> DoubleDownAggregates(
        DateOnly current,
        DateOnly previous,
        IReadOnlyCollection<Guid> issuerIds
    )
    {
        return DoubleDownRows(current, previous, issuerIds)
            .AsActivityLegs()
            .GroupBy(h => new
            {
                h.InstitutionalHolderId,
                h.EquityIssuerId,
                h.ListedTicker,
            })
            .Select(g => new DoubleDownAggregate
            {
                InstitutionalHolderId = g.Key.InstitutionalHolderId,
                CommonStockId = g.Key.EquityIssuerId,
                ListedTicker = g.Key.ListedTicker,
                CurrentShares = g.Sum(h => h.ReportDate == current ? h.Shares : 0L),
                PreviousShares = g.Sum(h => h.ReportDate == previous ? h.Shares : 0L),
                CurrentValue = g.Sum(h => h.ReportDate == current ? h.Value : 0L),
                PreviousValue = g.Sum(h => h.ReportDate == previous ? h.Value : 0L),
            });
    }

    // Recent filings feed: one row per 13F filing, read straight from the
    // InstitutionalFiling rollup (maintained at ingestion) instead of grouping the
    // whole holdings table on every request. Joins InstitutionalHolder for filer
    // metadata. The first-time-filer flag is deliberately NOT computed here: a per-row
    // correlated NOT EXISTS over the whole InstitutionalHolding table is evaluated far
    // beyond the page the caller keeps and times the request out (#3474). Callers order
    // by FilingDate descending, take their page, then call MarkNewFilers to set
    // IsNewFiler for just that page's filers.
    // The filing rollup rows behind one (holder, quarter) — usually a single filing, several
    // when the quarter was amended. Callers wanting "what did the filer declare for this
    // quarter" take the latest FilingDate: a restatement's declaration supersedes the
    // original's, and for the ordinary one-filing case it is simply that filing.
    public IQueryable<string> GetRetained13FAccessions(string cik, DateOnly fromDate) =>
        GetAll()
            .Where(h =>
                h.InstitutionalHolder.Cik == cik
                && h.FilingType == FilingType.Form13F
                && h.FilingDate >= fromDate
            )
            .Select(h => h.AccessionNumber)
            .Union(
                Zero13FRestatements()
                    .Where(f => f.InstitutionalHolder.Cik == cik && f.FilingDate >= fromDate)
                    .Select(f => f.AccessionNumber)
            );

    /// <summary>
    /// The date the stock's listing was delisted, or null while it is listed: the presentation
    /// listing for an issuer-wide read, otherwise the exact listed ticker, which counts as listed
    /// while any of its listings is.
    /// </summary>
    public async Task<DateOnly?> GetDelistedOn(
        EquityIssuer stock,
        string listedTicker,
        CancellationToken cancellationToken = default
    )
    {
        var presentation = UsEquityDirectory.MainLine(stock);
        if (
            listedTicker == null
            || string.Equals(listedTicker, presentation.Ticker, StringComparison.OrdinalIgnoreCase)
        )
            return presentation.DelistedOn;
        var delistings = await DbContext
            .Set<EquityListing>()
            .Where(listing =>
                listing.Security.EquityIssuerId == stock.Id && listing.Ticker == listedTicker
            )
            .Select(listing => listing.DelistedOn)
            .ToListAsync(cancellationToken);
        return delistings.Count == 0 || delistings.Any(delistedOn => delistedOn == null)
            ? null
            : delistings.Max();
    }

    /// <summary>
    /// The given holders that disclosed a 13F for a quarter strictly between the two: stored
    /// positions or a zero-holdings restatement. Each holder is probed for one row, as
    /// <see cref="GetFiledHolderIdsAmong"/> does; reading quarters off positions scans whole books.
    /// </summary>
    public IQueryable<Guid> GetHolderIdsDisclosing13FBetween(
        IReadOnlyCollection<Guid> holderIds,
        DateOnly after,
        DateOnly before
    )
    {
        var between = GetAll()
            .Where(Is13F)
            .Where(h => h.ReportDate > after && h.ReportDate < before);
        return DbContext
            .Set<InstitutionalHolder>()
            .Where(holder =>
                holderIds.Contains(holder.Id)
                && between.Any(h => h.InstitutionalHolderId == holder.Id)
            )
            .Select(holder => holder.Id)
            .Union(
                Zero13FRestatements()
                    .Where(f =>
                        f.ReportDate > after
                        && f.ReportDate < before
                        && holderIds.Contains(f.InstitutionalHolderId)
                    )
                    .Select(f => f.InstitutionalHolderId)
            );
    }

    /// <summary>The given 13F accessions whose rows, or zero-holdings restatement, are stored.</summary>
    public IQueryable<string> GetRetained13FAccessionsAmong(
        IReadOnlyCollection<string> accessions
    ) =>
        GetAll()
            .Where(h =>
                h.FilingType == FilingType.Form13F && accessions.Contains(h.AccessionNumber)
            )
            .Select(h => h.AccessionNumber)
            .Union(
                Zero13FRestatements()
                    .Where(f => accessions.Contains(f.AccessionNumber))
                    .Select(f => f.AccessionNumber)
            );

    // Recovery orders a filer's reports by filing date, then ordinal accession.
    public IQueryable<InstitutionalHolding> Get13FBookRowsThrough(
        string cik,
        DateOnly reportDate,
        DateOnly filed,
        string accession
    ) =>
        GetAll()
            .Where(Is13F)
            .Where(h =>
                h.InstitutionalHolder.Cik == cik
                && h.ReportDate == reportDate
                && (
                    h.FilingDate < filed
                    || (
                        h.FilingDate == filed
                        && (
                            h.AccessionNumber == null
                            || string.Compare(h.AccessionNumber, accession) <= 0
                        )
                    )
                )
            );

    public IQueryable<string> Get13FBookAccessionsThrough(
        string cik,
        DateOnly reportDate,
        DateOnly filed,
        string accession
    ) =>
        DbContext
            .Set<Form13FSubmission>()
            .Where(s =>
                s.FilerCik == cik
                && s.ReportDate == reportDate
                && (
                    s.FilingDate < filed
                    || (s.FilingDate == filed && string.Compare(s.AccessionNumber, accession) <= 0)
                )
            )
            .Select(s => s.AccessionNumber);

    /// <summary>
    /// All stored 13F report dates for <paramref name="accessions"/> across holdings, filing
    /// rollups, and recorded submissions in one query, tagging accessions that already hold stored
    /// position rows or verified zero-position restatement rollups.
    /// </summary>
    public Task<List<Stored13FAccessionDate>> GetStored13FReportDates(
        IReadOnlyCollection<string> accessions,
        CancellationToken cancellationToken = default
    )
    {
        if (accessions.Count == 0)
            return Task.FromResult(new List<Stored13FAccessionDate>());
        var accessionArray = accessions.ToArray();
        return DbContext
            .Database.SqlQuery<Stored13FAccessionDate>(
                $"""
                SELECT "AccessionNumber", "ReportDate", bool_or("HasStoredHoldings") AS "HasStoredHoldings"
                FROM (
                    SELECT "AccessionNumber", "ReportDate", TRUE AS "HasStoredHoldings"
                    FROM "InstitutionalHolding"
                    WHERE "FilingType" = {(int)FilingType.Form13F}
                      AND "AccessionNumber" = ANY({accessionArray})
                    UNION ALL
                    SELECT "AccessionNumber", "ReportDate",
                           COALESCE("IsAmendment" AND "PositionCount" = 0 AND "DeclaredTotalValue" = 0, FALSE) AS "HasStoredHoldings"
                    FROM "InstitutionalFiling"
                    WHERE "FilingType" = {(int)FilingType.Form13F}
                      AND "AccessionNumber" = ANY({accessionArray})
                    UNION ALL
                    SELECT "AccessionNumber", "ReportDate", FALSE AS "HasStoredHoldings"
                    FROM "Form13FSubmission"
                    WHERE "AccessionNumber" = ANY({accessionArray})
                ) AS stored
                GROUP BY "AccessionNumber", "ReportDate"
                """
            )
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// The stored 13F positions of the given accessions filed under one of the given CUSIPs.
    /// A row keeps the filer's spelling of the CUSIP, so pass the CUSIPs uppercase.
    /// </summary>
    public IQueryable<InstitutionalHolding> Get13FByAccessionsAndCusips(
        IReadOnlyCollection<string> accessions,
        IReadOnlyCollection<string> uppercaseCusips
    ) =>
        GetAll()
            .Where(h =>
                h.FilingType == FilingType.Form13F
                && accessions.Contains(h.AccessionNumber)
                && uppercaseCusips.Contains(h.Cusip.ToUpper())
            );

    public IQueryable<InstitutionalFiling> GetFilingsByHolder(
        InstitutionalHolder holder,
        DateOnly reportDate
    )
    {
        return DbContext
            .Set<InstitutionalFiling>()
            .Where(f => f.InstitutionalHolderId == holder.Id && f.ReportDate == reportDate);
    }

    public IQueryable<RecentFiling> GetRecentFilings()
    {
        // The rollup also stores one row per Schedule 13D/G event; the recent-filings feeds
        // list 13F books only.
        return DbContext
            .Set<InstitutionalFiling>()
            .Where(f => f.FilingType == FilingType.Form13F)
            .Join(
                DbContext.Set<InstitutionalHolder>(),
                f => f.InstitutionalHolderId,
                h => h.Id,
                (f, h) =>
                    new RecentFiling
                    {
                        AccessionNumber = f.AccessionNumber,
                        InstitutionalHolderId = f.InstitutionalHolderId,
                        FilerName = h.Name,
                        FilerCik = h.Cik,
                        FilingDate = f.FilingDate,
                        ReportDate = f.ReportDate,
                        PositionCount = f.PositionCount,
                        TotalValue = f.TotalValue,
                        IsAmendment = f.IsAmendment,
                        ImportedAt = f.CreationTime,
                    }
            );
    }

    // Sets IsNewFiler on a materialised page of recent filings (from GetRecentFilings).
    // A filer is "new" when no holding was reported before the filing's report date —
    // equivalently, the filing's report date is at or before the filer's earliest holding
    // report date. Computed with a single grouped lookup bounded to the page's filers
    // (served by the (InstitutionalHolderId, ReportDate) index), replacing the per-row
    // correlated NOT EXISTS over the full holdings table that timed the page out (#3474).
    public async Task MarkNewFilers(
        IReadOnlyCollection<RecentFiling> filings,
        CancellationToken cancellationToken = default
    )
    {
        if (filings.Count == 0)
        {
            return;
        }

        var holderIds = filings.Select(f => f.InstitutionalHolderId).Distinct().ToList();

        var earliestReportDateByFiler = await DbContext
            .Set<InstitutionalHolding>()
            .Where(h => holderIds.Contains(h.InstitutionalHolderId))
            .GroupBy(h => h.InstitutionalHolderId)
            .Select(g => new { HolderId = g.Key, Earliest = g.Min(h => h.ReportDate) })
            .ToDictionaryAsync(x => x.HolderId, x => x.Earliest, cancellationToken);

        foreach (var filing in filings)
        {
            // A filer with no holdings on record (absent from the lookup) has nothing
            // earlier, so it is new; otherwise it is new only when this filing is at or
            // before its earliest reported holding.
            filing.IsNewFiler =
                !earliestReportDateByFiler.TryGetValue(
                    filing.InstitutionalHolderId,
                    out var earliest
                )
                || filing.ReportDate <= earliest;
        }
    }

    // Cross-sectional 13F screener. Aggregates per-stock filer-count / total-value /
    // new-position / sold-out-position metrics across the two snapshots in a single SQL
    // round trip, joins CommonStock + Industry for display columns and the % of float
    // calculation, and applies each non-null criterion as a server-side filter so result
    // pagination stays cheap. Caller materializes with ToListAsync.
    //
    // splitAffectedStockIds: stocks with a split effective after `current` — their as-filed
    // CurrentShares sits on a different basis than today's SharesOutStanding, so the SQL
    // % of float predicates PASS them THROUGH instead of judging them on a wrong ratio;
    // ScreenRestated re-judges them in memory on the restated count. Null/empty keeps the
    // pure-SQL behaviour.
    public IQueryable<ScreenerRow> Screen(
        ScreenerCriteria criteria,
        DateOnly current,
        DateOnly previous,
        IReadOnlyCollection<Guid> splitAffectedStockIds = null
    )
    {
        var pctPassthroughIds = splitAffectedStockIds is { Count: > 0 }
            ? splitAffectedStockIds.ToList()
            : null;
        var filedCurrent = DbContext.Filed13FHolderIds(current);
        var filedPrevious = DbContext.Filed13FHolderIds(previous);
        var aggregated = BothQuarters(current, previous)
            .AsActivityLegs()
            .GroupBy(h => h.EquityIssuerId)
            .Select(g => new
            {
                CommonStockId = g.Key,
                CurrentValue = g.Sum(h => h.ReportDate == current ? h.Value : 0L),
                PreviousValue = g.Sum(h => h.ReportDate == previous ? h.Value : 0L),
                CurrentShares = g.Sum(h => h.ReportDate == current ? h.Shares : 0L),
                CurrentFilerCount = g.Where(h => h.ReportDate == current)
                    .Select(h => h.InstitutionalHolderId)
                    .Distinct()
                    .Count(),
                PreviousFilerCount = g.Where(h => h.ReportDate == previous)
                    .Select(h => h.InstitutionalHolderId)
                    .Distinct()
                    .Count(),
                // An entry or exit counts only from a filer that reported the other quarter.
                NewFilerCount = g.Where(h =>
                        h.ReportDate == current
                        && filedPrevious.Contains(h.InstitutionalHolderId)
                        && !DbContext
                            .Set<InstitutionalHolding>()
                            .Any(p =>
                                p.ReportDate == previous
                                && p.FilingType == FilingType.Form13F
                                && p.EquityIssuerId == h.EquityIssuerId
                                && p.InstitutionalHolderId == h.InstitutionalHolderId
                            )
                    )
                    .Select(h => h.InstitutionalHolderId)
                    .Distinct()
                    .Count(),
                SoldOutFilerCount = g.Where(h =>
                        h.ReportDate == previous
                        && filedCurrent.Contains(h.InstitutionalHolderId)
                        && !DbContext
                            .Set<InstitutionalHolding>()
                            .Any(c =>
                                c.ReportDate == current
                                && c.FilingType == FilingType.Form13F
                                && c.EquityIssuerId == h.EquityIssuerId
                                && c.InstitutionalHolderId == h.InstitutionalHolderId
                            )
                    )
                    .Select(h => h.InstitutionalHolderId)
                    .Distinct()
                    .Count(),
            });

        aggregated = aggregated
            .WhereIf(
                criteria.MinFilerCount.HasValue,
                r => r.CurrentFilerCount >= criteria.MinFilerCount.Value
            )
            .WhereIf(
                criteria.MaxFilerCount.HasValue,
                r => r.CurrentFilerCount <= criteria.MaxFilerCount.Value
            )
            .WhereIf(
                criteria.MinDeltaFilerCount.HasValue,
                r => r.CurrentFilerCount - r.PreviousFilerCount >= criteria.MinDeltaFilerCount.Value
            )
            .WhereIf(
                criteria.MaxDeltaFilerCount.HasValue,
                r => r.CurrentFilerCount - r.PreviousFilerCount <= criteria.MaxDeltaFilerCount.Value
            )
            .WhereIf(
                criteria.MinTotalValue.HasValue,
                r => r.CurrentValue >= criteria.MinTotalValue.Value
            )
            .WhereIf(
                criteria.MaxTotalValue.HasValue,
                r => r.CurrentValue <= criteria.MaxTotalValue.Value
            )
            .WhereIf(
                criteria.MinDeltaValue.HasValue,
                r => r.CurrentValue - r.PreviousValue >= criteria.MinDeltaValue.Value
            )
            .WhereIf(
                criteria.MaxDeltaValue.HasValue,
                r => r.CurrentValue - r.PreviousValue <= criteria.MaxDeltaValue.Value
            )
            .WhereIf(
                criteria.MinNewPositions.HasValue,
                r => r.NewFilerCount >= criteria.MinNewPositions.Value
            )
            .WhereIf(
                criteria.MinSoldOutPositions.HasValue,
                r => r.SoldOutFilerCount >= criteria.MinSoldOutPositions.Value
            );

        var joined = aggregated
            .Join(
                DbContext.Set<EquityIssuer>(),
                agg => agg.CommonStockId,
                cs => cs.Id,
                (agg, cs) => new { agg, cs }
            )
            .WhereIf(
                criteria.IndustryIds.Count > 0,
                j => j.cs.IndustryId != null && criteria.IndustryIds.Contains(j.cs.IndustryId.Value)
            )
            // SharesOutStanding == 0 means "unknown" in the current schema; any % filter
            // excludes those stocks rather than treating them as 100% held (false positive).
            .WhereIf(
                criteria.MinPctFloat.HasValue && pctPassthroughIds == null,
                j =>
                    UsEquityDirectory.MainLine(j.cs).Security.SharesOutstanding > 0
                    && (double)j.agg.CurrentShares
                        / UsEquityDirectory.MainLine(j.cs).Security.SharesOutstanding
                        * 100.0
                        >= criteria.MinPctFloat.Value
            )
            .WhereIf(
                criteria.MinPctFloat.HasValue && pctPassthroughIds != null,
                j =>
                    pctPassthroughIds.Contains(j.agg.CommonStockId)
                    || (
                        UsEquityDirectory.MainLine(j.cs).Security.SharesOutstanding > 0
                        && (double)j.agg.CurrentShares
                            / UsEquityDirectory.MainLine(j.cs).Security.SharesOutstanding
                            * 100.0
                            >= criteria.MinPctFloat.Value
                    )
            )
            .WhereIf(
                criteria.MaxPctFloat.HasValue && pctPassthroughIds == null,
                j =>
                    UsEquityDirectory.MainLine(j.cs).Security.SharesOutstanding > 0
                    && (double)j.agg.CurrentShares
                        / UsEquityDirectory.MainLine(j.cs).Security.SharesOutstanding
                        * 100.0
                        <= criteria.MaxPctFloat.Value
            )
            .WhereIf(
                criteria.MaxPctFloat.HasValue && pctPassthroughIds != null,
                j =>
                    pctPassthroughIds.Contains(j.agg.CommonStockId)
                    || (
                        UsEquityDirectory.MainLine(j.cs).Security.SharesOutstanding > 0
                        && (double)j.agg.CurrentShares
                            / UsEquityDirectory.MainLine(j.cs).Security.SharesOutstanding
                            * 100.0
                            <= criteria.MaxPctFloat.Value
                    )
            );

        return joined.Select(j => new ScreenerRow
        {
            CommonStockId = j.agg.CommonStockId,
            Ticker = UsEquityDirectory.MainLine(j.cs).Ticker,
            Name = j.cs.Name,
            IndustryId = j.cs.IndustryId,
            IndustryName = j.cs.Industry != null ? j.cs.Industry.Name : null,
            SharesOutStanding = UsEquityDirectory.MainLine(j.cs).Security.SharesOutstanding,
            CurrentFilerCount = j.agg.CurrentFilerCount,
            PreviousFilerCount = j.agg.PreviousFilerCount,
            CurrentValue = j.agg.CurrentValue,
            PreviousValue = j.agg.PreviousValue,
            CurrentShares = j.agg.CurrentShares,
            NewFilerCount = j.agg.NewFilerCount,
            SoldOutFilerCount = j.agg.SoldOutFilerCount,
            PercentOfFloat =
                UsEquityDirectory.MainLine(j.cs).Security.SharesOutstanding > 0
                    ? (double?)(
                        (double)j.agg.CurrentShares
                        / UsEquityDirectory.MainLine(j.cs).Security.SharesOutstanding
                        * 100.0
                    )
                    : null,
        });
    }

    // Split-aware screener entry point: runs Screen with % of float passthrough for stocks
    // that split after `current`, restates those stocks' CurrentShares / PercentOfFloat onto
    // today's basis from their exact per-listing sums, re-applies the % filters on the
    // restated ratio, and caps the ordered result. Ordering is by CurrentValue (a dollar
    // figure, split-invariant), so the SQL Take fast path stays correct whenever no
    // in-memory % re-judgement is needed.
    //
    // splitsSinceCurrent: splits effective strictly after `current` and on or before today
    // (load via StockSplitRepository.GetEffective(today) — announced-but-not-effective rows
    // must never restate anything).
    public async Task<List<ScreenerRow>> ScreenRestated(
        ScreenerCriteria criteria,
        DateOnly current,
        DateOnly previous,
        IReadOnlyList<StockSplit> splitsSinceCurrent,
        int? rowCap,
        CancellationToken cancellationToken = default
    )
    {
        var splitsByStock = (splitsSinceCurrent ?? [])
            .Where(s => s.Numerator > 0 && s.Denominator > 0)
            .GroupBy(s => s.EquityIssuerId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<StockSplit>)g.ToList());

        var query = Screen(criteria, current, previous, splitsByStock.Keys.ToList())
            .OrderByDescending(r => r.CurrentValue);

        // The SQL % predicates passed affected stocks through un-judged, so the cap can
        // only apply after the in-memory re-judgement; without an active % filter the
        // passthrough changes nothing and the SQL Take fast path is exact.
        var pctFilterActive = criteria.MinPctFloat.HasValue || criteria.MaxPctFloat.HasValue;
        var needsInMemoryPctPass = splitsByStock.Count > 0 && pctFilterActive;

        var rows =
            rowCap.HasValue && !needsInMemoryPctPass
                ? await query.Take(rowCap.Value).ToListAsync(cancellationToken)
                : await query.ToListAsync(cancellationToken);

        var affectedRows = rows.Where(r => splitsByStock.ContainsKey(r.CommonStockId)).ToList();
        if (affectedRows.Count > 0)
        {
            var affectedIds = affectedRows.Select(r => r.CommonStockId).Distinct().ToList();
            var listingShares = await BothQuarters(current, previous)
                .Where(h => h.ReportDate == current && affectedIds.Contains(h.EquityIssuerId))
                .AsActivityLegs()
                .GroupBy(h => new { h.EquityIssuerId, h.ListedTicker })
                .Select(g => new ScreenerListingShares
                {
                    CommonStockId = g.Key.EquityIssuerId,
                    ListedTicker = g.Key.ListedTicker,
                    Shares = g.Sum(h => h.Shares),
                })
                .ToListAsync(cancellationToken);
            var listingSharesByStock = listingShares
                .GroupBy(s => s.CommonStockId)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<ScreenerListingShares>)g.ToList());

            foreach (var row in affectedRows)
                ScreenerSplitRestatement.RestateRow(
                    row,
                    (IReadOnlyList<ScreenerListingShares>)(
                        CollectionExtensions.GetValueOrDefault<
                            Guid,
                            IReadOnlyList<ScreenerListingShares>
                        >(listingSharesByStock, row.CommonStockId) ?? []
                    ),
                    splitsByStock[row.CommonStockId],
                    current
                );

            if (needsInMemoryPctPass)
                rows = rows.Where(r =>
                        !splitsByStock.ContainsKey(r.CommonStockId)
                        || ScreenerSplitRestatement.PassesPctFloat(r, criteria)
                    )
                    .ToList();
        }

        return rowCap.HasValue && rows.Count > rowCap.Value
            ? rows.Take(rowCap.Value).ToList()
            : rows;
    }

    // 13F-only, like the listing overload: the summary is labelled 13F activity, and a Schedule
    // 13D/G stake would add a filing and a filer the 13F count never had.
    public IQueryable<FilingActivitySummary> GetFilingActivitySummary(
        EquityIssuer stock,
        DateOnly since
    )
    {
        return Get13FHistoryByStock(stock)
            .Where(h => h.FilingDate >= since)
            .GroupBy(h => h.EquityIssuerId)
            .Select(g => new FilingActivitySummary
            {
                FilingCount = g.Select(h => h.AccessionNumber).Distinct().Count(),
                FilerCount = g.Select(h => h.InstitutionalHolderId).Distinct().Count(),
            });
    }

    // One listed security's badge. A primary listing's rows sit under no ticker or its own, and
    // each label is read as its own range of the listing filing-activity index: a null test beside
    // an equality is one filter over the issuer's whole window, every sibling series of a trust.
    // The label is compared under that index's collation, the only way a label seeks it.
    public IQueryable<FilingActivitySummary> GetFilingActivitySummary(
        EquityIssuer stock,
        string listedTicker,
        DateOnly since
    )
    {
        var presentationTicker = UsEquityDirectory.MainLine(stock).Ticker;
        var isPrimary = string.Equals(
            listedTicker,
            presentationTicker,
            StringComparison.OrdinalIgnoreCase
        );
        var label = isPrimary ? presentationTicker : listedTicker;
        var filed = GetAll()
            .Where(Is13F)
            .Where(h => h.EquityIssuerId == stock.Id && h.FilingDate >= since);
        var labelled = filed
            .Where(h =>
                EF.Functions.Collate(
                    h.ListedTicker,
                    HoldingsModuleConfiguration.ListingFilingActivityLabelCollation
                ) == label
            )
            .Select(h => new
            {
                h.EquityIssuerId,
                h.AccessionNumber,
                h.InstitutionalHolderId,
            });
        var rows = isPrimary
            ? labelled.Concat(
                filed
                    .Where(h => h.ListedTicker == null)
                    .Select(h => new
                    {
                        h.EquityIssuerId,
                        h.AccessionNumber,
                        h.InstitutionalHolderId,
                    })
            )
            : labelled;
        return rows.GroupBy(h => h.EquityIssuerId)
            .Select(g => new FilingActivitySummary
            {
                FilingCount = g.Select(h => h.AccessionNumber).Distinct().Count(),
                FilerCount = g.Select(h => h.InstitutionalHolderId).Distinct().Count(),
            });
    }

    public IQueryable<KeyValuePair<Guid, DateOnly>> GetFirstOwnedQuarters(
        EquityIssuer stock,
        IEnumerable<Guid> holderIds
    )
    {
        var ids = holderIds.ToList();
        // 13F-only: "first owned quarter" is the earliest 13F quarter a holder reported the
        // stock. A Schedule 13D/G stake carries a daily event date that would otherwise win
        // the Min and mislabel the first-owned quarter (GH-4449).
        return GetAll()
            .Where(h =>
                h.EquityIssuerId == stock.Id
                && ids.Contains(h.InstitutionalHolderId)
                && h.FilingType == FilingType.Form13F
            )
            .GroupBy(h => h.InstitutionalHolderId)
            .Select(g => new KeyValuePair<Guid, DateOnly>(g.Key, g.Min(h => h.ReportDate)));
    }

    // "Current combined" quarter: best-available holdings per holder. Uses current-
    // quarter data for holders who already filed, falls back to the previous quarter
    // for holders who haven't. The NOT EXISTS subquery identifies non-filers.
    // 13F-only on BOTH sides, mirroring GetCombinedQuarterByStock: a Schedule 13G/D
    // event row landing on the current quarter end must not count as "already filed" —
    // it would drop the holder's entire carried-forward 13F book from the combined view
    // and read as a mass liquidation while the filing window is open (GH-4449).
    public IQueryable<InstitutionalHolding> GetCombinedQuarter(DateOnly current, DateOnly previous)
    {
        return GetAll()
            .Where(Is13F)
            .Where(holding => UsEquityDirectory.MainLine(holding.Issuer).Active)
            .Where(h =>
                h.ReportDate == current
                || (
                    h.ReportDate == previous
                    && !DbContext
                        .Set<InstitutionalHolding>()
                        .Any(c =>
                            c.ReportDate == current
                            && c.FilingType == FilingType.Form13F
                            && c.InstitutionalHolderId == h.InstitutionalHolderId
                        )
                    && !Zero13FRestatements()
                        .Any(f =>
                            f.ReportDate == current
                            && f.InstitutionalHolderId == h.InstitutionalHolderId
                        )
                )
            );
    }

    // Combined view scoped to one stock, 13F-only on BOTH sides (rows and the has-filed test —
    // unlike the market-wide GetCombinedQuarter): per-stock holder lists double-count a filer
    // whose 13D/G event date coincides with the quarter end, and that same coincidence must
    // not mark the fund as "filed" and drop its carried prior 13F row (GH-4449). The has-filed
    // test stays UNSCOPED by stock on purpose: a fund that filed this quarter without this
    // stock proved it sold out, so its prior row must not carry forward. Both quarters are also
    // stated as one bound the index can seek, since the carry-forward branch alone is no bound.
    public IQueryable<InstitutionalHolding> GetCombinedQuarterByStock(
        EquityIssuer stock,
        DateOnly current,
        DateOnly previous
    )
    {
        return GetAll()
            .Where(Is13F)
            .Where(h => h.EquityIssuerId == stock.Id)
            .Where(h => h.ReportDate == current || h.ReportDate == previous)
            .Where(h =>
                h.ReportDate == current
                || (
                    h.ReportDate == previous
                    && !DbContext
                        .Set<InstitutionalHolding>()
                        .Any(c =>
                            c.ReportDate == current
                            && c.FilingType == FilingType.Form13F
                            && c.InstitutionalHolderId == h.InstitutionalHolderId
                        )
                    && !Zero13FRestatements()
                        .Any(f =>
                            f.ReportDate == current
                            && f.InstitutionalHolderId == h.InstitutionalHolderId
                        )
                )
            );
    }

    // Same combined per-stock view with the holder navigation eagerly loaded for rendering.
    public IQueryable<InstitutionalHolding> GetCombinedQuarterByStockWithHolder(
        EquityIssuer stock,
        DateOnly current,
        DateOnly previous
    )
    {
        return GetCombinedQuarterByStock(stock, current, previous)
            .Include(h => h.InstitutionalHolder);
    }

    // Current successions whose successor's first 13F is one of these quarters.
    public IQueryable<HolderSuccession> GetSuccessionsFirstReportedOn(
        IReadOnlyCollection<DateOnly> reportDates
    ) =>
        DbContext
            .Set<HolderSuccession>()
            .Where(succession => reportDates.Contains(succession.SuccessorFirstReportDate))
            .StillSucceeded(DbContext);

    // Unfiltered successions whose successor first filed in these quarters; callers that already
    // loaded the quarters' 13F filings drop predecessors with a filing in memory instead of
    // running StillSucceeded's correlated anti-join once per pair.
    public IQueryable<HolderSuccession> GetRawSuccessionsFirstReportedOn(
        IReadOnlyCollection<DateOnly> reportDates
    ) =>
        DbContext
            .Set<HolderSuccession>()
            .Where(succession => reportDates.Contains(succession.SuccessorFirstReportDate));

    /// <summary>
    /// Every 13F filer with an <see cref="InstitutionalFiling"/> rollup in
    /// <paramref name="reportDates"/>, read inside <c>IX_InstitutionalFiling_Quarter13F</c>.
    /// Comparison coverage checks this small rollup set before probing the positions table and
    /// reuses it to filter live successions without per-pair scans of the quarter's filings.
    /// </summary>
    public IQueryable<QuarterFilingEvidence> Get13FFilingEvidence(
        IReadOnlyCollection<DateOnly> reportDates
    ) =>
        DbContext
            .Set<InstitutionalFiling>()
            .Where(f => f.FilingType == FilingType.Form13F && reportDates.Contains(f.ReportDate))
            .Select(f => new QuarterFilingEvidence
            {
                ReportDate = f.ReportDate,
                InstitutionalHolderId = f.InstitutionalHolderId,
                HasFiledEvidence =
                    f.PositionCount > 0
                    || (f.IsAmendment && f.PositionCount == 0 && f.DeclaredTotalValue == 0),
            })
            .Distinct();

    // Distinct holder ids among the given set that filed ANY 13F at reportDate — the "has this
    // fund reported yet?" test behind the combined view's reported-so-far counts. Each holder is
    // probed for one 13F row of the quarter: reading the ids off every position scanned whole
    // books, millions of rows for a large stock's holders (3 to 16 s per comparison).
    public IQueryable<Guid> GetFiledHolderIdsAmong(
        DateOnly reportDate,
        IReadOnlyCollection<Guid> holderIds
    )
    {
        var quarter13F = GetAll().Where(Is13F).Where(h => h.ReportDate == reportDate);
        return DbContext
            .Set<InstitutionalHolder>()
            .Where(holder =>
                holderIds.Contains(holder.Id)
                && quarter13F.Any(h => h.InstitutionalHolderId == holder.Id)
            )
            .Select(holder => holder.Id)
            .Union(
                Zero13FRestatements()
                    .Where(f =>
                        f.ReportDate == reportDate && holderIds.Contains(f.InstitutionalHolderId)
                    )
                    .Select(f => f.InstitutionalHolderId)
            );
    }

    /// <summary>
    /// Every holder's quarter, among the given ones, whose book is withheld and still undisclosed:
    /// its 13F declares omitted positions and discloses none, and no 13F of the holder for that
    /// quarter is stored. The later filing that discloses the book ends it.
    /// </summary>
    public IQueryable<WithheldBook> GetUndisclosedWithheldBooks(
        IReadOnlyCollection<DateOnly> reportDates
    ) =>
        DbContext
            .Set<Form13FConfidentialFiling>()
            .Where(filing =>
                reportDates.Contains(filing.ReportDate) && filing.DisclosedPositionCount == 0
            )
            .Join(
                DbContext.Set<InstitutionalHolder>(),
                filing => filing.FilerCik,
                holder => holder.Cik,
                (filing, holder) =>
                    new WithheldBook
                    {
                        ReportDate = filing.ReportDate,
                        HolderId = holder.Id,
                        Name = holder.Name,
                        Cik = holder.Cik,
                    }
            )
            .Where(book =>
                !GetAll()
                    .Where(Is13F)
                    .Any(h =>
                        h.InstitutionalHolderId == book.HolderId && h.ReportDate == book.ReportDate
                    )
                && !Zero13FRestatements()
                    .Any(f =>
                        f.InstitutionalHolderId == book.HolderId && f.ReportDate == book.ReportDate
                    )
            )
            .Distinct();

    /// <summary>
    /// The quarters after <paramref name="after"/> for which the holder's 13F withholds its whole
    /// book under a confidential treatment request, newest first. After the holder's newest stored
    /// quarter, these are quarters it reported whose positions are not public yet.
    /// </summary>
    public IQueryable<DateOnly> GetWithheldQuartersAfter(
        InstitutionalHolder holder,
        DateOnly after
    ) =>
        DbContext
            .Set<Form13FConfidentialFiling>()
            .Where(filing =>
                filing.FilerCik == holder.Cik
                && filing.ReportDate > after
                && filing.DisclosedPositionCount == 0
            )
            .Select(filing => filing.ReportDate)
            .Distinct()
            .OrderByDescending(date => date);

    /// <summary>
    /// The quarters, among the given ones, in which each given holder's 13F withholds its whole
    /// book under a confidential treatment request: it declares omitted positions and discloses
    /// none. For a holder with no observed 13F that quarter, this is the proof it filed rather
    /// than stopped reporting. A report that omits some positions and discloses others never
    /// counts: its missing rows are an import still pending.
    /// </summary>
    public IQueryable<WithheldBook> GetWithheldBooks(
        IReadOnlyCollection<DateOnly> reportDates,
        IReadOnlyCollection<Guid> holderIds
    ) =>
        DbContext
            .Set<Form13FConfidentialFiling>()
            .Where(filing =>
                reportDates.Contains(filing.ReportDate) && filing.DisclosedPositionCount == 0
            )
            .Join(
                DbContext.Set<InstitutionalHolder>().Where(holder => holderIds.Contains(holder.Id)),
                filing => filing.FilerCik,
                holder => holder.Cik,
                (filing, holder) =>
                    new WithheldBook { ReportDate = filing.ReportDate, HolderId = holder.Id }
            )
            .Distinct();

    // Combined-quarter variant of GetQuarterlyActivity. The "current" side aggregates
    // the combined view (current filers + previous-quarter fallback for non-filers).
    // The "previous" side uses the actual previous quarter for delta comparison. For
    // non-filers the combined shares equal their previous shares, so the delta is zero.
    // Unmatched current: a filed row whose filer has no 13F for the previous quarter (a
    // first-time filer's book is no buy) and, the one carried row it takes, a predecessor's
    // book carried forward although its comparable successor already filed: the successor's
    // book then compares with the predecessor's previous one instead of counting twice. Every
    // previous-quarter position is matched: a filer that has not filed yet is carried forward.
    public IQueryable<MarketWideStockActivity> GetQuarterlyActivityCombined(
        DateOnly current,
        DateOnly previous
    )
    {
        var comparedCurrent = DbContext.Compared13FHolderIds(current, previous);
        var movedPredecessors = DbContext
            .ComparableSuccessionsAcross(current, previous)
            .Select(succession => succession.PredecessorHolderId);
        return BothQuarters(current, previous)
            .AsActivityLegs()
            .GroupBy(h => h.EquityIssuerId)
            .Select(g => new MarketWideStockActivity
            {
                CommonStockId = g.Key,
                CurrentShares =
                    g.Where(h =>
                            h.ReportDate == current
                            || (
                                h.ReportDate == previous
                                && !DbContext
                                    .Set<InstitutionalHolding>()
                                    .Any(c =>
                                        c.ReportDate == current
                                        && c.FilingType == FilingType.Form13F
                                        && c.InstitutionalHolderId == h.InstitutionalHolderId
                                    )
                                && !Zero13FRestatements()
                                    .Any(f =>
                                        f.ReportDate == current
                                        && f.InstitutionalHolderId == h.InstitutionalHolderId
                                    )
                            )
                        )
                        .Sum(h => (long?)h.Shares)
                    ?? 0L,
                PreviousShares = g.Sum(h => h.ReportDate == previous ? h.Shares : 0L),
                CurrentValue =
                    g.Where(h =>
                            h.ReportDate == current
                            || (
                                h.ReportDate == previous
                                && !DbContext
                                    .Set<InstitutionalHolding>()
                                    .Any(c =>
                                        c.ReportDate == current
                                        && c.FilingType == FilingType.Form13F
                                        && c.InstitutionalHolderId == h.InstitutionalHolderId
                                    )
                                && !Zero13FRestatements()
                                    .Any(f =>
                                        f.ReportDate == current
                                        && f.InstitutionalHolderId == h.InstitutionalHolderId
                                    )
                            )
                        )
                        .Sum(h => (long?)h.Value)
                    ?? 0L,
                PreviousValue = g.Sum(h => h.ReportDate == previous ? h.Value : 0L),
                UnmatchedCurrentShares = g.Sum(h =>
                    (h.ReportDate == current && !comparedCurrent.Contains(h.InstitutionalHolderId))
                    || (
                        h.ReportDate == previous
                        && movedPredecessors.Contains(h.InstitutionalHolderId)
                        && !DbContext
                            .Set<InstitutionalHolding>()
                            .Any(c =>
                                c.ReportDate == current
                                && c.FilingType == FilingType.Form13F
                                && c.InstitutionalHolderId == h.InstitutionalHolderId
                            )
                        && !Zero13FRestatements()
                            .Any(f =>
                                f.ReportDate == current
                                && f.InstitutionalHolderId == h.InstitutionalHolderId
                            )
                    )
                        ? h.Shares
                        : 0L
                ),
                UnmatchedCurrentValue = g.Sum(h =>
                    (h.ReportDate == current && !comparedCurrent.Contains(h.InstitutionalHolderId))
                    || (
                        h.ReportDate == previous
                        && movedPredecessors.Contains(h.InstitutionalHolderId)
                        && !DbContext
                            .Set<InstitutionalHolding>()
                            .Any(c =>
                                c.ReportDate == current
                                && c.FilingType == FilingType.Form13F
                                && c.InstitutionalHolderId == h.InstitutionalHolderId
                            )
                        && !Zero13FRestatements()
                            .Any(f =>
                                f.ReportDate == current
                                && f.InstitutionalHolderId == h.InstitutionalHolderId
                            )
                    )
                        ? h.Value
                        : 0L
                ),
                // Carried forward or filed, every previous-quarter position has a current side.
                UnmatchedPreviousShares = 0L,
                UnmatchedPreviousValue = 0L,
                CurrentFilerCount = g.Where(h =>
                        h.ReportDate == current
                        || (
                            h.ReportDate == previous
                            && !DbContext
                                .Set<InstitutionalHolding>()
                                .Any(c =>
                                    c.ReportDate == current
                                    && c.FilingType == FilingType.Form13F
                                    && c.InstitutionalHolderId == h.InstitutionalHolderId
                                )
                            && !Zero13FRestatements()
                                .Any(f =>
                                    f.ReportDate == current
                                    && f.InstitutionalHolderId == h.InstitutionalHolderId
                                )
                        )
                    )
                    .Select(h => h.InstitutionalHolderId)
                    .Distinct()
                    .Count(),
                PreviousFilerCount = g.Where(h => h.ReportDate == previous)
                    .Select(h => h.InstitutionalHolderId)
                    .Distinct()
                    .Count(),
            });
    }

    public IQueryable<MarketWideStockActivity> GetMostHeldCombined(
        DateOnly current,
        DateOnly previous
    ) => GetQuarterlyActivityCombined(current, previous).Where(a => a.CurrentFilerCount > 0);

    public IQueryable<Guid> GetUniqueFilerIdsCombined(DateOnly current, DateOnly previous)
    {
        // The distinct filer universe of the combined view is exactly the union of
        // current- and previous-quarter 13F filers. Applying the per-row carry-forward
        // NOT-EXISTS predicate before DISTINCT does not change that set, but it turns a
        // sub-second indexed union into a corpus-wide correlated scan at production scale.
        return GetAll()
            .Where(Is13F)
            .Where(h => h.ReportDate == current || h.ReportDate == previous)
            .Select(h => h.InstitutionalHolderId)
            .Union(
                Zero13FRestatements()
                    .Where(f => f.ReportDate == current || f.ReportDate == previous)
                    .Select(f => f.InstitutionalHolderId)
            );
    }

    // Combined-quarter variant of churn detection. "New" = holder appears in the
    // combined view but not in the previous quarter. "Sold-out" = holder appears in
    // the previous quarter but not in the combined view.
    public IQueryable<MarketWideStockChurn> GetQuarterlyNewSoldOutPositionsCombined(
        DateOnly current,
        DateOnly previous
    )
    {
        var filedPrevious = DbContext.Filed13FHolderIds(previous);
        return BothQuarters(current, previous)
            .GroupBy(h => h.EquityIssuerId)
            .Select(g => new MarketWideStockChurn
            {
                CommonStockId = g.Key,
                // New: in current quarter and not in previous, from a filer that reported the
                // previous quarter (a first-time filer's book is no buy).
                NewFilerCount = g.Where(h =>
                        h.ReportDate == current
                        && filedPrevious.Contains(h.InstitutionalHolderId)
                        && !DbContext
                            .Set<InstitutionalHolding>()
                            .Any(p =>
                                p.ReportDate == previous
                                && p.FilingType == FilingType.Form13F
                                && p.EquityIssuerId == h.EquityIssuerId
                                && p.InstitutionalHolderId == h.InstitutionalHolderId
                            )
                    )
                    .Select(h => h.InstitutionalHolderId)
                    .Distinct()
                    .Count(),
                // Sold-out: in previous and not in the combined view. A holder counts as
                // sold-out only if they filed the current quarter (proving they dropped
                // the position). Non-filers are assumed to still hold.
                SoldOutFilerCount = g.Where(h =>
                        h.ReportDate == previous
                        && (
                            DbContext
                                .Set<InstitutionalHolding>()
                                .Any(c =>
                                    c.ReportDate == current
                                    && c.FilingType == FilingType.Form13F
                                    && c.InstitutionalHolderId == h.InstitutionalHolderId
                                )
                            || Zero13FRestatements()
                                .Any(f =>
                                    f.ReportDate == current
                                    && f.InstitutionalHolderId == h.InstitutionalHolderId
                                )
                        )
                        && !DbContext
                            .Set<InstitutionalHolding>()
                            .Any(c =>
                                c.ReportDate == current
                                && c.FilingType == FilingType.Form13F
                                && c.EquityIssuerId == h.EquityIssuerId
                                && c.InstitutionalHolderId == h.InstitutionalHolderId
                            )
                    )
                    .Select(h => h.InstitutionalHolderId)
                    .Distinct()
                    .Count(),
            });
    }

    public IQueryable<DoubleDownPosition> GetDoubleDownPositionsCombined(
        DateOnly current,
        DateOnly previous,
        double minPctIncrease
    )
    {
        var aggregated = BothQuarters(current, previous)
            .AsActivityLegs()
            .GroupBy(h => new
            {
                h.InstitutionalHolderId,
                h.EquityIssuerId,
                h.ListedTicker,
            })
            .Select(g => new DoubleDownAggregate
            {
                InstitutionalHolderId = g.Key.InstitutionalHolderId,
                CommonStockId = g.Key.EquityIssuerId,
                ListedTicker = g.Key.ListedTicker,
                CurrentShares =
                    g.Where(h =>
                            h.ReportDate == current
                            || (
                                h.ReportDate == previous
                                && !DbContext
                                    .Set<InstitutionalHolding>()
                                    .Any(c =>
                                        c.ReportDate == current
                                        && c.FilingType == FilingType.Form13F
                                        && c.InstitutionalHolderId == h.InstitutionalHolderId
                                    )
                            )
                        )
                        .Sum(h => (long?)h.Shares)
                    ?? 0L,
                PreviousShares = g.Sum(h => h.ReportDate == previous ? h.Shares : 0L),
                CurrentValue =
                    g.Where(h =>
                            h.ReportDate == current
                            || (
                                h.ReportDate == previous
                                && !DbContext
                                    .Set<InstitutionalHolding>()
                                    .Any(c =>
                                        c.ReportDate == current
                                        && c.FilingType == FilingType.Form13F
                                        && c.InstitutionalHolderId == h.InstitutionalHolderId
                                    )
                            )
                        )
                        .Sum(h => (long?)h.Value)
                    ?? 0L,
                PreviousValue = g.Sum(h => h.ReportDate == previous ? h.Value : 0L),
            });

        return ProjectDoubleDownPositions(aggregated, minPctIncrease);
    }

    private IQueryable<InstitutionalHolding> DoubleDownRows(
        DateOnly current,
        DateOnly previous,
        IReadOnlyCollection<Guid> issuerIds
    )
    {
        var rows = BothQuarters(current, previous);
        return issuerIds == null ? rows : rows.Where(h => issuerIds.Contains(h.EquityIssuerId));
    }

    // Every position these issuers' holders reported in both quarters, with no growth test.
    // A split between the quarters moves the as-filed counts, so the growth test on them drops
    // real increases across a reverse split; the caller restates the counts, then applies it.
    // The combined view needs no variant: a carried-forward position has no current-quarter row.
    public IQueryable<DoubleDownPosition> GetDoubleDownCandidates(
        DateOnly current,
        DateOnly previous,
        IReadOnlyCollection<Guid> issuerIds
    ) => ProjectDoubleDownPositions(DoubleDownAggregates(current, previous, issuerIds), null);

    // A double down needs a non-trivial existing position: a 1-share / near-$0 prior
    // base turns an ordinary new position into a "+190,898,100%" share-change artifact
    // that dominates the percentage ranking and buries genuine conviction increases.
    public const long MinDoubleDownPreviousValue = 10_000;

    // Shared tail for both double-down queries: applies the common increase
    // filters to the per-filer aggregate, then joins filer + stock metadata.
    // Identical generated SQL whether the aggregate came from the single-quarter
    // or combined-quarter projection.
    private IQueryable<DoubleDownPosition> ProjectDoubleDownPositions(
        IQueryable<DoubleDownAggregate> aggregated,
        double? minPctIncrease
    ) =>
        aggregated
            .Where(a =>
                a.PreviousShares > 0
                && a.PreviousValue >= MinDoubleDownPreviousValue
                && a.CurrentShares > 0
            )
            // Null skips the growth test on as-filed counts (GetDoubleDownCandidates).
            .Where(a =>
                minPctIncrease == null
                || (
                    a.CurrentShares > a.PreviousShares
                    && (double)(a.CurrentShares - a.PreviousShares) / a.PreviousShares * 100.0
                        >= minPctIncrease
                )
            )
            .Join(
                DbContext.Set<InstitutionalHolder>(),
                a => a.InstitutionalHolderId,
                h => h.Id,
                (a, h) =>
                    new
                    {
                        a,
                        FilerName = h.Name,
                        FilerCik = h.Cik,
                    }
            )
            .Join(
                DbContext.Set<EquityIssuer>(),
                x => x.a.CommonStockId,
                s => s.Id,
                (x, s) =>
                    new DoubleDownPosition
                    {
                        InstitutionalHolderId = x.a.InstitutionalHolderId,
                        FilerName = x.FilerName,
                        FilerCik = x.FilerCik,
                        CommonStockId = x.a.CommonStockId,
                        ListedTicker = x.a.ListedTicker,
                        Ticker = x.a.ListedTicker ?? UsEquityDirectory.MainLine(s).Ticker,
                        // A trust's listed fund is its own product, so the trust's name is not
                        // its name (FundOverlapCalculator.ProductName). The stored row label is
                        // the listing's own ticker, so an exact comparison is the right one.
                        StockName =
                            x.a.ListedTicker != null
                            && s.Securities.SelectMany(security => security.Listings)
                                .Any(listing =>
                                    listing.MarketCountryCode == "US"
                                    && listing.IsReferenceListed
                                    && listing.Ticker == x.a.ListedTicker
                                )
                                ? null
                                : s.Name,
                        CurrentShares = x.a.CurrentShares,
                        PreviousShares = x.a.PreviousShares,
                        CurrentValue = x.a.CurrentValue,
                        PreviousValue = x.a.PreviousValue,
                    }
            );

    public IQueryable<MarketWideStockActivity> GetQuarterlyActivity(
        DateOnly current,
        DateOnly previous,
        bool combined
    ) =>
        combined
            ? GetQuarterlyActivityCombined(current, previous)
            : GetQuarterlyActivity(current, previous);

    public IQueryable<MarketWideStockActivity> GetMostHeld(
        DateOnly current,
        DateOnly previous,
        bool combined
    ) => combined ? GetMostHeldCombined(current, previous) : GetMostHeld(current, previous);

    public IQueryable<Guid> GetUniqueFilerIds(DateOnly current, DateOnly previous, bool combined) =>
        combined ? GetUniqueFilerIdsCombined(current, previous) : GetUniqueFilerIds(current);

    public IQueryable<MarketWideStockChurn> GetQuarterlyNewSoldOutPositions(
        DateOnly current,
        DateOnly previous,
        bool combined
    ) =>
        combined
            ? GetQuarterlyNewSoldOutPositionsCombined(current, previous)
            : GetQuarterlyNewSoldOutPositions(current, previous);

    public IQueryable<DoubleDownPosition> GetDoubleDownPositions(
        DateOnly current,
        DateOnly previous,
        double minPctIncrease,
        bool combined
    ) =>
        combined
            ? GetDoubleDownPositionsCombined(current, previous, minPctIncrease)
            : GetDoubleDownPositions(current, previous, minPctIncrease);

    // Intermediate per-filer aggregate shared by both double-down projections.
    // Never materialized — only its members feed the EF Core SQL translation —
    // so a member-init named type is equivalent to the former anonymous type.
    private sealed class DoubleDownAggregate
    {
        public Guid InstitutionalHolderId { get; set; }
        public Guid CommonStockId { get; set; }
        public string ListedTicker { get; set; }
        public long CurrentShares { get; set; }
        public long PreviousShares { get; set; }
        public long CurrentValue { get; set; }
        public long PreviousValue { get; set; }
    }
}

file static class InstitutionalHoldingQueryableExtensions
{
    public static IQueryable<DateOnly> DistinctReportDatesDescending(
        this IQueryable<InstitutionalHolding> source
    ) => source.Select(h => h.ReportDate).Distinct().OrderByDescending(d => d);
}

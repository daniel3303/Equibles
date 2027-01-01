using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Data.Models.Taxonomies;
using Equibles.Holdings.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Data;

public class HoldingsModuleConfiguration : Equibles.Data.IFinancialModule
{
    // The stock shell's recent-filing badge; named here for the migration that builds it and the
    // plan test that proves the planner reads it.
    public const string FilingActivityIndex = "IX_InstitutionalHolding_FilingActivity";

    // The same badge for one listed security; named here for the migration that builds it and
    // the plan test that proves the planner reads it.
    public const string ListingFilingActivityIndex =
        "IX_InstitutionalHolding_ListingFilingActivity";
    public const string ListingFilingActivityLabelCollation = "C";

    // One listed security's rows inside an issuer, and an issuer's Schedule 13D and 13G rows; named
    // here for the migration that builds them and the plan tests that prove the planner reads them.
    public const string ListingQuarterIndex = "IX_InstitutionalHolding_ListingQuarter";
    public const string Schedule13DGByIssuerIndex = "IX_InstitutionalHolding_Schedule13DGByIssuer";

    // The holder list's 13F common-share rows and each quarter's 13F filings; named here for the
    // migration that builds them and the plan tests that prove the planner reads them.
    public const string StockQuarterPositionsIndex =
        "IX_InstitutionalHolding_StockQuarterPositions";
    public const string Quarter13FFilingsIndex = "IX_InstitutionalFiling_Quarter13F";
    public const string HolderQuarter13FFilingsIndex = "IX_InstitutionalFiling_HolderQuarter13F";

    public void ConfigureEntities(ModelBuilder builder)
    {
        builder
            .HasDbFunction(
                typeof(HoldingsDbFunctions).GetMethod(nameof(HoldingsDbFunctions.HashText))!
            )
            .HasName("hashtextextended")
            .IsBuiltIn();
        builder
            .Entity<InstitutionalHolding>()
            .HasOne(row => row.Issuer)
            .WithMany()
            .HasForeignKey(row => row.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .Entity<StockQuarterlyActivity>()
            .HasOne<EquityIssuer>()
            .WithMany()
            .HasForeignKey(row => row.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .Entity<StockQuarterlyActivityCombined>()
            .HasOne<EquityIssuer>()
            .WithMany()
            .HasForeignKey(row => row.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .Entity<StockQuarterlyListingActivity>()
            .HasOne<EquityIssuer>()
            .WithMany()
            .HasForeignKey(row => row.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Entity<LateCusipPosition>(position =>
        {
            position
                .HasOne<EquityIssuer>()
                .WithMany()
                .HasForeignKey(row => row.EquityIssuerId)
                .OnDelete(DeleteBehavior.Restrict);
            position
                .HasIndex(row => new
                {
                    row.AccessionNumber,
                    row.Cusip,
                    row.ShareType,
                    row.OptionType,
                })
                .IsUnique()
                .AreNullsDistinct(false);
        });
        builder
            .Entity<HoldingsLateRecoveryFiling>()
            .HasOne<EquityIssuer>()
            .WithMany()
            .HasForeignKey(row => row.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);

        // Holdings unique index: include OptionType and FilingType with NULLS NOT DISTINCT (cannot be expressed via attributes)
        builder
            .Entity<InstitutionalHolding>()
            .HasIndex(h => new
            {
                h.EquityIssuerId,
                h.InstitutionalHolderId,
                h.ReportDate,
                h.ShareType,
                h.OptionType,
                h.FilingType,
                h.ListedTicker,
            })
            .IsUnique()
            .AreNullsDistinct(false);

        // Principal-value repair must scan only principal rows, not the full holdings corpus.
        builder
            .Entity<InstitutionalHolding>()
            .HasIndex(h => new { h.ShareType, h.Id })
            .HasDatabaseName("IX_InstitutionalHolding_Principal")
            .HasFilter("\"ShareType\" = 1")
            .IsCreatedConcurrently();

        // Covering index for the per-stock ownership-trend GROUP BY on the stock
        // Holdings page. Postgres-specific `INCLUDE` is not expressible via the
        // [Index] attribute, so it lives here. Holders / value / shares ride along
        // with the indexed (CommonStockId, ReportDate) tuple so the trend rollup
        // runs as an index-only scan instead of a bitmap heap scan with lossy
        // blocks — a heavily-held name like AAPL has ~76k holdings across 18+
        // quarters and the heap fetch dominated cold load time. EF merges this
        // with the entity's `[Index(CommonStockId, ReportDate)]` attribute, so
        // there's a single btree on those columns with the INCLUDE list attached.
        // Listing, filing-type and option filters must also be covered; otherwise the
        // position totals and concentration history still fetch the entire stock's heap slice.
        builder
            .Entity<InstitutionalHolding>()
            .HasIndex(h => new { h.EquityIssuerId, h.ReportDate })
            .HasDatabaseName("IX_InstitutionalHolding_StockQuarterExposure")
            .IncludeProperties(h => new
            {
                h.InstitutionalHolderId,
                h.Value,
                h.Shares,
                h.ListedTicker,
                h.FilingType,
                h.OptionType,
                // The per-stock quarter book groups by the row grain, so ShareType rides along;
                // without it every row of the stock was a heap fetch (42 s for the most-held one).
                h.ShareType,
            })
            .IsCreatedConcurrently();

        // Partial covering index built for the holder-rank aggregate on the single-holder /
        // single-stock page (#6049): 13F rows with no option type for one stock+quarter,
        // grouped by holder and summed by Value. That aggregate now also leaves principal
        // rows out (ShareType), which this index cannot answer without heap fetches, so it
        // reads IX_InstitutionalHolding_StockQuarterExposure above, index-only. This index
        // stays until production shows no scans of it, then a migration drops it.
        builder
            .Entity<InstitutionalHolding>()
            .HasIndex(h => new
            {
                h.EquityIssuerId,
                h.ReportDate,
                h.InstitutionalHolderId,
            })
            .HasDatabaseName("IX_InstitutionalHolding_StockQuarterCommonValue")
            .IncludeProperties(h => h.Value)
            .HasFilter("\"FilingType\" = 0 AND \"OptionType\" IS NULL")
            .IsCreatedConcurrently();

        // The holder list's 13F common-share rows of an issuer, or of one listed security, at a
        // few quarter ends, with every column the lane and its cache fingerprint read, so both
        // stay inside the index: the heap visit per row was most of a large stock's cold read.
        // The label follows the quarter, so a series of a fund trust seeks its own rows instead
        // of walking its siblings'. It covers the common-value index above, which can go once
        // production shows no scans of it.
        builder
            .Entity<InstitutionalHolding>()
            .HasIndex(
                h => new
                {
                    h.EquityIssuerId,
                    h.ReportDate,
                    h.ListedTicker,
                    h.InstitutionalHolderId,
                },
                StockQuarterPositionsIndex
            )
            .HasDatabaseName(StockQuarterPositionsIndex)
            .IncludeProperties(h => new
            {
                h.ShareType,
                h.Shares,
                h.Value,
                h.ValuePending,
                h.ValueUnavailable,
                h.FilingDate,
                h.AccessionNumber,
            })
            .HasFilter("\"FilingType\" = 0 AND \"OptionType\" IS NULL")
            .IsCreatedConcurrently();

        // Each quarter's 13F filings with what decides whether a filer reported, so the holder
        // list's cache fingerprint reads them without visiting the table.
        builder
            .Entity<InstitutionalFiling>()
            .HasIndex(f => f.ReportDate, Quarter13FFilingsIndex)
            .HasDatabaseName(Quarter13FFilingsIndex)
            .IncludeProperties(f => new
            {
                f.AccessionNumber,
                f.InstitutionalHolderId,
                f.IsAmendment,
                f.PositionCount,
                f.DeclaredTotalValue,
            })
            .HasFilter("\"FilingType\" = 0")
            .IsCreatedConcurrently();

        // Pin the holder FK index explicitly so EF Core does not drop it when the partial 13F
        // index below leads with InstitutionalHolderId; non-13F lookups (Schedule 13D/G) still
        // depend on this unfiltered index.
        builder.Entity<InstitutionalFiling>().HasIndex(f => f.InstitutionalHolderId);

        // Per-holder quarter 13F probes (StillSucceeded and withheld-book restatement checks) seek
        // (InstitutionalHolderId, ReportDate) directly instead of scanning an entire quarter in
        // Quarter13FFilingsIndex. Filtering on FilingType = 0 keeps Schedule 13D/G rows out and
        // preserves the holder FK index for non-13F lookups.
        builder
            .Entity<InstitutionalFiling>()
            .HasIndex(
                f => new { f.InstitutionalHolderId, f.ReportDate },
                HolderQuarter13FFilingsIndex
            )
            .HasDatabaseName(HolderQuarter13FFilingsIndex)
            .HasFilter("\"FilingType\" = 0")
            .IsCreatedConcurrently();

        // Covering index for the stock shell's recent-filing badge (EquityIssuerId = @issuer AND
        // FilingDate >= @since, counting distinct accessions and holders): the range predicate leads,
        // so the read stays inside the recent filing window instead of every position the stock ever
        // had, which exhausted the portal's command timeout under 13F ingest (#6049). It carries the
        // count keys and the badge's filters (FilingType, ListedTicker), so the read runs index-only.
        // It serves the whole-issuer badge; one listed security's badge reads the index below.
        builder
            .Entity<InstitutionalHolding>()
            .HasIndex(h => new { h.EquityIssuerId, h.FilingDate }, FilingActivityIndex)
            .HasDatabaseName(FilingActivityIndex)
            .IncludeProperties(h => new
            {
                h.AccessionNumber,
                h.InstitutionalHolderId,
                h.FilingType,
                h.ListedTicker,
            })
            .IsCreatedConcurrently();

        // The recent-filing badge of one listed security (EquityIssuerId = @issuer AND ListedTicker
        // = @ticker or IS NULL, AND FilingDate >= @since). The index above orders an issuer's rows
        // by filing date only, so the badge of one fund series, or of a trust's own listing, walked
        // the recent rows of every sibling series: tens of thousands of entries to count a few
        // hundred. Here the label leads the date, so each label's window is one range. The label
        // key is collated on purpose, so a read naming a ticker seeks it by label only when it names
        // that collation, as the badge does: left plain it matched every listing read by ticker,
        // and at an estimate of one row the planner chose it over the listing index and read a
        // label's whole history to find one quarter. Rows with no ticker match under any collation.
        builder
            .Entity<InstitutionalHolding>()
            .HasIndex(
                h => new
                {
                    h.EquityIssuerId,
                    h.ListedTicker,
                    h.FilingDate,
                },
                ListingFilingActivityIndex
            )
            .HasDatabaseName(ListingFilingActivityIndex)
            .UseCollation(null, ListingFilingActivityLabelCollation, null)
            .IncludeProperties(h => new
            {
                h.AccessionNumber,
                h.InstitutionalHolderId,
                h.FilingType,
            })
            .IsCreatedConcurrently();

        // One listed security's rows inside an issuer (ListedTicker = @ticker), by filing type and
        // quarter. A fund trust files hundreds of series under one issuer, and the issuer-keyed
        // indexes above order them by quarter only: finding one series' newest 13F quarter walked
        // every series' rows, the whole trust when the series held none, and outlived the command
        // timeout. Key columns only, so the btree stores each listing and quarter once.
        builder
            .Entity<InstitutionalHolding>()
            .HasIndex(
                h => new
                {
                    h.EquityIssuerId,
                    h.ListedTicker,
                    h.FilingType,
                    h.ReportDate,
                },
                ListingQuarterIndex
            )
            .HasDatabaseName(ListingQuarterIndex)
            .IsCreatedConcurrently();

        // An issuer's Schedule 13D and 13G rows, which are a few in every thousand holdings and
        // otherwise read through the filing-type index: every such row of every issuer, a heap
        // visit each. It carries what the beneficial-ownership read selects, so that read stays
        // inside the index, and its filter is that read's own filing-type clause, which the
        // planner must match to use it.
        builder
            .Entity<InstitutionalHolding>()
            .HasIndex(h => new { h.EquityIssuerId, h.ListedTicker }, Schedule13DGByIssuerIndex)
            .HasDatabaseName(Schedule13DGByIssuerIndex)
            .IncludeProperties(h => new
            {
                h.InstitutionalHolderId,
                h.FilingType,
                h.ReportDate,
                h.FilingDate,
                h.AccessionNumber,
                h.IsAmendment,
                h.Shares,
                h.PercentOfClass,
                h.Id,
            })
            .HasFilter("\"FilingType\" IN (1, 2)")
            .IsCreatedConcurrently();

        // Covering index for the per-holder portfolio rollups on the holder page
        // (StocksController.ShowHolder → ComputeTopPortfolioPositions /
        // HolderPortfolioProvider.GetTrend). Both filter by holder and GROUP BY
        // either ReportDate or CommonStockId while summing Value / Shares; without
        // the INCLUDE list those run as a bitmap heap scan, and under crawler
        // concurrency the slow reads drained the portal's Financial pool (#1262).
        // Mirrors the per-stock covering index above so the rollups are
        // index-only scans. EF merges this with the entity's
        // `[Index(InstitutionalHolderId, ReportDate)]` attribute into one btree.
        //
        // FilingDate rides along too so the per-holder latest-filing-date probe
        // (`SELECT max(FilingDate) WHERE InstitutionalHolderId = @h AND ReportDate
        // = @d`) on the institution-profile / valuation path runs index-only. Without
        // it Postgres had no index that could seek that holder+quarter and read
        // FilingDate, so it fell back to a backward scan of the FilingDate index that
        // filtered out millions of rows before finding the match and hit the 30s
        // command timeout — a hard 500 on /institutions/{id} and
        // /stocks/{ticker}/holders/{cik} (#3605).
        //
        // FilingType rides along so the 13F-only per-holder rollups (Only13F():
        // quarterly TotalValue/PositionCount trend, distinct report dates) stay
        // index-only. FilingType is in no holder-leading index, so its filter
        // forced a heap fetch for every index row — ~5s and 100k+ buffer reads
        // per trend query for a mega-filer, thousands of times a day.
        builder
            .Entity<InstitutionalHolding>()
            .HasIndex(h => new { h.InstitutionalHolderId, h.ReportDate })
            .IncludeProperties(h => new
            {
                h.EquityIssuerId,
                h.Value,
                h.Shares,
                h.FilingDate,
                h.FilingType,
                // The holder's common-share total (a position page's portfolio-weight denominator)
                // sums Value where OptionType is null; it ran per request on every position page.
                h.OptionType,
                // The fund-scoring history read projects ListedTicker; without it every row of a
                // filer's history was fetched from the heap, the worker's heaviest statement.
                h.ListedTicker,
            });

        // Covering index for the per-stock 13F ranking pages (Most-Held Stocks,
        // Last-Quarter Movers): WHERE ReportDate = <quarter> GROUP BY CommonStockId
        // with COUNT(DISTINCT InstitutionalHolderId) and SUM(Shares)/SUM(Value).
        // Leading with ReportDate lets the quarter filter seek; rows then arrive
        // ordered by (CommonStockId, InstitutionalHolderId) so the grouped
        // aggregate + distinct count run as an index-only scan with no sort. The
        // per-stock covering index above leads with CommonStockId and so can't
        // serve this ReportDate-first ranking scan over the whole quarter.
        builder
            .Entity<InstitutionalHolding>()
            .HasIndex(h => new
            {
                h.ReportDate,
                h.EquityIssuerId,
                h.InstitutionalHolderId,
            })
            .IncludeProperties(h => new { h.Shares, h.Value });

        // Serves the per-holder 13F ranking pages, every quarter-slice read of the snapshot
        // rebuild (ReportDate = <quarter>[ OR <prior>] AND FilingType = 13F) and the
        // holder-intelligence rebuild's filer-batch loads and aggregate benchmark as one
        // contiguous index-only range, instead of skip-scanning a holder- or stock-leading index or
        // fetching each heap tuple for AccessionNumber or the share, option and value-state columns.
        builder
            .Entity<InstitutionalHolding>()
            .HasIndex(h => new
            {
                h.ReportDate,
                h.InstitutionalHolderId,
                h.EquityIssuerId,
            })
            .HasDatabaseName("IX_InstitutionalHolding_QuarterSlice")
            .IncludeProperties(h => new
            {
                h.Shares,
                h.Value,
                h.FilingType,
                h.FilingDate,
                h.AccessionNumber,
                h.ListedTicker,
                h.ShareType,
                h.OptionType,
                h.FiledValue,
                h.ValuePending,
                h.ValueUnavailable,
            })
            .IsCreatedConcurrently();

        // Partial index for the repricing lane — in steady state ~0% of rows are
        // pending, so a full btree wastes space; without any index the lane's
        // "WHERE ValuePending" distinct-pair scan walks all ~33M rows and can
        // outlive the command timeout. Columns match the lane's pair identity
        // (CommonStockId, ListedTicker, ReportDate) — deliberately NOT the bare
        // (CommonStockId, ReportDate) tuple, which would collide with (and
        // silently replace) the covering index above. The [Index] attribute
        // cannot express the HasFilter predicate (same trade-off as
        // AumQuarterlySnapshot.DirtyAt).
        builder
            .Entity<InstitutionalHolding>()
            .HasIndex(h => new
            {
                h.EquityIssuerId,
                h.ListedTicker,
                h.ReportDate,
            })
            .HasDatabaseName("IX_InstitutionalHolding_ValuePending_Pairs")
            // The pair scan keeps only share rows; carrying ShareType keeps it index-only across
            // millions of pending rows. ShareType is row identity and never changes, so HOT holds.
            .IncludeProperties(h => h.ShareType)
            .HasFilter("\"ValuePending\"");

        // Worklist for the bounded stuck-zero repair. The table holds tens of millions of
        // historical rows, while only the abandoned zero backlog matches this predicate.
        // Leading with Id satisfies ORDER BY Id + LIMIT without scanning and heap-filtering the
        // primary key. Entries disappear as the repair publishes FiledValue, so the index
        // converges toward an empty steady state instead of indexing the holdings corpus.
        builder
            .Entity<InstitutionalHolding>()
            .HasIndex(h => h.Id)
            .HasDatabaseName("IX_InstitutionalHolding_StuckZeroRepair")
            .HasFilter(
                "\"Value\" = 0 AND NOT \"ValuePending\" AND NOT \"ValueUnavailable\" "
                    + "AND \"FiledValue\" IS NOT NULL AND \"FiledValue\" > 0"
            )
            .IsCreatedConcurrently();

        // Worklist for the implausible-derivation reset, spelled exactly as EF renders the phase
        // query because Postgres serves a partial index only when it can prove the query's WHERE
        // implies the index's, node for node. The model name keeps a second index on Id from
        // renaming the stuck-zero one.
        builder
            .Entity<InstitutionalHolding>()
            .HasIndex(h => h.Id, "IX_InstitutionalHolding_ImplausibleDerivationRepair")
            .HasDatabaseName("IX_InstitutionalHolding_ImplausibleDerivationRepair")
            .HasFilter(
                "NOT \"ValuePending\" AND \"ShareType\" = 0 AND \"ValueSource\" <> 1 "
                    + "AND \"Shares\" > 0 AND \"Value\"::numeric > 1000000.0 * \"Shares\"::numeric"
            )
            .IsCreatedConcurrently();

        // Worklist for the filed-publish revise phase: Filed rows are under 1% of the corpus, and
        // without it every page sequentially scanned the whole table to find them. The retry stamp
        // stays out of every holdings index so the lane's daily retry updates remain HOT; the phase
        // filters stamped rows itself.
        builder
            .Entity<InstitutionalHolding>()
            .HasIndex(h => h.Id, "IX_InstitutionalHolding_FiledReviseRepair")
            .HasDatabaseName("IX_InstitutionalHolding_FiledReviseRepair")
            .HasFilter(
                "NOT \"ValuePending\" AND \"ShareType\" = 0 AND NOT \"ValueUnavailable\" "
                    + "AND \"ValueSource\" = 1 "
                    + "AND \"FiledValue\" IS NOT NULL AND \"FiledValue\" > 0 "
                    + "AND \"Value\" = \"FiledValue\" AND \"Shares\" > 0"
            )
            .IsCreatedConcurrently();

        // Worklist for the unmarked-zero stamp: abandoned zeros with no filed figure to publish,
        // the complement of the stuck-zero predicate on FiledValue; ValueRetryCount stays out for
        // the same reason as above.
        builder
            .Entity<InstitutionalHolding>()
            .HasIndex(h => h.Id, "IX_InstitutionalHolding_UnmarkedZeroRepair")
            .HasDatabaseName("IX_InstitutionalHolding_UnmarkedZeroRepair")
            .HasFilter(
                "\"Value\" = 0 AND NOT \"ValuePending\" AND NOT \"ValueUnavailable\" "
                    + "AND (\"FiledValue\" IS NULL OR \"FiledValue\" <= 0)"
            )
            .IsCreatedConcurrently();

        // Candidate index for the impossible-position scan: common-share rows still carrying a
        // value, keyed by issuer then share count, only above the scan's floor so it holds the
        // largest positions rather than the corpus. ImpossiblePositionRepairService.CandidateSharesFloor
        // pins the literal, and every batch at or above it filters on exactly these clauses.
        builder
            .Entity<InstitutionalHolding>()
            .HasIndex(
                h => new { h.EquityIssuerId, h.Shares },
                "IX_InstitutionalHolding_ImpossiblePositionRepair"
            )
            .HasDatabaseName("IX_InstitutionalHolding_ImpossiblePositionRepair")
            .HasFilter("\"ShareType\" = 0 AND NOT \"ValueUnavailable\" AND \"Shares\" > 1000000")
            .IsCreatedConcurrently();

        builder.Entity<UnmappedCusip>();
        builder.Entity<FilingOtherManager>();
        builder.Entity<Form13FNotice>();
        builder.Entity<Form13FNoticeReporter>();
        builder.Entity<Form13FNoticeDataSet>();
        builder.Entity<Form13FConfidentialFiling>();
        builder.Entity<Form13FSubmission>();
        builder.Entity<ProcessedDataSet>();
        builder.Entity<ProcessedDataSetAccession>();
        builder.Entity<HoldingsCusipRescan>();
        builder.Entity<HoldingsRescanFiling>();
        // No date stands for every quarter, so it is one key value like any other.
        builder
            .Entity<CusipArchiveRead>()
            .HasIndex(row => new { row.Cusip, row.ReportDate })
            .IsUnique()
            .AreNullsDistinct(false);
        builder.Entity<CusipArchiveFiling>();
        builder.Entity<ProcessedFiling>();
        builder.Entity<HoldingsImportFailure>();
        builder.Entity<HoldingsReplayBatch>();
        builder.Entity<HoldingLabelConvergenceState>();
        builder.Entity<HolderListChange>();
        builder.Entity<InstitutionalFiling>();
        builder.Entity<RealtimeSweepState>();
        builder.Entity<BeneficialOwnershipFiling>();
        builder.Entity<HolderClassificationEvidence>();
        builder.Entity<InstitutionalHolderProfile>();
        builder.Entity<HolderSuccession>();
        builder.Entity<HolderLinkEvidence>();
        builder.Entity<HolderRollup>();
        builder.Entity<FundSeriesHolderLink>();
        builder.Entity<BeneficialOwnershipReportingPerson>();
        builder.Entity<FundScore>();
        builder.Entity<FundScoreAttempt>();

        // Holder-intelligence engine: per-quarter drain state, per-holder metrics and the
        // presence bitmask tenure reads, unique per exact listing with a null primary.
        builder.Entity<HolderIntelligenceQuarterState>();
        builder.Entity<HolderQuarterlyMetrics>();
        // The compared predecessor is provenance; removing that filer must never delete metrics.
        builder
            .Entity<HolderQuarterlyMetrics>()
            .HasOne<InstitutionalHolder>()
            .WithMany()
            .HasForeignKey(metrics => metrics.ComparedHolderId)
            .OnDelete(DeleteBehavior.SetNull);
        builder.Entity<HolderQuarterlyBenchmarkActiveShare>();
        // A sector change in the taxonomy must never silently delete published flows.
        builder
            .Entity<HolderQuarterlySectorFlow>()
            .HasOne<Sector>()
            .WithMany()
            .HasForeignKey(flow => flow.SectorId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .Entity<HolderQuarterlySectorFlow>()
            .HasIndex(flow => new
            {
                flow.InstitutionalHolderId,
                flow.ReportDate,
                flow.SectorGroup,
                flow.SectorId,
            })
            .IsUnique()
            .AreNullsDistinct(false);
        builder
            .Entity<HolderStockPresence>()
            .HasIndex(p => new
            {
                p.InstitutionalHolderId,
                p.EquityIssuerId,
                p.ListedTicker,
            })
            .IsUnique()
            .AreNullsDistinct(false);
        builder
            .Entity<HolderPositionCostBasis>()
            .HasIndex(p => new
            {
                p.InstitutionalHolderId,
                p.EquityIssuerId,
                p.ListedTicker,
            })
            .IsUnique()
            .AreNullsDistinct(false);
        builder
            .Entity<StockQuarterlyHolderSignals>()
            .HasIndex(s => new
            {
                s.EquityIssuerId,
                s.ListedTicker,
                s.ReportDate,
            })
            .IsUnique()
            .AreNullsDistinct(false);
        builder
            .Entity<StockQuarterlyHolderOverlap>()
            .HasIndex(o => new
            {
                o.EquityIssuerId,
                o.ListedTicker,
                o.ReportDate,
                o.PeerEquityIssuerId,
                o.PeerListedTicker,
            })
            .IsUnique()
            .AreNullsDistinct(false);

        // One row per ranked security and lane; the null listing is the issuer's other lines.
        builder
            .Entity<StockQuarterlyRankingActivity>()
            .HasIndex(row => new
            {
                row.EquityIssuerId,
                row.ReportDate,
                row.IsCombined,
                row.EquityListingId,
            })
            .IsUnique()
            .AreNullsDistinct(false);

        // Registered-fund ownership by N-CEN fund type, published per closed quarter by its own
        // drain; unique per exact listing with a null primary, and a retired issuer keeps its rows.
        builder.Entity<FundOwnershipQuarterState>();
        builder
            .Entity<StockQuarterlyFundOwnership>()
            .HasOne<EquityIssuer>()
            .WithMany()
            .HasForeignKey(row => row.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .Entity<StockQuarterlyFundOwnership>()
            .HasIndex(row => new
            {
                row.EquityIssuerId,
                row.ListedTicker,
                row.ReportDate,
                row.Bucket,
            })
            .IsUnique()
            .AreNullsDistinct(false);
        builder
            .Entity<HolderStockAdvisedFundShares>()
            .HasOne<EquityIssuer>()
            .WithMany()
            .HasForeignKey(row => row.EquityIssuerId)
            .OnDelete(DeleteBehavior.Restrict);
        builder
            .Entity<HolderStockAdvisedFundShares>()
            .HasIndex(row => new
            {
                row.InstitutionalHolderId,
                row.EquityIssuerId,
                row.ListedTicker,
                row.ReportDate,
            })
            .IsUnique()
            .AreNullsDistinct(false);

        // Audit trail for on-demand 13F reconciliation runs; its CreationTime and
        // InstitutionalHolderId indexes are declared as attributes on the entity.
        builder.Entity<HoldingsReconciliationLog>();
        builder.Entity<HoldingsCorrectionEvidence>();

        // StockQuarterlyActivity carries its composite (CommonStockId, ReportDate)
        // key and ReportDate index as attributes on the entity; no Fluent config
        // is needed beyond registering it.
        builder.Entity<StockQuarterlyActivity>();
        builder.Entity<Stock13FQuarterSummary>();

        // Combined-lane twin for the open filing window (carry-forward view); same
        // attribute-declared composite key and index. See the entity for why it is
        // a separate table rather than a lane column.
        builder.Entity<StockQuarterlyActivityCombined>();

        // Exact listing-series share breakdown shared by the closed and combined snapshots.
        // Its attribute-declared key includes IsCombined so both generations can coexist.
        builder.Entity<StockQuarterlyListingActivity>();

        // HolderQuarterlySnapshot likewise declares its composite
        // (InstitutionalHolderId, ReportDate) key and ReportDate index as
        // attributes.
        builder.Entity<HolderQuarterlySnapshot>();

        // AumQuarterlySnapshot uses ReportDate as the primary key. The [Key]
        // attribute can't be paired with [DatabaseGenerated(None)] without EF
        // also treating it as identity-by-convention on integral types, but the
        // intent is identical here — DateOnly key, caller-supplied. Configured
        // via Fluent API to keep the entity declaration attribute-only.
        builder.Entity<AumQuarterlySnapshot>().HasKey(s => s.ReportDate);

        // Partial index on DirtyAt — in steady state ~99% of rows have
        // DirtyAt = NULL, so a full btree wastes space and slows the drain
        // worker's "WHERE DirtyAt IS NOT NULL AND DirtyAt < cutoff" scan.
        // The [Index] attribute cannot express the HasFilter predicate, so
        // this overrides the attribute-declared index in AumQuarterlySnapshot.
        builder
            .Entity<AumQuarterlySnapshot>()
            .HasIndex(s => s.DirtyAt)
            .HasFilter("\"DirtyAt\" IS NOT NULL");

        // SectorQuarterlySnapshot uses a composite (ReportDate, SectorId) key,
        // which the [Key] attribute cannot express. Reads on /holdings/trends
        // scan the whole table ordered by ReportDate, then SectorName — the
        // composite key already covers the ordering by date, so no further
        // index is needed.
        builder
            .Entity<SectorQuarterlySnapshot>()
            .HasKey(s => new { s.ReportDate, s.SectorId });
    }
}

using System.Security.Cryptography;
using System.Text.Json;
using Equibles.CommonStocks.Data.Models;
using Equibles.Core.AutoWiring;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

// Resolves a stock's common shares outstanding from the authoritative SEC cover-page tag
// (dei:EntityCommonStockSharesOutstanding) the financial-facts importer already ingests, rather
// than the per-share-class figure a price feed returns (which understates multi-class issuers ~2x and
// lags corporate actions like reverse splits). A single-class issuer reports a consolidated fact,
// read by GetReportedSharesOutstanding, giving the current entity total (#3575). A multi-class
// issuer reports the count only per share class (dimensional facts on a class-of-stock axis,
// no consolidated fact), so GetSummedPerClassSharesOutstanding sums those classes into the entity
// total (#2503).
[Service(ServiceLifetime.Scoped, typeof(ISharesOutstandingProvider))]
public class SharesOutstandingProvider : ISharesOutstandingProvider
{
    private const string SharesUnit = "shares";

    // XBRL axes that mark a per-share-class cover-page count (e.g. Class A vs Class C) as opposed
    // to the consolidated total. Multi-class issuers report dei:EntityCommonStockSharesOutstanding
    // dimensioned on one of these axes and carry no consolidated fact, so the entity total is the
    // sum across the axis members. Domestic filers use the us-gaap statement axis; IFRS filers
    // (20-F) report the same semantic on the ifrs-full share-capital axes — without them a
    // multi-class IFRS filer's per-class counts are invisible and a stale consolidated fact wins.
    internal static readonly string[] ClassOfStockAxes =
    [
        "us-gaap:StatementClassOfStockAxis",
        "ifrs-full:ClassesOfShareCapitalAxis",
        "ifrs-full:ClassesOfOrdinarySharesAxis",
    ];

    // A cover-page count this many times smaller than BOTH the issuer's recent cover-page history
    // and the same filing's balance-sheet count is treated as a filing artifact (see
    // TryResolveCollapseCorrection). Observed artifacts are 10x-1000x off (a dropped digit or a
    // thousands-scaled entry). A genuine reduction this large in one filing window (a reverse
    // split, going private) resolves safely either way: a balance sheet stated on the new share
    // basis agrees with the reduced cover page and the count is kept, while a contradicted one
    // is replaced by the balance-sheet count that contradicted it.
    private const decimal CoverPageCollapseFactor = 5m;

    // Members left out of the balance-sheet per-class sum: treasury shares, the ADS listing, and
    // the common-stock member. On the balance sheet that member is a roll-up that rarely equals the
    // classes beside it to the share, so the equality test of ShareClassTotal, which cover-page
    // counts pass, cannot tell it from a class there.
    internal static readonly string[] NonClassMembers =
    [
        ShareClassTotal.CommonStockMember,
        .. ShareClassTotal.ExcludedMembers,
    ];

    // How far back the collapse check's history anchor looks. The anchor asks whether the issuer
    // was RECENTLY much bigger, and it must survive the artifact being repeated (Air Lease filed
    // 200 on two consecutive cover pages, so "the previous fact" was the artifact itself) — hence
    // the maximum over a window rather than the single most recent fact. Two years spans an
    // annual filer with a missed year while keeping some ancient mis-scaled fact from posing as
    // recent history.
    private const int CollapseHistoryWindowDays = 730;

    private readonly FinancialFactRepository _financialFactRepository;
    private readonly FinancialConceptRepository _financialConceptRepository;
    private readonly StockSplitRepository _stockSplitRepository;
    private readonly TimeProvider _timeProvider;

    public SharesOutstandingProvider(
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        StockSplitRepository stockSplitRepository,
        TimeProvider timeProvider = null
    )
    {
        _financialFactRepository = financialFactRepository;
        _financialConceptRepository = financialConceptRepository;
        _stockSplitRepository = stockSplitRepository;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The UTC day this provider uses to decide which stock splits are effective.</summary>
    public DateOnly CurrentUtcDay() => DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);

    // The current entity share count together with the filing that stated it. AsOf is the
    // instant the count was stated for (the fact's PeriodEnd), which trails the filed date —
    // a 10-Q cover states "shares outstanding as of <a few days before filing>".
    private sealed record SharesFact(
        long Shares,
        DateOnly AsOf,
        DateOnly Filed,
        DocumentType Form,
        string AccessionNumber
    );

    /// <summary>
    /// A compact fingerprint of the inputs to the ownership share count and share-class test.
    /// The caller adds the issuer listing graph and effective splits, and computes the count
    /// in the same snapshot. The scope includes fallback and historical evidence for a correction,
    /// the facts' filing dates and report periods, and the dimensions used to decide share class.
    /// </summary>
    public async Task<string> ReadOwnershipInputsVersion(
        EquityIssuer stock,
        CancellationToken cancellationToken
    )
    {
        var concepts = ShareConcepts();
        var members = _financialFactRepository.GetDimensionMembers();
        var facts = await _financialFactRepository
            .GetByIssuerId(stock.Id)
            .Where(fact => fact.Unit == SharesUnit)
            .Join(
                concepts,
                fact => fact.FinancialConceptId,
                concept => concept.Id,
                (fact, concept) =>
                    new
                    {
                        Fact = fact,
                        concept.Taxonomy,
                        concept.Tag,
                    }
            )
            .OrderBy(row => row.Fact.Id)
            .AsSingleQuery()
            .Select(row => new
            {
                row.Fact.Id,
                row.Fact.FinancialConceptId,
                row.Taxonomy,
                row.Tag,
                row.Fact.Value,
                row.Fact.FiledDate,
                row.Fact.PeriodEnd,
                row.Fact.Form,
                row.Fact.AccessionNumber,
                row.Fact.DimensionsKey,
                ReportingFor = row.Fact.Document == null
                    ? (DateOnly?)null
                    : row.Fact.Document.ReportingForDate,
                FilingForm = row.Fact.Document == null ? null : row.Fact.Document.DocumentType,
                Members = members
                    .Where(member => member.DimensionSetKey == row.Fact.DimensionsKey)
                    .OrderBy(member => member.Axis)
                    .ThenBy(member => member.Member)
                    .Select(member => new { member.Axis, member.Member })
                    .ToList(),
            })
            .ToListAsync(cancellationToken);
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(facts)));
    }

    // The shares on the most-recently-filed consolidated cover-page fact, or null when the issuer
    // has none on record (e.g. a multi-class filer that reports the count only per share class).
    public async Task<long?> GetReportedSharesOutstanding(
        EquityIssuer stock,
        CancellationToken cancellationToken = default
    ) =>
        (
            await GetLatestConsolidated(
                stock,
                await ResolveConceptIds(cancellationToken),
                cancellationToken
            )
        )?.Shares;

    // The entity-wide share count for a multi-class issuer, summed across its share classes from
    // the latest filing's per-class cover-page facts, or null when the issuer reports no per-class
    // count on a class-of-stock axis (a single-class filer's consolidated fact is read by
    // GetReportedSharesOutstanding instead). Sourced straight from the issuer's per-class cover-page
    // tags — no heuristic, no MarketCap / Price shortcut.
    public async Task<long?> GetSummedPerClassSharesOutstanding(
        EquityIssuer stock,
        CancellationToken cancellationToken = default
    ) =>
        (
            await GetLatestPerClass(
                stock,
                await ResolveConceptIds(cancellationToken),
                cancellationToken
            )
        )?.Shares;

    // The issuer's current entity total. The authoritative source is the dei:EntityCommonStock
    // SharesOutstanding COVER-PAGE figure: the latest consolidated cover-page fact, or — for a
    // multi-class issuer that reports the count only per share class — the sum across those classes.
    // The us-gaap:CommonStockSharesOutstanding BALANCE-SHEET tag the shares-outstanding alias also
    // maps is NOT an entity total: shells and multi-class filers routinely carry a nominal placeholder
    // there (1, 100, 1000 shares) alongside the real per-class cover-page counts, filed the same day.
    // Resolving both tags together let that placeholder win the same-filing tie, pinning
    // SharesOutStanding to 1 and blowing up every ratio built on it (short interest % of shares,
    // market cap, ownership %). So the cover-page (dei) figure is resolved first; the balance-sheet
    // count is used only as a last-resort fallback for an issuer that never reported the dei tag.
    //
    // A dual-class filer (e.g. Mastercard, Visa) can report BOTH a consolidated cover-page fact and
    // per-class ones — its classless series ended years ago when it moved to per-class reporting,
    // leaving a stale consolidated fact alongside current per-class facts — so the figure from the
    // most recent filing wins; a same-filing tie keeps the consolidated total, which is the entity
    // figure directly (#5158).
    //
    // When the latest cover-page count is a filing artifact (see TryResolveCollapseCorrection),
    // the same filing's balance-sheet count — the figure that proved the artifact — is returned in
    // its place, so a repeated artifact cannot pin the stored count to garbage while every other
    // statement in the filing carries the real figure. Null when nothing is on record.
    public async Task<long?> GetCurrentSharesOutstanding(
        EquityIssuer stock,
        CancellationToken cancellationToken = default
    )
    {
        var fact = await ResolveCurrentSharesFact(stock, cancellationToken);
        if (fact == null)
            return null;
        return await RestateToCurrentSplitBasis(stock, fact, cancellationToken);
    }

    public async Task<long?> GetCorroboratedSharesOutstanding(
        EquityIssuer stock,
        CancellationToken cancellationToken = default
    )
    {
        var fact = await ResolveCurrentSharesFact(stock, cancellationToken);
        if (fact == null)
            return null;

        // Two statements are needed. An issuer that never filed the cover-page tag resolves to
        // its balance-sheet count, which would only agree with itself.
        var coverPageConceptIds = await ResolveConceptIds(cancellationToken, FactTaxonomy.Dei);
        var statedOnCoverPage = await _financialFactRepository
            .GetByIssuerId(stock.Id)
            .AnyAsync(
                f =>
                    coverPageConceptIds.Contains(f.FinancialConceptId)
                    && f.AccessionNumber == fact.AccessionNumber,
                cancellationToken
            );
        if (!statedOnCoverPage)
            return null;

        var balanceSheet = await GetSameFilingBalanceSheetCount(
            stock,
            fact.AccessionNumber,
            cancellationToken
        );
        if (balanceSheet is not > 0 || balanceSheet > long.MaxValue)
            return null;

        return ShareBasisPlausibility.IsUnitMismatch(fact.Shares, (long)balanceSheet.Value)
            ? null
            : fact.Shares;
    }

    // A cover-page count is stated as-of a date inside its filing window, and the NEXT cover page
    // is typically a quarter away — so a split effective in between leaves this figure on the
    // pre-split basis for months (BYND's 1-for-30 kept every market-cap and ownership surface 30x
    // wrong until its next 10-Q). Restate the count onto today's basis with the captured splits,
    // the same read-time contract every other share-count consumer applies (SplitAdjustment):
    // only splits already effective apply (never an announced future one), and the strict
    // after-AsOf comparison makes the first post-split cover page a natural no-op — no flag to
    // clear, no double application. Scoped to the primary price series (exact primary ticker plus
    // legacy null attribution): the entity total moves with the issuer's common stock, and a
    // split attributed only to a sibling listing must not rescale it. A ratio the issuer's own
    // counts contradict is a price factor, never a count change.
    private async Task<long> RestateToCurrentSplitBasis(
        EquityIssuer stock,
        SharesFact fact,
        CancellationToken cancellationToken
    )
    {
        var today = CurrentUtcDay();
        var splits = await _stockSplitRepository
            .GetEffectiveByStock(stock.Id, today)
            .Where(split =>
                split.PriceSeriesTicker == null
                || split.PriceSeriesTicker == stock.Presentation.Listing.Ticker
            )
            .Where(split =>
                split.ShareCountEvidence == null
                || split.ShareCountEvidence != StockSplitShareCountEvidence.Contradicted
            )
            .ToListAsync(cancellationToken);

        var factor = SplitAdjustment.ShareCountFactor(fact.AsOf, splits);
        // Defensive: a corrupt split row (zero/negative numerator) zeroes the factor, and a zeroed
        // count is a worse answer than the stale one — leave the count as filed, like every other
        // non-positive-factor fallback in the split-adjustment family.
        return factor <= 0m ? fact.Shares : SplitAdjustment.AdjustShareCount(fact.Shares, factor);
    }

    // Foreign annual forms protect listed ADR counts from issuer ordinary-share counts.
    // Preserve cover-page priority independently of whether a count's date is usable.
    // Filing form remains identity evidence even when its numerical count has a bad date.
    public async Task<bool> IsForeignPrivateIssuer(
        EquityIssuer stock,
        CancellationToken cancellationToken = default
    )
    {
        var conceptIds = await ResolveConceptIds(cancellationToken, FactTaxonomy.Dei);
        var form = await GetLatestShareForm(stock, conceptIds, cancellationToken);
        if (form == null)
        {
            conceptIds = await ResolveConceptIds(cancellationToken);
            form = await GetLatestShareForm(stock, conceptIds, cancellationToken);
        }
        return form == DocumentType.TwentyF
            || form == DocumentType.TwentyFa
            || form == DocumentType.FortyF
            || form == DocumentType.FortyFa;
    }

    private async Task<DocumentType> GetLatestShareForm(
        EquityIssuer stock,
        IReadOnlyCollection<Guid> conceptIds,
        CancellationToken cancellationToken
    )
    {
        var members = _financialFactRepository.GetDimensionMembers();
        return await _financialFactRepository
            .GetByIssuerId(stock.Id)
            .Where(f => conceptIds.Contains(f.FinancialConceptId) && f.Unit == SharesUnit)
            .Where(f =>
                f.DimensionsKey == ""
                || (
                    members.Count(d => d.DimensionSetKey == f.DimensionsKey) == 1
                    && members.Any(d =>
                        d.DimensionSetKey == f.DimensionsKey && ClassOfStockAxes.Contains(d.Axis)
                    )
                )
            )
            .OrderByDescending(f => f.FiledDate)
            .ThenBy(f => f.DimensionsKey != "")
            .ThenByDescending(f => f.PeriodEnd)
            .Select(f => f.Form)
            .FirstOrDefaultAsync(cancellationToken);
    }

    // Memoize the selected numerical evidence for this scoped instance's lifetime.
    private readonly Dictionary<Guid, SharesFact> _currentFactByStock = [];

    private async Task<SharesFact> ResolveCurrentSharesFact(
        EquityIssuer stock,
        CancellationToken cancellationToken
    )
    {
        if (_currentFactByStock.TryGetValue(stock.Id, out var cached))
            return cached;

        var resolved = await ResolveCurrentSharesFactUncached(stock, cancellationToken);
        _currentFactByStock[stock.Id] = resolved;
        return resolved;
    }

    private async Task<SharesFact> ResolveCurrentSharesFactUncached(
        EquityIssuer stock,
        CancellationToken cancellationToken
    )
    {
        var coverPageConceptIds = await ResolveConceptIds(cancellationToken, FactTaxonomy.Dei);
        var consolidated = await GetLatestConsolidated(
            stock,
            coverPageConceptIds,
            cancellationToken
        );
        var perClass = await GetLatestPerClass(stock, coverPageConceptIds, cancellationToken);

        // The more-recently-filed figure wins; a same-filing tie keeps the consolidated total,
        // which is the entity figure directly (#5158).
        if (perClass != null && (consolidated == null || perClass.Filed > consolidated.Filed))
            return perClass;

        if (consolidated != null)
        {
            var collapse = await EvaluateCoverPageCollapse(
                stock,
                consolidated,
                coverPageConceptIds,
                cancellationToken
            );
            // Not collapsed → the cover page stands. Collapsed with a grounded correction → the
            // correction. Collapsed without one → abstain, so the caller's fallback source (the
            // price feed's listed-security count) stands and nothing propagates a contested figure.
            return collapse.Collapsed ? collapse.Correction : consolidated;
        }

        // No dei cover-page fact on record — fall back to the balance-sheet consolidated count,
        // the best available for an issuer that never reported the authoritative cover-page tag.
        var fallbackConceptIds = await ResolveConceptIds(cancellationToken);
        return await GetLatestConsolidated(stock, fallbackConceptIds, cancellationToken);
    }

    // Whether the latest consolidated cover-page count is a collapse artifact, and — separately —
    // whether the evidence is strong enough to state the corrected figure. NotCollapsed keeps the
    // cover page; Collapsed with a null Correction abstains (the pre-existing behavior, so the
    // price feed's listed-security count stands); Collapsed with a Correction returns it.
    private sealed record CollapseOutcome(bool Collapsed, SharesFact Correction)
    {
        public static readonly CollapseOutcome NotCollapsed = new(false, null);
        public static readonly CollapseOutcome Abstain = new(true, null);
    }

    // A cover-page count is COLLAPSED when contradicted by BOTH of the filer's own other
    // statements of the same measure: the issuer's recent cover-page history and the same filing's
    // us-gaap balance-sheet count, each at least CoverPageCollapseFactor times larger. Real
    // filings show this shape when the filer drops a digit or types the count in thousands
    // (observed: 36,710 vs 36.4M; 161,489 vs 17.0M; 8,294,933 vs 82.9M; Air Lease's flat 200 vs
    // 112.4M). Requiring both anchors keeps the check conservative: a genuinely tiny issuer (a
    // wholly-owned subsidiary with 1 share) has a tiny history, so it never fires. The history
    // anchor is the MAXIMUM over a recent window, not the single previous fact — AL filed the
    // artifact on two consecutive cover pages, so "the previous fact" was the artifact itself and
    // a most-recent-prior check could never fire again.
    //
    // A collapse is CORRECTED — the balance-sheet count returned as the answer instead of
    // abstaining — only when the evidence is overdetermined, because a wrong correction is a write
    // where abstention wrote nothing:
    //
    //   - the two corroborators must AGREE with each other as same-unit statements (within the
    //     collapse factor). That grounds the correction in two independent agreeing figures — and
    //     kills the trap where a nominal balance-sheet placeholder (1/100/1000 shares) happens to
    //     clear a threshold computed from a count that is itself garbage-small;
    //   - the cover page must sit beyond MaxPlausibleSameUnitRatio of the correction — too far off
    //     to be a statement of the same unit at all (a flat placeholder, a thousands-scaled
    //     entry). Inside that ratio the cover page could be the one honest figure in the filing —
    //     Reliability Inc's cover page says a correct 46.7M while its history AND classless
    //     balance-sheet fact both carry the same 300M mis-tag (the authorized count): 6.4x apart,
    //     two agreeing statements, and both wrong. In that band the collapse stands but the
    //     correction abstains, exactly as the check behaved before corrections existed.
    //
    // Abstention is not free — an issuer the price feed carries no share base for keeps its
    // garbage until the filer corrects itself — which is why the overdetermined cases correct
    // rather than abstain. AL clears both bars (history 112.0M vs balance sheet 112.4M, cover page
    // 562,000x away); RLBY clears neither.
    private async Task<CollapseOutcome> EvaluateCoverPageCollapse(
        EquityIssuer stock,
        SharesFact latest,
        IReadOnlyCollection<Guid> coverPageConceptIds,
        CancellationToken cancellationToken
    )
    {
        var collapseThreshold = latest.Shares * CoverPageCollapseFactor;
        var historyWindowStart = latest.Filed.AddDays(-CollapseHistoryWindowDays);

        var priorCoverPageMax = await _financialFactRepository
            .GetConsolidatedByIssuerId(stock.Id)
            .Where(f =>
                coverPageConceptIds.Contains(f.FinancialConceptId)
                && f.Unit == SharesUnit
                && f.FiledDate < latest.Filed
                && f.FiledDate >= historyWindowStart
                && f.Value > 0
            )
            .MaxAsync(f => (decimal?)f.Value, cancellationToken);
        if (priorCoverPageMax == null || priorCoverPageMax < collapseThreshold)
            return CollapseOutcome.NotCollapsed;

        var sameFilingBalanceSheet = await GetSameFilingBalanceSheetCount(
            stock,
            latest.AccessionNumber,
            cancellationToken
        );
        if (sameFilingBalanceSheet == null || sameFilingBalanceSheet < collapseThreshold)
            return CollapseOutcome.NotCollapsed;

        // Corroborator agreement: history and balance sheet must be same-unit statements of the
        // same figure, or the correction has no ground to stand on.
        var larger = Math.Max(priorCoverPageMax.Value, sameFilingBalanceSheet.Value);
        var smaller = Math.Min(priorCoverPageMax.Value, sameFilingBalanceSheet.Value);
        if (larger > smaller * CoverPageCollapseFactor)
            return CollapseOutcome.Abstain;

        // The cover page must be beyond any same-unit reading of the correction. A zero-valued
        // cover-page fact (no count at all) is trivially beyond it — without the explicit branch
        // the threshold arithmetic above degenerates to zero and admits anything.
        var beyondSameUnit =
            latest.Shares <= 0
            || sameFilingBalanceSheet
                >= latest.Shares * (decimal)ShareBasisPlausibility.MaxPlausibleSameUnitRatio;
        if (!beyondSameUnit)
            return CollapseOutcome.Abstain;

        // Same range-check as every other decimal->long cast here; an unrepresentable count
        // degrades to abstention rather than a throw.
        return sameFilingBalanceSheet <= long.MaxValue
            ? new CollapseOutcome(
                true,
                new SharesFact(
                    (long)sameFilingBalanceSheet.Value,
                    latest.AsOf,
                    latest.Filed,
                    latest.Form,
                    latest.AccessionNumber
                )
            )
            : CollapseOutcome.Abstain;
    }

    // The filing's own balance-sheet share count at its most recent as-of date: the consolidated
    // (classless) fact when the filer states one, otherwise the sum of its single-dimension
    // per-class facts on a class-of-stock axis — mirroring the consolidated-then-per-class shape
    // of the cover-page resolution, because filers split the balance-sheet count the same way (Air
    // Lease states it only on us-gaap:StatementClassOfStockAxis, so a consolidated-only read is
    // blind to its real figure). Same-accession so a later filing can never masquerade as the
    // corroborating anchor. Null when the filing states no balance-sheet count at all.
    private async Task<decimal?> GetSameFilingBalanceSheetCount(
        EquityIssuer stock,
        string accessionNumber,
        CancellationToken cancellationToken
    )
    {
        var balanceSheetConceptIds = await ResolveConceptIds(
            cancellationToken,
            FactTaxonomy.UsGaap
        );
        if (balanceSheetConceptIds.Count == 0)
            return null;

        var consolidated = await _financialFactRepository
            .GetConsolidatedByIssuerId(stock.Id)
            .Where(f =>
                balanceSheetConceptIds.Contains(f.FinancialConceptId)
                && f.Unit == SharesUnit
                && f.AccessionNumber == accessionNumber
                && f.Value > 0
            )
            .OrderByDescending(f => f.PeriodEnd)
            .Select(f => (decimal?)f.Value)
            .FirstOrDefaultAsync(cancellationToken);
        if (consolidated != null)
            return consolidated;

        // Per-class facts, pinned the way GetLatestPerClass pins the cover-page sum: one axis and
        // one as-of date within the accession, grouped by class member so a restated row never
        // double-counts a class. Zero-valued members (a class with nothing outstanding) are kept —
        // they simply add nothing — while a negative row is excluded rather than silently
        // subtracted. Members that are not a share class by taxonomy definition are excluded too:
        // filers put the consolidated roll-up, treasury shares, and the ADS listing on the same
        // axis, and summing any of those with the real classes double-counts or mixes units.
        var members = _financialFactRepository.GetDimensionMembers();
        var perClassFacts = await _financialFactRepository
            .GetByIssuerId(stock.Id)
            .Where(f =>
                balanceSheetConceptIds.Contains(f.FinancialConceptId)
                && f.Unit == SharesUnit
                && f.AccessionNumber == accessionNumber
                && f.Value >= 0
                && members.Count(d => d.DimensionSetKey == f.DimensionsKey) == 1
                && members.Any(d =>
                    d.DimensionSetKey == f.DimensionsKey
                    && ClassOfStockAxes.Contains(d.Axis)
                    && !NonClassMembers.Contains(d.Member)
                )
            )
            .Include(f => f.Document)
            // Ties between same-day filings and repeated class rows resolve to the lowest fact id.
            .OrderBy(f => f.Id)
            .ToListAsync(cancellationToken);
        if (perClassFacts.Count == 0)
            return null;

        var classOf = await ClassMembers(perClassFacts, cancellationToken);
        var latest = LatestDatedClassFact(perClassFacts, classOf);
        if (latest == null)
            return null;

        var total = perClassFacts
            .Where(f =>
                f.PeriodEnd == latest.PeriodEnd
                && classOf[f.DimensionsKey].Axis == classOf[latest.DimensionsKey].Axis
            )
            .GroupBy(f => classOf[f.DimensionsKey].Member)
            .Sum(g => g.First().Value);

        return total > 0 ? total : null;
    }

    // The latest-filed consolidated (classless) cover-page count and the filing it came from, or
    // null when the issuer has no consolidated fact on record or the count is unrepresentable as
    // Int64.
    private async Task<SharesFact> GetLatestConsolidated(
        EquityIssuer stock,
        IReadOnlyCollection<Guid> conceptIds,
        CancellationToken cancellationToken
    )
    {
        if (conceptIds.Count == 0)
            return null;

        // The latest filing wins (FiledDate), then the most recent as-of date within it; the value
        // is a whole share count. FromValue round-trips Form back to the cached DocumentType
        // statics, so reference equality holds after materialization.
        var facts = _financialFactRepository
            .GetConsolidatedByIssuerId(stock.Id)
            .Where(CurrentShareEvidenceDates.Eligible)
            .Where(f => conceptIds.Contains(f.FinancialConceptId) && f.Unit == SharesUnit);
        var match = await Latest(
            facts.OrderByDescending(f => f.FiledDate).ThenByDescending(f => f.PeriodEnd)
        );
        if (match == null)
            return null;
        if (match.IsCoverPage && CurrentShareEvidenceDates.MayRepeatAnOlderCoverPage(match.Form))
            match =
                await Latest(
                    NewerReportCounts(facts, stock, match.PeriodEnd, match.ReportingFor)
                        .OrderByDescending(f => f.PeriodEnd)
                        .ThenByDescending(f => f.FiledDate)
                ) ?? match;

        Task<CountRow> Latest(IQueryable<FinancialFact> ordered) =>
            ordered
                .Select(f => new CountRow(
                    f.Value,
                    f.PeriodEnd,
                    f.FiledDate,
                    f.Form,
                    f.AccessionNumber,
                    f.FinancialConcept.Taxonomy == FactTaxonomy.Dei,
                    f.Document == null ? (DateOnly?)null : f.Document.ReportingForDate
                ))
                .FirstOrDefaultAsync(cancellationToken);

        // A corrupt/typo'd cover-page fact can carry a count that parses but exceeds Int64; the
        // decimal->long cast would throw, crashing the caller. Treat an unrepresentable figure as
        // none on record (null), matching how every other decimal->long cast here is range-checked.
        return match.Value >= long.MinValue && match.Value <= long.MaxValue
            ? new SharesFact(
                (long)match.Value,
                match.PeriodEnd,
                match.FiledDate,
                match.Form,
                match.AccessionNumber
            )
            : null;
    }

    private sealed record CountRow(
        decimal Value,
        DateOnly PeriodEnd,
        DateOnly FiledDate,
        DocumentType Form,
        string AccessionNumber,
        bool IsCoverPage,
        DateOnly? ReportingFor
    );

    // The cover-page counts that replace an amendment's: stated for a later day, by the report of a
    // later period, since an amendment corrects the report of its own period. Sibannac's 10-Q put its
    // 60M authorized shares on the cover beside 17.5M outstanding, so such a count replaces nothing.
    private IQueryable<FinancialFact> NewerReportCounts(
        IQueryable<FinancialFact> counts,
        EquityIssuer stock,
        DateOnly amendedAsOf,
        DateOnly? amendedPeriod
    )
    {
        var sameFiling = _financialFactRepository
            .GetConsolidatedByIssuerId(stock.Id)
            .Where(f => f.FinancialConcept.Taxonomy == FactTaxonomy.UsGaap);
        return counts
            .Where(f =>
                f.FinancialConcept.Taxonomy == FactTaxonomy.Dei && f.PeriodEnd > amendedAsOf
            )
            .Where(f =>
                amendedPeriod == null
                || f.Document == null
                || f.Document.ReportingForDate > amendedPeriod
            )
            .Where(f =>
                !sameFiling.Any(other =>
                    other.AccessionNumber == f.AccessionNumber
                    && other.FinancialConcept.Tag == "CommonStockSharesAuthorized"
                    && other.Value == f.Value
                )
                || sameFiling.Any(other =>
                    other.AccessionNumber == f.AccessionNumber
                    && other.FinancialConcept.Tag == "CommonStockSharesOutstanding"
                    && other.Value == f.Value
                )
            );
    }

    // The entity total summed across the latest filing's per-class cover-page facts and that
    // filing, or null when the issuer reports no per-class count on a class-of-stock axis or the
    // sum is unrepresentable as Int64.
    private async Task<SharesFact> GetLatestPerClass(
        EquityIssuer stock,
        IReadOnlyCollection<Guid> conceptIds,
        CancellationToken cancellationToken
    )
    {
        if (conceptIds.Count == 0)
            return null;

        // Per-share-class cover-page facts only: a single explicit dimension, on a class-of-stock
        // axis. A fact dimensioned otherwise (segment/geography), on several axes, or with none is
        // excluded so only genuine per-class counts are summed.
        var members = _financialFactRepository.GetDimensionMembers();
        var perClassFacts = await _financialFactRepository
            .GetByIssuerId(stock.Id)
            .Where(f =>
                conceptIds.Contains(f.FinancialConceptId)
                && f.Unit == SharesUnit
                && members.Count(d => d.DimensionSetKey == f.DimensionsKey) == 1
                && members.Any(d =>
                    d.DimensionSetKey == f.DimensionsKey
                    && ClassOfStockAxes.Contains(d.Axis)
                    && !ShareClassTotal.ExcludedMembers.Contains(d.Member)
                )
            )
            .Include(f => f.Document)
            // Ties between same-day filings and repeated class rows resolve to the lowest fact id.
            .OrderBy(f => f.Id)
            .ToListAsync(cancellationToken);
        if (perClassFacts.Count == 0)
            return null;
        var classOf = await ClassMembers(perClassFacts, cancellationToken);

        // Sum across share classes from the latest filing only — pinned to that one accession,
        // as-of date and axis (a filer double-tagging the same classes on two axes must not be
        // double-counted), and grouped by class member so a restated row never double-counts a
        // class.
        var latest = LatestDatedClassFact(perClassFacts, classOf);
        if (latest == null)
            return null;

        var total = ShareClassTotal.Of(
            perClassFacts
                .Where(f =>
                    f.AccessionNumber == latest.AccessionNumber
                    && f.PeriodEnd == latest.PeriodEnd
                    && classOf[f.DimensionsKey].Axis == classOf[latest.DimensionsKey].Axis
                )
                .Select(f => (classOf[f.DimensionsKey].Member, f.Value))
        );

        // Same range-check: a corrupt per-class count can push the sum past Int64; degrade to null
        // rather than let the decimal->long cast throw.
        return total > 0 && total <= long.MaxValue
            ? new SharesFact(
                (long)total,
                latest.PeriodEnd,
                latest.FiledDate,
                latest.Form,
                latest.AccessionNumber
            )
            : null;
    }

    // Comparative classes may repeat, but a class stated only at another date cannot
    // silently disappear from the purported entity total.
    private static FinancialFact LatestDatedClassFact(
        IEnumerable<FinancialFact> facts,
        IReadOnlyDictionary<string, (string Axis, string Member)> classOf
    )
    {
        FinancialFact amended = null;
        foreach (
            var filing in facts
                .GroupBy(f => f.AccessionNumber)
                .OrderByDescending(g => g.Max(f => f.FiledDate))
        )
        {
            var latest = filing
                .OrderByDescending(f => f.PeriodEnd)
                .ThenBy(f => Array.IndexOf(ClassOfStockAxes, classOf[f.DimensionsKey].Axis))
                .First();
            if (!CurrentShareEvidenceDates.IsEligible(latest))
                continue;
            var axis = classOf[latest.DimensionsKey].Axis;
            var axisFacts = filing.Where(f => classOf[f.DimensionsKey].Axis == axis);
            var currentMembers = axisFacts
                .Where(f => f.PeriodEnd == latest.PeriodEnd)
                .Select(f => classOf[f.DimensionsKey].Member)
                .ToHashSet(StringComparer.Ordinal);
            if (axisFacts.Any(f => !currentMembers.Contains(classOf[f.DimensionsKey].Member)))
                continue;
            if (
                amended != null
                && (
                    latest.PeriodEnd <= amended.PeriodEnd
                    || latest.Document?.ReportingForDate <= amended.Document?.ReportingForDate
                )
            )
                continue;
            if (!CurrentShareEvidenceDates.MayRepeatAnOlderCoverPage(latest.Form))
                return latest;
            amended = latest;
        }
        return amended;
    }

    // The single (axis, member) pair of each fact's dimension set, by DimensionsKey; callers
    // pass only facts whose set holds exactly one pair.
    private async Task<Dictionary<string, (string Axis, string Member)>> ClassMembers(
        IReadOnlyCollection<FinancialFact> perClassFacts,
        CancellationToken cancellationToken
    )
    {
        var keys = perClassFacts.Select(f => f.DimensionsKey).Distinct().ToArray();
        var rows = await _financialFactRepository
            .GetDimensionMembers()
            .Where(d => keys.Contains(d.DimensionSetKey))
            .Select(d => new
            {
                d.DimensionSetKey,
                d.Axis,
                d.Member,
            })
            .ToListAsync(cancellationToken);
        return rows.ToDictionary(
            row => row.DimensionSetKey,
            row => (row.Axis, row.Member),
            StringComparer.Ordinal
        );
    }

    // The financial-concept ids the "shares-outstanding" alias resolves to, or an empty list when
    // the alias is unmapped or no matching concept has been ingested yet. Pass a taxonomy to narrow
    // to that source: FactTaxonomy.Dei isolates the authoritative EntityCommonStockSharesOutstanding
    // cover-page tag from the us-gaap CommonStockSharesOutstanding balance-sheet tag the alias also
    // maps.
    private Task<List<Guid>> ResolveConceptIds(
        CancellationToken cancellationToken,
        FactTaxonomy? taxonomy = null
    ) => ShareConcepts(taxonomy).Select(concept => concept.Id).ToListAsync(cancellationToken);

    private IQueryable<FinancialConcept> ShareConcepts(FactTaxonomy? taxonomy = null)
    {
        if (!FinancialConceptAliases.TryResolve("shares-outstanding", out var refs))
            return _financialConceptRepository.GetAll().Where(_ => false);

        var selected = taxonomy is { } chosen
            ? refs.Where(reference => reference.Taxonomy == chosen)
            : refs;
        return _financialConceptRepository.GetMatching(
            selected.Select(reference => reference.Taxonomy).Distinct().ToList(),
            selected.Select(reference => reference.Tag).Distinct().ToList()
        );
    }
}

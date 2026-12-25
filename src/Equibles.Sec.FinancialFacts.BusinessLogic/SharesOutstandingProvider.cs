using System.Security.Cryptography;
using System.Text.Json;
using Equibles.CommonStocks.Data.Extensions;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Holdings.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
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

    // How far apart a filing's balance-sheet count and its cover-page count may stand and still be read as one
    // measure, all common stock. The sheet is a few weeks older, so buybacks and grants part them slightly.
    private const decimal SameMeasureTolerance = 0.05m;

    // The same distance where the cover sums share classes and the sheet may leave one out. The smallest class a
    // 2026 sheet omits is 1.3% of its cover's shares, and BlackRock's exchangeable units, at 4.7%, pass the wider one.
    private const decimal ClassSumTolerance = 0.01m;

    private readonly FinancialFactRepository _financialFactRepository;
    private readonly FinancialConceptRepository _financialConceptRepository;
    private readonly StockSplitRepository _stockSplitRepository;
    private readonly TimeProvider _timeProvider;
    private readonly BeneficialOwnershipFilingDetailRepository _beneficialOwnershipFilingRepository;
    private readonly DocumentRepository _documentRepository;
    private readonly EquityIssuerRepository _equityIssuerRepository;

    // Schedule 13D/13G post-closing share-count corroboration and conflict tolerances.
    private const int ClosingEventDateWindowDays = 7;
    private const int ClosingFilingLagWithoutEventDateDays = 6;
    private const int ClosingFilingAfter13DGDays = 14;
    private const int ConflictWindowDays = 14;
    private const double MaxConflictDivergence = 0.01;

    private static readonly HashSet<string> ClosingEventItems = new(StringComparer.Ordinal)
    {
        "2.01",
        "3.02",
        "5.01",
    };

    private static readonly DocumentType[] ForeignAnnualForms =
    [
        DocumentType.TwentyF,
        DocumentType.TwentyFa,
        DocumentType.FortyF,
        DocumentType.FortyFa,
    ];

    public SharesOutstandingProvider(
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        StockSplitRepository stockSplitRepository,
        TimeProvider timeProvider = null,
        BeneficialOwnershipFilingDetailRepository beneficialOwnershipFilingRepository = null,
        DocumentRepository documentRepository = null,
        EquityIssuerRepository equityIssuerRepository = null
    )
    {
        _financialFactRepository = financialFactRepository;
        _financialConceptRepository = financialConceptRepository;
        _stockSplitRepository = stockSplitRepository;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _beneficialOwnershipFilingRepository = beneficialOwnershipFilingRepository;
        _documentRepository = documentRepository;
        _equityIssuerRepository = equityIssuerRepository;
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
        string AccessionNumber,
        SharesOutstandingSourceKind Source = SharesOutstandingSourceKind.PeriodicCover,
        SharesFact SupersededPeriodic = null
    )
    {
        public ShareCountCorrection Correction { get; init; }

        // Set where Shares, the cover page's count, is not to be shown.
        public UnprovenShareCount Unproven { get; init; }

        // The share classes the count sums; none when the filing states the total itself.
        public IReadOnlyCollection<string> Classes { get; init; } = [];
    }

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
        var (version, covers, newest, notCommon) = await ReadShareCountInputsVersion(
            stock,
            cancellationToken
        );
        // A class leaves the count by figures outside the share concepts the version covers.
        if (notCommon.Fingerprint() is { Count: > 0 } leftOut)
            version = Convert.ToHexString(
                SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { version, leftOut }))
            );
        // So do the correction of a cover page and the proof it no longer counts for.
        var findings = await OutsideOwners().Read(newest, cancellationToken);
        if (findings.Count > 0)
            version = Convert.ToHexString(
                SHA256.HashData(
                    JsonSerializer.SerializeToUtf8Bytes(
                        new
                        {
                            version,
                            findings = findings
                                .OrderBy(entry => entry.Key.AsOf)
                                .ThenBy(entry => entry.Key.Report.FiledDate)
                                .Select(entry => entry.Value),
                        }
                    )
                )
            );
        // The weighted averages decide the scale only where a cover page is doubted.
        var scale = await new CoverPageShareScaleReader(
            _financialFactRepository,
            _financialConceptRepository
        ).Read(
            stock.Id,
            covers,
            await LoadEffectiveSplits(stock, CurrentUtcDay(), cancellationToken),
            cancellationToken
        );
        return scale.WeightedAverages.Count == 0
            ? version
            : Convert.ToHexString(
                SHA256.HashData(
                    JsonSerializer.SerializeToUtf8Bytes(
                        new
                        {
                            version,
                            weightedAverages = scale
                                .WeightedAverages.OrderBy(
                                    average => average.AccessionNumber,
                                    StringComparer.Ordinal
                                )
                                .ThenBy(average => average.Shares),
                        }
                    )
                )
            );
    }

    private async Task<(
        string Version,
        List<FiledShareStatement> Covers,
        List<OutsideOwnersShareCountReader.CoverCount> NewestCovers,
        NonCommonShareClasses NotCommon
    )> ReadShareCountInputsVersion(EquityIssuer stock, CancellationToken cancellationToken)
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
                // The test GetNewerReportCount puts to a report.
                FilingRead = row.Fact.Document != null
                    && row.Fact.Document.XbrlFactsVersion >= XbrlFilingRead.CoverCountVersion
                    && row.Fact.Document.XbrlUncompressedSize
                        <= XbrlFilingRead.MaxParseableEnvelopeBytes,
                Members = members
                    .Where(member => member.DimensionSetKey == row.Fact.DimensionsKey)
                    .OrderBy(member => member.Axis)
                    .ThenBy(member => member.Member)
                    .Select(member => new { member.Axis, member.Member })
                    .ToList(),
            })
            .ToListAsync(cancellationToken);
        var statedCovers = facts
            .Where(fact => fact.Taxonomy == FactTaxonomy.Dei && fact.Value > 0)
            .Select(fact =>
                (
                    IsEligible: CurrentShareEvidenceDates.IsEligible(
                        new FinancialFact
                        {
                            PeriodEnd = fact.PeriodEnd,
                            FiledDate = fact.FiledDate,
                            Document =
                                fact.FilingForm == null
                                    ? null
                                    : new Document
                                    {
                                        DocumentType = fact.FilingForm,
                                        ReportingForDate = fact.ReportingFor.Value,
                                    },
                        }
                    ),
                    Page: new CoverPageShareScaleReader.CoverPageCount(
                        fact.AccessionNumber,
                        fact.PeriodEnd,
                        new ShareReport(stock.Id, fact.FiledDate, fact.Form),
                        fact.Value,
                        fact.DimensionsKey,
                        fact.Members.Select(member => (member.Axis, member.Member)).ToList()
                    )
                )
            )
            .ToList();
        // A cover page dated on an impossible day still completes its report's sheet (GetNewerReportCount).
        var notCommon = await new CoverPageShareScaleReader(
            _financialFactRepository,
            _financialConceptRepository
        ).ReadNotCommon(statedCovers.Select(cover => cover.Page), cancellationToken);
        var covers = CoverPageShareScaleReader.OnePerFiling(
            statedCovers.Where(cover => cover.IsEligible).Select(cover => cover.Page),
            notCommon
        );
        // An amended report gives way to a cover page stated for a later day, so the newest in either order can be
        // the current one.
        var newestCovers = new[]
        {
            covers.MaxBy(cover => (cover.FiledDate, cover.AsOf)),
            covers.MaxBy(cover => (cover.AsOf, cover.FiledDate)),
        }
            .OfType<FiledShareStatement>()
            .Select(cover => new OutsideOwnersShareCountReader.CoverCount(
                statedCovers
                    .First(stated => stated.Page.AccessionNumber == cover.AccessionNumber)
                    .Page.Report,
                cover.AsOf,
                cover.Shares
            ))
            .Distinct()
            .ToList();

        if (_beneficialOwnershipFilingRepository != null && _documentRepository != null)
        {
            var canonicalCiks = CanonicalCiks(stock);
            if (canonicalCiks.Count > 0)
            {
                var supplements = await _beneficialOwnershipFilingRepository
                    .GetIssuerSuppliedShareCounts(canonicalCiks)
                    .OrderBy(filing => filing.AccessionNumber)
                    .Select(filing => new
                    {
                        filing.AccessionNumber,
                        filing.FilingDate,
                        filing.DateOfEvent,
                        filing.IssuerCusip,
                        filing.SecuritiesClassTitle,
                        filing.IssuerSuppliedSharesOutstanding,
                        filing.IssuerSuppliedSharesOutstandingAsOf,
                    })
                    .ToListAsync(cancellationToken);
                if (supplements.Count > 0)
                {
                    var closingDocs = await _documentRepository
                        .GetAll()
                        .AsNoTracking()
                        .Where(doc =>
                            doc.EquityIssuerId == stock.Id
                            && (
                                doc.DocumentType == DocumentType.EightK
                                || doc.DocumentType == DocumentType.EightKa
                            )
                            && doc.Items != null
                        )
                        .OrderBy(doc => doc.Id)
                        .Select(doc => new
                        {
                            doc.AccessionNumber,
                            doc.ReportingDate,
                            doc.ReportingForDate,
                            doc.Items,
                        })
                        .ToListAsync(cancellationToken);
                    return (
                        Convert.ToHexString(
                            SHA256.HashData(
                                JsonSerializer.SerializeToUtf8Bytes(
                                    new
                                    {
                                        facts,
                                        supplements,
                                        closingDocs,
                                    }
                                )
                            )
                        ),
                        covers,
                        newestCovers,
                        notCommon
                    );
                }
            }
        }

        return (
            Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(facts))),
            covers,
            newestCovers,
            notCommon
        );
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
    ) =>
        await GetCurrentSharesEvidence(stock, cancellationToken) is { Unproven: null } evidence
            ? evidence.Shares
            : null;

    public async Task<CurrentSharesOutstanding> GetCurrentSharesEvidence(
        EquityIssuer stock,
        CancellationToken cancellationToken = default
    )
    {
        var today = CurrentUtcDay();
        var cacheKey = (stock.Id, today);
        if (_currentEvidenceByStock.TryGetValue(cacheKey, out var cached))
            return cached;

        var fact = await ResolveCurrentSharesFact(stock, cancellationToken);
        if (fact == null)
        {
            _currentEvidenceByStock[cacheKey] = null;
            return null;
        }
        if (fact.Unproven != null)
            return _currentEvidenceByStock[cacheKey] = new CurrentSharesOutstanding(
                0,
                fact.AsOf,
                fact.Filed,
                fact.Source
            )
            {
                AccessionNumber = fact.AccessionNumber,
                Unproven = fact.Unproven,
            };
        var splits = await LoadEffectiveSplits(stock, today, cancellationToken);
        var restated = RestateWithSplits(fact, splits);
        long? supersededRestated =
            fact.SupersededPeriodic != null
                ? RestateWithSplits(fact.SupersededPeriodic, splits)
                : null;
        var evidence = new CurrentSharesOutstanding(
            restated,
            fact.AsOf,
            fact.Filed,
            fact.Source,
            supersededRestated
        )
        {
            AccessionNumber = fact.AccessionNumber,
            Correction = fact.Correction,
        };
        _currentEvidenceByStock[cacheKey] = evidence;
        return evidence;
    }

    public async Task<CurrentSharesOutstanding> GetNewlyCorrectedShares(
        EquityIssuer stock,
        long storedShares,
        CancellationToken cancellationToken = default
    )
    {
        var current = await GetCurrentSharesEvidence(stock, cancellationToken);
        if (current?.Correction == null)
            return null;
        // What this provider answered before the report came in tells how the stored count was made.
        var before = await GetSharesEvidenceBeforeNewestReport(stock, cancellationToken);
        return
            before?.Correction?.Reason == current.Correction.Reason && before.Shares == storedShares
            ? null
            : current;
    }

    public async Task<CurrentSharesOutstanding> GetSharesEvidenceBeforeNewestReport(
        EquityIssuer stock,
        CancellationToken cancellationToken = default
    )
    {
        if (await GetCurrentSharesEvidence(stock, cancellationToken) is not { } current)
            return null;
        return await new SharesOutstandingProvider(
            _financialFactRepository.KnownOn(current.Filed.AddDays(-1)),
            _financialConceptRepository,
            _stockSplitRepository,
            _timeProvider,
            _beneficialOwnershipFilingRepository,
            _documentRepository,
            _equityIssuerRepository
        ).GetCurrentSharesEvidence(stock, cancellationToken);
    }

    public async Task<Dictionary<Guid, CurrentSharesOutstanding>> GetPostClosingShareCounts(
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken = default
    )
    {
        if (
            _beneficialOwnershipFilingRepository == null
            || _documentRepository == null
            || _equityIssuerRepository == null
            || issuerIds == null
            || issuerIds.Count == 0
        )
            return [];

        var distinctIds = issuerIds.Distinct().ToList();
        var issuers = await _equityIssuerRepository
            .GetAll()
            .AsNoTracking()
            .Where(issuer => distinctIds.Contains(issuer.Id))
            .Select(issuer => new
            {
                issuer.Id,
                issuer.Cik,
                issuer.SecondaryCiks,
                PrimaryTicker = issuer.Presentation == null
                    ? null
                    : UsEquityDirectory.MainLine(issuer).Ticker,
            })
            .ToListAsync(cancellationToken);

        var issuersByCik = new Dictionary<string, List<EquityIssuer>>(StringComparer.Ordinal);
        foreach (var row in issuers)
        {
            var ciks = new[] { row.Cik }
                .Concat(row.SecondaryCiks ?? [])
                .Select(CikNormalizer.Canonicalize)
                .Where(cik => cik != null)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (ciks.Count == 0)
                continue;
            if (!string.IsNullOrWhiteSpace(row.PrimaryTicker))
                _primaryTickerByStock[row.Id] = row.PrimaryTicker;
            var shell = new EquityIssuer
            {
                Id = row.Id,
                Cik = row.Cik,
                SecondaryCiks = row.SecondaryCiks ?? [],
            };
            foreach (var cik in ciks)
            {
                if (!issuersByCik.TryGetValue(cik, out var list))
                    issuersByCik[cik] = list = [];
                list.Add(shell);
            }
        }

        if (issuersByCik.Count == 0)
            return [];

        var today = CurrentUtcDay();
        var matchingCiks = await _beneficialOwnershipFilingRepository
            .GetIssuerSuppliedShareCounts(issuersByCik.Keys.ToList())
            .Where(filing =>
                filing.FilingDate <= today
                && filing.IssuerSuppliedSharesOutstandingAsOf <= filing.FilingDate
                && filing.IssuerSuppliedSharesOutstandingAsOf <= today
            )
            .Select(filing => filing.IssuerCik)
            .Distinct()
            .ToListAsync(cancellationToken);
        if (matchingCiks.Count == 0)
            return [];

        var candidates = matchingCiks
            .Where(cik => cik != null && issuersByCik.ContainsKey(cik))
            .SelectMany(cik => issuersByCik[cik])
            .DistinctBy(issuer => issuer.Id);

        var resolved = new Dictionary<Guid, CurrentSharesOutstanding>();
        foreach (var shell in candidates)
        {
            var evidence = await GetCurrentSharesEvidence(shell, cancellationToken);
            if (
                evidence?.Source == SharesOutstandingSourceKind.PostClosingBeneficialOwnership
                && evidence.Shares > 0
            )
                resolved[shell.Id] = evidence;
        }
        return resolved;
    }

    public async Task<long?> GetCorroboratedSharesOutstanding(
        EquityIssuer stock,
        CancellationToken cancellationToken = default
    )
    {
        var fact = await ResolveCurrentSharesFact(stock, cancellationToken);
        if (fact is not { Unproven: null })
            return null;

        // Two statements are needed. A newer report's balance-sheet count was checked against the count it
        // replaced; an issuer that never filed the cover-page tag resolves to its balance-sheet count, which
        // would only agree with itself.
        if (
            fact.Source == SharesOutstandingSourceKind.BalanceSheetFallback
            && fact.SupersededPeriodic != null
        )
            return fact.Shares;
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
    // filings refute (FactSplitScope) is a price factor, never a count change.
    private async Task<List<StockSplit>> LoadEffectiveSplits(
        EquityIssuer stock,
        DateOnly today,
        CancellationToken cancellationToken
    )
    {
        var primaryTicker = UsEquityDirectory.MainLine(stock)?.Ticker;
        if (
            primaryTicker == null
            && _primaryTickerByStock.TryGetValue(stock.Id, out var cachedTicker)
        )
            primaryTicker = cachedTicker;
        else if (primaryTicker == null && _equityIssuerRepository != null)
        {
            primaryTicker = await _equityIssuerRepository
                .GetAll()
                .AsNoTracking()
                .Where(issuer => issuer.Id == stock.Id)
                .Select(issuer =>
                    issuer.Presentation == null ? null : UsEquityDirectory.MainLine(issuer).Ticker
                )
                .FirstOrDefaultAsync(cancellationToken);
            _primaryTickerByStock[stock.Id] = primaryTicker;
        }
        var splits = await _stockSplitRepository
            .GetEffectiveByStock(stock.Id, today)
            .Where(split =>
                split.PriceSeriesTicker == null
                || (primaryTicker != null && split.PriceSeriesTicker == primaryTicker)
            )
            .ToListAsync(cancellationToken);
        return splits
            .Where(split => !FactSplitScope.Refutes(FactSplitKind.ObservedShareCount, split))
            .ToList();
    }

    private static long RestateWithSplits(SharesFact fact, IReadOnlyList<StockSplit> splits)
    {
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
        if (_isForeignPrivateIssuerByStock.TryGetValue(stock.Id, out var cached))
            return cached;
        var conceptIds = await ResolveConceptIds(cancellationToken, FactTaxonomy.Dei);
        var form = await GetLatestShareForm(stock, conceptIds, cancellationToken);
        if (form == null)
        {
            conceptIds = await ResolveConceptIds(cancellationToken);
            form = await GetLatestShareForm(stock, conceptIds, cancellationToken);
        }
        var isFpi =
            form == DocumentType.TwentyF
            || form == DocumentType.TwentyFa
            || form == DocumentType.FortyF
            || form == DocumentType.FortyFa;
        _isForeignPrivateIssuerByStock[stock.Id] = isFpi;
        return isFpi;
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

    // Memoize the selected numerical evidence and FPI status for this scoped instance's lifetime.
    private readonly Dictionary<(Guid StockId, DateOnly Day), SharesFact> _currentFactByStock = [];
    private readonly Dictionary<
        (Guid StockId, DateOnly Day),
        CurrentSharesOutstanding
    > _currentEvidenceByStock = [];
    private readonly Dictionary<Guid, bool> _isForeignPrivateIssuerByStock = [];
    private readonly Dictionary<Guid, string> _primaryTickerByStock = [];

    private async Task<SharesFact> ResolveCurrentSharesFact(
        EquityIssuer stock,
        CancellationToken cancellationToken
    )
    {
        var key = (stock.Id, CurrentUtcDay());
        if (_currentFactByStock.TryGetValue(key, out var cached))
            return cached;

        var resolved = await ResolveCurrentSharesFactUncached(stock, cancellationToken);
        _currentFactByStock[key] = resolved;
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
        var cover =
            perClass != null && (consolidated == null || perClass.Filed > consolidated.Filed)
                ? perClass
                : consolidated;
        SharesFact periodicFact;
        if (
            cover != null
            && await GetNewerReportCount(stock, cover, cancellationToken) is { } newer
        )
        {
            periodicFact = newer;
        }
        else if (cover != null)
        {
            periodicFact = await AtProvenScale(stock, cover, cancellationToken);
            if (periodicFact != null && ReferenceEquals(periodicFact, consolidated))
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
                periodicFact = collapse.Collapsed ? collapse.Correction : consolidated;
            }
            if (ReferenceEquals(periodicFact, cover))
                periodicFact = await HeldByOutsideOwners(stock, cover, cancellationToken);
        }
        else
        {
            // No dei cover-page fact on record — fall back to the balance-sheet consolidated count,
            // the best available for an issuer that never reported the authoritative cover-page tag.
            var fallbackConceptIds = await ResolveConceptIds(cancellationToken);
            var fallback = await GetLatestConsolidated(
                stock,
                fallbackConceptIds,
                cancellationToken
            );
            periodicFact =
                fallback == null
                    ? null
                    : fallback with
                    {
                        Source = SharesOutstandingSourceKind.BalanceSheetFallback,
                    };
        }

        // A holder's filing quotes the company's count, so it repeats the cover page that no proof covers.
        if (periodicFact?.Unproven != null)
            return periodicFact;
        var postClosing = await TryResolvePostClosingBeneficialOwnership(
            stock,
            periodicFact,
            hasPerClassCover: perClass != null,
            cancellationToken
        );
        return postClosing ?? periodicFact;
    }

    private OutsideOwnersShareCountReader OutsideOwners() =>
        new(_financialFactRepository, _financialConceptRepository, _stockSplitRepository);

    // The cover page's count without the shares its report proves outside owners do not hold.
    private async Task<SharesFact> HeldByOutsideOwners(
        EquityIssuer stock,
        SharesFact cover,
        CancellationToken cancellationToken
    )
    {
        var count = new OutsideOwnersShareCountReader.CoverCount(
            new ShareReport(stock.Id, cover.Filed, cover.Form),
            cover.AsOf,
            cover.Shares
        );
        var findings = await OutsideOwners().Read([count], cancellationToken);
        return findings.GetValueOrDefault(count) switch
        {
            { Correction: { } correction } => cover with
            {
                Shares = (long)correction.Shares,
                Correction = correction,
            },
            { Unproven: { } unproven } => cover with { Unproven = unproven },
            _ => cover,
        };
    }

    // The balance-sheet count of a 10-Q/10-K for a later period than the latest usable cover-page count, or null
    // when there is none or nothing shows that it counts the same shares. Such a report was read and states no count
    // on its cover, or dates it outside its own filing window. An amendment never replaces a count: it reports its
    // own period again.
    private async Task<SharesFact> GetNewerReportCount(
        EquityIssuer stock,
        SharesFact cover,
        CancellationToken cancellationToken
    )
    {
        var balanceSheetConceptIds = await ResolveConceptIds(
            cancellationToken,
            FactTaxonomy.UsGaap
        );
        if (balanceSheetConceptIds.Count == 0)
            return null;
        // A sheet dated after the count belongs to a report of a later period. A row dated after the report's own
        // period is a subsequent event. Whether the filing was read is picked from the issuer's few rows: as a filter it
        // draws the planner to the version index, and so through every filing read since the version changed.
        var reports = await _financialFactRepository
            .GetByIssuerId(stock.Id)
            .Where(f =>
                balanceSheetConceptIds.Contains(f.FinancialConceptId)
                && f.Unit == SharesUnit
                && f.Value > 0
                && f.PeriodEnd > cover.AsOf
                && f.PeriodEnd <= f.FiledDate
                && f.FiledDate > cover.Filed
                && (f.Form == DocumentType.TenQ || f.Form == DocumentType.TenK)
                && f.PeriodEnd <= f.Document.ReportingForDate
            )
            .OrderByDescending(f => f.PeriodEnd)
            .ThenByDescending(f => f.FiledDate)
            .Select(f => new
            {
                f.AccessionNumber,
                f.PeriodEnd,
                f.FiledDate,
                f.Form,
                IsRead = f.Document.XbrlFactsVersion >= XbrlFilingRead.CoverCountVersion
                    && f.Document.XbrlUncompressedSize <= XbrlFilingRead.MaxParseableEnvelopeBytes,
            })
            .ToListAsync(cancellationToken);
        var report = reports.FirstOrDefault(candidate => candidate.IsRead);
        if (report == null)
            return null;

        var coverConceptIds = await ResolveConceptIds(cancellationToken, FactTaxonomy.Dei);
        var classCovers = await PerClassFacts(
            stock,
            coverConceptIds,
            ShareClassTotal.ExcludedMembers,
            report.AccessionNumber,
            cancellationToken
        );
        var classOf = await ClassMembers(classCovers, cancellationToken);
        var notCommon = (await ReadNotCommon(classCovers, classOf, cancellationToken)).In(
            new ShareReport(stock.Id, report.FiledDate, report.Form)
        );
        // A cover page that counts only other securities by class states no count of the common stock.
        if (
            classCovers.Any(f =>
                CurrentShareEvidenceDates.IsEligible(f)
                && !notCommon.Contains(classOf[f.DimensionsKey].Member)
            )
            || await _financialFactRepository
                .GetConsolidatedByIssuerId(stock.Id)
                .Where(CurrentShareEvidenceDates.Eligible)
                .AnyAsync(
                    f =>
                        coverConceptIds.Contains(f.FinancialConceptId)
                        && f.Unit == SharesUnit
                        && f.AccessionNumber == report.AccessionNumber,
                    cancellationToken
                )
        )
            return null;

        var splits = await LoadEffectiveSplits(stock, CurrentUtcDay(), cancellationToken);
        // A split between the sheet's day and the filing may or may not be in the sheet already.
        if (
            splits.Any(split =>
                split.EffectiveDate > report.PeriodEnd && split.EffectiveDate <= report.FiledDate
            )
        )
            return null;

        var sheet = await ReadBalanceSheetCount(
            stock,
            report.AccessionNumber,
            cancellationToken,
            report.PeriodEnd
        );
        if (sheet == null)
            return null;
        var total =
            CompletedFromItsCover(sheet, classCovers, classOf, notCommon)
            ?? (
                await CountsTheSameShares(stock, cover, sheet, splits, cancellationToken)
                    ? sheet.Total
                    : null
            );
        if (total is not > 0 || total > long.MaxValue)
            return null;

        var newer = new SharesFact(
            (long)total.Value,
            report.PeriodEnd,
            report.FiledDate,
            report.Form,
            report.AccessionNumber,
            SharesOutstandingSourceKind.BalanceSheetFallback,
            cover
        );
        // A count typed at another scale stands this far off without any filing having issued the shares.
        var (now, before) = (RestateWithSplits(newer, splits), RestateWithSplits(cover, splits));
        return now > before * CoverPageCollapseFactor || before > now * CoverPageCollapseFactor
            ? null
            : newer;
    }

    // Whether a newer sheet counts what the cover page it would replace counted: all common stock, without the
    // shares a cover adds or a sheet leaves out (treasury stock, a class, redeemable shares). The replaced count's
    // own filing answers it, by the same lines of its sheet; without a sheet there, only a near-equal count does, and
    // none does for a sum of classes.
    private async Task<bool> CountsTheSameShares(
        EquityIssuer stock,
        SharesFact cover,
        BalanceSheetCount sheet,
        IReadOnlyList<StockSplit> splits,
        CancellationToken cancellationToken
    )
    {
        var sumsClasses = cover.Classes.Count > 0;
        var earlier = await ReadBalanceSheetCount(stock, cover.AccessionNumber, cancellationToken);
        var restatedCover = (decimal)RestateWithSplits(cover, splits);
        var restatedSheet = sheet.Total * SplitAdjustment.ShareCountFactor(sheet.AsOf, splits);
        if (earlier == null)
            return !sumsClasses && SameMeasure(restatedSheet, restatedCover);
        if (!earlier.Members.SetEquals(sheet.Members))
            return false;
        if (sumsClasses)
            return SameMeasure(
                earlier.Total,
                cover.Shares,
                // Stating the very classes the cover sums, a sheet leaves none out.
                sheet.Members.SetEquals(cover.Classes)
                    ? SameMeasureTolerance
                    : ClassSumTolerance
            );
        // Shares issued between the earlier sheet and its cover page are in the newer sheet too.
        return SameMeasure(earlier.Total, cover.Shares)
            || (earlier.Total < cover.Shares && restatedSheet >= restatedCover);
    }

    private static bool SameMeasure(
        decimal count,
        decimal reference,
        decimal tolerance = SameMeasureTolerance
    ) => Math.Abs(count - reference) <= reference * tolerance;

    // The sheet's classes with those only the same report's cover page counts, or null when the cover contradicts a
    // class the sheet states. A sheet can tag one class and leave another to a cover whose own day is impossible.
    private static decimal? CompletedFromItsCover(
        BalanceSheetCount sheet,
        IReadOnlyCollection<FinancialFact> stated,
        IReadOnlyDictionary<string, (string Axis, string Member)> classOf,
        IReadOnlySet<string> notCommon
    )
    {
        var latest = LatestClassFact(
            stated.Where(f => !notCommon.Contains(classOf[f.DimensionsKey].Member)),
            classOf
        );
        if (sheet.Classes.Count == 0 || latest == null)
            return null;
        var axisFacts = stated
            .Where(f => classOf[f.DimensionsKey].Axis == classOf[latest.DimensionsKey].Axis)
            .Select(f => (classOf[f.DimensionsKey].Member, f.PeriodEnd, f.Value))
            .ToList();
        if (
            !ShareClassTotal.StatesEveryClassAt(
                axisFacts
                    .Where(f => !notCommon.Contains(f.Member))
                    .Select(f => (f.Member, f.PeriodEnd)),
                latest.PeriodEnd
            )
        )
            return null;
        var classes = ShareClassTotal.Classes(
            axisFacts.Where(f => f.PeriodEnd == latest.PeriodEnd).Select(f => (f.Member, f.Value)),
            notCommon
        );
        if (
            !sheet.Classes.All(line =>
                classes.Any(count =>
                    count.Member == line.Member && SameMeasure(line.Value, count.Value)
                )
            )
        )
            return null;
        var onSheet = sheet.Members;
        var total = sheet.Total + classes.Where(c => !onSheet.Contains(c.Member)).Sum(c => c.Value);
        // Every line stands this close to the cover's own, so a total that does not counted something twice.
        return SameMeasure(total, classes.Sum(c => c.Value)) ? total : null;
    }

    // The cover-page count at the scale the issuer's other filed counts prove, or null, as for a
    // collapse nothing corrects, where they contradict it without proving one.
    private async Task<SharesFact> AtProvenScale(
        EquityIssuer stock,
        SharesFact cover,
        CancellationToken cancellationToken
    )
    {
        var scale = await ReadCoverPageShareScale(stock, cancellationToken);
        var shares = scale.Read(
            new FiledShareStatement(cover.AccessionNumber, cover.AsOf, cover.Filed, cover.Shares)
        );
        return shares == cover.Shares ? cover
            : shares is { } proven ? cover with { Shares = (long)proven }
            : null;
    }

    private async Task<CoverPageShareScale> ReadCoverPageShareScale(
        EquityIssuer stock,
        CancellationToken cancellationToken
    ) =>
        await new CoverPageShareScaleReader(
            _financialFactRepository,
            _financialConceptRepository
        ).Read(
            stock.Id,
            await LoadEffectiveSplits(stock, CurrentUtcDay(), cancellationToken),
            cancellationToken
        );

    // Effective-dated post-closing share count from a Schedule 13D/13G filing carrying an explicit,
    // cover-percent-verified issuer-supplied basic common share count. Prefilters candidate rows
    // before running authoritative issuer-class/ADR/CUSIP and FPI queries; enforces strict closing
    // chronology (no pre-event or future dates) and never reverts to an older periodic count by age.
    private async Task<SharesFact> TryResolvePostClosingBeneficialOwnership(
        EquityIssuer stock,
        SharesFact periodicFact,
        bool hasPerClassCover,
        CancellationToken cancellationToken
    )
    {
        if (
            _beneficialOwnershipFilingRepository == null
            || _documentRepository == null
            || _equityIssuerRepository == null
            || hasPerClassCover
        )
            return null;

        var canonicalCiks = CanonicalCiks(stock);
        if (canonicalCiks.Count == 0)
            return null;

        var today = CurrentUtcDay();
        var rawCandidates = await _beneficialOwnershipFilingRepository
            .GetIssuerSuppliedShareCounts(canonicalCiks)
            .Where(filing =>
                filing.FilingDate <= today
                && filing.IssuerSuppliedSharesOutstandingAsOf <= filing.FilingDate
                && filing.IssuerSuppliedSharesOutstandingAsOf <= today
                && (
                    filing.DateOfEvent == null
                    || (
                        filing.DateOfEvent <= filing.FilingDate
                        && filing.DateOfEvent <= today
                        && filing.IssuerSuppliedSharesOutstandingAsOf >= filing.DateOfEvent
                    )
                )
            )
            .Select(filing => new PostClosingCandidate(
                filing.AccessionNumber,
                filing.FilingDate,
                filing.IssuerCusip,
                filing.SecuritiesClassTitle,
                filing.IssuerSuppliedSharesOutstanding.GetValueOrDefault(),
                filing.IssuerSuppliedSharesOutstandingAsOf.GetValueOrDefault()
            ))
            .ToListAsync(cancellationToken);

        var candidates = rawCandidates
            .Where(candidate =>
                (periodicFact == null || candidate.AsOf > periodicFact.AsOf)
                && BeneficialOwnershipClassTitle.IsEligibleSingleClassCommon(
                    candidate.SecuritiesClassTitle
                )
            )
            .ToList();
        if (candidates.Count == 0)
            return null;

        // Query authoritative presentation, class, ADR and CUSIP data from Postgres rather than
        // trusting caller navigation properties that may not be loaded.
        var issuerMeta = await _equityIssuerRepository
            .GetAll()
            .AsNoTracking()
            .Where(issuer => issuer.Id == stock.Id)
            .Select(issuer => new
            {
                PresentedSecurityId = issuer.Presentation == null
                    ? (Guid?)null
                    : issuer.Presentation.Listing.EquitySecurityId,
                PrimaryTicker = issuer.Presentation == null
                    ? null
                    : UsEquityDirectory.MainLine(issuer).Ticker,
                Securities = issuer
                    .Securities.Select(security => new
                    {
                        security.Id,
                        security.SecurityType,
                        security.RegistrationType,
                        security.RegistrationTitle,
                        security.Cusip,
                        HasActiveListing = security.Listings.Any(listing => listing.Active),
                    })
                    .ToList(),
            })
            .FirstOrDefaultAsync(cancellationToken);
        if (issuerMeta?.PresentedSecurityId == null)
            return null;
        if (!string.IsNullOrWhiteSpace(issuerMeta.PrimaryTicker))
            _primaryTickerByStock[stock.Id] = issuerMeta.PrimaryTicker;

        var presented = issuerMeta.Securities.FirstOrDefault(security =>
            security.Id == issuerMeta.PresentedSecurityId.Value
        );
        if (
            presented == null
            // A new listing may still lack a classification. A known non-common unit cannot use this count.
            || presented.SecurityType
                is not (EquitySecurityKind.Unknown or EquitySecurityKind.OrdinaryShare)
            || presented.RegistrationType.IsNonEquity()
            || ListedSecurityClassifier.IsAmericanDepositary(presented.RegistrationTitle)
        )
            return null;

        var activeCommonCount = issuerMeta.Securities.Count(security =>
            !security.RegistrationType.IsNonEquity()
            && security.SecurityType
                is EquitySecurityKind.Unknown
                    or EquitySecurityKind.OrdinaryShare
            && !ListedSecurityClassifier.IsAmericanDepositary(security.RegistrationTitle)
            && security.HasActiveListing
        );
        if (activeCommonCount > 1)
            return null;

        var presentedCusip = NormalizeCusip(presented.Cusip);
        var otherActiveCusips = issuerMeta
            .Securities.Where(security => security.Id != presented.Id && security.HasActiveListing)
            .Select(security => NormalizeCusip(security.Cusip))
            .Where(cusip => cusip != null)
            .ToHashSet(StringComparer.Ordinal);

        candidates = candidates
            .Where(candidate =>
            {
                var candidateCusip = NormalizeCusip(candidate.IssuerCusip);
                if (candidateCusip == null)
                    return true;
                if (
                    presentedCusip != null
                    && !string.Equals(candidateCusip, presentedCusip, StringComparison.Ordinal)
                )
                    return false;
                return !otherActiveCusips.Contains(candidateCusip);
            })
            .ToList();
        if (candidates.Count == 0)
            return null;

        // Defer FPI checks until eligible candidate rows survive class and CUSIP filtering.
        if (await IsForeignPrivateIssuer(stock, cancellationToken))
            return null;

        // Also reject an FPI whose latest periodic filing is a 20-F/40-F even if it has no XBRL share facts.
        var latestPeriodicForm = await _documentRepository
            .GetAll()
            .AsNoTracking()
            .Where(doc =>
                doc.EquityIssuerId == stock.Id
                && (
                    doc.DocumentType == DocumentType.TenK
                    || doc.DocumentType == DocumentType.TenKa
                    || doc.DocumentType == DocumentType.TenQ
                    || doc.DocumentType == DocumentType.TenQa
                    || doc.DocumentType == DocumentType.TwentyF
                    || doc.DocumentType == DocumentType.TwentyFa
                    || doc.DocumentType == DocumentType.FortyF
                    || doc.DocumentType == DocumentType.FortyFa
                )
            )
            .OrderByDescending(doc => doc.ReportingDate)
            .ThenByDescending(doc => doc.Id)
            .Select(doc => doc.DocumentType)
            .FirstOrDefaultAsync(cancellationToken);
        if (latestPeriodicForm != null && ForeignAnnualForms.Contains(latestPeriodicForm))
            return null;

        var earliestCandidateAsOf = candidates.Min(candidate => candidate.AsOf);
        var closingDocs = (
            await _documentRepository
                .GetAll()
                .AsNoTracking()
                .Where(doc =>
                    doc.EquityIssuerId == stock.Id
                    && (
                        doc.DocumentType == DocumentType.EightK
                        || doc.DocumentType == DocumentType.EightKa
                    )
                    && doc.ReportingDate <= today
                    && doc.ReportingDate
                        >= earliestCandidateAsOf.AddDays(-ClosingEventDateWindowDays)
                    && doc.Items != null
                )
                .Select(doc => new
                {
                    doc.ReportingDate,
                    doc.ReportingForDate,
                    doc.Items,
                })
                .ToListAsync(cancellationToken)
        ).Where(doc => HasClosingEventItem(doc.Items)).Select(doc => (FiledDate: doc.ReportingDate, EventDate: Document.StatedPeriod(doc.ReportingForDate))).Where(doc => doc.FiledDate <= today && (doc.EventDate == null || (doc.EventDate <= today && doc.EventDate <= doc.FiledDate))).ToList();

        if (closingDocs.Count == 0)
            return null;

        var corroborated = candidates
            .Where(candidate =>
                closingDocs.Any(closing =>
                    IsCorroboratingClosing(
                        closing.FiledDate,
                        closing.EventDate,
                        candidate,
                        periodicFact,
                        today
                    )
                )
            )
            .ToList();
        if (corroborated.Count == 0)
            return null;

        var latestAsOf = corroborated.Max(candidate => candidate.AsOf);
        var latestDayCounts = corroborated
            .Where(candidate => candidate.AsOf == latestAsOf)
            .Select(candidate => candidate.Shares)
            .Distinct()
            .ToList();
        if (latestDayCounts.Count != 1)
            return null;

        var winnerShares = latestDayCounts[0];
        var conflictStart = latestAsOf.AddDays(-ConflictWindowDays);
        foreach (
            var prior in corroborated.Where(candidate =>
                candidate.AsOf >= conflictStart && candidate.AsOf < latestAsOf
            )
        )
        {
            var separateInterveningClosing = closingDocs.Any(closing =>
            {
                var date = closing.EventDate ?? closing.FiledDate;
                return date > prior.AsOf && date <= latestAsOf;
            });
            if (
                !separateInterveningClosing
                && Math.Abs((double)prior.Shares - winnerShares) / winnerShares
                    > MaxConflictDivergence
            )
                return null;
        }

        var winner = corroborated
            .Where(candidate => candidate.AsOf == latestAsOf)
            .OrderByDescending(candidate => candidate.FilingDate)
            .ThenByDescending(candidate => candidate.AccessionNumber, StringComparer.Ordinal)
            .First();

        return new SharesFact(
            winner.Shares,
            winner.AsOf,
            winner.FilingDate,
            DocumentType.Other,
            winner.AccessionNumber,
            SharesOutstandingSourceKind.PostClosingBeneficialOwnership,
            periodicFact
        );
    }

    private static bool IsCorroboratingClosing(
        DateOnly closingFiledDate,
        DateOnly? closingEventDate,
        PostClosingCandidate candidate,
        SharesFact periodicFact,
        DateOnly today
    )
    {
        if (closingFiledDate > today || candidate.AsOf > today || candidate.FilingDate > today)
            return false;
        if (closingFiledDate > candidate.FilingDate.AddDays(ClosingFilingAfter13DGDays))
            return false;
        if (closingEventDate is { } explicitEventDate)
        {
            if (explicitEventDate > today || explicitEventDate > closingFiledDate)
                return false;
            if (periodicFact != null && explicitEventDate <= periodicFact.AsOf)
                return false;
            // Enforce chronology: a share count dated before the closing event is pre-event.
            return candidate.AsOf >= explicitEventDate
                && candidate.AsOf <= explicitEventDate.AddDays(ClosingEventDateWindowDays);
        }
        if (periodicFact != null && closingFiledDate <= periodicFact.AsOf)
            return false;
        return candidate.AsOf >= closingFiledDate.AddDays(-ClosingFilingLagWithoutEventDateDays)
            && candidate.AsOf <= closingFiledDate.AddDays(ClosingEventDateWindowDays);
    }

    private static string NormalizeCusip(string cusip)
    {
        if (string.IsNullOrWhiteSpace(cusip))
            return null;
        var normalized = string.Concat(
            cusip.Trim().Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant)
        );
        return normalized.Length >= 6 ? normalized : null;
    }

    private static bool HasClosingEventItem(string items) =>
        !string.IsNullOrWhiteSpace(items)
        && items
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(item => ClosingEventItems.Contains(item));

    private static List<string> CanonicalCiks(EquityIssuer stock) =>
        new[] { stock.Cik }
            .Concat(stock.SecondaryCiks ?? [])
            .Select(CikNormalizer.Canonicalize)
            .Where(cik => cik != null)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    private sealed record PostClosingCandidate(
        string AccessionNumber,
        DateOnly FilingDate,
        string IssuerCusip,
        string SecuritiesClassTitle,
        long Shares,
        DateOnly AsOf
    );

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
    ) => (await ReadBalanceSheetCount(stock, accessionNumber, cancellationToken))?.Total;

    // A filing's balance-sheet share count at one day, with the classes it was summed from; none when the filing
    // states the total itself.
    private sealed record BalanceSheetCount(
        decimal Total,
        DateOnly AsOf,
        IReadOnlyList<(string Member, decimal Value)> Classes
    )
    {
        public HashSet<string> Members =>
            Classes.Select(line => line.Member).ToHashSet(StringComparer.Ordinal);
    }

    // The count at the filing's most recent day, or at exactly asOf where the caller knows the sheet's own day.
    private async Task<BalanceSheetCount> ReadBalanceSheetCount(
        EquityIssuer stock,
        string accessionNumber,
        CancellationToken cancellationToken,
        DateOnly? asOf = null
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
                && (asOf == null || f.PeriodEnd == asOf)
            )
            .OrderByDescending(f => f.PeriodEnd)
            .Select(f => new { f.Value, f.PeriodEnd })
            .FirstOrDefaultAsync(cancellationToken);
        if (consolidated != null)
            return new BalanceSheetCount(consolidated.Value, consolidated.PeriodEnd, []);

        // Per-class facts, pinned the way GetLatestPerClass pins the cover-page sum: one axis and
        // one as-of date within the accession, grouped by class member so a restated row never
        // double-counts a class. Zero-valued members (a class with nothing outstanding) are kept —
        // they simply add nothing — while a negative row is excluded rather than silently
        // subtracted. Members that are not a share class by taxonomy definition are excluded too:
        // filers put the consolidated roll-up, treasury shares, and the ADS listing on the same
        // axis, and summing any of those with the real classes double-counts or mixes units. No other class
        // is left out: a sheet that states a class on this concept says that it is common stock.
        var perClassFacts = (
            await PerClassFacts(
                stock,
                balanceSheetConceptIds,
                NonClassMembers,
                accessionNumber,
                cancellationToken
            )
        )
            .Where(f => f.Value >= 0)
            .ToList();
        if (perClassFacts.Count == 0)
            return null;

        var classOf = await ClassMembers(perClassFacts, cancellationToken);
        var latest = asOf is { } day
            ? LatestClassFact(perClassFacts.Where(f => f.PeriodEnd == day), classOf)
            : LatestDatedClassFact(perClassFacts, classOf);
        if (latest == null)
            return null;

        var axisFacts = perClassFacts
            .Where(f => classOf[f.DimensionsKey].Axis == classOf[latest.DimensionsKey].Axis)
            .ToList();
        if (
            !ShareClassTotal.StatesEveryClassAt(
                axisFacts.Select(f => (classOf[f.DimensionsKey].Member, f.PeriodEnd)),
                latest.PeriodEnd
            )
        )
            return null;
        var classes = axisFacts
            .Where(f => f.PeriodEnd == latest.PeriodEnd)
            .GroupBy(f => classOf[f.DimensionsKey].Member)
            .Select(g => (g.Key, g.First().Value))
            .ToList();
        var total = classes.Sum(line => line.Value);

        return total > 0 ? new BalanceSheetCount(total, latest.PeriodEnd, classes) : null;
    }

    // Per-share-class facts of the concepts only: a single explicit dimension, on a class-of-stock
    // axis. A fact dimensioned otherwise (segment/geography), on several axes, or with none is
    // excluded so only genuine per-class counts are summed.
    private async Task<List<FinancialFact>> PerClassFacts(
        EquityIssuer stock,
        IReadOnlyCollection<Guid> conceptIds,
        IReadOnlyCollection<string> excludedMembers,
        string accessionNumber,
        CancellationToken cancellationToken
    )
    {
        var members = _financialFactRepository.GetDimensionMembers();
        return await _financialFactRepository
            .GetByIssuerId(stock.Id)
            .Where(f =>
                conceptIds.Contains(f.FinancialConceptId)
                && f.Unit == SharesUnit
                && (accessionNumber == null || f.AccessionNumber == accessionNumber)
                && members.Count(d => d.DimensionSetKey == f.DimensionsKey) == 1
                && members.Any(d =>
                    d.DimensionSetKey == f.DimensionsKey
                    && ClassOfStockAxes.Contains(d.Axis)
                    && !excludedMembers.Contains(d.Member)
                )
            )
            .Include(f => f.Document)
            // Ties between same-day filings and repeated class rows resolve to the lowest fact id.
            .OrderBy(f => f.Id)
            .ToListAsync(cancellationToken);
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

        var perClassFacts = await PerClassFacts(
            stock,
            conceptIds,
            ShareClassTotal.ExcludedMembers,
            accessionNumber: null,
            cancellationToken
        );
        if (perClassFacts.Count == 0)
            return null;
        var classOf = await ClassMembers(perClassFacts, cancellationToken);
        var notCommon = await ReadNotCommon(perClassFacts, classOf, cancellationToken);

        // Sum across the common classes from the latest filing only — pinned to that one accession,
        // as-of date and axis (a filer double-tagging the same classes on two axes must not be
        // double-counted), and grouped by class member so a restated row never double-counts a
        // class.
        var latest = LatestDatedClassFact(
            perClassFacts.Where(f =>
                !notCommon.In(ReportOf(f)).Contains(classOf[f.DimensionsKey].Member)
            ),
            classOf
        );
        if (latest == null)
            return null;

        var classes = ShareClassTotal.Classes(
            perClassFacts
                .Where(f =>
                    f.AccessionNumber == latest.AccessionNumber
                    && f.PeriodEnd == latest.PeriodEnd
                    && classOf[f.DimensionsKey].Axis == classOf[latest.DimensionsKey].Axis
                )
                .Select(f => (classOf[f.DimensionsKey].Member, f.Value)),
            notCommon.In(ReportOf(latest))
        );
        var total = classes.Sum(member => member.Value);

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
            {
                Classes = classes.Select(member => member.Member).ToList(),
            }
            : null;
    }

    // The classes among the facts that their own reports prove not to be common stock.
    private Task<NonCommonShareClasses> ReadNotCommon(
        IEnumerable<FinancialFact> perClassFacts,
        IReadOnlyDictionary<string, (string Axis, string Member)> classOf,
        CancellationToken cancellationToken
    ) =>
        new NonCommonShareClassReader(_financialFactRepository, _financialConceptRepository).Read(
            perClassFacts.Select(f => new NonCommonShareClassReader.ClassCount(
                ReportOf(f),
                classOf[f.DimensionsKey].Member,
                f.Value
            )),
            cancellationToken
        );

    private static ShareReport ReportOf(FinancialFact fact) =>
        new(fact.EquityIssuerId, fact.FiledDate, fact.Form);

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
            var latest = LatestClassFact(filing, classOf);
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

    private static FinancialFact LatestClassFact(
        IEnumerable<FinancialFact> facts,
        IReadOnlyDictionary<string, (string Axis, string Member)> classOf
    ) =>
        facts
            .OrderByDescending(f => f.PeriodEnd)
            .ThenBy(f => Array.IndexOf(ClassOfStockAxes, classOf[f.DimensionsKey].Axis))
            .FirstOrDefault();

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

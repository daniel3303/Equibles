using Equibles.CommonStocks.Data.Helpers;
using Equibles.Data;
using Equibles.Holdings.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories.Extensions;
using Equibles.Holdings.Repositories.Models;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Repositories;

public class InstitutionalHolderRepository : BaseRepository<InstitutionalHolder>
{
    public InstitutionalHolderRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public async Task<InstitutionalHolder> GetByCik(string cik)
    {
        var validatedCik = CikNormalizer.Validate(cik);
        if (validatedCik == null)
            return null;

        var exact = await GetAll().FirstOrDefaultAsync(h => h.Cik == validatedCik);
        if (exact != null)
            return exact;

        var alternateCik = AlternateCikSpelling(validatedCik);
        return alternateCik == null
            ? null
            : await GetAll().FirstOrDefaultAsync(h => h.Cik == alternateCik);
    }

    // Each holder's newest stored 13F report date; an import of an older quarter must not override it.
    public async Task<Dictionary<Guid, DateOnly>> GetLatest13FReportDates(
        IReadOnlyCollection<Guid> holderIds,
        CancellationToken cancellationToken = default
    )
    {
        return await DbContext
            .Set<InstitutionalFiling>()
            .Where(f =>
                holderIds.Contains(f.InstitutionalHolderId) && f.FilingType == FilingType.Form13F
            )
            .GroupBy(f => f.InstitutionalHolderId)
            .Select(g => new { HolderId = g.Key, ReportDate = g.Max(f => f.ReportDate) })
            .ToDictionaryAsync(r => r.HolderId, r => r.ReportDate, cancellationToken);
    }

    // CIKs of every holder that filed at least one 13F report, as stored (either padding).
    public IQueryable<string> Get13FFilerCiks()
    {
        var filings = DbContext
            .Set<InstitutionalFiling>()
            .Where(f => f.FilingType == FilingType.Form13F);
        return GetAll()
            .Where(h => filings.Any(f => f.InstitutionalHolderId == h.Id))
            .Select(h => h.Cik);
    }

    // Holders whose identity numbers were never read from a cover page since IdentityAccession
    // existed, each with its newest 13F filings (latest report, then filing date, then accession).
    public async Task<List<HolderIdentityBackfillCandidate>> GetIdentityBackfillCandidates(
        int take,
        int filingsPerHolder,
        CancellationToken cancellationToken = default
    )
    {
        var filings = DbContext
            .Set<InstitutionalFiling>()
            .Where(f => f.FilingType == FilingType.Form13F);
        var holders = await GetAll()
            .Where(h =>
                h.IdentityAccession == null && filings.Any(f => f.InstitutionalHolderId == h.Id)
            )
            .OrderBy(h => h.Id)
            .Take(take)
            .Select(h => new
            {
                h.Id,
                h.Cik,
                h.Form13FFileNumber,
                h.CrdNumber,
                h.SecFileNumber,
            })
            .ToListAsync(cancellationToken);
        if (holders.Count == 0)
            return [];

        var holderIds = holders.Select(h => h.Id).ToList();
        var rows = await filings
            .Where(f => holderIds.Contains(f.InstitutionalHolderId))
            .Select(f => new
            {
                f.InstitutionalHolderId,
                f.AccessionNumber,
                f.ReportDate,
                f.FilingDate,
            })
            .ToListAsync(cancellationToken);
        var filingsByHolder = rows.GroupBy(r => r.InstitutionalHolderId)
            .ToDictionary(
                g => g.Key,
                g =>
                    (IReadOnlyList<HolderIdentityBackfillFiling>)
                        g.OrderByDescending(r => r.ReportDate)
                            .ThenByDescending(r => r.FilingDate)
                            .ThenByDescending(r => r.AccessionNumber, StringComparer.Ordinal)
                            .Take(filingsPerHolder)
                            .Select(r => new HolderIdentityBackfillFiling(
                                r.AccessionNumber,
                                r.FilingDate
                            ))
                            .ToList()
            );

        return holders
            .Where(h => filingsByHolder.ContainsKey(h.Id))
            .Select(h => new HolderIdentityBackfillCandidate(
                h.Id,
                h.Cik,
                h.Form13FFileNumber,
                h.CrdNumber,
                h.SecFileNumber,
                filingsByHolder[h.Id]
            ))
            .ToList();
    }

    // Writes a cover page's resolved identity numbers, unless an import stamped the holder first:
    // an import always reads a cover at least as new, so the backfill never overwrites it.
    public Task<int> ApplyBackfilledIdentity(
        Guid holderId,
        string accessionNumber,
        string form13FFileNumber,
        string crdNumber,
        string secFileNumber,
        CancellationToken cancellationToken = default
    )
    {
        return GetAll()
            .Where(h => h.Id == holderId && h.IdentityAccession == null)
            .ExecuteUpdateAsync(
                set =>
                    set.SetProperty(h => h.Form13FFileNumber, form13FFileNumber)
                        .SetProperty(h => h.CrdNumber, crdNumber)
                        .SetProperty(h => h.SecFileNumber, secFileNumber)
                        .SetProperty(h => h.IdentityAccession, accessionNumber),
                cancellationToken
            );
    }

    public async Task<List<InstitutionalHolder>> GetByCiks(
        IEnumerable<string> ciks,
        CancellationToken cancellationToken = default
    )
    {
        var requestedCiks = (ciks ?? [])
            .Select(CikNormalizer.Validate)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (requestedCiks.Count == 0 || requestedCiks.Any(cik => cik == null))
            return [];

        var candidateCiks = requestedCiks
            .SelectMany(cik => new[] { cik, AlternateCikSpelling(cik) })
            .Where(cik => cik != null)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var candidates = await GetAll()
            .Where(holder => candidateCiks.Contains(holder.Cik))
            .ToListAsync(cancellationToken);
        var byCik = candidates.ToDictionary(holder => holder.Cik, StringComparer.Ordinal);

        var selected = new List<InstitutionalHolder>(requestedCiks.Count);
        var selectedIds = new HashSet<Guid>();
        foreach (var requestedCik in requestedCiks)
        {
            if (!byCik.TryGetValue(requestedCik, out var holder))
            {
                var alternateCik = AlternateCikSpelling(requestedCik);
                if (alternateCik == null || !byCik.TryGetValue(alternateCik, out holder))
                    continue;
            }

            if (selectedIds.Add(holder.Id))
                selected.Add(holder);
        }

        return selected;
    }

    public static InstitutionalHolder MatchRequestedCik(
        IReadOnlyList<InstitutionalHolder> holders,
        string cik
    )
    {
        var validatedCik = CikNormalizer.Validate(cik);
        if (validatedCik == null)
            return null;

        var exact = holders.FirstOrDefault(holder => holder.Cik == validatedCik);
        if (exact != null)
            return exact;

        var alternateCik = AlternateCikSpelling(validatedCik);
        return alternateCik == null
            ? null
            : holders.FirstOrDefault(holder => holder.Cik == alternateCik);
    }

    public IQueryable<InstitutionalHolder> Search(string search)
    {
        var matches = SearchNameTokens(search, requireAll: true);
        var aliasCik = InstitutionalHolderSearchAliases.ResolveCik(search);
        var strict =
            aliasCik == null
                ? matches
                : matches.Concat(GetAll().Where(h => h.Cik == aliasCik)).Distinct();
        return SearchTerms.WithSparseAnyTokenFallback(
            strict,
            SearchNameTokens(search, requireAll: false)
        );
    }

    // Typeahead variant: matches a CIK prefix as well as a name substring so the
    // picker can resolve either "berk" or "1067983" to the same row. The user's
    // input is escaped first so '%' / '_' / '\\' in the query don't behave as LIKE
    // wildcards (e.g. "50%" would otherwise match every name).
    public IQueryable<InstitutionalHolder> SearchNameOrCik(string search)
    {
        return SearchTerms.WithSparseAnyTokenFallback(
            SearchNameOrCikStrict(search),
            SearchNameTokens(search, requireAll: false)
        );
    }

    // Resolution must never discard an unmatched word through discovery's any-token fallback:
    // "wrong Berkshire" is not an exact or unique all-token identity. Scoped tools call this
    // strict shape through ResolveNameOrCik and fail closed when it has multiple candidates.
    private IQueryable<InstitutionalHolder> SearchNameOrCikStrict(string search)
    {
        var nameMatches = SearchNameTokens(search, requireAll: true);
        var exactCik = NormalizeExactCikQuery(search);
        var identityMatches = GetAll().Where(_ => false);
        if (exactCik != null)
        {
            var primaryCikPrefix = $"{EscapeLikePattern(exactCik)}%";
            var alternateCik = AlternateCikSpelling(exactCik);
            var alternateCikPrefix =
                alternateCik == null ? null : $"{EscapeLikePattern(alternateCik)}%";
            identityMatches = GetAll()
                .Where(h =>
                    EF.Functions.ILike(h.Cik, primaryCikPrefix, LikePattern.EscapeChar)
                    || (
                        alternateCikPrefix != null
                        && EF.Functions.ILike(h.Cik, alternateCikPrefix, LikePattern.EscapeChar)
                    )
                );
        }

        var strict = nameMatches.Concat(identityMatches);
        var aliasCik = InstitutionalHolderSearchAliases.ResolveCik(search);
        if (aliasCik != null)
            strict = strict.Concat(GetAll().Where(h => h.Cik == aliasCik));
        return strict.Distinct();
    }

    private IQueryable<InstitutionalHolder> SearchNameTokens(string search, bool requireAll)
    {
        var tokens = SearchTerms.Tokenize(search);
        if (tokens.Count == 0 && !string.IsNullOrWhiteSpace(search))
            return GetAll().Where(_ => false);
        if (tokens.Count == 0)
            return requireAll ? GetAll() : GetAll().Where(_ => false);

        if (requireAll)
        {
            var matches = GetAll();
            foreach (var token in tokens)
            {
                var pattern = LikePattern.Contains(token);
                matches = matches.Where(h =>
                    EF.Functions.ILike(h.Name, pattern, LikePattern.EscapeChar)
                );
            }

            return matches;
        }

        var anyTokenMatches = GetAll().Where(_ => false);
        foreach (var token in tokens)
        {
            var pattern = LikePattern.Contains(token);
            anyTokenMatches = anyTokenMatches.Concat(
                GetAll().Where(h => EF.Functions.ILike(h.Name, pattern, LikePattern.EscapeChar))
            );
        }

        return anyTokenMatches.Distinct();
    }

    // CIKs are stored unpadded but SEC-canonical form zero-pads them to 10 digits (EDGAR and
    // most sources hand out '0001067983', not '1067983'), so an all-digit query strips its
    // leading zeros before becoming the CIK prefix. An all-zero query keeps the original
    // input — trimming it to empty would turn the prefix into a match-everything '%'.
    private static string NormalizeCikQuery(string search)
    {
        var trimmed = search?.Trim();
        if (string.IsNullOrEmpty(trimmed) || !trimmed.All(char.IsAsciiDigit))
            return search;
        var unpadded = trimmed.TrimStart('0');
        return unpadded.Length == 0 ? search : unpadded;
    }

    // A filer whose newest 13F quarter is within this window of the newest 13F quarter among
    // the matches is "live". The threshold compares report dates to report dates (never the
    // wall clock), so the effective rule is "at most one quarter behind the newest match":
    // consecutive quarter ends sit 90-92 days apart and two quarters sit 181-184 apart, and any
    // constant between those bands behaves identically. Mid filing season the flagship may not
    // have filed the newest quarter yet, and must not lose its bucket to a smaller filer that
    // filed a few days earlier.
    private const int LiveFilerWindowDays = 135;

    // Resolves a name/CIK query to filers ranked live-and-largest-first. Recency comes before
    // size: corporate re-registrations leave the old CIK dormant with its giant historical
    // filings intact, and pure size ranking then resolves the household name to the dead entity
    // forever — "BlackRock" answered a two-year-stale portfolio off the retired filer while the
    // live successor CIK filed on schedule. Within a bucket, size at the LATEST quarter ranks
    // (not the all-time maximum, which rewards a filer for a past it no longer has); a bare
    // famous name must still resolve to the flagship filer, not a small same-named RIA
    // ("Bridgewater" → Bridgewater Associates, LP, never Bridgewater Advisors Inc.). Filers
    // with no 13F rollup rows (13D/G-only filers) rank last; ties break on name length then
    // name so an exact name still beats longer decorated variants at equal size. The live
    // anchor is the newest quarter among the MATCHES, so the same filer can rank live for one
    // query and dormant for a narrower one — deliberate, so a defunct name still ranks.
    public async Task<List<InstitutionalHolder>> SearchNameOrCikLargestFirst(
        string search,
        int maxResults,
        CancellationToken cancellationToken = default
    ) =>
        (await SearchNameOrCikLargestFirstWithStats(search, maxResults, cancellationToken))
            .Select(m => m.Holder)
            .ToList();

    public async Task<List<InstitutionalHolderSearchMatch>> SearchNameOrCikLargestFirstWithStats(
        string search,
        int maxResults,
        CancellationToken cancellationToken = default
    ) => await RankWithStats(SearchNameOrCik(search), maxResults, cancellationToken);

    public async Task<List<InstitutionalHolderSearchMatch>> SearchNameOrCikLargestFirstWithStats(
        string search,
        IReadOnlySet<HolderEntityType> entityTypes,
        int maxResults,
        CancellationToken cancellationToken = default
    ) =>
        await RankWithStats(
            OfEntityTypes(SearchNameOrCik(search), entityTypes),
            maxResults,
            cancellationToken
        );

    // Holders whose profile has one of these entity types; Unknown also matches a holder not
    // yet profiled. Null types leave the source unfiltered.
    public IQueryable<InstitutionalHolder> OfEntityTypes(
        IQueryable<InstitutionalHolder> source,
        IReadOnlySet<HolderEntityType> entityTypes
    )
    {
        if (entityTypes == null)
            return source;
        var profiles = DbContext.Set<InstitutionalHolderProfile>();
        var listed = entityTypes.ToArray();
        return entityTypes.Contains(HolderEntityType.Unknown)
            ? source.Where(holder =>
                profiles.Any(profile =>
                    profile.InstitutionalHolderId == holder.Id
                    && listed.Contains(profile.EntityType)
                ) || !profiles.Any(profile => profile.InstitutionalHolderId == holder.Id)
            )
            : source.Where(holder =>
                profiles.Any(profile =>
                    profile.InstitutionalHolderId == holder.Id
                    && listed.Contains(profile.EntityType)
                )
            );
    }

    // Each listed holder's profiled entity type; a holder not yet profiled is absent. Only the
    // type is read: the dictionary selectors alone loaded and tracked every whole profile.
    public Task<Dictionary<Guid, HolderEntityType>> GetEntityTypes(
        IReadOnlyCollection<Guid> holderIds,
        CancellationToken cancellationToken = default
    ) =>
        DbContext
            .Set<InstitutionalHolderProfile>()
            .Where(profile => holderIds.Contains(profile.InstitutionalHolderId))
            .Select(profile => new { profile.InstitutionalHolderId, profile.EntityType })
            .ToDictionaryAsync(
                profile => profile.InstitutionalHolderId,
                profile => profile.EntityType,
                cancellationToken
            );

    // The holder's entity type, null when it is not yet profiled.
    public Task<HolderEntityType?> GetEntityType(
        InstitutionalHolder holder,
        CancellationToken cancellationToken = default
    ) =>
        GetProfile(holder)
            .Select(profile => (HolderEntityType?)profile.EntityType)
            .FirstOrDefaultAsync(cancellationToken);

    public IQueryable<InstitutionalHolderProfile> GetProfile(InstitutionalHolder holder) =>
        DbContext
            .Set<InstitutionalHolderProfile>()
            .Where(profile => profile.InstitutionalHolderId == holder.Id);

    // The Form ADV history a profile's adviser CRD links to, for point-in-time client bases.
    public IQueryable<FormAdvAdviserVersion> GetAdviserVersions() =>
        DbContext.Set<FormAdvAdviserVersion>();

    public IQueryable<FormAdvClientTypeAum> GetAdviserClientTypes() =>
        DbContext.Set<FormAdvClientTypeAum>();

    public IQueryable<FormAdvPrivateFundFiling> GetPrivateFundFilings() =>
        DbContext.Set<FormAdvPrivateFundFiling>();

    public IQueryable<FormAdvRosterImport> GetAdviserRosters() =>
        DbContext.Set<FormAdvRosterImport>();

    // Distinct adviser CRDs referenced by any profiled holder, for bulk Form ADV snapshots.
    public IQueryable<int> GetAdviserProfileCrds() =>
        DbContext
            .Set<InstitutionalHolderProfile>()
            .Where(profile => profile.AdviserCrd != null)
            .Select(profile => profile.AdviserCrd.Value)
            .Distinct();

    // Cheap version stamp for Form ADV roster and Schedule D private-fund caches: 166-row roster
    // table plus two backward index-only seeks on (Registration, FilingId).
    public async Task<string> GetFormAdvStamp(CancellationToken cancellationToken = default)
    {
        var rosters = await DbContext
            .Set<FormAdvRosterImport>()
            .AsNoTracking()
            .Select(r => new { r.ReportDate, r.VersionedAt })
            .ToListAsync(cancellationToken);
        var maxVersionedTicks = rosters
            .Where(r => r.VersionedAt.HasValue)
            .Select(r => r.VersionedAt.Value.Ticks)
            .DefaultIfEmpty(0L)
            .Max();
        var maxReportDay = rosters.Select(r => r.ReportDate.DayNumber).DefaultIfEmpty(0).Max();
        var maxRegisteredFiling = await DbContext
            .Set<FormAdvPrivateFundFiling>()
            .AsNoTracking()
            .Where(f => f.Registration == FormAdvRegistration.Registered)
            .OrderByDescending(f => f.FilingId)
            .Select(f => (int?)f.FilingId)
            .FirstOrDefaultAsync(cancellationToken);
        var maxExemptFiling = await DbContext
            .Set<FormAdvPrivateFundFiling>()
            .AsNoTracking()
            .Where(f => f.Registration == FormAdvRegistration.ExemptReporting)
            .OrderByDescending(f => f.FilingId)
            .Select(f => (int?)f.FilingId)
            .FirstOrDefaultAsync(cancellationToken);
        return string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{rosters.Count}:{maxVersionedTicks}:{maxReportDay}:{maxRegisteredFiling ?? 0}:{maxExemptFiling ?? 0}"
        );
    }

    // The holder's measured quarters, one row per closed quarter the intelligence drain computed.
    public IQueryable<HolderQuarterlyMetrics> GetQuarterlyMetrics(InstitutionalHolder holder) =>
        DbContext
            .Set<HolderQuarterlyMetrics>()
            .Where(metrics => metrics.InstitutionalHolderId == holder.Id);

    // The holder's active share against each benchmark, one row per benchmark per measured quarter.
    public IQueryable<HolderQuarterlyBenchmarkActiveShare> GetQuarterlyBenchmarkActiveShares(
        InstitutionalHolder holder
    ) =>
        DbContext
            .Set<HolderQuarterlyBenchmarkActiveShare>()
            .Where(row => row.InstitutionalHolderId == holder.Id);

    // The listed holders' profiles; a holder not yet profiled has none.
    public IQueryable<InstitutionalHolderProfile> GetProfiles(
        IReadOnlyCollection<Guid> holderIds
    ) =>
        DbContext
            .Set<InstitutionalHolderProfile>()
            .Where(profile => holderIds.Contains(profile.InstitutionalHolderId));

    // The listed holders' measurements in the listed quarters.
    public IQueryable<HolderQuarterlyMetrics> GetQuarterlyMetrics(
        IReadOnlyCollection<Guid> holderIds,
        IReadOnlyCollection<DateOnly> reportDates
    ) =>
        DbContext
            .Set<HolderQuarterlyMetrics>()
            .Where(metrics =>
                reportDates.Contains(metrics.ReportDate)
                && holderIds.Contains(metrics.InstitutionalHolderId)
            );

    // The closed quarters the intelligence drain has computed at least once.
    public IQueryable<HolderIntelligenceQuarterState> GetComputedIntelligenceQuarters() =>
        DbContext.Set<HolderIntelligenceQuarterState>().Where(state => state.ComputedAt != null);

    // Every filer's measurements in one quarter.
    public IQueryable<HolderQuarterlyMetrics> GetQuarterlyMetrics(DateOnly reportDate) =>
        DbContext.Set<HolderQuarterlyMetrics>().Where(metrics => metrics.ReportDate == reportDate);

    // Every filer's measurements in the listed quarters.
    public IQueryable<HolderQuarterlyMetrics> GetQuarterlyMetrics(
        IReadOnlyCollection<DateOnly> reportDates
    ) =>
        DbContext
            .Set<HolderQuarterlyMetrics>()
            .Where(metrics => reportDates.Contains(metrics.ReportDate));

    // The profiles of the filers measured in one quarter, joined on the server.
    public IQueryable<InstitutionalHolderProfile> GetProfilesMeasuredIn(DateOnly reportDate) =>
        DbContext
            .Set<InstitutionalHolderProfile>()
            .Where(profile =>
                DbContext
                    .Set<HolderQuarterlyMetrics>()
                    .Any(metrics =>
                        metrics.ReportDate == reportDate
                        && metrics.InstitutionalHolderId == profile.InstitutionalHolderId
                    )
            );

    // Every filer's per-sector buying and selling in one quarter.
    public IQueryable<HolderQuarterlySectorFlow> GetSectorFlows(DateOnly reportDate) =>
        DbContext.Set<HolderQuarterlySectorFlow>().Where(flow => flow.ReportDate == reportDate);

    // The newest measured quarter on or before the date, null when none is measured yet.
    public Task<DateOnly?> GetLatestMetricsReportDate(
        DateOnly onOrBefore,
        CancellationToken cancellationToken = default
    ) =>
        DbContext
            .Set<HolderQuarterlyMetrics>()
            .Where(metrics => metrics.ReportDate <= onOrBefore)
            .MaxAsync(metrics => (DateOnly?)metrics.ReportDate, cancellationToken);

    // Each listed holder's style band in one measured quarter; a holder not measured is absent.
    // Only the band is read, for the same reason as the entity types.
    public Task<Dictionary<Guid, HolderStyleBand>> GetStyleBands(
        IReadOnlyCollection<Guid> holderIds,
        DateOnly reportDate,
        CancellationToken cancellationToken = default
    ) =>
        DbContext
            .Set<HolderQuarterlyMetrics>()
            .Where(metrics =>
                metrics.ReportDate == reportDate
                && holderIds.Contains(metrics.InstitutionalHolderId)
            )
            .Select(metrics => new { metrics.InstitutionalHolderId, metrics.StyleBand })
            .ToDictionaryAsync(
                metrics => metrics.InstitutionalHolderId,
                metrics => metrics.StyleBand,
                cancellationToken
            );

    // The holder's current successions, as predecessor or successor.
    public IQueryable<HolderSuccession> GetSuccessions(InstitutionalHolder holder) =>
        DbContext
            .Set<HolderSuccession>()
            .Where(succession =>
                succession.PredecessorHolderId == holder.Id
                || succession.SuccessorHolderId == holder.Id
            )
            .StillSucceeded(DbContext);

    // The current successions of these predecessors.
    public IQueryable<HolderSuccession> GetSuccessionsOf(
        IReadOnlyCollection<Guid> predecessorIds
    ) =>
        DbContext
            .Set<HolderSuccession>()
            .Where(succession => predecessorIds.Contains(succession.PredecessorHolderId))
            .StillSucceeded(DbContext);

    /// <summary>
    /// A content hash of the successions still in force: a predecessor that has since filed a 13F
    /// for its successor's first quarter drops out, whatever quarter that is, before the next
    /// refresh rewrites the table.
    /// </summary>
    public Task<decimal> GetLiveSuccessionsHash(CancellationToken cancellationToken = default) =>
        DbContext
            .Set<HolderSuccession>()
            .StillSucceeded(DbContext)
            .SumAsync(
                succession =>
                    (decimal)
                        HoldingsDbFunctions.HashText(
                            succession.PredecessorHolderId + "|" + succession.SuccessorHolderId,
                            0
                        ),
                cancellationToken
            );

    /// <summary>
    /// A content hash of every holder's identity and labels (id, CIK, name, state or country), so a
    /// renamed holder, or one created for a CIK a list already names, changes it.
    /// </summary>
    public Task<decimal> GetIdentityHash(CancellationToken cancellationToken = default) =>
        DbContext
            .Set<InstitutionalHolder>()
            .SumAsync(
                holder =>
                    (decimal)
                        HoldingsDbFunctions.HashText(
                            holder.Id
                                + "|"
                                + (holder.Cik ?? "")
                                + "|"
                                + (holder.Name ?? "")
                                + "|"
                                + (holder.StateOrCountry ?? ""),
                            0
                        ),
                cancellationToken
            );

    /// <summary>When the stored parent rollups were last replaced; null before the first refresh.</summary>
    public Task<DateTime?> GetRollupsComputedAt(CancellationToken cancellationToken = default) =>
        DbContext
            .Set<HolderRollup>()
            .Select(rollup => (DateTime?)rollup.ComputedAt)
            .MaxAsync(cancellationToken);

    /// <summary>The stored parent rollups of these canonical CIKs.</summary>
    public IQueryable<HolderRollup> GetRollups(IReadOnlyCollection<string> canonicalCiks) =>
        DbContext.Set<HolderRollup>().Where(rollup => canonicalCiks.Contains(rollup.Cik));

    /// <summary>
    /// The confirmed link evidence naming this canonical CIK as parent, of these kinds, for these
    /// quarters.
    /// </summary>
    public IQueryable<HolderLinkEvidence> GetConfirmedLinkEvidenceByParent(
        string canonicalParentCik,
        IReadOnlyCollection<HolderLinkKind> kinds,
        IReadOnlyCollection<DateOnly> reportDates
    ) =>
        DbContext
            .Set<HolderLinkEvidence>()
            .Where(evidence =>
                evidence.ParentCik == canonicalParentCik
                && evidence.Confirmed
                && kinds.Contains(evidence.Kind)
                && evidence.ReportDate != null
                && reportDates.Contains(evidence.ReportDate.Value)
            );

    /// <summary>The stored 13F filer links of these fund series.</summary>
    public IQueryable<FundSeriesHolderLink> GetFundSeriesLinks(
        IReadOnlyCollection<string> seriesIds
    ) => DbContext.Set<FundSeriesHolderLink>().Where(link => seriesIds.Contains(link.SeriesId));

    private async Task<List<InstitutionalHolderSearchMatch>> RankWithStats(
        IQueryable<InstitutionalHolder> source,
        int maxResults,
        CancellationToken cancellationToken
    )
    {
        var matches = await source.Select(h => new { h.Id, h.Name }).ToListAsync(cancellationToken);
        if (matches.Count == 0)
            return [];

        var ids = matches.Select(m => m.Id).ToList();
        // 13F rows ONLY: the rollup also carries Schedule 13D/G rows, whose event dates are
        // always fresher than the last quarter end and whose TotalValue is one stake — ranked
        // unfiltered, "Millennium" resolves to whichever namesake filed a 13D/G most recently
        // instead of the $79B flagship. (Rows predating the FilingType column default to 13F
        // until the worker's backfill restamps them — the pre-existing failure mode, healed
        // within its first pass.)
        var thirteenFRollups = DbContext
            .Set<InstitutionalFiling>()
            .Where(f =>
                ids.Contains(f.InstitutionalHolderId) && f.FilingType == FilingType.Form13F
            );

        // One row per holder, aggregated in SQL: the newest reported quarter, with every
        // accession rollup in that quarter summed. A NEW HOLDINGS amendment deliberately leaves
        // disjoint positions split between the original and amendment accessions, so taking one
        // accession (or Max) understates both AUM and breadth. A grouped-subquery join keeps a
        // broad match set from materialising every (holder, quarter) pair client-side.
        var latestQuarters = thirteenFRollups
            .GroupBy(f => f.InstitutionalHolderId)
            .Select(g => new { Id = g.Key, Latest = g.Max(f => f.ReportDate) });
        var stats = await (
            from f in thirteenFRollups
            join l in latestQuarters
                on new { Id = f.InstitutionalHolderId, Date = f.ReportDate } equals new
                {
                    l.Id,
                    Date = l.Latest,
                }
            group f by f.InstitutionalHolderId into g
            select new
            {
                Id = g.Key,
                LatestReportDate = g.Max(f => f.ReportDate),
                SizeAtLatest = g.Sum(f => f.TotalValue),
                PositionCountAtLatest = g.Sum(f => f.PositionCount),
            }
        ).ToListAsync(cancellationToken);

        var statsByHolder = stats.ToDictionary(
            s => s.Id,
            s => (s.LatestReportDate, s.SizeAtLatest, s.PositionCountAtLatest)
        );

        // The live window anchors on the newest quarter among the MATCHES, so an all-dormant
        // match set (a genuinely defunct name) still ranks sensibly instead of losing its
        // bucket to an empty threshold.
        var liveThreshold =
            statsByHolder.Count > 0
                ? statsByHolder.Values.Max(s => s.LatestReportDate).AddDays(-LiveFilerWindowDays)
                : DateOnly.MinValue;

        var topIds = matches
            .OrderByDescending(m =>
                statsByHolder.TryGetValue(m.Id, out var s) && s.LatestReportDate >= liveThreshold
            )
            .ThenByDescending(m =>
                statsByHolder.TryGetValue(m.Id, out var s) ? s.SizeAtLatest : -1L
            )
            .ThenBy(m => m.Name.Length)
            .ThenBy(m => m.Name, StringComparer.Ordinal)
            .Take(maxResults)
            .Select(m => m.Id)
            .ToList();

        var holders = await GetAll()
            .Where(h => topIds.Contains(h.Id))
            .ToListAsync(cancellationToken);
        var holdersById = holders.ToDictionary(h => h.Id);
        return topIds
            .Select(id =>
            {
                var hasStats = statsByHolder.TryGetValue(id, out var holderStats);
                return new InstitutionalHolderSearchMatch
                {
                    Holder = holdersById[id],
                    LatestReportDate = hasStats ? holderStats.LatestReportDate : null,
                    ReportedAum = hasStats ? holderStats.SizeAtLatest : null,
                    PositionCount = hasStats ? holderStats.PositionCountAtLatest : null,
                };
            })
            .ToList();
    }

    /// <summary>
    /// Resolves an exact legal name, exact CIK, or verified brand alias. A unique partial match
    /// also resolves; multiple partial matches remain explicit candidates so callers cannot
    /// silently run a portfolio query against the wrong filer.
    /// </summary>
    public async Task<InstitutionalHolderResolution> ResolveNameOrCik(
        string search,
        int maxCandidates = 5,
        CancellationToken cancellationToken = default
    )
    {
        var normalized = SearchTerms.Normalize(search);
        var exactCik = NormalizeExactCikQuery(search);
        if (exactCik != null)
        {
            var identity = await RankWithStats(
                GetAll().Where(h => h.Cik == exactCik),
                2,
                cancellationToken
            );
            if (identity.Count == 1)
            {
                return new InstitutionalHolderResolution
                {
                    Selected = identity[0],
                    Candidates = identity,
                };
            }

            var alternateCik = AlternateCikSpelling(exactCik);
            if (alternateCik != null)
            {
                var alternate = await RankWithStats(
                    GetAll().Where(h => h.Cik == alternateCik),
                    2,
                    cancellationToken
                );
                if (alternate.Count == 1)
                {
                    return new InstitutionalHolderResolution
                    {
                        Selected = alternate[0],
                        Candidates = alternate,
                    };
                }
            }
        }

        var nameCandidates = await SearchNameOrCikStrict(search ?? string.Empty)
            .Select(h => new { h.Id, h.Name })
            .ToListAsync(cancellationToken);
        var trimmed = search?.Trim();
        var literalExactIds = nameCandidates
            .Where(m => string.Equals(m.Name?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
            .Select(m => m.Id)
            .ToList();
        if (literalExactIds.Count > 0)
            return await BuildExactResolution(literalExactIds, maxCandidates, cancellationToken);

        var normalizedExactIds = nameCandidates
            .Where(m => SearchTerms.Normalize(m.Name) == normalized)
            .Select(m => m.Id)
            .ToList();
        if (normalizedExactIds.Count > 0)
            return await BuildExactResolution(normalizedExactIds, maxCandidates, cancellationToken);

        // A name of several words that exactly one filer carries word for word is that filer:
        // the substring match also admits a filer holding a word only inside another one
        // ("PL Capital Advisors" against "Capital Planning Advisors").
        var words = SearchTerms.Tokenize(search);
        if (words.Count > 1)
        {
            var wholeWordIds = nameCandidates
                .Where(m => words.All(SearchTerms.Tokenize(m.Name).Contains))
                .Select(m => m.Id)
                .ToList();
            if (wholeWordIds.Count == 1)
                return await BuildExactResolution(wholeWordIds, maxCandidates, cancellationToken);
        }

        var aliasCik = InstitutionalHolderSearchAliases.ResolveCik(search);
        if (aliasCik != null)
        {
            var alias = await RankWithStats(
                GetAll().Where(h => h.Cik == aliasCik),
                2,
                cancellationToken
            );
            if (alias.Count == 1)
            {
                return new InstitutionalHolderResolution
                {
                    Selected = alias[0],
                    Candidates = alias,
                };
            }
        }

        var candidateIds = nameCandidates.Select(m => m.Id).ToList();
        var ranked = await RankWithStats(
            GetAll().Where(h => candidateIds.Contains(h.Id)),
            Math.Max(25, maxCandidates),
            cancellationToken
        );
        if (ranked.Count == 0)
            return new InstitutionalHolderResolution();

        if (ranked.Count == 1)
        {
            return new InstitutionalHolderResolution { Selected = ranked[0], Candidates = ranked };
        }

        return new InstitutionalHolderResolution
        {
            Candidates = ranked.Take(Math.Max(1, maxCandidates)).ToList(),
        };
    }

    private async Task<InstitutionalHolderResolution> BuildExactResolution(
        List<Guid> exactIds,
        int maxCandidates,
        CancellationToken cancellationToken
    )
    {
        var exact = await RankWithStats(
            GetAll().Where(h => exactIds.Contains(h.Id)),
            Math.Max(1, maxCandidates),
            cancellationToken
        );
        return new InstitutionalHolderResolution
        {
            Selected = exactIds.Count == 1 ? exact[0] : null,
            Candidates = exact.Take(Math.Max(1, maxCandidates)).ToList(),
        };
    }

    private static string NormalizeExactCikQuery(string search) => CikNormalizer.Validate(search);

    // Both padded and unpadded CIK spellings exist in the holder table. Exact input wins;
    // this alternate is consulted only when the exact spelling has no row.
    public static string AlternateCikSpelling(string exactCik)
    {
        if (exactCik == null)
            return null;

        var unpadded = NormalizeCikQuery(exactCik);
        if (unpadded != exactCik)
            return unpadded;
        if (exactCik.All(char.IsAsciiDigit) && exactCik.Any(c => c != '0'))
        {
            var padded = exactCik.PadLeft(10, '0');
            return padded == exactCik ? null : padded;
        }

        return null;
    }

    // Local alias over the shared escaper, kept so SearchNameOrCik reads as one concept.
    private static string EscapeLikePattern(string input) => LikePattern.Escape(input);

    // Distinct non-empty state/country codes across the filer universe, used to
    // populate the location filter dropdown on the institutions index so the user
    // picks from values that actually exist rather than typing a free-form code.
    public IQueryable<string> DistinctStatesOrCountries()
    {
        return GetAll()
            .Where(h => h.StateOrCountry != null && h.StateOrCountry != "")
            .Select(h => h.StateOrCountry)
            .Distinct();
    }
}

internal static class InstitutionalHolderSearchAliases
{
    private static readonly IReadOnlyDictionary<string, string> Ciks = new Dictionary<
        string,
        string
    >(StringComparer.OrdinalIgnoreCase)
    {
        // Fidelity's flagship 13F filer is legally named FMR LLC, so the brand
        // word does not occur in its filed name.
        ["fidelity"] = "315066",
        ["fmr fidelity"] = "315066",
        ["fidelity fmr"] = "315066",
        ["vanguard"] = "102909",
        ["vanguard group"] = "102909",
        ["vanguard group inc"] = "102909",
        ["blackrock"] = "2012383",
        ["blackrock inc"] = "2012383",
    };

    public static string ResolveCik(string query) =>
        Ciks.GetValueOrDefault(SearchTerms.Normalize(query));
}

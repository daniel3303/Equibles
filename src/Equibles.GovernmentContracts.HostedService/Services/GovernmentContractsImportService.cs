using System.Net;
using Equibles.Core.AutoWiring;
using Equibles.Core.Configuration;
using Equibles.Core.Extensions;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.GovernmentContracts.Data.Models;
using Equibles.GovernmentContracts.HostedService.Configuration;
using Equibles.GovernmentContracts.Repositories;
using Equibles.Integrations.GovernmentContracts.Contracts;
using Equibles.Integrations.GovernmentContracts.Models;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Equibles.GovernmentContracts.HostedService.Services;

[Service]
public class GovernmentContractsImportService : IImporter
{
    private const int InsertBatchSize = 1000;

    // How many windows in a row may fail before the scan treats the failure as source-wide and
    // aborts the cycle. Low enough that a fan-out costs a handful of Error rows instead of
    // thousands, high enough that a short run of genuinely bad days does not stop the scan.
    private const int MaxConsecutiveWindowFailures = 5;

    // USAspending rejects action-date searches earlier than its federal-award data epoch.
    private static readonly DateOnly UsaSpendingMinimumActionDate = new(2007, 10, 1);

    // Single well-known row that persists the forward award scan's resume point.
    private const string ScanStateName = "award-scan";

    // This import reads and writes US awards only; Canadian awards have their own lane and must
    // never move the US resume point or count as US history.
    private const string UsCountryCode = "US";

    // Version of the recipient-matching rules (normaliser + parent fallback). Unmatched
    // awards are dropped, not stored, so a matching improvement is invisible to history
    // until the range is re-walked: bump this when matching can newly resolve recipients it
    // previously dropped, and the next cycle pulls the cursor back to the epoch once
    // (deduplicated by AwardUniqueKey). Version 1 is the original exact-name matching;
    // 2 added the 2-character key floor, EDGAR slash-marker stripping, and SAM
    // parent-fallback resolution; 3 drops self entries beside a different current parent.
    internal const int RecipientMatchingVersion = SelfParentHistoryVersion;

    // Stored versions below this also purge cached parentless answers, which predate the rule.
    internal const int SelfParentHistoryVersion = 3;

    // Re-fetch a cached recipient-parent profile at point of use once it is older than
    // this — acquisitions move subsidiaries between listed parents, and a permanently
    // stale row would mis-attribute every future award. Encounter-driven, so recipients
    // that stop appearing cost nothing.
    private const int ParentCacheStalenessDays = 180;

    // A failure row (ProfileFetchFailed) re-resolves much sooner: it records an
    // unavailability, not a reading, so it should not silence the recipient for the full
    // staleness window if the server-side fault clears.
    private const int FailedProfileRetryDays = 7;

    // How many recipients per window may have their profile fetch fail server-side before
    // the failure stops looking recipient-specific and starts looking like a source
    // outage. Isolated poisoned profiles (USAspending 502s some individual recipients
    // permanently) are skipped with a short-TTL failure row so one broken profile can
    // never wedge the scan; past this budget the window fails and the checkpoint
    // machinery re-covers it — an outage must never mass-cache "no parent" answers.
    private const int MaxProfileFailuresPerWindow = 3;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<GovernmentContractsImportService> _logger;
    private readonly IUsaSpendingClient _client;
    private readonly RecipientResolver _resolver;
    private readonly GovernmentContractsScraperOptions _options;
    private readonly WorkerOptions _workerOptions;
    private readonly ErrorReporter _errorReporter;

    public GovernmentContractsImportService(
        IServiceScopeFactory scopeFactory,
        ILogger<GovernmentContractsImportService> logger,
        IUsaSpendingClient client,
        RecipientResolver resolver,
        IOptions<GovernmentContractsScraperOptions> options,
        IOptions<WorkerOptions> workerOptions,
        ErrorReporter errorReporter
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _client = client;
        _resolver = resolver;
        _options = options.Value;
        _workerOptions = workerOptions.Value;
        _errorReporter = errorReporter;
    }

    public async Task Import(CancellationToken cancellationToken)
    {
        var recipientLookup = await _resolver.BuildLookup(cancellationToken);
        if (recipientLookup.Count == 0)
        {
            _logger.LogWarning(
                "Government contracts import: the CommonStock universe is empty; skipping cycle"
            );
            return;
        }

        await ApplyMatchingVersionReset(cancellationToken);

        var startDate = await DetermineStartDate(cancellationToken);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        if (startDate > today)
        {
            _logger.LogInformation("Government contracts import: already up to date");
            return;
        }

        _logger.LogInformation(
            "Government contracts import: scanning {Start}..{Today} (>= ${Min:N0}) against {Count} companies",
            startDate,
            today,
            _options.MinimumAwardAmount,
            recipientLookup.Count
        );

        var windowDays = Math.Max(1, _options.WindowDays);
        var totalInserted = 0;

        // The checkpoint records the CONTIGUOUS fully-scanned frontier, so it may only advance
        // while every window behind it has succeeded. On the first failure of a cycle the
        // frontier is pulled back behind that window and stops advancing: later windows still
        // run (their awards are ingested and deduplicated by AwardUniqueKey), but the resume
        // point stays behind the hole so the next cycle re-covers it. Leaving the frontier past
        // a failed window would silently lose its awards once it fell outside the trailing
        // rescan lookback.
        var frontierIsContiguous = true;

        // A backfill (above all the matching-version epoch rescan) runs thousands of
        // windows in one cycle; a periodic marker keeps a multi-hour walk distinguishable
        // from a hang.
        var windowsCompleted = 0;

        // Nothing stepped over may fan out across the range. 422 is USAspending's validation
        // rejection for the WHOLE request, not just its dates, so a bad request-invariant field
        // (a filter shape, an award-type code, an out-of-range amount bound) 422s on every
        // window alike — and stepping over each of ~6,900 of them would write an Error row
        // apiece while the worker still saw a successful cycle. Past this many consecutive
        // window failures the pattern is the source, not the window: stop and let the worker's
        // failure streak back off. Counted consecutively so a scan pockmarked with isolated bad
        // days still completes.
        var consecutiveWindowFailures = 0;

        // Recipient-parent resolutions already read or fetched THIS cycle, so a recipient
        // appearing in many windows costs one profile lookup per cycle at most. Keyed by
        // USAspending's level-qualified recipient hash.
        var parentCache = new Dictionary<string, GovernmentContractRecipientParent>(
            StringComparer.Ordinal
        );

        for (
            var windowStart = startDate;
            windowStart <= today;
            windowStart = windowStart.AddDays(windowDays)
        )
        {
            cancellationToken.ThrowIfCancellationRequested();

            var windowEnd = windowStart.AddDays(windowDays - 1);
            if (windowEnd > today)
                windowEnd = today;

            try
            {
                totalInserted += await ImportWindow(
                    windowStart,
                    windowEnd,
                    recipientLookup,
                    parentCache,
                    cancellationToken
                );

                // The window completed — advance the resumable checkpoint even when it
                // inserted nothing, so an empty or all-non-public window (and, above all, a
                // later transport abort in this same cycle) can't rewind the scan to here.
                // This is decoupled from MAX(ActionDate), which only moves on an insert.
                if (frontierIsContiguous)
                    await AdvanceCheckpoint(windowEnd);

                consecutiveWindowFailures = 0;

                if (++windowsCompleted % 250 == 0)
                {
                    _logger.LogInformation(
                        "Government contracts import: {Windows} windows scanned, at {WindowEnd} "
                            + "({Inserted} awards persisted so far)",
                        windowsCompleted,
                        windowEnd,
                        totalInserted
                    );
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(
                    ex,
                    "Government contracts import failed for window {Start}..{End}",
                    windowStart,
                    windowEnd
                );

                // Anything the classifier calls systemic says nothing about this window and
                // everything about the source: the remaining windows would fail identically,
                // and re-entering the client's retry ladder for each of them only hammers an
                // API that already told us to stop. Rethrow so the worker's consecutive-failure
                // streak owns reporting and backoff. Only a 422 — USAspending rejecting THIS
                // window's own date filters — is stepped over: report it, pull the frontier
                // back behind it, and scan the rest.
                if (
                    ex is HttpRequestException httpException
                    && IsSystemicHttpFailure(httpException)
                )
                {
                    _logger.LogWarning(
                        "Government contracts import: aborting this cycle after a systemic failure "
                            + "({StatusCode}); remaining windows will be retried on the next run",
                        httpException.StatusCode?.ToString() ?? "no response"
                    );
                    throw;
                }

                if (frontierIsContiguous)
                {
                    // The first hole this cycle. Windows run oldest-first, so this is the
                    // earliest unresolved day — pull the frontier back behind it and stop
                    // advancing for the rest of the cycle. Freezing alone is not enough: once
                    // the scan has caught up, the checkpoint LEADS the trailing-rescan window,
                    // so a failure inside that window is already behind the frontier and the
                    // next cycle would step straight over it as the lookback slid forward.
                    frontierIsContiguous = false;
                    await RetractCheckpoint(windowStart.AddDays(-1));
                }

                await _errorReporter.Report(
                    ErrorSource.GovernmentContractsScraper,
                    "GovernmentContractsImport.ImportWindow",
                    ex,
                    $"window: {windowStart}..{windowEnd}"
                );

                if (++consecutiveWindowFailures >= MaxConsecutiveWindowFailures)
                {
                    _logger.LogWarning(
                        "Government contracts import: aborting this cycle after {Count} "
                            + "consecutive window failures; the failure is source-wide, not "
                            + "window-specific",
                        consecutiveWindowFailures
                    );
                    throw;
                }
            }
        }

        _logger.LogInformation(
            "Government contracts import complete: {Count} new awards persisted",
            totalInserted
        );
    }

    /// <summary>
    /// Does this HTTP failure condemn the whole cycle, or only the window that produced it?
    ///
    /// Systemic is the DEFAULT, and deliberately so. Stepping over a failure only makes sense
    /// when we know it is about the dates we asked for; for anything else, continuing fans the
    /// same failure out across every remaining window — up to ~6,900 of them from the 2007
    /// epoch at the default one-day width — writing an Error row each time while the source is
    /// telling us to stop. A systemic abort instead hands the outage to the worker's
    /// consecutive-failure streak, which reports once and backs off.
    ///
    /// 422 is the sole request-level exit: it is USAspending's validation rejection of the
    /// window's own filters, the failure this classifier exists for (an action-date range below
    /// the 2007-10-01 epoch). 400 stays systemic even though it reads "malformed" — the fields
    /// it most likely refers to (filter shape, award-type codes) are identical in every window,
    /// so treating it as window-level would fan out a source-wide defect.
    /// </summary>
    private static bool IsSystemicHttpFailure(HttpRequestException exception) =>
        exception.StatusCode != HttpStatusCode.UnprocessableEntity;

    private async Task<int> ImportWindow(
        DateOnly windowStart,
        DateOnly windowEnd,
        IReadOnlyDictionary<string, Guid> recipientLookup,
        Dictionary<string, GovernmentContractRecipientParent> parentCache,
        CancellationToken cancellationToken
    )
    {
        var awards = await _client.GetContractAwards(
            windowStart,
            windowEnd,
            _options.MinimumAwardAmount,
            cancellationToken
        );
        if (awards.Count == 0)
            return 0;

        // Resolve to public companies, map, and de-duplicate within the batch by unique key.
        // Direct name matches first; recipients whose own name matched nothing get a second
        // chance through their SAM-registered parent (operating subsidiaries — "CACI Inc -
        // Federal" — award under names our CommonStock universe never carries).
        var unmatched = new List<UsaSpendingAwardRecord>();
        var mapped = new Dictionary<string, GovernmentContract>(StringComparer.Ordinal);
        foreach (var award in awards)
        {
            var commonStockId = RecipientResolver.Resolve(award.RecipientName, recipientLookup);
            if (commonStockId == null)
            {
                if (award.RecipientId != null)
                    unmatched.Add(award);
                continue;
            }

            var entity = UsaSpendingAwardMapper.Map(award, commonStockId.Value);
            if (entity != null)
                mapped[entity.AwardUniqueKey] = entity;
        }

        if (unmatched.Count > 0)
        {
            // A profile fetch that fails transport-level propagates out of here like the
            // award search itself: non-422 is systemic, so the CYCLE aborts and the
            // checkpoint machinery re-covers this window next cycle — an outage can never
            // silently drop its parent-resolved awards. (Accepted trade-off: a recipient
            // whose profile deterministically fails non-404 stalls ingestion at this
            // window until the source recovers — freshness loss, never data loss.) A 404
            // never reaches this path; the client answers it as a null profile, cached as
            // parentless.
            await ResolveParents(unmatched, parentCache, cancellationToken);

            foreach (var award in unmatched)
            {
                if (!parentCache.TryGetValue(award.RecipientId, out var parent))
                    continue;
                var commonStockId = RecipientResolver.ResolveViaParents(
                    SplitParentNames(parent.ParentNames),
                    recipientLookup
                );
                if (commonStockId == null)
                    continue;

                var entity = UsaSpendingAwardMapper.Map(award, commonStockId.Value);
                if (entity != null)
                    mapped[entity.AwardUniqueKey] = entity;
            }
        }

        if (mapped.Count == 0)
            return 0;

        var existingKeys = await RefreshStoredAwards(mapped, cancellationToken);
        var toInsert = mapped.Values.Where(c => !existingKeys.Contains(c.AwardUniqueKey)).ToList();
        if (toInsert.Count == 0)
            return 0;

        var inserted = await BatchPersister.Persist<
            GovernmentContract,
            GovernmentContractRepository
        >(toInsert, InsertBatchSize, _scopeFactory);

        _logger.LogDebug(
            "Government contracts {Start}..{End}: {Inserted} new of {Matched} matched ({Fetched} fetched)",
            windowStart,
            windowEnd,
            inserted,
            mapped.Count,
            awards.Count
        );
        return inserted;
    }

    /// <summary>
    /// Ensure every unmatched award's recipient has a parent-resolution row in
    /// <paramref name="parentCache"/>: stored rows are read in one batch, and recipients
    /// with no stored row (or a stale one, per <see cref="ParentCacheStalenessDays"/>) get
    /// one profile fetch each, persisted so the answer — including "no usable parent" —
    /// survives across cycles. The fetch runs inside the caller's window try/catch on
    /// purpose: a transport failure here must fail the window, not skip the recipient.
    /// </summary>
    private async Task ResolveParents(
        IReadOnlyList<UsaSpendingAwardRecord> unmatched,
        Dictionary<string, GovernmentContractRecipientParent> parentCache,
        CancellationToken cancellationToken
    )
    {
        var now = DateTime.UtcNow;
        var pending = unmatched
            .Where(a => a.RecipientId != null && !parentCache.ContainsKey(a.RecipientId))
            .GroupBy(a => a.RecipientId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().RecipientName, StringComparer.Ordinal);
        if (pending.Count == 0)
            return;

        using var scope = _scopeFactory.CreateScope();
        var repository =
            scope.ServiceProvider.GetRequiredService<GovernmentContractRecipientParentRepository>();

        var stored = await repository.GetByRecipientIds(pending.Keys.ToList(), cancellationToken);
        foreach (var row in stored.Where(r => IsFresh(r, now)))
        {
            parentCache[row.RecipientId] = row;
            pending.Remove(row.RecipientId);
        }
        var staleRows = stored
            .Where(r => !IsFresh(r, now))
            .ToDictionary(r => r.RecipientId, StringComparer.Ordinal);

        if (pending.Count == 0)
            return;

        // Successful resolutions persist even when a later fetch aborts the window —
        // without this, one failing recipient forces every earlier one to be re-fetched
        // on every retry of the same window.
        var persisted = 0;
        var profileFailures = 0;
        try
        {
            foreach (var (recipientId, recipientName) in pending)
            {
                cancellationToken.ThrowIfCancellationRequested();

                UsaSpendingRecipientProfile profile = null;
                var fetchFailed = false;
                try
                {
                    profile = await _client.GetRecipientProfile(recipientId, cancellationToken);
                }
                catch (HttpRequestException ex) when ((int?)ex.StatusCode >= 500)
                {
                    // A server error that survived the client's whole retry ladder for
                    // THIS recipient. Isolated, that is a poisoned profile (observed
                    // live: some recipients 502 permanently) — record the unavailability
                    // on a short retry window and keep scanning. Repeated, it is a source
                    // outage: rethrow so the window fails and nothing gets mass-cached.
                    if (++profileFailures > MaxProfileFailuresPerWindow)
                        throw;

                    fetchFailed = true;
                    _logger.LogWarning(
                        ex,
                        "Government contracts import: recipient profile {RecipientId} keeps "
                            + "failing server-side; caching as unavailable for {Days} days",
                        recipientId,
                        FailedProfileRetryDays
                    );
                }

                var parent = ChooseParent(profile);
                if (parent?.ResolvedByDroppingSelfEntries == true)
                {
                    _logger.LogInformation(
                        "Government contracts import: recipient {RecipientId} resolved to parent "
                            + "{ParentName} only after dropping its self-registration entries",
                        recipientId,
                        parent.Names[0]
                    );
                }

                if (staleRows.TryGetValue(recipientId, out var row))
                {
                    row.ParentRecipientId = parent?.ParentId;
                    row.ParentNames = JoinParentNames(parent?.Names);
                    row.ResolvedAt = now;
                    row.ProfileFetchFailed = fetchFailed;
                    repository.Update(row);
                }
                else
                {
                    row = new GovernmentContractRecipientParent
                    {
                        RecipientId = recipientId,
                        RecipientName = recipientName.TruncateToFit(512),
                        ParentRecipientId = parent?.ParentId,
                        ParentNames = JoinParentNames(parent?.Names),
                        ResolvedAt = now,
                        ProfileFetchFailed = fetchFailed,
                    };
                    repository.Add(row);
                }

                parentCache[recipientId] = row;
                persisted++;
            }
        }
        catch when (persisted > 0)
        {
            // Best-effort save of the resolutions completed before the abort; the window
            // still fails and is re-covered, but the finished lookups are banked.
            try
            {
                await repository.SaveChanges();
            }
            catch (Exception saveEx)
            {
                _logger.LogWarning(
                    saveEx,
                    "Government contracts import: failed to bank {Count} parent resolutions "
                        + "before the window abort",
                    persisted
                );
            }
            throw;
        }

        if (persisted > 0)
            await repository.SaveChanges();
    }

    /// <summary>
    /// Pick the ONE parent REGISTRANT a recipient profile supports, or null.
    ///
    /// The unit of ambiguity is the registrant, not the name or the hash: the same owner
    /// appears under several names (legal renames — CACI International's history also
    /// carries its former name Systemware) and several ids/UEIs (the DUNS→UEI migration
    /// re-hashed identities), while genuinely different owners always carry different
    /// DUNS. So the union of the profile's current top-level parent and its parents[]
    /// history is grouped by DUNS (falling back to UEI, then id, for entries missing it),
    /// and only a SINGLE surviving group resolves — every name that group has carried is
    /// returned so exact-match resolution can try each. More than one group means
    /// ownership moved over the recipient's history (Sikorsky lists both RTX and Lockheed
    /// Martin), and one link cannot be right for awards spanning both eras — verified
    /// live against USAspending, and the epoch rescan would make a guess permanent, so
    /// ambiguity is always dropped.
    ///
    /// Self entries (the recipient listed as its own parent, recognised by its own DUNS or
    /// UEI) are dropped only when the current parent is a DIFFERENT registrant: SAM records
    /// such eras while the owner already held the recipient (Kratos SRE lists itself for
    /// awards signed under Kratos ownership), so they are reporting noise, not independence.
    /// The accepted trade-off, shared with USAspending's own parent roll-up, is that awards
    /// from before an acquisition may also link to the current owner. A current parent that
    /// IS the recipient (CACI NSS) drops nothing, so its history stays ambiguous.
    /// </summary>
    internal static RecipientParentChoice ChooseParent(UsaSpendingRecipientProfile profile)
    {
        if (profile == null)
            return null;

        UsaSpendingRecipientParentRef current = null;
        if (!string.IsNullOrWhiteSpace(profile.ParentName))
        {
            current = new UsaSpendingRecipientParentRef
            {
                ParentId = profile.ParentId,
                ParentName = profile.ParentName,
                ParentDuns = profile.ParentDuns,
                ParentUei = profile.ParentUei,
            };
        }

        var candidates = (profile.Parents ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p?.ParentName))
            .Prepend(current)
            .Where(c => c != null && RegistrantKey(c) != null)
            .ToList();

        var dropSelf =
            current != null && RegistrantKey(current) != null && !IsSelf(profile, current);
        var kept = dropSelf ? candidates.Where(c => !IsSelf(profile, c)).ToList() : candidates;

        var groups = kept.GroupBy(RegistrantKey, StringComparer.Ordinal).ToList();
        if (groups.Count != 1)
            return null;

        var members = groups[0].ToList();
        return new RecipientParentChoice
        {
            ParentId = members
                .Select(m => m.ParentId)
                .FirstOrDefault(id => !string.IsNullOrWhiteSpace(id)),
            Names = members
                .Select(m => m.ParentName.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            ResolvedByDroppingSelfEntries =
                candidates.Select(RegistrantKey).Distinct(StringComparer.Ordinal).Count() != 1,
            IsRecipientItself = members.Any(member => IsSelf(profile, member)),
        };
    }

    /// <summary>
    /// Whether a parent entry names the recipient itself, by its own DUNS or UEI. Hashes
    /// cannot decide it: a self entry carries the parent-level hash, not the recipient's.
    /// </summary>
    private static bool IsSelf(
        UsaSpendingRecipientProfile profile,
        UsaSpendingRecipientParentRef candidate
    ) =>
        (!string.IsNullOrWhiteSpace(profile.Duns) && candidate.ParentDuns == profile.Duns)
        || (!string.IsNullOrWhiteSpace(profile.Uei) && candidate.ParentUei == profile.Uei);

    /// <summary>
    /// The identity two parent entries must share to count as the SAME registrant. DUNS
    /// first — it survives renames and the DUNS→UEI migration (Lockheed appears under one
    /// DUNS but two UEIs/hashes). Entries missing every identity are unusable. Prefixed
    /// so a DUNS value can never collide with a UEI or hash value.
    /// </summary>
    private static string RegistrantKey(UsaSpendingRecipientParentRef candidate)
    {
        if (!string.IsNullOrWhiteSpace(candidate.ParentDuns))
            return "duns:" + candidate.ParentDuns;
        if (!string.IsNullOrWhiteSpace(candidate.ParentUei))
            return "uei:" + candidate.ParentUei;
        if (!string.IsNullOrWhiteSpace(candidate.ParentId))
            return "id:" + candidate.ParentId;
        return null;
    }

    /// <summary>
    /// The registrant's names pack newline-delimited into one bounded column; whole names
    /// only — a name that would cross the 1024 bound is dropped, never cut mid-way into a
    /// string that could exact-match the wrong company.
    /// </summary>
    internal static string JoinParentNames(IReadOnlyList<string> names)
    {
        if (names == null || names.Count == 0)
            return null;

        var kept = new List<string>();
        var length = 0;
        foreach (var name in names)
        {
            var cost = name.Length + (kept.Count > 0 ? 1 : 0);
            if (length + cost > 1024)
                continue;
            kept.Add(name);
            length += cost;
        }

        return kept.Count > 0 ? string.Join('\n', kept) : null;
    }

    /// <summary>
    /// Whether a cached parent row still answers for its recipient. A reading holds for
    /// <see cref="ParentCacheStalenessDays"/>; a failure row (an unavailability, not a
    /// reading) re-resolves after <see cref="FailedProfileRetryDays"/>.
    /// </summary>
    internal static bool IsFresh(GovernmentContractRecipientParent row, DateTime now) =>
        row.ResolvedAt
        >= now.AddDays(
            -(row.ProfileFetchFailed ? FailedProfileRetryDays : ParentCacheStalenessDays)
        );

    internal static string[] SplitParentNames(string parentNames) =>
        parentNames == null ? [] : parentNames.Split('\n');

    /// <summary>
    /// Pull the scan cursor back to the epoch ONCE when the recipient-matching code is
    /// newer than the version the stored range was matched under. Unmatched awards are
    /// dropped rather than stored, so this rescan is the only way a matching improvement
    /// reaches history; everything re-fetched deduplicates by AwardUniqueKey. Cursor,
    /// version stamp and any parent-cache purge move in one save — a crash between cycles
    /// just re-triggers the same idempotent rescan. Unlike the checkpoint writes this is NOT best-effort: failing to
    /// persist must fail the cycle, or the scan would advance and re-stamp under the new
    /// version without ever having re-walked history.
    /// </summary>
    private async Task ApplyMatchingVersionReset(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var scope = _scopeFactory.CreateScope();
        var repository =
            scope.ServiceProvider.GetRequiredService<GovernmentContractsScanStateRepository>();

        var state = await repository.GetByName(ScanStateName);
        if (state == null)
        {
            // No checkpoint row yet. A truly fresh install needs no reset (whatever it
            // scans, it scans under current rules, and AdvanceCheckpoint stamps its first
            // row current) — but an install that already HOLDS contracts scanned them
            // under older rules, and skipping here would let that history be marked
            // current without ever re-walking it. Open the row as a version-0 reset.
            var contractRepository =
                scope.ServiceProvider.GetRequiredService<GovernmentContractRepository>();
            if (!await contractRepository.GetByCountry(UsCountryCode).AnyAsync(cancellationToken))
                return;

            state = new GovernmentContractsScanState { Name = ScanStateName };
            repository.Add(state);
        }
        else if (state.MatchingVersion >= RecipientMatchingVersion)
        {
            return;
        }

        _logger.LogInformation(
            "Government contracts import: recipient matching upgraded (v{From} -> v{To}); "
                + "rescanning from the {Epoch} epoch to recover previously unmatched awards",
            state.MatchingVersion,
            RecipientMatchingVersion,
            UsaSpendingMinimumActionDate
        );

        if (state.MatchingVersion < SelfParentHistoryVersion)
        {
            // Cached "no usable parent" readings were decided before self entries could be
            // dropped and stay fresh for months; purge them so the rescan re-fetches.
            // Failure rows already re-resolve on their short retry window.
            var parentRepository =
                scope.ServiceProvider.GetRequiredService<GovernmentContractRecipientParentRepository>();
            var parentless = await parentRepository
                .GetAll()
                .Where(p => p.ParentNames == null && !p.ProfileFetchFailed)
                .ToListAsync(cancellationToken);
            parentRepository.Delete(parentless);
            _logger.LogInformation(
                "Government contracts import: purged {Count} cached parentless recipient "
                    + "answers ahead of the rescan",
                parentless.Count
            );
        }

        state.LastCompletedWindowEnd = UsaSpendingMinimumActionDate.AddDays(-1);
        state.MatchingVersion = RecipientMatchingVersion;
        state.UpdatedAt = DateTime.UtcNow;
        await repository.SaveChanges();
    }

    // A modification brings an award back into a window carrying its current state, so a stored
    // award takes the newer amount, outlays, end date and description instead of keeping the
    // values from the first time it was seen. Returns every stored key, refreshed or not.
    private async Task<HashSet<string>> RefreshStoredAwards(
        IReadOnlyDictionary<string, GovernmentContract> mapped,
        CancellationToken cancellationToken
    )
    {
        var keyList = mapped.Keys.ToList();
        using var scope = _scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<GovernmentContractRepository>();
        var stored = await repository
            .GetByCountry(UsCountryCode)
            .Where(c => keyList.Contains(c.AwardUniqueKey))
            .ToListAsync(cancellationToken);

        var refreshed = 0;
        foreach (var contract in stored)
        {
            var current = mapped[contract.AwardUniqueKey];
            if (
                contract.LastModifiedDate is { } storedAt
                && current.LastModifiedDate is { } incomingAt
                && incomingAt < storedAt
            )
                continue;

            // The mapper writes a missing amount as 0, and outlays never un-happen.
            var amount = current.Amount != 0m ? current.Amount : contract.Amount;
            var outlays = current.TotalOutlays ?? contract.TotalOutlays;
            var endDate = current.EndDate ?? contract.EndDate;
            var lastModified = current.LastModifiedDate ?? contract.LastModifiedDate;
            var description = string.IsNullOrWhiteSpace(current.Description)
                ? contract.Description
                : current.Description;
            if (
                contract.Amount == amount
                && contract.TotalOutlays == outlays
                && contract.EndDate == endDate
                && contract.LastModifiedDate == lastModified
                && contract.Description == description
            )
                continue;

            contract.Amount = amount;
            contract.TotalOutlays = outlays;
            contract.EndDate = endDate;
            contract.LastModifiedDate = lastModified;
            contract.Description = description;
            refreshed++;
        }

        if (refreshed > 0)
        {
            await repository.SaveChanges();
            _logger.LogDebug("Refreshed {Count} stored US contract awards", refreshed);
        }
        return stored.Select(c => c.AwardUniqueKey).ToHashSet(StringComparer.Ordinal);
    }

    private async Task<DateOnly> DetermineStartDate(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<GovernmentContractRepository>();
        var scanStateRepository =
            scope.ServiceProvider.GetRequiredService<GovernmentContractsScanStateRepository>();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        // Future action dates are excluded from the watermark: a single mis-dated row would
        // otherwise push the resume point past today and freeze the import forever (this
        // happened in prod when period-of-performance starts were stored as ActionDate).
        var latest = await repository
            .GetByCountry(UsCountryCode)
            .Where(c => c.ActionDate != null && c.ActionDate <= today)
            .MaxAsync(c => c.ActionDate, cancellationToken);

        var checkpoint = await scanStateRepository.GetByName(ScanStateName);

        return ResolveStartDate(
            latest,
            checkpoint?.LastCompletedWindowEnd,
            today,
            _options.RescanLookbackDays,
            _workerOptions
        );
    }

    /// <summary>
    /// Resolve the date the next scan cycle starts from. Pure so the cursor policy is
    /// unit-testable.
    ///
    /// With no persisted checkpoint (the first run after this ships, or a fresh install) the
    /// cursor falls back to the data-derived watermark exactly as before: the day after the
    /// newest credible action date, or the configured floor when the table is empty.
    ///
    /// Once a checkpoint exists it SOLELY owns the cursor. The scan resumes the day after the
    /// furthest contiguous window it has fully completed, but never later than a trailing
    /// <paramref name="rescanLookbackDays"/> window, so awards USAspending publishes late
    /// (dated inside a window already passed) are still re-covered and deduplicated by
    /// AwardUniqueKey on insert. A consequence is that once caught up the scan no longer
    /// reports "already up to date"; it re-scans the trailing window each cycle.
    ///
    /// <paramref name="latestActionDate"/> deliberately does NOT pull the cursor forward here.
    /// A cycle that fails one window keeps scanning the later ones, so ingested data routinely
    /// leads the frontier — letting MAX(ActionDate) win would step straight over the failed
    /// window and lose its awards for good. It still seeds the cold-start path below, where no
    /// checkpoint exists to be trusted.
    ///
    /// Every resolution path is clamped to USAspending's 2007-10-01 action-date epoch without
    /// lowering a later cursor.
    /// </summary>
    public static DateOnly ResolveStartDate(
        DateOnly? latestActionDate,
        DateOnly? checkpointEnd,
        DateOnly today,
        int rescanLookbackDays,
        WorkerOptions workerOptions
    )
    {
        if (latestActionDate > today)
            latestActionDate = today;

        DateOnly resolvedStartDate;
        if (checkpointEnd == null)
        {
            resolvedStartDate = SyncDateResolver.Resolve(
                latestActionDate ?? default,
                workerOptions
            );
        }
        else
        {
            // Resume after the furthest point we have CONTIGUOUSLY scanned. See the remarks
            // above for why an ingested action date past this point must not drag it forward.
            var afterFrontier = checkpointEnd.Value.AddDays(1);
            var lookbackFloor = today.AddDays(-(Math.Max(1, rescanLookbackDays) - 1));
            resolvedStartDate = afterFrontier < lookbackFloor ? afterFrontier : lookbackFloor;
        }

        return resolvedStartDate < UsaSpendingMinimumActionDate
            ? UsaSpendingMinimumActionDate
            : resolvedStartDate;
    }

    /// <summary>
    /// Advance the persisted scan checkpoint to <paramref name="windowEnd"/>. Best-effort by
    /// design — a persist failure must never fail the scan; the window is simply re-scanned
    /// next cycle and deduplicated by AwardUniqueKey. The write is monotonic so a trailing
    /// lookback rescan (which re-completes earlier windows) can never rewind the frontier.
    /// </summary>
    private async Task AdvanceCheckpoint(DateOnly windowEnd)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var repository =
                scope.ServiceProvider.GetRequiredService<GovernmentContractsScanStateRepository>();

            var state = await repository.GetByName(ScanStateName);
            var isNew = state == null;
            if (isNew)
            {
                // A first row is born current: whatever range this install scans, it scans
                // under today's matching rules, so stamping the version here keeps a fresh
                // install from triggering the version-reset epoch rescan on its next cycle.
                state = new GovernmentContractsScanState
                {
                    Name = ScanStateName,
                    MatchingVersion = RecipientMatchingVersion,
                };
            }
            else if (state.LastCompletedWindowEnd >= windowEnd)
            {
                return;
            }

            state.LastCompletedWindowEnd = windowEnd;
            state.UpdatedAt = DateTime.UtcNow;
            if (isNew)
                repository.Add(state);
            else
                repository.Update(state);
            await repository.SaveChanges();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Government contracts import: failed to persist scan checkpoint at {WindowEnd}; "
                    + "the window will be re-scanned next cycle",
                windowEnd
            );
        }
    }

    /// <summary>
    /// Pull the persisted checkpoint BACK to <paramref name="windowEnd"/> when it currently
    /// leads that day, so the next cycle resumes at the window that just failed. The mirror of
    /// <see cref="AdvanceCheckpoint"/>, and the only path allowed to lower the frontier.
    ///
    /// Needed because a caught-up scan re-covers a trailing lookback window that sits BEHIND
    /// the checkpoint: a failure there is already inside the scanned region, so merely
    /// declining to advance would leave the frontier untouched and the next cycle's lookback
    /// would slide past the failed day, losing any award published for it late. Best-effort
    /// like its counterpart — a persist failure only costs the retry, never the cycle.
    /// </summary>
    private async Task RetractCheckpoint(DateOnly windowEnd)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var repository =
                scope.ServiceProvider.GetRequiredService<GovernmentContractsScanStateRepository>();

            var state = await repository.GetByName(ScanStateName);

            // No row yet is NOT "nothing to do". Without one the next cycle falls back to the
            // cold-start cursor, which resolves off MAX(ActionDate) — and the later windows of
            // this very cycle are still running and inserting rows past the failure. Leaving
            // the row absent would let that watermark carry the scan straight over the failed
            // window. Create it here so the hole survives to the next cycle.
            if (state == null)
            {
                _logger.LogWarning(
                    "Government contracts import: opening the scan checkpoint at {To} so the "
                        + "failed first window is re-covered next cycle",
                    windowEnd
                );
                repository.Add(
                    new GovernmentContractsScanState
                    {
                        Name = ScanStateName,
                        LastCompletedWindowEnd = windowEnd,
                        UpdatedAt = DateTime.UtcNow,
                        MatchingVersion = RecipientMatchingVersion,
                    }
                );
                await repository.SaveChanges();
                return;
            }

            if (state.LastCompletedWindowEnd <= windowEnd)
                return;

            _logger.LogWarning(
                "Government contracts import: pulling the scan checkpoint back from {From} to "
                    + "{To} so the failed window is re-covered next cycle",
                state.LastCompletedWindowEnd,
                windowEnd
            );

            state.LastCompletedWindowEnd = windowEnd;
            state.UpdatedAt = DateTime.UtcNow;
            repository.Update(state);
            await repository.SaveChanges();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Government contracts import: failed to retract the scan checkpoint to "
                    + "{WindowEnd}; the failed window may not be re-covered",
                windowEnd
            );
        }
    }
}

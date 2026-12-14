using System.Collections.Concurrent;
using System.Linq.Expressions;
using Equibles.CommonStocks.BusinessLogic.Websites;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.HostedService.Configuration;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Core.Extensions;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Messaging.Contracts.CommonStocks;
using Equibles.Worker;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Equibles.CommonStocks.HostedService.Services;

/// <summary>
/// Fills in <c>EquityIssuer.Website</c> for issuers of the current directory, US and verified
/// venue listings alike, that don't have one yet, one bounded batch per cycle. Candidate URLs
/// come from the registered <see cref="IWebsiteSource"/> implementations, consulted in priority
/// order so each source only sees the issuers every more-authoritative source left unfilled;
/// the first candidate that survives a reachability probe wins. A stored website judged under
/// older rules is re-checked once (<see cref="WebsiteDiscoveryVersion"/>), a departed company's
/// too, and every stored website in the directory is probed periodically so a dead one leaves the
/// company's pages. Upstream of IR discovery:
/// issuers without a website can never get an IR page, news, events, or call artefacts.
/// </summary>
[Service]
public class WebsiteDiscoveryService : IImporter
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IReadOnlyList<IWebsiteSource> _sources;
    private readonly WebsiteProbeClient _probeClient;
    private readonly ErrorReporter _errorReporter;
    private readonly ILogger<WebsiteDiscoveryService> _logger;
    private readonly WebsiteDiscoveryOptions _options;
    private readonly IBus _bus;

    private static readonly TimeSpan RecheckProbeRetryDelay = TimeSpan.FromDays(1);
    private const int ControlRenders = 3;
    private const int SettleChunkSize = 1000;

    public WebsiteDiscoveryService(
        IServiceScopeFactory scopeFactory,
        IEnumerable<IWebsiteSource> sources,
        WebsiteProbeClient probeClient,
        ErrorReporter errorReporter,
        ILogger<WebsiteDiscoveryService> logger,
        IOptions<WebsiteDiscoveryOptions> options,
        IBus bus
    )
    {
        _scopeFactory = scopeFactory;
        _sources = sources.OrderBy(s => s.Priority).ToList();
        _probeClient = probeClient;
        _errorReporter = errorReporter;
        _logger = logger;
        _options = options.Value;
        _bus = bus;
    }

    // Seam for tests: a bump that changes the rules for every website leaves no version to settle.
    internal int UnsharedSettledFrom { get; init; } = WebsiteDiscoveryVersion.UnsharedSettledFrom;

    public Task Import(CancellationToken cancellationToken) => DiscoverBatch(cancellationToken);

    /// <summary>
    /// Runs one discovery batch and one re-check batch, and returns true when discovery filled a
    /// full batch — i.e. more pending stocks remain — so the worker chains straight into the next
    /// batch (short ContinuationInterval) instead of sleeping the full SleepInterval, draining a
    /// large backlog in successive bursts rather than one batch per cycle.
    /// </summary>
    public async Task<bool> DiscoverBatch(CancellationToken cancellationToken)
    {
        if (_sources.Count == 0)
        {
            _logger.LogInformation("Website discovery: no website sources registered");
            return false;
        }

        var morePending = await DiscoverPending(cancellationToken);
        await RecheckBatch(cancellationToken);
        await CheckStoredWebsites(cancellationToken);
        return morePending;
    }

    private async Task<bool> DiscoverPending(CancellationToken cancellationToken)
    {
        var batch = await LoadCandidates(cancellationToken);
        if (batch.Count == 0)
        {
            _logger.LogInformation("Website discovery: no stocks pending discovery");
            return false;
        }

        _logger.LogInformation(
            "Website discovery: attempting {Count} stocks across {Sources} sources",
            batch.Count,
            _sources.Count
        );

        var remaining = batch;
        var discovered = 0;
        var anySourceFailed = false;
        foreach (var source in _sources)
        {
            if (remaining.Count == 0)
                break;

            cancellationToken.ThrowIfCancellationRequested();

            IReadOnlyDictionary<Guid, string> candidates;
            try
            {
                candidates = await source.FindWebsites(remaining, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (WebsiteSourceUnavailableException ex)
            {
                // A throttled or overloaded backend is an expected outage, not a fault:
                // its stocks fall through and retry next cycle without an Errors row.
                anySourceFailed = true;
                _logger.LogWarning(
                    "Website source {Source} unavailable this batch: {Reason}",
                    source.Name,
                    ex.Message
                );
                continue;
            }
            catch (Exception ex)
            {
                // A failing source must not block the less-authoritative ones —
                // its stocks simply fall through, and the batch skips the
                // definitive-miss stamp so they retry next cycle.
                anySourceFailed = true;
                _logger.LogError(ex, "Website source {Source} failed", source.Name);
                await _errorReporter.Report(
                    ErrorSource.WebsiteDiscovery,
                    $"FindWebsites({source.Name})",
                    ex
                );
                continue;
            }

            // Probe candidates concurrently: each probe is a stealth-browser render that can take up
            // to the render timeout for a dead/slow host, so a serial loop made a batch with many
            // dead candidates take many minutes (and the cycle never reached its commit step). The
            // stealth client caps actual renders via its own semaphore; Persist/MarkChecked each open
            // their own scope, so this is safe to fan out. Stocks with no candidate skip the probe.
            var unfilled = new ConcurrentBag<WebsiteSourceStock>();
            await Parallel.ForEachAsync(
                remaining,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Max(1, _options.ProbeConcurrency),
                    CancellationToken = cancellationToken,
                },
                async (stock, ct) =>
                {
                    var validated = candidates.TryGetValue(stock.Id, out var candidate)
                        ? await _probeClient.Validate(candidate, ct)
                        : null;
                    if (validated != null && await Persist(stock.Id, validated))
                    {
                        _logger.LogDebug(
                            "Discovered website for {Symbol} via {Source}: {Url}",
                            stock.Symbol,
                            source.Name,
                            validated
                        );
                    }
                    else
                    {
                        unfilled.Add(stock);
                    }
                }
            );

            discovered += remaining.Count - unfilled.Count;
            remaining = unfilled.ToList();
        }

        // Every source definitively missed these stocks — stamp the attempt so they
        // back off for the cooldown window instead of re-occupying a batch slot every
        // cycle. Skipped when a source errored: those stocks deserve a clean retry.
        if (!anySourceFailed)
        {
            foreach (var stock in remaining)
                await MarkChecked(stock.Id);
        }

        _logger.LogInformation(
            "Website discovery complete. Discovered {Discovered} websites, {Missed} missed",
            discovered,
            remaining.Count
        );

        // A full batch means more pending stocks remain (the candidate query was capped by BatchSize),
        // so signal the worker to chain into the next batch rather than sleeping the full interval.
        return batch.Count >= _options.BatchSize;
    }

    /// <summary>
    /// Re-checks one batch of stored websites judged under older rules, in the current directory
    /// or not: each source in priority order may name a replacement, the first that survives the
    /// probe overwrites the website and cascades into IR discovery, a website that shares its host
    /// and that a source disowns without naming another is cleared once the host's other holders
    /// moved away in the same pass, and the rest are stamped with the current version so each is
    /// re-checked once. A website the current rules change only when it shares its host, and that
    /// holds its host alone, is stamped first without a source.
    /// </summary>
    private async Task RecheckBatch(CancellationToken cancellationToken)
    {
        var probeFailedBefore = DateTime.UtcNow - RecheckProbeRetryDelay;
        if (!await AnyPendingRecheck(probeFailedBefore, cancellationToken))
            return;

        var websites = await LoadStoredWebsites(cancellationToken);
        var sharing = new HostSharing(websites);
        await SettleUnsharedWebsites(websites, sharing, cancellationToken);
        var batch = await LoadRecheckCandidates(sharing, probeFailedBefore, cancellationToken);
        if (batch.Count == 0)
            return;

        var remaining = batch;
        var anySourceFailed = false;
        var outcomes = new RecheckOutcomes(batch.Select(s => s.Id));
        foreach (var source in _sources)
        {
            cancellationToken.ThrowIfCancellationRequested();

            IReadOnlyDictionary<Guid, string> replacements;
            try
            {
                replacements = await source.FindReplacements(remaining, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (WebsiteSourceUnavailableException ex)
            {
                anySourceFailed = true;
                _logger.LogWarning(
                    "Website source {Source} unavailable for the re-check: {Reason}",
                    source.Name,
                    ex.Message
                );
                continue;
            }
            catch (Exception ex)
            {
                anySourceFailed = true;
                _logger.LogError(ex, "Website source {Source} failed the re-check", source.Name);
                await _errorReporter.Report(
                    ErrorSource.WebsiteDiscovery,
                    $"FindReplacements({source.Name})",
                    ex
                );
                continue;
            }

            // Replacements are rare, so their probes run one at a time.
            var kept = new List<WebsiteSourceStock>();
            foreach (var stock in remaining)
            {
                if (replacements.TryGetValue(stock.Id, out var replacement))
                {
                    // A null answer disowns the stored site and names no other. A site another
                    // issuer shares stays in the batch, so a later source may still replace it,
                    // and is judged once every source ran; one the company holds alone is kept.
                    if (replacement == null)
                    {
                        if (stock.SharesWebsiteHost)
                            outcomes.Disowned[stock.Id] = source.Name;
                    }
                    else
                    {
                        var validated = await _probeClient.Validate(replacement, cancellationToken);
                        // A deferred or settled stock leaves the batch either way, so no later
                        // source probes it again this cycle.
                        if (validated == null)
                        {
                            if (await DeferAfterFailedProbe(stock.Id))
                                outcomes.Deferred.Add(stock.Id);
                            continue;
                        }
                        if (await Replace(stock, validated, source.Name))
                        {
                            outcomes.Replaced[stock.Id] = validated;
                            continue;
                        }
                    }
                }
                kept.Add(stock);
            }
            remaining = kept;
        }

        // A stock left unstamped after a source error is re-checked next cycle, and so is a
        // disowned shared site waiting on another holder of its host.
        var waiting = 0;
        if (!anySourceFailed)
        {
            var unreplaced = remaining.Select(s => s.Id).ToHashSet();
            foreach (var stock in remaining)
            {
                var verdict = outcomes.Disowned.TryGetValue(stock.Id, out var sourceName)
                    ? JudgeDisowned(stock, sharing, outcomes, unreplaced)
                    : DisownedVerdict.Keep;
                if (verdict == DisownedVerdict.Wait)
                    waiting++;
                else if (
                    verdict != DisownedVerdict.Clear
                    || !await ClearDisownedWebsite(stock, sourceName)
                )
                    await StampVersion(stock.Id);
            }
        }

        _logger.LogInformation(
            "Website re-check complete. {Settled} of {Count} stored websites settled, {Deferred} deferred after a failed replacement probe, {Waiting} waiting on another holder of their host",
            batch.Count - outcomes.Deferred.Count - waiting,
            batch.Count,
            outcomes.Deferred.Count,
            waiting
        );
    }

    // A disowned site several issuers hold reads as a third party's only once the host's other
    // holders turn out to live elsewhere: a fund family's joint proxy can disown the family's own
    // site in every fund's name. One holder staying on the host keeps it; one still being
    // re-checked, with none staying, defers the decision.
    private static DisownedVerdict JudgeDisowned(
        WebsiteSourceStock stock,
        HostSharing sharing,
        RecheckOutcomes outcomes,
        IReadOnlySet<Guid> unreplaced
    )
    {
        var site = SiteOf(stock.Website);
        var anyMoved = false;
        var anyUnsettled = false;
        foreach (var other in sharing.IssuersOn(stock.Website).Where(w => w.Id != stock.Id))
        {
            if (outcomes.Replaced.TryGetValue(other.Id, out var website) && SiteOf(website) != site)
                anyMoved = true;
            else if (
                outcomes.Deferred.Contains(other.Id)
                || (
                    !outcomes.Batch.Contains(other.Id)
                    && other.Version < WebsiteDiscoveryVersion.Current
                    && other.HasPresentation
                )
            )
                anyUnsettled = true;
            else if (!(outcomes.Disowned.ContainsKey(other.Id) && unreplaced.Contains(other.Id)))
                return DisownedVerdict.Keep;
        }

        if (anyUnsettled)
            return DisownedVerdict.Wait;
        return anyMoved ? DisownedVerdict.Clear : DisownedVerdict.Keep;
    }

    /// <summary>
    /// Probes one batch of stored websites, longest unprobed first. A site that reads dead gets a
    /// day's grace, then falls back to its nearest address that answers; one with none is cleared,
    /// which lets discovery look for its replacement on the next cycle.
    /// </summary>
    private async Task CheckStoredWebsites(CancellationToken cancellationToken)
    {
        var batch = await LoadLivenessCandidates(cancellationToken);
        if (batch.Count == 0)
            return;

        var readings = new ConcurrentBag<(WebsiteSourceStock Stock, WebsiteLiveness Reading)>();
        await Parallel.ForEachAsync(
            batch,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, _options.ProbeConcurrency),
                CancellationToken = cancellationToken,
            },
            async (stock, ct) =>
                readings.Add((stock, await _probeClient.CheckLiveness(stock.Website, ct)))
        );

        var dead = readings.Count(r => r.Reading == WebsiteLiveness.Dead);
        var answered = readings
            .Where(r => r.Reading == WebsiteLiveness.Alive)
            .Select(r => r.Stock.Website);
        var deadReadingsCount =
            dead == 0 || await SidecarRendersLiveSites(answered, cancellationToken);

        foreach (var (stock, reading) in readings)
        {
            if (reading != WebsiteLiveness.Dead)
                await MarkLivenessChecked(stock);
            else if (deadReadingsCount && !await DeferDeadWebsite(stock))
                await SettleDeadWebsite(stock, cancellationToken);
        }

        _logger.LogInformation(
            "Website liveness complete. {Dead} of {Count} stored websites read dead",
            dead,
            batch.Count
        );
    }

    // Dead readings say nothing while the sidecar cannot reach the web. The controls are sites
    // known to be up rather than the rows being judged, so a run of dead sites never reads as an
    // outage, and an outage never reads as a run of dead sites.
    private async Task<bool> SidecarRendersLiveSites(
        IEnumerable<string> answered,
        CancellationToken cancellationToken
    )
    {
        var known = await LoadControlWebsites(cancellationToken);
        foreach (var control in answered.Concat(known).Distinct().Take(ControlRenders))
        {
            if (await _probeClient.Renders(control, cancellationToken))
                return true;
        }

        _logger.LogWarning(
            "Website liveness set aside its dead readings: no control site rendered"
        );
        return false;
    }

    private async Task<List<string>> LoadControlWebsites(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository repo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();

        return await repo.GetCurrentDirectory()
            .Where(s =>
                s.Website != null
                && s.WebsiteLivenessCheckedAt != null
                && s.WebsiteRecheckProbeFailedAt == null
            )
            .OrderByDescending(s => s.Presentation.Listing.Security.MarketCapitalization)
            .Take(ControlRenders)
            .Select(s => s.Website)
            .ToListAsync(cancellationToken);
    }

    private async Task<List<WebsiteSourceStock>> LoadLivenessCandidates(
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository repo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();

        var now = DateTime.UtcNow;
        var candidates = repo.GetCurrentDirectory()
            .Where(
                PendingLivenessCheck(
                    WebsiteDiscoveryVersion.Current,
                    now.AddDays(-_options.LivenessCheckDays),
                    now - RecheckProbeRetryDelay
                )
            )
            .OrderBy(s => s.WebsiteLivenessCheckedAt != null)
            .ThenBy(s => s.WebsiteLivenessCheckedAt)
            .ThenByDescending(s => s.Presentation.Listing.Security.MarketCapitalization)
            .ThenBy(s => s.Presentation.Listing.MarketIdentifierCode ?? "")
            .ThenBy(s => s.Presentation.Listing.Ticker)
            .Take(_options.LivenessBatchSize);
        return await ToStoredWebsites(candidates, cancellationToken);
    }

    // True when this is the first dead reading, which only starts the day's grace: a site can be
    // down for an hour, and the second reading is what acts on it.
    private async Task<bool> DeferDeadWebsite(WebsiteSourceStock stock)
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository repo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();

        EquityIssuer issuer = await repo.GetCurrentDirectoryIssuer(stock.Id);
        if (issuer == null || issuer.Website != stock.Website)
            return true;
        if (issuer.WebsiteRecheckProbeFailedAt != null)
            return false;

        issuer.WebsiteRecheckProbeFailedAt = DateTime.UtcNow;
        await repo.SaveChanges();
        return true;
    }

    // Only a conclusive reading of every alternative clears the website: one that could not be
    // read leaves the address standing until the next sweep.
    private async Task SettleDeadWebsite(
        WebsiteSourceStock stock,
        CancellationToken cancellationToken
    )
    {
        foreach (var alternative in WebsiteProbeClient.Alternatives(stock.Website))
        {
            var reading = await _probeClient.CheckLiveness(alternative, cancellationToken);
            if (reading == WebsiteLiveness.Alive)
            {
                await Replace(stock, alternative, "its own site");
                return;
            }
            if (reading == WebsiteLiveness.Unknown)
            {
                await MarkLivenessChecked(stock);
                return;
            }
        }

        if (await ClearWebsite(stock))
            _logger.LogInformation(
                "Website liveness cleared dead website {Website} for {Symbol}",
                stock.Website,
                stock.Symbol
            );
    }

    private async Task MarkLivenessChecked(WebsiteSourceStock stock)
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository repo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();

        EquityIssuer issuer = await repo.GetCurrentDirectoryIssuer(stock.Id);
        if (issuer == null || issuer.Website != stock.Website)
            return;

        issuer.WebsiteLivenessCheckedAt = DateTime.UtcNow;
        issuer.WebsiteRecheckProbeFailedAt = null;
        await repo.SaveChanges();
    }

    private async Task<bool> ClearDisownedWebsite(WebsiteSourceStock stock, string sourceName)
    {
        if (!await ClearWebsite(stock))
            return false;

        _logger.LogInformation(
            "Website re-check cleared {Website} for {Symbol}: {Source} disowns it and the other holders of its host moved away",
            stock.Website,
            stock.Symbol,
            sourceName
        );
        return true;
    }

    // Leaves the liveness stamp on the emptied website, which the SEC company sync reads as a
    // removed site it must not restore raw; discovery looks for another on its next cycle.
    private async Task<bool> ClearWebsite(WebsiteSourceStock stock)
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository repo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();

        EquityIssuer issuer = await repo.Get(stock.Id);
        if (issuer == null || issuer.Website != stock.Website)
            return false;

        issuer.Website = null;
        issuer.WebsiteCheckedAt = null;
        issuer.WebsiteLivenessCheckedAt = DateTime.UtcNow;
        issuer.WebsiteRecheckProbeFailedAt = null;
        issuer.WebsiteDiscoveryVersion = WebsiteDiscoveryVersion.Current;
        await repo.SaveChanges();
        return true;
    }

    private async Task<bool> AnyPendingRecheck(
        DateTime probeFailedBefore,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository repo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();

        return await RecheckCandidates(
                repo.GetAll(),
                WebsiteDiscoveryVersion.Current,
                probeFailedBefore
            )
            .AnyAsync(cancellationToken);
    }

    // Every stored website, any issuer's, since a host is shared whoever else holds it.
    private async Task<List<StoredWebsite>> LoadStoredWebsites(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository repo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();

        var rows = await repo.GetIssuerRows()
            .Where(s => s.Website != null && s.Website != "")
            .Select(s => new
            {
                s.Id,
                s.Website,
                s.WebsiteDiscoveryVersion,
                HasPresentation = s.Presentation != null,
            })
            .ToListAsync(cancellationToken);
        return rows.Select(r => new StoredWebsite(
                r.Id,
                r.Website,
                r.WebsiteDiscoveryVersion,
                r.HasPresentation
            ))
            .ToList();
    }

    // All in one pass rather than a batch a cycle: the liveness sweep skips a website until it
    // carries the current version. Only the version changes, and a website another writer changed
    // since the projection waits for the next cycle's judgement.
    private async Task SettleUnsharedWebsites(
        IReadOnlyList<StoredWebsite> websites,
        HostSharing sharing,
        CancellationToken cancellationToken
    )
    {
        var settled = websites
            .Where(w =>
                w.Version >= UnsharedSettledFrom
                && w.Version < WebsiteDiscoveryVersion.Current
                && !sharing.Shares(w.Website)
            )
            .ToDictionary(w => w.Id, w => w.Website);
        var stamped = 0;
        foreach (var chunk in settled.Keys.Chunk(SettleChunkSize))
        {
            using var scope = _scopeFactory.CreateScope();
            EquityIssuerRepository repo =
                scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();

            // A website deferred after a failed replacement probe keeps its retry.
            var issuers = await repo.GetIssuerRows()
                .Where(s =>
                    chunk.Contains(s.Id)
                    && s.WebsiteDiscoveryVersion < WebsiteDiscoveryVersion.Current
                    && s.WebsiteRecheckProbeFailedAt == null
                )
                .ToListAsync(cancellationToken);
            foreach (var issuer in issuers.Where(i => i.Website == settled[i.Id]))
            {
                issuer.WebsiteDiscoveryVersion = WebsiteDiscoveryVersion.Current;
                stamped++;
            }
            await repo.SaveChanges();
        }

        if (stamped > 0)
            _logger.LogInformation(
                "Website re-check settled {Count} stored websites that hold their host alone",
                stamped
            );
    }

    // A batch takes every pending issuer on a host it shares: once one of them moves off the host,
    // the rest would hold it alone and be settled without the re-read.
    private async Task<List<WebsiteSourceStock>> LoadRecheckCandidates(
        HostSharing sharing,
        DateTime probeFailedBefore,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository repo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();

        var batch = await ToStoredWebsites(
            RecheckCandidates(repo.GetAll(), WebsiteDiscoveryVersion.Current, probeFailedBefore)
                .Take(_options.RecheckBatchSize),
            cancellationToken
        );
        var inBatch = batch.Select(s => s.Id).ToHashSet();
        var peers = batch
            .SelectMany(s => sharing.IssuersOn(s.Website))
            .Select(w => w.Id)
            .Where(id => !inBatch.Contains(id))
            .Distinct()
            .ToList();
        if (peers.Count > 0)
            batch.AddRange(
                await ToStoredWebsites(
                    RecheckCandidates(
                        repo.GetAll().Where(s => peers.Contains(s.Id)),
                        WebsiteDiscoveryVersion.Current,
                        probeFailedBefore
                    ),
                    cancellationToken
                )
            );

        return batch.Select(s => s with { SharesWebsiteHost = sharing.Shares(s.Website) }).ToList();
    }

    private static async Task<List<WebsiteSourceStock>> ToStoredWebsites(
        IQueryable<EquityIssuer> candidates,
        CancellationToken cancellationToken
    )
    {
        var rows = await candidates
            .Select(s => new
            {
                s.Id,
                Ticker = s.Presentation.Listing.Ticker,
                s.Cik,
                s.LegalEntityIdentifier,
                s.Presentation.Listing.Security.Isin,
                s.Presentation.Listing.MarketIdentifierCode,
                s.Presentation.Listing.MarketCountryCode,
                s.Website,
            })
            .ToListAsync(cancellationToken);

        return rows.Select(r => new WebsiteSourceStock(
                r.Id,
                r.Ticker,
                r.Cik,
                r.LegalEntityIdentifier,
                r.Isin,
                r.MarketIdentifierCode,
                r.MarketCountryCode,
                r.Website
            ))
            .ToList();
    }

    private async Task<bool> Replace(WebsiteSourceStock stock, string website, string sourceName)
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository repo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();

        EquityIssuer issuer = await repo.Get(stock.Id);
        // Another writer may have changed the website since the batch loaded; only the website
        // the source re-judged is replaced.
        if (issuer == null || issuer.Website != stock.Website)
            return false;

        issuer.Website = website;
        issuer.WebsiteCheckedAt = DateTime.UtcNow;
        issuer.WebsiteDiscoveryVersion = WebsiteDiscoveryVersion.Current;
        issuer.WebsiteLivenessCheckedAt = DateTime.UtcNow;
        issuer.WebsiteRecheckProbeFailedAt = null;
        await repo.SaveChanges();
        _logger.LogInformation(
            "Website re-check replaced {Old} with {New} for {Symbol} via {Source}",
            stock.Website,
            website,
            stock.Symbol,
            sourceName
        );

        // IR discovery serves only the current directory; an issuer that left it gets no event.
        if (EquityIssuerRepository.IsCurrentDirectoryIssuer(issuer))
            await PublishDiscovered(issuer, website);
        return true;
    }

    private async Task StampVersion(Guid commonStockId)
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository repo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();

        EquityIssuer stock = await repo.Get(commonStockId);
        if (stock == null)
            return;

        stock.WebsiteDiscoveryVersion = WebsiteDiscoveryVersion.Current;
        stock.WebsiteRecheckProbeFailedAt = null;
        await repo.SaveChanges();
    }

    // A probe that could not run (a sidecar restart) reads the same as a dead site, so a first
    // failure defers the stock a day and a second one settles it. True when deferred.
    private async Task<bool> DeferAfterFailedProbe(Guid commonStockId)
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository repo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();

        EquityIssuer stock = await repo.Get(commonStockId);
        if (stock == null)
            return false;

        var firstFailure = stock.WebsiteRecheckProbeFailedAt == null;
        if (firstFailure)
            stock.WebsiteRecheckProbeFailedAt = DateTime.UtcNow;
        else
        {
            stock.WebsiteDiscoveryVersion = WebsiteDiscoveryVersion.Current;
            stock.WebsiteRecheckProbeFailedAt = null;
        }
        await repo.SaveChanges();
        return firstFailure;
    }

    private async Task<List<WebsiteSourceStock>> LoadCandidates(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository repo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();

        var cutoff = DateTime.UtcNow.AddDays(-_options.CheckCooldownDays);
        // Largest companies first: a single bad bulk run can leave thousands of issuers pending,
        // and alphabetical order buries the high-value ones (e.g. TSLA, WMT) behind obscure
        // tickers for hours. Market cap is the priority signal; unknown caps (0) drain last,
        // tie-broken by venue then ticker for a stable order across markets.
        var rows = await repo.GetCurrentDirectory()
            .Where(PendingDiscovery(cutoff))
            .OrderByDescending(s => s.Presentation.Listing.Security.MarketCapitalization)
            .ThenBy(s => s.Presentation.Listing.MarketIdentifierCode ?? "")
            .ThenBy(s => s.Presentation.Listing.Ticker)
            .Take(_options.BatchSize)
            .Select(s => new
            {
                s.Id,
                Ticker = s.Presentation.Listing.Ticker,
                s.Cik,
                s.LegalEntityIdentifier,
                s.Presentation.Listing.Security.Isin,
                s.Presentation.Listing.MarketIdentifierCode,
                s.Presentation.Listing.MarketCountryCode,
            })
            .ToListAsync(cancellationToken);

        return rows.Select(r => new WebsiteSourceStock(
                r.Id,
                r.Ticker,
                r.Cik,
                r.LegalEntityIdentifier,
                r.Isin,
                r.MarketIdentifierCode,
                r.MarketCountryCode
            ))
            .ToList();
    }

    private async Task<bool> Persist(Guid commonStockId, string website)
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository repo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();

        EquityIssuer stock = await repo.GetCurrentDirectoryIssuer(commonStockId);
        // The issuer may have been deleted, or filled in by an overlapping run,
        // between loading the batch and persisting — leave an existing value alone.
        if (stock == null || !string.IsNullOrEmpty(stock.Website))
            return false;

        stock.Website = website;
        stock.WebsiteCheckedAt = DateTime.UtcNow;
        stock.WebsiteLivenessCheckedAt = DateTime.UtcNow;
        stock.WebsiteDiscoveryVersion = WebsiteDiscoveryVersion.Current;
        stock.WebsiteRecheckProbeFailedAt = null;
        await repo.SaveChanges();

        await PublishDiscovered(stock, website);
        return true;
    }

    private async Task PublishDiscovered(EquityIssuer stock, string website)
    {
        // The website is the input IR discovery needs, so cascade straight into an IR probe instead
        // of waiting out that worker's own cooldown. Published via the root bus after the write
        // commits (financial-domain event, bypasses any bus outbox); the consumer is idempotent and
        // a reconciliation backstop in IR discovery's candidate query catches a publish lost to a
        // crash, so at-least-once delivery is safe.
        EquityListing listing = stock.Presentation.Listing;
        await _bus.Publish(
            new StockWebsiteDiscovered(
                stock.Id,
                listing.Ticker,
                website,
                listing.MarketCountryCode == "US" ? null : listing.MarketIdentifierCode
            )
        );
    }

    private async Task MarkChecked(Guid commonStockId)
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository repo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();

        EquityIssuer stock = await repo.GetCurrentDirectoryIssuer(commonStockId);
        if (stock == null)
            return;

        // A blank the SEC metadata once left as "" is stored as no website, so readers send
        // null rather than an empty string.
        if (stock.Website == "")
            stock.Website = null;
        stock.WebsiteCheckedAt = DateTime.UtcNow;
        await repo.SaveChanges();
    }

    /// <summary>
    /// Stocks eligible for a website discovery attempt: no website yet (empty string
    /// counts as missing — SEC metadata blanks were historically stored as "") and no
    /// attempt since <paramref name="cutoff"/> (never-attempted stocks are always
    /// eligible).
    /// </summary>
    public static Expression<Func<EquityIssuer, bool>> PendingDiscovery(DateTime cutoff)
    {
        return s =>
            (s.Website == null || s.Website == "")
            && (s.WebsiteCheckedAt == null || s.WebsiteCheckedAt < cutoff);
    }

    /// <summary>
    /// Stocks whose stored website is due a liveness probe: judged under the current rules, not
    /// probed since <paramref name="checkedBefore"/>, and not inside the grace a dead reading
    /// started, which ends at <paramref name="probeFailedBefore"/>.
    /// </summary>
    public static Expression<Func<EquityIssuer, bool>> PendingLivenessCheck(
        int currentVersion,
        DateTime checkedBefore,
        DateTime probeFailedBefore
    )
    {
        return s =>
            s.Website != null
            && s.Website != ""
            && s.WebsiteDiscoveryVersion >= currentVersion
            && (s.WebsiteLivenessCheckedAt == null || s.WebsiteLivenessCheckedAt < checkedBefore)
            && (
                s.WebsiteRecheckProbeFailedAt == null
                || s.WebsiteRecheckProbeFailedAt < probeFailedBefore
            );
    }

    /// <summary>
    /// Stocks whose stored website was judged under older discovery rules than
    /// <paramref name="currentVersion"/>, so their sources re-check it; one deferred after a
    /// failed replacement probe waits until <paramref name="probeFailedBefore"/>.
    /// </summary>
    public static Expression<Func<EquityIssuer, bool>> PendingRecheck(
        int currentVersion,
        DateTime probeFailedBefore
    )
    {
        return s =>
            s.Website != null
            && s.Website != ""
            && s.WebsiteDiscoveryVersion < currentVersion
            && (
                s.WebsiteRecheckProbeFailedAt == null
                || s.WebsiteRecheckProbeFailedAt < probeFailedBefore
            );
    }

    /// <summary>
    /// The re-check's candidates among <paramref name="issuers"/>, largest companies first: every
    /// issuer with a presentation listing whose website is <see cref="PendingRecheck"/>, in the
    /// current directory or not, so a website stored before its company left is still re-judged.
    /// </summary>
    public static IQueryable<EquityIssuer> RecheckCandidates(
        IQueryable<EquityIssuer> issuers,
        int currentVersion,
        DateTime probeFailedBefore
    ) =>
        issuers
            .Where(s => s.Presentation != null)
            .Where(PendingRecheck(currentVersion, probeFailedBefore))
            .OrderByDescending(s => s.Presentation.Listing.Security.MarketCapitalization)
            .ThenBy(s => s.Presentation.Listing.MarketIdentifierCode ?? "")
            .ThenBy(s => s.Presentation.Listing.Ticker);

    // A stored website may lack a scheme: the SEC company sync stores the filer's address raw.
    private static string SiteOf(string website)
    {
        if (string.IsNullOrWhiteSpace(website))
            return null;
        var url = website.Trim();
        if (!url.Contains("://", StringComparison.Ordinal))
            url = "https://" + url;
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Contains('.')
            ? RegistrableDomain.Of(uri.Host.ToLowerInvariant())
            : null;
    }

    private sealed record StoredWebsite(Guid Id, string Website, int Version, bool HasPresentation);

    // The stored websites on each registrable domain at least two of them share.
    private sealed class HostSharing
    {
        private readonly Dictionary<string, List<StoredWebsite>> _websitesBySharedSite;

        public HostSharing(IEnumerable<StoredWebsite> websites)
        {
            _websitesBySharedSite = websites
                .Select(w => (Site: SiteOf(w.Website), Website: w))
                .Where(w => w.Site != null)
                .GroupBy(w => w.Site, w => w.Website)
                .Where(g => g.Count() > 1)
                .ToDictionary(g => g.Key, g => g.ToList());
        }

        public bool Shares(string website) =>
            SiteOf(website) is { } site && _websitesBySharedSite.ContainsKey(site);

        public IReadOnlyList<StoredWebsite> IssuersOn(string website) =>
            SiteOf(website) is { } site && _websitesBySharedSite.TryGetValue(site, out var websites)
                ? websites
                : [];
    }

    private enum DisownedVerdict
    {
        Keep,
        Wait,
        Clear,
    }

    // What one re-check pass did to its batch, read when judging a disowned site on a shared host.
    private sealed class RecheckOutcomes
    {
        public RecheckOutcomes(IEnumerable<Guid> batch) => Batch = batch.ToHashSet();

        public HashSet<Guid> Batch { get; }

        public Dictionary<Guid, string> Replaced { get; } = [];

        public HashSet<Guid> Deferred { get; } = [];

        // The source that disowned each shared site without naming another.
        public Dictionary<Guid, string> Disowned { get; } = [];
    }
}

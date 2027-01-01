using System.Net;
using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Core.AutoWiring;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Holdings.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Stores what <see cref="UnrecordedVerdictRule"/> says about every open candidate. It writes the
/// verdicts and the filing lists they need, and no identity: a verdict here converts nothing.
/// </summary>
[Service]
public class CusipCandidateVerdictService(
    IServiceScopeFactory scopeFactory,
    CusipHandoverFilingLists filingLists,
    TimeProvider timeProvider,
    ILogger<CusipCandidateVerdictService> logger
)
{
    /// <summary>A list is one request, and one more for every thousand older filings.</summary>
    public const int ListsPerPass = 150;

    /// <summary>The <see cref="BackfillState"/> row that says which evidence the verdicts have seen.</summary>
    public const string StateName = "Sec.CusipCandidateVerdicts";

    // A proof found on the first lists can name a predecessor whose list is needed next.
    private const int MaximumListRounds = 4;
    private const int ConsecutiveFailedReadsBeforeStop = 3;

    private static readonly TimeSpan ListRepeat = TimeSpan.FromDays(7);

    // Changes of identities, splits and stored filings are not watched one by one.
    private static readonly TimeSpan Repeat = TimeSpan.FromDays(1);

    public async Task Refresh(CancellationToken cancellationToken)
    {
        var started = timeProvider.GetUtcNow().UtcDateTime;
        await using var scope = scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        // A half-read archive makes a stretch look ended.
        if (!await CusipHandoverVerdictService.IsArchiveRead(services))
            return;
        if (!await IsDue(services, started, cancellationToken))
            return;

        var directory = await services
            .GetRequiredService<CusipHandoverEvidenceLoader>()
            .LoadDirectory(cancellationToken);
        var candidates = (
            await services
                .GetRequiredService<CusipHandoverCandidateRepository>()
                .GetAll()
                .AsNoTracking()
                .Where(row => row.ClosedOn == null)
                .ToListAsync(cancellationToken)
        )
            // The list can be older than the directory: finding the candidates may have failed.
            .Where(row =>
                directory.Issuers.ContainsKey(row.EquityIssuerId)
                && !directory.CusipHolders.Contains(row.Cusip)
                && directory.Archive.OfCusip(row.Cusip).Any(span => span.Symbol == row.Symbol)
            )
            .ToList();
        var evidence = await LoadEvidence(services, directory, candidates, cancellationToken);
        var holders = await LoadHolders(services, directory, candidates, cancellationToken);
        var classes = await services
            .GetRequiredService<CusipCandidateReader>()
            .ReadClasses(
                directory,
                candidates.Select(row => (row.EquityIssuerId, row.Cusip, row.Symbol)).ToList(),
                cancellationToken
            );
        var cases = candidates
            .Select(row => new UnrecordedVerdictCase(
                row.EquityIssuerId,
                row.Cusip,
                row.Symbol,
                classes[(row.EquityIssuerId, row.Cusip)],
                row.NextCusipAtQuarterAfter != null,
                holders.GetValueOrDefault(row.Id).Holders
            ))
            .ToList();

        var (verdicts, reads, isComplete) = await Judge(evidence, cases, cancellationToken);
        var changed = await Store(services, candidates, verdicts, holders, cancellationToken);
        if (isComplete)
            await Stamp(services, started);

        logger.LogInformation(
            "CUSIP candidate verdicts: {Proven} proven, {Waiting} wait for the holders, {Undecided} otherwise undecided, {Refused} refused, {Changed} changed, {Lists} filing lists read, lists complete {Complete}",
            verdicts.Count(verdict => verdict.Outcome == CusipHandoverOutcome.Proven),
            verdicts.Count(verdict => verdict.Reason == CusipHandoverReason.ContinuityUnread),
            verdicts.Count(verdict =>
                verdict.Outcome == CusipHandoverOutcome.Undecided
                && verdict.Reason != CusipHandoverReason.ContinuityUnread
            ),
            verdicts.Count(verdict => verdict.Outcome == CusipHandoverOutcome.Refused),
            changed,
            reads,
            isComplete
        );
    }

    private static async Task<bool> IsDue(
        IServiceProvider services,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var state = await services
            .GetRequiredService<BackfillStateRepository>()
            .GetByName(StateName);
        if (state?.Floor is not { } seen || seen + Repeat <= now)
            return true;
        return await services
                .GetRequiredService<CusipSubjectReadRepository>()
                .GetAll()
                .AnyAsync(row => row.ReadAt >= seen, cancellationToken)
            || await services
                .GetRequiredService<CusipHolderContinuityRepository>()
                .GetAll()
                .AnyAsync(row => row.ComputedAt >= seen, cancellationToken)
            || await services
                .GetRequiredService<CusipCandidateVerdictRepository>()
                .GetAll()
                .AnyAsync(
                    row =>
                        row.RuleVersion != UnrecordedVerdictRule.Version
                        && row.Candidate.ClosedOn == null,
                    cancellationToken
                );
    }

    private static async Task Stamp(IServiceProvider services, DateTime started)
    {
        var states = services.GetRequiredService<BackfillStateRepository>();
        var state = await states.GetByName(StateName);
        if (state == null)
            states.Add(state = new BackfillState { Name = StateName });
        state.Floor = started;
        await states.SaveChanges();
    }

    // Judges, reads the filing lists the verdicts ask for, and judges again.
    private async Task<(
        IReadOnlyList<UnrecordedVerdict> Verdicts,
        int Reads,
        bool IsComplete
    )> Judge(
        UnrecordedVerdictEvidence evidence,
        IReadOnlyCollection<UnrecordedVerdictCase> cases,
        CancellationToken cancellationToken
    )
    {
        var lists = new Dictionary<string, RegistrantFilingList>(StringComparer.Ordinal);
        var recent = new HashSet<string>(StringComparer.Ordinal);
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var repeatedBefore = timeProvider.GetUtcNow().UtcDateTime - ListRepeat;
            var stored = await scope
                .ServiceProvider.GetRequiredService<RegistrantFilingListReadRepository>()
                .GetAll()
                .AsNoTracking()
                .ToListAsync(cancellationToken);
            foreach (var row in stored)
            {
                if (row.AttemptedAt > repeatedBefore)
                    recent.Add(row.Cik);
                if (row.ReadThrough is { } through)
                    lists[row.Cik] = new(
                        row.Cik,
                        DateOnly.MinValue,
                        through,
                        row.EightKs,
                        row.Bankruptcies,
                        row.SuccessionNotices,
                        row.Exits,
                        row.FirstPeriodicOn
                    );
            }
        }
        evidence = evidence with { FilingLists = lists };

        var reads = 0;
        var failedInARow = 0;
        for (var round = 1; ; round++)
        {
            var verdicts = UnrecordedVerdictRule.Judge(evidence, cases);
            var needed = verdicts
                .SelectMany(verdict => verdict.FilingListsNeeded)
                .Where(cik => !recent.Contains(cik))
                .Distinct()
                .Order(StringComparer.Ordinal)
                .ToList();
            if (needed.Count == 0)
                return (verdicts, reads, true);
            if (
                round > MaximumListRounds
                || reads >= ListsPerPass
                || failedInARow >= ConsecutiveFailedReadsBeforeStop
            )
                return (verdicts, reads, false);
            foreach (var cik in needed.Take(ListsPerPass - reads))
            {
                cancellationToken.ThrowIfCancellationRequested();
                reads++;
                var (list, answered) = await ReadList(cik);
                if (answered)
                {
                    await StoreList(cik, list, cancellationToken);
                    recent.Add(cik);
                    failedInARow = 0;
                }
                else if (++failedInARow >= ConsecutiveFailedReadsBeforeStop)
                {
                    logger.LogWarning(
                        "CUSIP candidate verdicts: EDGAR is not answering, no more lists in this pass"
                    );
                    break;
                }
                if (list != null)
                    lists[cik] = list;
            }
        }
    }

    // A CIK EDGAR does not know is an answer: it is asked again only when the list would be.
    private async Task<(RegistrantFilingList List, bool Answered)> ReadList(string cik)
    {
        try
        {
            return (await filingLists.ReadWhole(cik), true);
        }
        catch (HttpRequestException exception)
            when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return (null, true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(
                exception,
                "CUSIP candidate verdicts: the filing list of CIK {Cik} could not be read",
                cik
            );
            return (null, false);
        }
    }

    private async Task StoreList(
        string cik,
        RegistrantFilingList list,
        CancellationToken cancellationToken
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var repository =
            scope.ServiceProvider.GetRequiredService<RegistrantFilingListReadRepository>();
        var row = await repository
            .GetAll()
            .FirstOrDefaultAsync(stored => stored.Cik == cik, cancellationToken);
        if (row == null)
            repository.Add(row = new RegistrantFilingListRead { Cik = cik });
        row.AttemptedAt = timeProvider.GetUtcNow().UtcDateTime;
        if (list != null)
        {
            row.ReadThrough = list.Through;
            row.EightKs = [.. list.EightKs];
            row.Bankruptcies = [.. list.Bankruptcies];
            row.SuccessionNotices = [.. list.SuccessionNotices];
            row.Exits = [.. list.Exits];
            row.FirstPeriodicOn = list.FirstPeriodicOn;
        }
        await repository.SaveChanges();
    }

    private static async Task<UnrecordedVerdictEvidence> LoadEvidence(
        IServiceProvider services,
        CusipHandoverDirectory directory,
        IReadOnlyCollection<CusipHandoverCandidate> candidates,
        CancellationToken cancellationToken
    )
    {
        // An issuer whose candidates are all refused as not common needs nothing beside the directory.
        var judged = candidates
            .Where(row => !row.IsNotCommon)
            .Select(row => row.EquityIssuerId)
            .Distinct()
            .ToList();
        var issuers = new Dictionary<Guid, CusipHandoverEvidence>(
            await services
                .GetRequiredService<CusipHandoverEvidenceLoader>()
                .LoadOwnEvidence(directory, judged, cancellationToken)
        );
        foreach (var candidate in candidates)
        {
            if (!issuers.ContainsKey(candidate.EquityIssuerId))
                issuers[candidate.EquityIssuerId] = directory.Evidence(candidate.EquityIssuerId);
        }

        var symbols = candidates
            .Select(row => row.Symbol)
            .Concat(
                issuers.Values.Select(issuer => TickerNormalizer.ArchiveSymbol(issuer.MainTicker))
            )
            .ToHashSet(StringComparer.Ordinal);
        var statements = new SymbolStatements();
        foreach (
            var stated in await services
                .GetRequiredService<CusipCandidateReader>()
                .LoadStatements(symbols, cancellationToken)
        )
        foreach (var (issuerId, filedOn) in stated)
            statements.Add(stated.Key, issuerId, filedOn);

        var verdicts = await services
            .GetRequiredService<CusipHandoverVerdictRepository>()
            .GetAll()
            .AsNoTracking()
            .Where(row => row.WithdrawalProof != null || row.Verdict == CusipHandoverOutcome.Proven)
            .Select(row => new
            {
                row.EquityIssuerId,
                row.Cusip,
                row.WithdrawalProof,
                row.HandoverPath,
            })
            .ToListAsync(cancellationToken);
        var given = verdicts
            .Where(row => row.WithdrawalProof != null)
            .Select(row => (IssuerId: row.EquityIssuerId, row.Cusip))
            .ToHashSet();
        var withdrawn = await WithdrawnCusips
            .Proven(services.GetRequiredService<EquiblesFinancialDbContext>())
            .Select(row => new { row.EquityIssuerId, row.Cusip })
            .ToListAsync(cancellationToken);

        var recorded = new Dictionary<(Guid IssuerId, string Cusip), string>();
        foreach (var (issuerId, issuer) in issuers)
        {
            if (issuer.MainCusip != null)
                recorded[(issuerId, issuer.MainCusip)] = "main";
            foreach (var cusip in directory.Aliases[issuerId])
                recorded.TryAdd((issuerId, cusip), "alias");
        }
        foreach (var row in verdicts)
        {
            var key = (row.EquityIssuerId, row.Cusip);
            if (
                row.WithdrawalProof == null
                && row.HandoverPath != null
                && issuers.ContainsKey(row.EquityIssuerId)
                && directory.CusipHolders[row.Cusip].Contains(row.EquityIssuerId)
                && issuers[row.EquityIssuerId].MainCusip != row.Cusip
            )
                recorded[key] = row.HandoverPath;
        }

        var (filings, searched) = await LoadOwnershipFilings(
            services,
            candidates,
            cancellationToken
        );
        return new UnrecordedVerdictEvidence
        {
            Archive = directory.Archive,
            Issuers = issuers,
            Statements = statements,
            OwnCusips = directory.OwnCusips,
            CusipHolders = directory.CusipHolders,
            CikHolders = directory
                .Issuers.SelectMany(issuer =>
                    issuer.Value.Ciks.Select(cik => (Cik: cik.TrimStart('0'), issuer.Key))
                )
                .ToLookup(row => row.Cik, row => row.Key, StringComparer.Ordinal),
            Recorded = recorded,
            OwnershipFilings = filings,
            SearchedCusips = searched,
            FilingLists = new Dictionary<string, RegistrantFilingList>(),
            LeavingCusips = given
                .Where(row => directory.CusipHolders[row.Cusip].Contains(row.IssuerId))
                .ToLookup(row => row.IssuerId, row => row.Cusip),
            Withdrawn = withdrawn.Select(row => (row.EquityIssuerId, row.Cusip)).ToHashSet(),
        };
    }

    // The stored filings and the search hits, each accession once: the stored copy says whom it is
    // about, and the filers are those of both.
    private static async Task<(
        ILookup<string, OwnershipFiling> Filings,
        IReadOnlySet<string> Searched
    )> LoadOwnershipFilings(
        IServiceProvider services,
        IReadOnlyCollection<CusipHandoverCandidate> candidates,
        CancellationToken cancellationToken
    )
    {
        var numbers = candidates
            .Where(row => !row.IsNotCommon)
            .Select(row => row.Cusip)
            .Distinct()
            .ToList();
        var stored = await services
            .GetRequiredService<BeneficialOwnershipFilingDetailRepository>()
            .GetAll()
            .Where(row =>
                row.IssuerCik != null
                && row.FilerCik != null
                && numbers.Contains(row.IssuerCusip.ToUpper())
            )
            .Select(row => new
            {
                Cusip = row.IssuerCusip.ToUpper(),
                row.AccessionNumber,
                row.IssuerCik,
                row.FilerCik,
                row.FilingDate,
            })
            .ToListAsync(cancellationToken);
        var hits = await services
            .GetRequiredService<CusipSubjectFilingRepository>()
            .GetAll()
            .AsNoTracking()
            .Where(row => numbers.Contains(row.Cusip))
            .ToListAsync(cancellationToken);
        var lastDays = candidates
            .GroupBy(row => row.Cusip)
            .ToDictionary(rows => rows.Key, rows => rows.Max(row => row.LastSettledOn));
        var reads = await services
            .GetRequiredService<CusipSubjectReadRepository>()
            .GetAll()
            .AsNoTracking()
            .Where(row => row.ReadThrough != null)
            .Select(row => new { row.Cusip, row.ReadThrough })
            .ToListAsync(cancellationToken);

        var filings = new List<(string Cusip, OwnershipFiling Filing)>();
        var byAccession = stored
            .GroupBy(row => (row.Cusip, row.AccessionNumber))
            .ToDictionary(rows => rows.Key, rows => rows.ToList());
        foreach (var hit in hits)
        {
            if (hit.Ciks is not [var subject, .. var filers])
                continue;
            if (!byAccession.ContainsKey((hit.Cusip, hit.AccessionNumber)))
                filings.Add(
                    (
                        hit.Cusip,
                        new(
                            hit.FilingDate,
                            subject,
                            filers.ToHashSet(StringComparer.Ordinal),
                            IsStored: false
                        )
                    )
                );
        }
        var named = hits.ToLookup(hit => (hit.Cusip, hit.AccessionNumber), hit => hit.Ciks);
        foreach (var (key, rows) in byAccession)
        foreach (var subject in rows.GroupBy(row => row.IssuerCik.TrimStart('0')))
            filings.Add(
                (
                    key.Cusip,
                    new(
                        subject.Min(row => row.FilingDate),
                        subject.Key,
                        subject
                            .Select(row => row.FilerCik.TrimStart('0'))
                            .Concat(
                                named[key].SelectMany(ciks => ciks).Where(cik => cik != subject.Key)
                            )
                            .ToHashSet(StringComparer.Ordinal),
                        IsStored: true
                    )
                )
            );
        return (
            filings.ToLookup(row => row.Cusip, row => row.Filing, StringComparer.Ordinal),
            // A read made while the number still traded says nothing about how it ended.
            reads
                .Where(row => row.ReadThrough >= lastDays.GetValueOrDefault(row.Cusip))
                .Select(row => row.Cusip)
                .ToHashSet(StringComparer.Ordinal)
        );
    }

    private static async Task<
        IReadOnlyDictionary<Guid, (UnrecordedHolders Holders, CusipRatioExplanation? Ratio)>
    > LoadHolders(
        IServiceProvider services,
        CusipHandoverDirectory directory,
        IReadOnlyCollection<CusipHandoverCandidate> candidates,
        CancellationToken cancellationToken
    )
    {
        var byId = candidates.ToDictionary(row => row.Id);
        var rows = (
            await services
                .GetRequiredService<CusipHolderContinuityRepository>()
                .GetAll()
                .AsNoTracking()
                .Where(row => row.Candidate.ClosedOn == null)
                .ToListAsync(cancellationToken)
        )
            .Where(row =>
                byId.TryGetValue(row.CandidateId, out var candidate) && IsPresent(row, candidate)
            )
            .ToLookup(row => row.CandidateId);
        var issuers = candidates.Select(row => row.EquityIssuerId).Distinct().ToList();
        var splits = (
            await services
                .GetRequiredService<StockSplitRepository>()
                .GetAll()
                .AsNoTracking()
                .Where(split => issuers.Contains(split.EquityIssuerId))
                .ToListAsync(cancellationToken)
        )
            .GroupBy(split => split.EquityIssuerId)
            .SelectMany(rows =>
            {
                var main = directory.Issuers[rows.Key].MainTicker;
                return ShareCountSplitScope.ForListedSeries(rows, main, main);
            })
            // What the issuer's own counts contradict moved prices, and no holder's shares.
            .Where(split => split.ShareCountEvidence != StockSplitShareCountEvidence.Contradicted)
            .ToLookup(split => split.EquityIssuerId);

        // A split of the main share counts anywhere between the quarter-ends around the change and those
        // the holders are read at: a filer can still report the old number after it.
        CusipRatioExplanation? Explain(
            CusipHandoverCandidate candidate,
            CusipHolderContinuity row,
            string ratio
        )
        {
            if (ratio == null)
                return null;
            var (from, through) = (row.QuarterBefore, row.QuarterAfter);
            if (row.ReadsMoved && row.MovedOn == row.QuarterBefore)
                from = from.AddDays(1).AddMonths(-3).AddDays(-1);
            else if (row.ReadsMoved)
                through = row.MovedOn.Value;
            if (
                splits[candidate.EquityIssuerId]
                    .Any(split =>
                        split.EffectiveDate > from
                        && split.EffectiveDate <= through
                        && SplitEvents.Ratio(split) is { } stated
                        && HolderRatio.Is(ratio, stated)
                    )
            )
                return CusipRatioExplanation.Split;
            var main = TickerNormalizer.ArchiveSymbol(
                directory.Issuers[candidate.EquityIssuerId].MainTicker
            );
            return directory
                .Registrations[candidate.EquityIssuerId]
                .Where(registered =>
                    registered.IsAmericanDepositary
                    && (registered.Symbol == candidate.Symbol || registered.Symbol == main)
                )
                .Select(registered => HolderRatio.SharesPerReceipt(registered.Title))
                .OfType<decimal>()
                // Receipts became shares, or shares receipts.
                .Any(shares => HolderRatio.Is(ratio, shares) || HolderRatio.Is(ratio, 1 / shares))
                ? CusipRatioExplanation.ReceiptTitle
                : null;
        }

        var holders =
            new Dictionary<Guid, (UnrecordedHolders Holders, CusipRatioExplanation? Ratio)>();
        foreach (var candidate in candidates)
        {
            if (candidate.NextCusipAtQuarterAfter == null)
            {
                // Nothing follows it, so no reading of its holders can carry the proof.
                if (candidate.ComparedCusips.Count == 0 || rows[candidate.Id].Any())
                    holders[candidate.Id] = (new UnrecordedHolders(null), null);
                continue;
            }
            var row = rows[candidate.Id]
                .FirstOrDefault(row => row.ComparedCusip == candidate.NextCusipAtQuarterAfter);
            if (row == null)
                continue;
            var figures = FiguresRead(row);
            var explanation = Explain(candidate, row, figures.Ratio);
            holders[candidate.Id] = (
                new UnrecordedHolders(
                    figures,
                    row.AreHeldTogether,
                    row.IsUsedLate,
                    explanation != null
                ),
                explanation
            );
        }
        return holders;
    }

    private static HolderContinuityFigures FiguresRead(CusipHolderContinuity row) =>
        row.ReadsMoved
            ? new(
                row.MovedBefore.Value,
                row.MovedAfter.Value,
                row.MovedCommon.Value,
                row.MovedSameCount.Value,
                row.MovedAtRatio.Value,
                row.MovedRatio
            )
            : new(row.Before, row.After, row.Common, row.SameCount, row.AtRatio, row.Ratio);

    // Figures of another window or an earlier calculation stand for nothing until they are redone.
    private static bool IsPresent(CusipHolderContinuity row, CusipHandoverCandidate candidate) =>
        row.RuleVersion == HolderContinuity.Version
        && row.QuarterBefore == candidate.QuarterBefore
        && row.QuarterAfter == candidate.QuarterAfter
        && row.ComparedFrom
            == UnrecordedCusipRule.ComparedQuarters(
                candidate.QuarterBefore,
                candidate.LastSettledOn,
                candidate.QuarterAfter
            )[0];

    private async Task<int> Store(
        IServiceProvider services,
        IReadOnlyCollection<CusipHandoverCandidate> candidates,
        IReadOnlyCollection<UnrecordedVerdict> verdicts,
        IReadOnlyDictionary<
            Guid,
            (UnrecordedHolders Holders, CusipRatioExplanation? Ratio)
        > holders,
        CancellationToken cancellationToken
    )
    {
        var repository = services.GetRequiredService<CusipCandidateVerdictRepository>();
        var stored = await repository
            .GetAll()
            .ToDictionaryAsync(row => row.CandidateId, cancellationToken);
        var byNumber = verdicts.ToDictionary(verdict => (verdict.IssuerId, verdict.Cusip));
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var changed = 0;
        foreach (var candidate in candidates)
        {
            var isNew = !stored.TryGetValue(candidate.Id, out var row);
            if (isNew)
                repository.Add(row = new CusipCandidateVerdict { CandidateId = candidate.Id });
            Describe(
                row,
                candidate,
                byNumber[(candidate.EquityIssuerId, candidate.Cusip)],
                holders.GetValueOrDefault(candidate.Id).Ratio
            );
            if (!isNew && !repository.HasChanges(row))
                continue;
            row.DecidedAt = now;
            changed++;
        }
        await repository.SaveChanges();
        repository.ClearChangeTracker();
        return changed;
    }

    private static void Describe(
        CusipCandidateVerdict row,
        CusipHandoverCandidate candidate,
        UnrecordedVerdict verdict,
        CusipRatioExplanation? ratio
    )
    {
        row.Verdict = verdict.Outcome;
        row.Reason = verdict.Reason;
        row.ProofKind = verdict.Proof;
        // A chain of many hops spells a longer path than the column holds.
        row.HandoverPath = verdict.Path?.Length > 64 ? verdict.Path[..64] : verdict.Path;
        row.NextCusip = verdict.NextCusip;
        row.NextStartsOn = verdict.NextStartsOn;
        row.MainClass = verdict.MainClass?.Describe();
        row.SubjectCik = verdict.SubjectCik;
        row.OwnWitnesses = verdict.OwnWitnesses;
        row.OtherWitnesses = verdict.OtherWitnesses;
        row.RestsOnSearchOnly = verdict.RestsOnSearchOnly;
        row.PredecessorCik = verdict.PredecessorCik;
        row.HasNoPredecessor = verdict.HasNoPredecessor;
        row.BankruptcyOn = verdict.BankruptcyOn;
        row.ComparedCusip = candidate.NextCusipAtQuarterAfter;
        row.WaitsFor = verdict.WaitsFor;
        row.Bar = verdict.Bar;
        row.ReasonIfShown = verdict.ReasonIfShown;
        row.ReasonIfNotShown = verdict.ReasonIfNotShown;
        row.RatioExplainedBy = ratio;
        row.Unread = verdict.Unread;
        row.RuleVersion = UnrecordedVerdictRule.Version;
    }
}

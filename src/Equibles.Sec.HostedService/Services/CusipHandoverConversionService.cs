using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Acts on the stored verdicts: a number proven to be the main share's earlier one becomes its retired
/// CUSIP, and a retired CUSIP that names another class becomes that class's claim. Every number is
/// judged again under the identity locks before anything is written.
/// </summary>
[Service]
public class CusipHandoverConversionService
{
    /// <summary>The first batch is small, so a defect shows on a few issuers before it reaches the rest.</summary>
    public const int FirstPassIssuers = 25;

    /// <summary>Every batch costs one rescan of all archives, so later ones are large and few.</summary>
    public const int IssuersPerPass = 200;

    /// <summary>The <see cref="BackfillState"/> row that says when the last pass started.</summary>
    public const string PassStateName = "Ftd.CusipHandoverConversion";

    /// <summary>The <see cref="BackfillState"/> row that says a pass has moved an issuer's numbers.</summary>
    public const string MovedStateName = "Ftd.CusipHandoverConversion.Moved";

    /// <summary>
    /// The worker's cycles can follow each other within seconds, so this leaves a day to look at one
    /// batch before the next; it is under 24 hours so that a daily cycle never just misses it.
    /// </summary>
    public static readonly TimeSpan PassInterval = TimeSpan.FromHours(20);

    // A list read for one number can show that another it leads through needs an earlier one.
    private const int MaximumListReads = 3;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly CusipHandoverFilingLists _filingLists;
    private readonly IEnumerable<ICusipConversionGate> _gates;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<CusipHandoverConversionService> _logger;
    private readonly ErrorReporter _errorReporter;

    public CusipHandoverConversionService(
        IServiceScopeFactory scopeFactory,
        CusipHandoverFilingLists filingLists,
        IEnumerable<ICusipConversionGate> gates,
        TimeProvider timeProvider,
        ILogger<CusipHandoverConversionService> logger,
        ErrorReporter errorReporter
    )
    {
        _scopeFactory = scopeFactory;
        _filingLists = filingLists;
        _gates = gates;
        _timeProvider = timeProvider;
        _logger = logger;
        _errorReporter = errorReporter;
    }

    /// <summary>Converts one batch and returns the number of issuers whose numbers moved.</summary>
    public async Task<int> Convert(CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        if (!await CusipHandoverVerdictService.IsArchiveRead(scope.ServiceProvider))
            return 0;
        var proven = await ProvenNumbers(scope.ServiceProvider, cancellationToken);
        var aliases = await WrongAliases(scope.ServiceProvider, cancellationToken);
        if (proven.Count == 0 && aliases.Count == 0)
            return 0;
        var states = scope.ServiceProvider.GetRequiredService<BackfillStateRepository>();
        var state = await states.GetByName(PassStateName);
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        if (state?.LastFullRescanAt is { } lastPass && now - lastPass < PassInterval)
        {
            _logger.LogInformation(
                "CUSIP handover: {Proven} issuers with proven numbers and {Aliases} with wrong aliases wait, the last pass started at {LastPass:u}",
                proven.Count,
                aliases.Count,
                lastPass
            );
            return 0;
        }
        foreach (var gate in _gates)
        {
            if (await gate.WaitingFor(cancellationToken) is not { } reason)
                continue;
            _logger.LogInformation(
                "CUSIP handover: {Proven} issuers with proven numbers and {Aliases} with wrong aliases wait for {Reason}",
                proven.Count,
                aliases.Count,
                reason
            );
            return 0;
        }

        // LastFullRescanAt is the column that says when a run started; Floor is a position in the data.
        // Stored before the first issuer, so a pass that stops or moves nothing still counts.
        if (state == null)
        {
            state = new BackfillState { Name = PassStateName };
            states.Add(state);
        }
        state.LastFullRescanAt = now;
        await states.SaveChanges();

        // Not every kind of move leaves a trace in the identity rows, so the first one leaves a mark.
        var movedBefore = await states.GetByName(MovedStateName) != null;
        var pass = new Pass(movedBefore);
        foreach (var (issuerId, numbers) in proven)
            await Attempt(
                pass,
                issuerId,
                () => ConvertIssuer(issuerId, numbers, cancellationToken),
                cancellationToken
            );
        foreach (var (issuerId, cusips) in aliases)
            await Attempt(
                pass,
                issuerId,
                () => MoveAliases(issuerId, cusips, cancellationToken),
                cancellationToken
            );

        if (pass.Failure != null)
            await _errorReporter.Report(
                ErrorSource.FtdScraper,
                "CusipHandoverConversionService.Convert",
                pass.Failure,
                $"{pass.Failed.Count} issuers failed"
            );
        _logger.LogInformation(
            "CUSIP handover: moved numbers of {Moved} issuers, {Failed} failed; {Found} had numbers to move",
            pass.Moved.Count,
            pass.Failed.Count,
            proven.Select(row => row.IssuerId).Union(aliases.Select(row => row.IssuerId)).Count()
        );
        return pass.Moved.Count;
    }

    // A failed issuer counts against the batch: its numbers may have moved before the event failed.
    private async Task Attempt(
        Pass pass,
        Guid issuerId,
        Func<Task<bool>> convert,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (pass.IsFull && !pass.Moved.Contains(issuerId))
            return;
        try
        {
            if (!await convert())
                return;
            pass.Moved.Add(issuerId);
            if (!pass.IsMarked)
                await MarkMoved();
            pass.IsMarked = true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(
                ex,
                "CUSIP handover: the numbers of issuer {IssuerId} were not all moved",
                issuerId
            );
            pass.Failure ??= ex;
            pass.Failed.Add(issuerId);
        }
    }

    private async Task MarkMoved()
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var states = scope.ServiceProvider.GetRequiredService<BackfillStateRepository>();
        states.Add(
            new BackfillState
            {
                Name = MovedStateName,
                LastFullRescanAt = _timeProvider.GetUtcNow().UtcDateTime,
            }
        );
        await states.SaveChanges();
    }

    // A converted or withdrawn number leaves its verdict behind, so only one still held as it was
    // judged is taken. A number named as another security's is never the main share's.
    private static async Task<List<(Guid IssuerId, List<NumberKey> Numbers)>> ProvenNumbers(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var issuers = services.GetRequiredService<EquityIssuerRepository>();
        var claims = issuers.GetListedCusips();
        var listings = issuers.GetListings();
        var rows = await services
            .GetRequiredService<CusipHandoverVerdictRepository>()
            .GetAll()
            .AsNoTracking()
            .Where(verdict =>
                verdict.ListedTicker != CusipHandoverVerdictService.AliasTicker
                && verdict.Verdict == CusipHandoverOutcome.Proven
                && verdict.RuleVersion == CusipHandoverRule.Version
                && verdict.WithdrawalProof == null
                && (
                    claims.Any(claim =>
                        claim.EquityIssuerId == verdict.EquityIssuerId
                        && claim.ListedTicker == verdict.ListedTicker
                        && claim.Cusip.ToUpper() == verdict.Cusip
                    )
                    || listings.Any(listing =>
                        listing.MarketCountryCode == "US"
                        && listing.Ticker == verdict.ListedTicker
                        && listing.Security.EquityIssuerId == verdict.EquityIssuerId
                        && listing.Security.Cusip.ToUpper() == verdict.Cusip
                        && listing.EquitySecurityId
                            != UsEquityDirectory.MainLine(verdict.Issuer).EquitySecurityId
                    )
                )
            )
            .Select(verdict => new
            {
                verdict.EquityIssuerId,
                verdict.ListedTicker,
                verdict.Cusip,
                verdict.EvaluatedAt,
            })
            .ToListAsync(cancellationToken);
        return rows.GroupBy(row => row.EquityIssuerId)
            .OrderBy(group => group.Min(row => row.EvaluatedAt))
            .ThenBy(group => group.Key)
            .Select(group =>
                (
                    group.Key,
                    group.Select(row => new NumberKey(row.ListedTicker, row.Cusip)).ToList()
                )
            )
            .ToList();
    }

    private static async Task<List<(Guid IssuerId, List<string> Cusips)>> WrongAliases(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var aliases = services.GetRequiredService<EquityIssuerRepository>().GetCusipAliases();
        var rows = await services
            .GetRequiredService<CusipHandoverVerdictRepository>()
            .GetAll()
            .AsNoTracking()
            .Where(verdict =>
                verdict.ListedTicker == CusipHandoverVerdictService.AliasTicker
                && (
                    verdict.Reason == CusipHandoverReason.OldNotCommon
                    || verdict.Reason == CusipHandoverReason.MainNotCommon
                )
                && verdict.RuleVersion == CusipHandoverRule.Version
                && aliases.Any(alias =>
                    alias.EquityIssuerId == verdict.EquityIssuerId
                    && alias.Cusip.ToUpper() == verdict.Cusip
                )
            )
            .Select(verdict => new { verdict.EquityIssuerId, verdict.Cusip })
            .ToListAsync(cancellationToken);
        return rows.GroupBy(row => row.EquityIssuerId, row => row.Cusip)
            .OrderBy(group => group.Key)
            .Select(group => (group.Key, group.Order(StringComparer.Ordinal).ToList()))
            .ToList();
    }

    private async Task<bool> ConvertIssuer(
        Guid issuerId,
        IReadOnlyList<NumberKey> numbers,
        CancellationToken cancellationToken
    )
    {
        // Only lists read in this attempt count; a stored clearance can predate a CIK of the issuer.
        var reads = new List<(IReadOnlyList<string> Ciks, BankruptcyListRead List)>();
        while (true)
        {
            Judgement judged = null;
            PredecessorConversionResult result;
            // A scope of its own each time: the locks end with it, before EDGAR is asked anything.
            await using (var scope = _scopeFactory.CreateAsyncScope())
            {
                result = await scope
                    .ServiceProvider.GetRequiredService<EquityIdentityManager>()
                    .ConvertProvenPredecessors(
                        issuerId,
                        CusipHandoverRule.Version,
                        async token =>
                        {
                            judged = await Judge(
                                scope.ServiceProvider,
                                issuerId,
                                numbers,
                                reads,
                                token
                            );
                            return judged.Predecessors;
                        },
                        cancellationToken
                    );
            }
            if (result == PredecessorConversionResult.Converted)
            {
                _logger.LogInformation(
                    "CUSIP handover: issuer {IssuerId} takes {Numbers} as earlier numbers of its main share",
                    issuerId,
                    string.Join(", ", judged.Predecessors.Select(row => row.Cusip))
                );
                return true;
            }
            if (result != PredecessorConversionResult.NotProven)
            {
                _logger.LogWarning(
                    "CUSIP handover: left the proven numbers of issuer {IssuerId} where they are, {Result}: {Numbers}",
                    issuerId,
                    result,
                    string.Join(", ", numbers.Select(row => row.Cusip))
                );
                return false;
            }

            var needed = judged.Decisions.Values.Min(decision => decision.BankruptcyListNeededFrom);
            if (needed == null)
            {
                await StoreVerdicts(issuerId, judged.Decisions, cancellationToken);
                return false;
            }
            if (reads.Count == MaximumListReads)
                return false;
            reads.Add(
                (judged.Ciks, await _filingLists.ReadBankruptcies(judged.Ciks, needed.Value))
            );
        }
    }

    // Runs under the locks, on the caller's own connection.
    private static async Task<Judgement> Judge(
        IServiceProvider services,
        Guid issuerId,
        IReadOnlyList<NumberKey> numbers,
        IReadOnlyCollection<(IReadOnlyList<string> Ciks, BankruptcyListRead List)> reads,
        CancellationToken cancellationToken
    )
    {
        var loader = services.GetRequiredService<CusipHandoverEvidenceLoader>();
        var directory = await loader.LoadDirectory(cancellationToken);
        var held = directory
            .Cases[issuerId]
            .Select(row => new NumberKey(row.ListedTicker, row.Cusip))
            .Intersect(numbers)
            .ToList();
        if (held.Count == 0)
            return new(new Dictionary<NumberKey, CusipHandoverDecision>(), null, []);

        var issuer = directory.Issuers[issuerId];
        var evidence = (await loader.LoadEvidence(directory, [issuerId], cancellationToken))[
            issuerId
        ] with
        {
            BankruptcyReads =
            [
                .. reads.Where(read => issuer.IsWholeFor(read.Ciks)).Select(read => read.List),
            ],
        };
        var decisions = held.ToDictionary(
            row => row,
            row => CusipHandoverRule.Judge(evidence, row.ListedTicker, row.Cusip)
        );
        var walk = new CusipChainWalk(
            directory.Archive,
            TickerNormalizer.ArchiveSymbol(issuer.MainTicker),
            issuer.MainCusip,
            directory.OwnCusips[issuerId]
        );
        var predecessors = decisions.Values.All(decision =>
            decision.Outcome == CusipHandoverOutcome.Proven
        )
            ? decisions
                .OrderByDescending(entry => entry.Value.LastSettledOn)
                .ThenBy(entry => entry.Key.Cusip, StringComparer.Ordinal)
                .DistinctBy(entry => entry.Key.Cusip)
                .Select(entry => new ProvenPredecessor(
                    entry.Key.ListedTicker,
                    entry.Key.Cusip,
                    entry.Value.FirstSettledOn,
                    entry.Value.LastSettledOn,
                    entry.Value.Proof.Value,
                    // The day the number went on under the main symbol; no single record names the others.
                    entry.Value.Proof == CusipHandoverProof.SameNumber
                        ? entry.Value.NextStartsOn?.ToString("O")
                        : null,
                    entry.Value.NextCusip
                )
                {
                    NextStartsOn = entry.Value.NextStartsOn,
                    Chain = walk.From(
                        walk.Next(
                            entry.Key.Cusip,
                            TickerNormalizer.ArchiveSymbol(entry.Key.ListedTicker)
                        )
                    ),
                })
                .ToList()
            : null;
        return new(decisions, predecessors, issuer.Ciks);
    }

    private async Task StoreVerdicts(
        Guid issuerId,
        IReadOnlyDictionary<NumberKey, CusipHandoverDecision> decisions,
        CancellationToken cancellationToken
    )
    {
        if (decisions.Count == 0)
            return;
        await using var scope = _scopeFactory.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<CusipHandoverVerdictRepository>();
        var stored = await repository.GetByIssuer(issuerId).ToListAsync(cancellationToken);
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        foreach (var verdict in stored)
        {
            if (decisions.TryGetValue(new(verdict.ListedTicker, verdict.Cusip), out var decision))
                CusipHandoverVerdictService.Record(verdict, decision, now);
        }
        await repository.SaveChanges();
        _logger.LogInformation(
            "CUSIP handover: the numbers of issuer {IssuerId} are not all proven any more, nothing moved",
            issuerId
        );
    }

    private async Task<bool> MoveAliases(
        Guid issuerId,
        IReadOnlyList<string> cusips,
        CancellationToken cancellationToken
    )
    {
        var moved = false;
        foreach (var cusip in cusips)
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            EquityListingCusipEvidence claim = null;
            var done = await scope
                .ServiceProvider.GetRequiredService<EquityIdentityManager>()
                .MoveRetiredCusipToListing(
                    issuerId,
                    cusip,
                    async token =>
                        claim = await JudgeAlias(scope.ServiceProvider, issuerId, cusip, token),
                    cancellationToken
                );
            if (!done)
                continue;
            moved = true;
            _logger.LogInformation(
                "CUSIP handover: {Cusip} of issuer {IssuerId} is not a number of its main share, claimed under {Ticker}",
                cusip,
                issuerId,
                claim.ListedTicker
            );
        }
        return moved;
    }

    // Null when the alias no longer reads as another class, or no symbol of its own names it.
    private static async Task<EquityListingCusipEvidence> JudgeAlias(
        IServiceProvider services,
        Guid issuerId,
        string cusip,
        CancellationToken cancellationToken
    )
    {
        var loader = services.GetRequiredService<CusipHandoverEvidenceLoader>();
        var directory = await loader.LoadDirectory(cancellationToken);
        if (!directory.Issuers.TryGetValue(issuerId, out var issuer))
            return null;
        if (CusipAliasRule.Judge(directory.Evidence(issuerId), cusip) == null)
            return null;
        var evidence = await loader.LoadEvidence(directory, [issuerId], cancellationToken);
        var span = CusipAliasRule.LastNamedSpan(evidence[issuerId], cusip);
        if (span == null || span.Symbol == TickerNormalizer.ArchiveSymbol(issuer.MainTicker))
            return null;
        return new EquityListingCusipEvidence
        {
            EquityIssuerId = issuerId,
            // Every reader joins on the listing's own spelling.
            ListedTicker =
                directory
                    .Listings[issuerId]
                    .Select(listing => listing.Ticker)
                    .FirstOrDefault(ticker => TickerNormalizer.ArchiveSymbol(ticker) == span.Symbol)
                ?? span.Symbol,
            Cusip = cusip,
            FirstSettledOn = span.First,
            LastSettledOn = span.Last,
        };
    }

    private sealed record NumberKey(string ListedTicker, string Cusip);

    private sealed record Judgement(
        IReadOnlyDictionary<NumberKey, CusipHandoverDecision> Decisions,
        IReadOnlyList<ProvenPredecessor> Predecessors,
        IReadOnlyList<string> Ciks
    );

    private sealed class Pass(bool movedBefore)
    {
        private readonly int _limit = movedBefore ? IssuersPerPass : FirstPassIssuers;

        public bool IsMarked { get; set; } = movedBefore;
        public HashSet<Guid> Moved { get; } = [];
        public HashSet<Guid> Failed { get; } = [];
        public Exception Failure { get; set; }
        public bool IsFull => Moved.Count + Failed.Count >= _limit;
    }
}

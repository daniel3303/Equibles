using System.Net;
using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Core.AutoWiring;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Stores what the handover rules say about every number held under a former symbol, and about the
/// class of every retired CUSIP. It writes its own table only: no claim, alias, security or holding
/// moves here.
/// </summary>
[Service]
public class CusipHandoverVerdictService
{
    public const int IssuersPerPass = 200;

    /// <summary>The symbol of a verdict on a retired-CUSIP alias, which has none.</summary>
    public const string AliasTicker = "";

    private const int ConsecutiveFailedReadsBeforeStop = 3;

    // A list read for one number can show that another it leads through needs an earlier one.
    private const int MaximumListReads = 3;

    private const int BankruptcyReachDays = 400;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly CusipHandoverFilingLists _filingLists;
    private readonly ILogger<CusipHandoverVerdictService> _logger;
    private readonly ErrorReporter _errorReporter;

    public CusipHandoverVerdictService(
        IServiceScopeFactory scopeFactory,
        CusipHandoverFilingLists filingLists,
        ILogger<CusipHandoverVerdictService> logger,
        ErrorReporter errorReporter
    )
    {
        _scopeFactory = scopeFactory;
        _filingLists = filingLists;
        _logger = logger;
        _errorReporter = errorReporter;
    }

    /// <summary>
    /// Judges one slice of issuers: those without a verdict of the current rule first, then those
    /// whose filing list could not be read, then the oldest verdicts. Returns whether issuers without
    /// one remain and another pass is worth starting now.
    /// </summary>
    public async Task<bool> Refresh(CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        // A half-read archive makes a stretch look ended.
        if (!await IsArchiveRead(scope.ServiceProvider))
        {
            _logger.LogInformation("CUSIP handover: the fails archive is not read whole, waiting");
            return false;
        }

        var loader = scope.ServiceProvider.GetRequiredService<CusipHandoverEvidenceLoader>();
        var directory = await loader.LoadDirectory(cancellationToken);
        await JudgeAliases(scope.ServiceProvider, directory, cancellationToken);

        var (slice, remaining) = await NextIssuers(
            scope.ServiceProvider,
            directory,
            cancellationToken
        );
        var evidence = await loader.LoadEvidence(directory, slice, cancellationToken);

        var pass = new Pass();
        foreach (var issuerId in slice)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await JudgeIssuer(
                    evidence[issuerId],
                    directory.Issuers[issuerId].Ciks,
                    directory.Cases[issuerId].ToList(),
                    pass,
                    cancellationToken
                );
                pass.Judged++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "CUSIP handover: issuer {IssuerId} was not judged", issuerId);
                pass.Failure ??= ex;
                pass.Failed++;
            }
            if (pass.ConsecutiveFailedReads >= ConsecutiveFailedReadsBeforeStop)
            {
                _logger.LogWarning("CUSIP handover: EDGAR is not answering, stopping this pass");
                break;
            }
        }

        if (pass.Failure != null)
            await _errorReporter.Report(
                ErrorSource.FtdScraper,
                "CusipHandoverVerdictService.Refresh",
                pass.Failure,
                $"{pass.Failed} issuers failed"
            );
        _logger.LogInformation(
            "CUSIP handover: judged {Judged} issuers, {Remaining} remain unjudged, {Reads} filing lists read",
            pass.Judged,
            remaining,
            pass.ListReads
        );
        return remaining > 0
            && pass.Judged > 0
            && pass.ConsecutiveFailedReads < ConsecutiveFailedReadsBeforeStop;
    }

    private static async Task<bool> IsArchiveRead(IServiceProvider services)
    {
        var cursor = await services
            .GetRequiredService<BackfillStateRepository>()
            .GetByName(FtdImportService.ListedCusipSettlementCursorName);
        return cursor?.Floor != null && FtdImportService.IsArchiveReadThrough(cursor.Floor.Value);
    }

    private static async Task<(IReadOnlyList<Guid> Slice, int Remaining)> NextIssuers(
        IServiceProvider services,
        CusipHandoverDirectory directory,
        CancellationToken cancellationToken
    )
    {
        var stored = await services
            .GetRequiredService<CusipHandoverVerdictRepository>()
            .GetAll()
            .AsNoTracking()
            .Where(verdict => verdict.ListedTicker != AliasTicker)
            .Select(verdict => new
            {
                verdict.EquityIssuerId,
                verdict.ListedTicker,
                verdict.Cusip,
                verdict.RuleVersion,
                verdict.Reason,
                verdict.EvaluatedAt,
            })
            .ToListAsync(cancellationToken);
        var verdicts = stored
            .Where(row => row.RuleVersion == CusipHandoverRule.Version && row.EvaluatedAt != null)
            .ToDictionary(row => (row.EquityIssuerId, row.ListedTicker, row.Cusip));

        var issuers = directory
            .Cases.Select(cases =>
            {
                var judged = cases
                    .Select(row =>
                        verdicts.GetValueOrDefault((row.IssuerId, row.ListedTicker, row.Cusip))
                    )
                    .ToList();
                return (
                    IssuerId: cases.Key,
                    Rank: judged.Contains(null) ? 0
                    : judged.Any(row => row.Reason == CusipHandoverReason.BankruptcyUnread) ? 1
                    : 2,
                    Oldest: judged.Min(row => row?.EvaluatedAt)
                );
            })
            .OrderBy(row => row.Rank)
            .ThenBy(row => row.Oldest)
            .ThenBy(row => row.IssuerId)
            .ToList();
        var unjudged = issuers.Count(row => row.Rank == 0);
        return (
            issuers.Take(IssuersPerPass).Select(row => row.IssuerId).ToList(),
            Math.Max(0, unjudged - IssuersPerPass)
        );
    }

    private async Task JudgeIssuer(
        CusipHandoverEvidence evidence,
        IReadOnlyList<string> ciks,
        IReadOnlyList<CusipHandoverCase> cases,
        Pass pass,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<CusipHandoverVerdictRepository>();
        var stored = await repository
            .GetByIssuer(evidence.IssuerId)
            .Where(verdict => verdict.ListedTicker != AliasTicker)
            .ToDictionaryAsync(verdict => (verdict.ListedTicker, verdict.Cusip), cancellationToken);

        evidence = evidence with { BankruptcyReads = EarlierReads(stored.Values) };
        var decisions = JudgeAll(evidence, cases);
        for (var read = 0; read < MaximumListReads; read++)
        {
            var from = decisions.Values.Min(decision => decision.BankruptcyListNeededFrom);
            if (from == null)
                break;
            var list = await Read(
                pass,
                () => _filingLists.ReadBankruptcies(ciks, from.Value),
                evidence.IssuerId
            );
            if (list == null)
                break;
            evidence = evidence with { BankruptcyReads = [.. evidence.BankruptcyReads, list] };
            decisions = JudgeAll(evidence, cases);
        }

        var withdrawals = JudgeWithdrawals(evidence, cases, decisions);
        if (withdrawals.Values.Any(withdrawal => withdrawal.NeedsFirstReport))
        {
            var firstReport = await Read(
                pass,
                async () => new FirstReport(await _filingLists.ReadFirstReport(ciks)),
                evidence.IssuerId
            );
            if (firstReport?.On != null)
            {
                evidence = evidence with { FirstReportOn = firstReport.On };
                withdrawals = JudgeWithdrawals(evidence, cases, decisions);
            }
        }

        var now = DateTime.UtcNow;
        foreach (var judged in cases)
        {
            var key = (judged.ListedTicker, judged.Cusip);
            if (!stored.TryGetValue(key, out var verdict))
            {
                verdict = new CusipHandoverVerdict
                {
                    EquityIssuerId = evidence.IssuerId,
                    ListedTicker = judged.ListedTicker,
                    Cusip = judged.Cusip,
                };
                repository.Add(verdict);
            }
            Record(verdict, decisions[key], now);
            verdict.WithdrawalProof = withdrawals.GetValueOrDefault(key)?.Proof;
            if (verdict.WithdrawalProof != null)
                _logger.LogInformation(
                    "CUSIP handover: {Cusip} under {Ticker} of issuer {IssuerId} reads as another security's ({Proof}, first report {FirstReport})",
                    judged.Cusip,
                    judged.ListedTicker,
                    evidence.IssuerId,
                    verdict.WithdrawalProof,
                    evidence.FirstReportOn
                );
        }
        await repository.SaveChanges();
    }

    private static Dictionary<(string Ticker, string Cusip), CusipHandoverDecision> JudgeAll(
        CusipHandoverEvidence evidence,
        IEnumerable<CusipHandoverCase> cases
    ) =>
        cases.ToDictionary(
            row => (row.ListedTicker, row.Cusip),
            row => CusipHandoverRule.Judge(evidence, row.ListedTicker, row.Cusip)
        );

    // Only a claim can be withdrawn; a number on a security has an identity of its own.
    private static Dictionary<
        (string Ticker, string Cusip),
        CusipWithdrawalDecision
    > JudgeWithdrawals(
        CusipHandoverEvidence evidence,
        IEnumerable<CusipHandoverCase> cases,
        IReadOnlyDictionary<(string Ticker, string Cusip), CusipHandoverDecision> decisions
    ) =>
        cases
            .Where(row => row.IsClaim)
            .ToDictionary(
                row => (row.ListedTicker, row.Cusip),
                row =>
                    CusipWithdrawalRule.Judge(
                        evidence,
                        row.ListedTicker,
                        row.Cusip,
                        decisions[(row.ListedTicker, row.Cusip)].Outcome
                    )
            );

    // A stretch checked once is read again only when it grows. One where Item 1.03 was found keeps no
    // list of its dates, so it is read again.
    private static List<BankruptcyListRead> EarlierReads(
        IEnumerable<CusipHandoverVerdict> verdicts
    ) =>
        verdicts
            .Where(verdict =>
                verdict.BankruptcyOn == null
                && verdict.BankruptcyCheckedThrough != null
                && verdict.FirstSettledOn != null
            )
            .Select(verdict =>
            {
                var through = verdict.BankruptcyCheckedThrough.Value;
                var reach = through.AddDays(-BankruptcyReachDays);
                return new BankruptcyListRead(
                    verdict.FirstSettledOn.Value > reach ? verdict.FirstSettledOn.Value : reach,
                    through,
                    []
                );
            })
            .ToList();

    // A failed read leaves the fact unread, never proven absent.
    private async Task<T> Read<T>(Pass pass, Func<Task<T>> read, Guid issuerId)
        where T : class
    {
        pass.ListReads++;
        try
        {
            var result = await read();
            pass.ConsecutiveFailedReads = 0;
            return result;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(
                ex,
                "CUSIP handover: the filing list of issuer {IssuerId} could not be read",
                issuerId
            );
            // A CIK EDGAR does not know says nothing about whether EDGAR answers.
            if (ex is not HttpRequestException { StatusCode: HttpStatusCode.NotFound })
                pass.ConsecutiveFailedReads++;
            return null;
        }
    }

    private static void Record(
        CusipHandoverVerdict verdict,
        CusipHandoverDecision decision,
        DateTime now
    )
    {
        verdict.Verdict = decision.Outcome;
        verdict.Reason = decision.Reason;
        verdict.ProofKind = decision.Proof;
        verdict.HandoverPath = Clip(decision.Path, 64);
        verdict.FirstSettledOn = decision.FirstSettledOn;
        verdict.LastSettledOn = decision.LastSettledOn;
        verdict.NextCusip = decision.NextCusip;
        verdict.NextStartsOn = decision.NextStartsOn;
        verdict.OldClass = decision.OldClass?.Describe();
        verdict.MainClass = decision.MainClass?.Describe();
        verdict.BankruptcyOn = decision.BankruptcyOn;
        verdict.BankruptcyCheckedThrough = decision.BankruptcyCheckedThrough;
        verdict.FollowerCusip = decision.FollowerCusip;
        verdict.RuleVersion = CusipHandoverRule.Version;
        verdict.EvaluatedAt = now;
    }

    // A chain of five hops spells a longer path than the column holds.
    private static string Clip(string value, int length) =>
        value?.Length > length ? value[..length] : value;

    // An alias resolves to the main share, so it is wrong when its own registration title and the
    // main one's do not agree on being common stock. Only wrong ones are stored.
    private async Task JudgeAliases(
        IServiceProvider services,
        CusipHandoverDirectory directory,
        CancellationToken cancellationToken
    )
    {
        var repository = services.GetRequiredService<CusipHandoverVerdictRepository>();
        var stored = await repository
            .GetAll()
            .Where(verdict => verdict.ListedTicker == AliasTicker)
            .ToDictionaryAsync(
                verdict => (verdict.EquityIssuerId, verdict.Cusip),
                cancellationToken
            );
        var now = DateTime.UtcNow;
        foreach (
            var aliases in directory.Aliases.Where(group =>
                directory.Issuers.ContainsKey(group.Key)
            )
        )
        {
            var evidence = directory.Evidence(aliases.Key);
            var mainSymbol = TickerNormalizer.ArchiveSymbol(evidence.MainTicker);
            var main = CusipClassReading.Registered(evidence, evidence.MainCusip, mainSymbol);
            foreach (var cusip in aliases)
            {
                var old = CusipClassReading.Registered(evidence, cusip);
                stored.TryGetValue((aliases.Key, cusip), out var verdict);
                if (main == null || old == null || main.IsCommon == old.IsCommon)
                {
                    if (verdict != null)
                        repository.Delete(verdict);
                    continue;
                }
                if (verdict == null)
                {
                    verdict = new CusipHandoverVerdict
                    {
                        EquityIssuerId = aliases.Key,
                        ListedTicker = AliasTicker,
                        Cusip = cusip,
                    };
                    repository.Add(verdict);
                }
                var spans = directory.Archive.OfCusip(cusip);
                Record(
                    verdict,
                    new CusipHandoverDecision
                    {
                        Outcome = CusipHandoverOutcome.Refused,
                        Reason = old.IsCommon
                            ? CusipHandoverReason.MainNotCommon
                            : CusipHandoverReason.OldNotCommon,
                        FirstSettledOn = spans.Min(span => span.First),
                        LastSettledOn = spans.Max(span => span.Last),
                        OldClass = old,
                        MainClass = main,
                    },
                    now
                );
            }
        }
        await repository.SaveChanges();
        repository.ClearChangeTracker();
    }

    private sealed record FirstReport(DateOnly? On);

    private sealed class Pass
    {
        public int Judged { get; set; }
        public int Failed { get; set; }
        public Exception Failure { get; set; }
        public int ListReads { get; set; }
        public int ConsecutiveFailedReads { get; set; }
    }
}

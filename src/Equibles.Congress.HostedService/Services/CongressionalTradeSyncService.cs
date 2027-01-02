using Equibles.CommonStocks.Data.Helpers;
using Equibles.Congress.Data.Models;
using Equibles.Congress.HostedService.Models;
using Equibles.Core.AutoWiring;
using Equibles.Core.Configuration;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Errors.Repositories;
using FlexLabs.EntityFrameworkCore.Upsert;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Equibles.Congress.HostedService.Services;

[Service]
public class CongressionalTradeSyncService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<CongressionalTradeSyncService> _logger;
    private readonly WorkerOptions _workerOptions;
    private readonly ErrorReporter _errorReporter;
    private readonly CongressionalFilingLedger _filingLedger;
    private readonly CongressionalTradeImportLedger _importLedger;
    private readonly CongressionalTradeIssuerResolver _issuerResolver;
    private readonly ICongressMemberIdentityService _memberIdentityService;

    public CongressionalTradeSyncService(
        IServiceScopeFactory scopeFactory,
        IOptions<WorkerOptions> workerOptions,
        ILogger<CongressionalTradeSyncService> logger,
        ErrorReporter errorReporter,
        CongressionalFilingLedger filingLedger,
        CongressionalTradeImportLedger importLedger,
        CongressionalTradeIssuerResolver issuerResolver,
        ICongressMemberIdentityService memberIdentityService
    )
    {
        _scopeFactory = scopeFactory;
        _workerOptions = workerOptions.Value;
        _logger = logger;
        _errorReporter = errorReporter;
        _filingLedger = filingLedger;
        _importLedger = importLedger;
        _issuerResolver = issuerResolver;
        _memberIdentityService = memberIdentityService;
    }

    // Congressional trade disclosures are available from 2012 (STOCK Act).
    private static readonly DateOnly EarliestAvailableDate = new(2012, 4, 1);
    private const int LegacyTradeParserVersion = 4;

    // Each chamber has its own parser, so each has its own version: a bump reopens only that
    // chamber's ledger rows and archive years. Both ledgers are keyed by filing kind.
    // v6 (both): reopens filings whose rows carried a filing-status-only inline metadata suffix
    // ("... F S: New" with no subholding field) — earlier parses stored it inside AssetName,
    // and the replay's repair deletes those polluted twins once the cleaned rows arrive.
    // v7 (House): reads the small-caps font (scrambled-case markers and labels), keeps a wrapped
    // maturity date in its row, skips exchange rows by policy, and records every deterministic
    // verdict — reopening the filings v6 refused every cycle and the stored rows whose names
    // still carry the scrambled "F ILING S TATUS : New" suffix.
    // v9 (House): recovers rows with unpadded transaction months or days; these already
    // consumed source row indices as rejected rows, so replay preserves later identities.
    // v10 (House): reads each row's filing status, so amended and deleted rows supersede the rows
    // they correct and deleted rows stop being stored as trades.
    private const int CurrentHouseTradeParserVersion = 11;
    private const int CurrentSenateTradeParserVersion = 7;
    private const int ReprocessPerCycleLimit = 1_000;

    public async Task SyncAll(CancellationToken ct)
    {
        await _memberIdentityService.ReconcileMembers(ct);

        var fromDate = _workerOptions.MinSyncDate.HasValue
            ? DateOnly.FromDateTime(_workerOptions.MinSyncDate.Value)
            : new DateOnly(DateTime.UtcNow.Year, 1, 1);

        if (fromDate < EarliestAvailableDate)
            fromDate = EarliestAvailableDate;
        var toDate = DateOnly.FromDateTime(DateTime.UtcNow);

        _logger.LogInformation(
            "Starting congressional trade sync from {From} to {To}",
            fromDate,
            toDate
        );

        var legacyReplayOnly = await IsLegacyReplayOnly(ct);
        var batches = await FetchBatches(fromDate, toDate, legacyReplayOnly, ct);
        var allTransactions = batches.SelectMany(b => b.Result.Transactions).ToList();

        var outcome = TradePersistOutcome.Empty;
        if (allTransactions.Count == 0)
        {
            _logger.LogInformation("No congressional transactions found");
        }
        else
        {
            _logger.LogInformation(
                "Fetched {Count} total congressional transactions, matching to tracked stocks",
                allTransactions.Count
            );

            outcome = await ProcessTransactions(allTransactions, ct);
        }

        var linked = await _issuerResolver.RelinkUnresolved(ct);
        if (linked > 0)
        {
            _logger.LogInformation(
                "Linked {Count} previously unresolved congressional trades from new ticker evidence",
                linked
            );
        }

        // Only after the transactions are committed: a failed persist above
        // throws before this point, so unrecorded filings re-fetch next cycle
        // instead of being lost.
        foreach (var batch in batches)
            await RecordBatch(batch, outcome, ct);
    }

    private async Task<bool> IsLegacyReplayOnly(CancellationToken cancellationToken)
    {
        var evidenceBackfillPending = await _filingLedger.HasPendingTickerEvidence(
            cancellationToken
        );

        var tickerScopeRestricted = (_workerOptions.TickersToSync ?? [])
            .Select(TickerNormalizer.NormalizeIdentity)
            .Any(ticker => ticker != null);
        var legacyReplayOnly = evidenceBackfillPending || tickerScopeRestricted;
        _logger.LogInformation(
            "Congressional trade parser versions active: House {HouseVersion}, Senate {SenateVersion}; ticker evidence backfill pending: {EvidenceBackfillPending}; ticker scope restricted: {TickerScopeRestricted}",
            SelectTradeParserVersion(
                CongressionalFilingKind.HousePeriodicTransactionReport,
                evidenceBackfillPending,
                tickerScopeRestricted
            ),
            SelectTradeParserVersion(
                CongressionalFilingKind.SenatePeriodicTransactionReport,
                evidenceBackfillPending,
                tickerScopeRestricted
            ),
            evidenceBackfillPending,
            tickerScopeRestricted
        );
        return legacyReplayOnly;
    }

    internal static int SelectTradeParserVersion(
        CongressionalFilingKind kind,
        bool evidenceBackfillPending,
        bool tickerScopeRestricted
    ) => ParserVersionFor(kind, evidenceBackfillPending || tickerScopeRestricted);

    private static int ParserVersionFor(CongressionalFilingKind kind, bool legacyReplayOnly) =>
        legacyReplayOnly
            ? LegacyTradeParserVersion
            : kind switch
            {
                CongressionalFilingKind.HousePeriodicTransactionReport =>
                    CurrentHouseTradeParserVersion,
                CongressionalFilingKind.SenatePeriodicTransactionReport =>
                    CurrentSenateTradeParserVersion,
                _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
            };

    private async Task<List<TradeFetchBatch>> FetchBatches(
        DateOnly fromDate,
        DateOnly toDate,
        bool legacyReplayOnly,
        CancellationToken ct
    )
    {
        var batches = new List<TradeFetchBatch>();
        var archiveCandidates = new List<(CongressionalFilingKind Kind, int Year)>();
        foreach (var kind in PeriodicTransactionKinds)
        {
            var parserVersion = ParserVersionFor(kind, legacyReplayOnly);
            var processed = await _filingLedger.GetProcessedSourceIds(
                kind,
                ct,
                parserVersion,
                ReprocessPerCycleLimit
            );
            var current = await FetchRange(kind, fromDate, toDate, processed, ct);
            batches.Add(new TradeFetchBatch(kind, current, null, parserVersion));

            var archiveYear = await _importLedger.GetNextYear(
                kind,
                parserVersion,
                EarliestAvailableDate.Year,
                fromDate.Year - 1,
                ct
            );
            if (archiveYear != null)
                archiveCandidates.Add((kind, archiveYear.Value));
        }

        // Bound historical work to one chamber/year partition per cycle. Prefer the newest
        // missing year across both chambers, then the stable chamber order above for ties.
        var archiveCandidate = archiveCandidates
            .OrderByDescending(candidate => candidate.Year)
            .ThenBy(candidate => Array.IndexOf(PeriodicTransactionKinds, candidate.Kind))
            .FirstOrDefault();
        if (archiveCandidate != default)
        {
            var archiveParserVersion = ParserVersionFor(archiveCandidate.Kind, legacyReplayOnly);
            // Only current-parser ledger rows are skipped in the bounded archive window. Every
            // stale filing in that one year is replayed, while later years remain untouched.
            var archiveProcessed = await _filingLedger.GetProcessedSourceIds(
                archiveCandidate.Kind,
                ct,
                archiveParserVersion,
                int.MaxValue
            );
            var archiveStart = new DateOnly(archiveCandidate.Year, 1, 1);
            if (archiveStart < EarliestAvailableDate)
                archiveStart = EarliestAvailableDate;
            var archiveEnd = new DateOnly(archiveCandidate.Year, 12, 31);
            var archive = await FetchRange(
                archiveCandidate.Kind,
                archiveStart,
                archiveEnd,
                archiveProcessed,
                ct
            );
            batches.Add(
                new TradeFetchBatch(
                    archiveCandidate.Kind,
                    archive,
                    archiveCandidate.Year,
                    archiveParserVersion
                )
            );
        }

        return batches;
    }

    private Task<DisclosureFetchResult> FetchRange(
        CongressionalFilingKind kind,
        DateOnly fromDate,
        DateOnly toDate,
        IReadOnlySet<string> processed,
        CancellationToken ct
    ) =>
        kind switch
        {
            CongressionalFilingKind.SenatePeriodicTransactionReport => FetchDisclosureTransactions(
                "Senate",
                "CongressTrades.SyncSenate",
                sp =>
                    sp.GetRequiredService<SenateDisclosureClient>()
                        .GetRecentTransactions(fromDate, toDate, processed, ct),
                ct
            ),
            CongressionalFilingKind.HousePeriodicTransactionReport => FetchDisclosureTransactions(
                "House",
                "CongressTrades.SyncHouse",
                sp =>
                    sp.GetRequiredService<HouseDisclosureClient>()
                        .GetRecentTransactions(fromDate, toDate, processed, ct),
                ct
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };

    private async Task RecordBatch(
        TradeFetchBatch batch,
        TradePersistOutcome outcome,
        CancellationToken ct
    )
    {
        var parserVersion = batch.ParserVersion;
        var recordable = FilterRecordable(batch.Result.ProcessedFilings, outcome);
        await _filingLedger.RecordProcessed(batch.Kind, recordable, ct, parserVersion);
        LogFilingVerdicts(_logger, batch.Kind, recordable, parserVersion);
        await ReportPartiallyReadFilings(batch.Kind, recordable, parserVersion);
        await ReportTickerConflicts(batch.Kind, recordable, outcome, parserVersion);
        LogRowsDatedAfterFiling(batch.Kind, recordable, outcome, parserVersion);

        if (
            batch.ArchiveYear == null
            || !batch.Result.IsComplete
            || recordable.Count != batch.Result.ProcessedFilings.Count
        )
            return;

        await _importLedger.RecordCompleted(
            batch.Kind,
            batch.ArchiveYear.Value,
            parserVersion,
            recordable.Count,
            batch.Result.Transactions.Count,
            ct
        );
    }

    internal static void LogFilingVerdicts(
        ILogger logger,
        CongressionalFilingKind kind,
        IReadOnlyCollection<ProcessedFiling> recorded,
        int parserVersion
    )
    {
        if (recorded.Count == 0)
            return;

        var filings = recorded.DistinctBy(filing => filing.SourceId).ToList();
        var unreadablePaper = filings
            .Where(filing => filing.Verdict == CongressionalFilingVerdict.UnreadablePaper)
            .ToList();
        logger.LogInformation(
            "Recorded {FilingCount} {FilingKind} filings at parser version {ParserVersion} "
                + "({ParsedZeroItemFilingCount} parsed with zero items and no rejected rows, "
                + "{UnreadablePaperFilingCount} unreadable paper, {UnknownVerdictFilingCount} unknown verdict)",
            filings.Count,
            kind,
            parserVersion,
            filings.Count(filing =>
                filing.Verdict == CongressionalFilingVerdict.Parsed
                && filing.ItemCount == 0
                && filing.RejectedRowCount == 0
            ),
            unreadablePaper.Count,
            filings.Count(filing => filing.Verdict == CongressionalFilingVerdict.Unknown)
        );

        foreach (var filing in unreadablePaper)
        {
            logger.LogInformation(
                "Recorded {FilingKind} {SourceId} filed {FilingDate} as {FilingVerdict} at parser version {ParserVersion}",
                kind,
                filing.SourceId,
                filing.FilingDate,
                filing.Verdict,
                parserVersion
            );
        }
    }

    // A recorded filing is not fetched again until a parser bump, so this runs once per partly
    // read filing and leaves a queryable Errors row naming the source document.
    private async Task ReportPartiallyReadFilings(
        CongressionalFilingKind kind,
        IEnumerable<ProcessedFiling> recorded,
        int parserVersion
    )
    {
        foreach (var filing in recorded.Where(filing => filing.RejectedRowCount > 0))
        {
            await _errorReporter.Report(
                ErrorSource.CongressScraper,
                PartialFilingErrorContext,
                DescribePartialFiling(kind, filing, parserVersion),
                stackTrace: null
            );
        }
    }

    internal const string PartialFilingErrorContext = "CongressTrades.PartialFiling";

    // Reported with the filing's checkpoint for the same reason: a conflict is this parser's
    // deterministic reading of the source, so it is seen once per parser version.
    private async Task ReportTickerConflicts(
        CongressionalFilingKind kind,
        IReadOnlyCollection<ProcessedFiling> recorded,
        TradePersistOutcome outcome,
        int parserVersion
    )
    {
        var recordedIds = recorded
            .Select(filing => filing.SourceId)
            .ToHashSet(StringComparer.Ordinal);
        foreach (
            var conflict in outcome.TickerConflicts.Where(conflict =>
                conflict.FilingKind == kind && recordedIds.Contains(conflict.SourceId)
            )
        )
        {
            await _errorReporter.Report(
                ErrorSource.CongressScraper,
                TickerConflictErrorContext,
                DescribeTickerConflict(conflict, parserVersion),
                stackTrace: null
            );
        }
    }

    internal const string TickerConflictErrorContext = "CongressTrades.TickerConflict";

    // A filer's date typo: retrying cannot change it and nobody can act on it, so it is a
    // warning in the worker log rather than an Errors row.
    private void LogRowsDatedAfterFiling(
        CongressionalFilingKind kind,
        IReadOnlyCollection<ProcessedFiling> recorded,
        TradePersistOutcome outcome,
        int parserVersion
    )
    {
        var recordedIds = recorded
            .Select(filing => filing.SourceId)
            .ToHashSet(StringComparer.Ordinal);
        foreach (
            var row in outcome.DatedAfterFiling.Where(row =>
                row.FilingKind == kind && recordedIds.Contains(row.SourceId)
            )
        )
        {
            _logger.LogWarning(
                "{FilingKind} {SourceId} row {SourceRowIndex}: transaction date {TransactionDate} "
                    + "is after the filing date {FilingDate}; the row was not stored and the filing "
                    + "was recorded at parser version {ParserVersion}",
                row.FilingKind,
                row.SourceId,
                row.SourceRowIndex,
                row.TransactionDate,
                row.FilingDate,
                parserVersion
            );
        }
    }

    internal static string DescribeTickerConflict(
        TradeTickerConflict conflict,
        int parserVersion
    ) =>
        $"{conflict.FilingKind} {conflict.SourceId} row {conflict.SourceRowIndex}: parser version "
        + $"{parserVersion} reads ticker {conflict.IncomingTicker ?? "(none)"} where the stored row "
        + $"filed {conflict.StoredTicker ?? "(none)"}; the stored row was kept";

    internal static string DescribePartialFiling(
        CongressionalFilingKind kind,
        ProcessedFiling filing,
        int parserVersion
    ) =>
        $"{kind} {filing.SourceId} filed {filing.FilingDate:yyyy-MM-dd}: {filing.RejectedRowCount} "
        + $"transaction rows could not be parsed and were not stored ({filing.ItemCount} parsed); "
        + $"recorded at parser version {parserVersion}";

    private static readonly CongressionalFilingKind[] PeriodicTransactionKinds =
    [
        CongressionalFilingKind.SenatePeriodicTransactionReport,
        CongressionalFilingKind.HousePeriodicTransactionReport,
    ];

    private sealed record TradeFetchBatch(
        CongressionalFilingKind Kind,
        DisclosureFetchResult Result,
        int? ArchiveYear,
        int ParserVersion
    );

    // A filing is only retired once everything it disclosed is accounted for. A ticker with no
    // safe issuer match is accounted for as an unlinked source row; malformed rows and ambiguous
    // legacy adoption remain retryable.
    internal static List<ProcessedFiling> FilterRecordable(
        List<ProcessedFiling> filings,
        TradePersistOutcome outcome
    ) => filings.Where(f => !outcome.UnpersistedSourceIds.Contains(f.SourceId)).ToList();

    /// <summary>
    /// The persistence outcome of one sync cycle: filings named here had
    /// transactions that were parsed but not stored, so they must not (yet)
    /// be recorded as ingested.
    /// </summary>
    internal sealed record TradePersistOutcome(
        IReadOnlySet<string> UnpersistedSourceIds,
        IReadOnlyList<TradeTickerConflict> TickerConflicts,
        IReadOnlyList<TradeDatedAfterFiling> DatedAfterFiling
    )
    {
        public TradePersistOutcome(IReadOnlySet<string> unpersistedSourceIds)
            : this(unpersistedSourceIds, [], []) { }

        public static readonly TradePersistOutcome Empty = new(new HashSet<string>());
    }

    /// <summary>
    /// A replayed source row whose filed ticker differs from the stored row under the same
    /// source key. The stored row is kept and the rest of the filing is persisted and recorded.
    /// </summary>
    internal sealed record TradeTickerConflict(
        CongressionalFilingKind? FilingKind,
        string SourceId,
        int? SourceRowIndex,
        string StoredTicker,
        string IncomingTicker
    );

    /// <summary>
    /// A source row whose transaction date is after its own filing date. The row is not stored;
    /// the rest of the filing is persisted and recorded.
    /// </summary>
    internal sealed record TradeDatedAfterFiling(
        CongressionalFilingKind? FilingKind,
        string SourceId,
        int? SourceRowIndex,
        DateOnly TransactionDate,
        DateOnly FilingDate
    );

    private async Task<DisclosureFetchResult> FetchDisclosureTransactions(
        string sourceLabel,
        string errorContext,
        Func<IServiceProvider, Task<DisclosureFetchResult>> fetch,
        CancellationToken ct
    )
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        try
        {
            return await fetch(scope.ServiceProvider);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SenateAccessDeniedException denial)
        {
            await SenateAccessGate.Record(
                denial,
                _errorReporter,
                _logger,
                "Senate PTR fetch",
                scope.ServiceProvider.GetService<ErrorRepository>(),
                ct
            );
            return new DisclosureFetchResult { IsComplete = false };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch {Source} disclosure data", sourceLabel);
            await _errorReporter.Report(ErrorSource.CongressScraper, errorContext, ex);
            return new DisclosureFetchResult { IsComplete = false };
        }
    }

    private async Task<TradePersistOutcome> ProcessTransactions(
        List<DisclosureTransaction> transactions,
        CancellationToken ct
    )
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var memberIdentityService =
            scope.ServiceProvider.GetRequiredService<ICongressMemberIdentityService>();

        var configuredTickers = (_workerOptions.TickersToSync ?? [])
            .Select(TickerNormalizer.NormalizeIdentity)
            .Where(ticker => ticker != null)
            .ToHashSet(StringComparer.Ordinal);
        // A trade is disclosed after it happens, so a row dated after its own filing is a source
        // typo (a wrong year: 3031, 2220, 2202 in production). Re-reading the same bytes gives the
        // same date, so the row is dropped and reported once and the rest of the filing records;
        // holding the filing back re-fetched it every cycle and blocked its archive year forever.
        var datedAfterFiling = transactions
            .Where(t => t.SourceId != null && t.TransactionDate > t.FilingDate)
            .Select(t => new TradeDatedAfterFiling(
                t.FilingKind,
                t.SourceId,
                t.SourceRowIndex,
                t.TransactionDate,
                t.FilingDate
            ))
            .ToList();

        var tickered = transactions
            .Where(transaction => transaction.TransactionDate <= transaction.FilingDate)
            .Where(transaction => TickerNormalizer.NormalizeIdentity(transaction.Ticker) != null)
            .Where(transaction =>
                configuredTickers.Count == 0
                || configuredTickers.Contains(
                    TickerNormalizer.NormalizeIdentity(transaction.Ticker)
                )
            )
            .ToList();

        var unpersistedSourceIds = new HashSet<string>();

        if (tickered.Count == 0)
            return new TradePersistOutcome(unpersistedSourceIds, [], datedAfterFiling);

        var resolutions = await _issuerResolver.Resolve(tickered, ct);
        _logger.LogInformation(
            "Resolved {Resolved}/{Tickered} tickered transactions to an issuer",
            resolutions.Count(pair => pair.Value.HasValue),
            tickered.Count
        );

        var members = await memberIdentityService.UpsertMembers(
            tickered
                .Select(transaction => new CongressMemberObservation(
                    transaction.MemberName,
                    transaction.Position,
                    transaction.StateDistrict,
                    transaction.FilingDate
                ))
                .ToList(),
            ct
        );

        // Mirrors BuildTrades' member-not-found guard: those rows are parsed
        // but never stored, so their filings must not be recorded as ingested.
        unpersistedSourceIds.UnionWith(
            tickered
                .Where(t =>
                    t.SourceId != null
                    && !members.ContainsKey(
                        DisclosureParsingHelper.NormalizeMemberName(t.MemberName)
                    )
                )
                .Select(t => t.SourceId)
        );

        var (trades, amendments) = SplitAmendments(
            tickered,
            BuildTrades(tickered, members, resolutions)
        );
        var tickerConflicts = new List<TradeTickerConflict>();
        unpersistedSourceIds.UnionWith(
            await PersistTrades(trades, amendments, tickerConflicts, dbContext, ct)
        );

        return new TradePersistOutcome(unpersistedSourceIds, tickerConflicts, datedAfterFiling);
    }

    /// <summary>
    /// The seat to record for a member from this batch of transactions. Only the House index
    /// states one, so a member's rows mix seat-bearing and seat-less transactions and picking
    /// the wrong one would blank a recorded seat. Redistricting moves a member between
    /// districts, so the most recently filed transaction that states a seat wins.
    /// </summary>
    internal static string SelectStateDistrict(IEnumerable<DisclosureTransaction> transactions) =>
        transactions
            .Where(t => !string.IsNullOrWhiteSpace(t.StateDistrict))
            .OrderBy(t => t.FilingDate)
            .LastOrDefault()
            ?.StateDistrict.Trim();

    internal List<CongressionalTrade> BuildTrades(
        List<DisclosureTransaction> tickered,
        Dictionary<string, CongressMember> members,
        IReadOnlyDictionary<DisclosureTransaction, Guid?> resolutions
    )
    {
        var trades = new List<CongressionalTrade>();

        foreach (var tx in tickered)
        {
            var memberName = DisclosureParsingHelper.NormalizeMemberName(tx.MemberName);
            if (!members.TryGetValue(memberName, out var member))
            {
                _logger.LogWarning("Congress member not found after upsert: {Name}", memberName);
                continue;
            }

            trades.Add(
                new CongressionalTrade
                {
                    CongressMemberId = member.Id,
                    EquityIssuerId = resolutions.GetValueOrDefault(tx),
                    FiledTicker = TickerNormalizer.NormalizeIdentity(tx.Ticker) ?? "",
                    FilingKind = tx.FilingKind,
                    SourceId = tx.SourceId,
                    SourceRowIndex = tx.SourceRowIndex,
                    TransactionDate = tx.TransactionDate,
                    FilingDate = tx.FilingDate,
                    TransactionType = tx.TransactionType,
                    // '' rather than null: OwnerType is part of the upsert key, and Postgres
                    // treats NULLs as distinct in unique indexes, which would disable dedup.
                    OwnerType = CleanStoredText(tx.OwnerType),
                    // The stored name is part of the trade upsert key (see PersistTrades), so it
                    // must be normalized here no matter which scraper emitted the transaction —
                    // an unnormalized variant would re-insert the same trade as a new row. Every
                    // source already cleans at emission; doing it here too makes this the single
                    // choke point, mirroring NormalizeMemberName above (GH-3374).
                    AssetName = DisclosureParsingHelper.CleanAssetName(
                        CleanStoredText(tx.AssetName)
                    ),
                    AssetType = CleanStoredText(tx.AssetType),
                    Subholding = CleanStoredText(tx.Subholding),
                    AmountFrom = tx.AmountFrom,
                    AmountTo = tx.AmountTo,
                }
            );
        }

        return trades;
    }

    /// <summary>
    /// Separates the rows an amending report changes. Amended rows stay trades (they are the
    /// corrected facts) and also become amendment records; deleted rows become records only.
    /// </summary>
    internal static (
        List<CongressionalTrade> Trades,
        List<CongressionalTradeAmendment> Amendments
    ) SplitAmendments(
        IEnumerable<DisclosureTransaction> transactions,
        List<CongressionalTrade> built
    )
    {
        var statuses = transactions
            .Where(t =>
                t.SourceId != null
                && t.FilingStatus
                    is CongressionalTradeFilingStatus.Amended
                        or CongressionalTradeFilingStatus.Deleted
            )
            .GroupBy(t => new TradeSourceIdentity(t.FilingKind, t.SourceId, t.SourceRowIndex))
            .ToDictionary(group => group.Key, group => group.First().FilingStatus);

        var trades = new List<CongressionalTrade>();
        var amendments = new List<CongressionalTradeAmendment>();
        foreach (var trade in built)
        {
            if (!statuses.TryGetValue(TradeSourceIdentity.From(trade), out var status))
            {
                trades.Add(trade);
                continue;
            }

            amendments.Add(CongressionalTradeAmendmentMatcher.Record(trade, status));
            if (status == CongressionalTradeFilingStatus.Amended)
                trades.Add(trade);
        }

        return (trades, amendments);
    }

    internal static string CleanStoredText(string value) =>
        value?.Replace("\0", "", StringComparison.Ordinal).Trim() ?? "";

    private async Task RepairLegacyInlineSubholdingNames(
        List<CongressionalTrade> incoming,
        EquiblesFinancialDbContext dbContext,
        CancellationToken ct
    )
    {
        if (incoming.Count == 0)
            return;

        var incomingByIdentity = incoming
            .GroupBy(InlineMetadataRepairIdentity.From)
            .ToDictionary(group => group.Key, group => group.ToList());
        var stockIds = incoming.Select(t => t.EquityIssuerId).Distinct().ToList();
        var memberIds = incoming.Select(t => t.CongressMemberId).Distinct().ToList();
        var firstDate = incoming.Min(t => t.TransactionDate);
        var lastDate = incoming.Max(t => t.TransactionDate);
        var legacyRows = await dbContext
            .Set<CongressionalTrade>()
            .Where(t =>
                stockIds.Contains(t.EquityIssuerId)
                && memberIds.Contains(t.CongressMemberId)
                && t.TransactionDate >= firstDate
                && t.TransactionDate <= lastDate
                && t.AssetName.Contains(":")
            )
            .ToListAsync(ct);
        var legacyCandidates = new List<LegacyInlineMetadataCandidate>();
        foreach (var legacy in legacyRows)
        {
            var details = HouseDisclosureClient.ExtractInlineAssetDetails(legacy.AssetName);
            // A row can carry a filing-status-only suffix and no subholding field; the
            // extractor still separates the metadata (Subholding stays null). Only rows the
            // extractor left untouched hold no separable metadata and are skipped — a
            // legitimate name such as "Series D:" never enters the repair.
            if (details.Subholding == null && details.AssetName == legacy.AssetName)
                continue;

            var cleanedName = DisclosureParsingHelper.CleanAssetName(details.AssetName);
            var cleanedSubholding =
                details.Subholding == null
                    ? ""
                    : CleanStoredText(DisclosureParsingHelper.Truncate(details.Subholding, 256));
            legacyCandidates.Add(
                new LegacyInlineMetadataCandidate(
                    legacy,
                    InlineMetadataRepairIdentity.From(legacy, cleanedName),
                    cleanedSubholding
                )
            );
        }

        var repairs = new List<CongressionalTrade>();
        foreach (var legacyCandidate in legacyCandidates)
        {
            if (!incomingByIdentity.TryGetValue(legacyCandidate.Identity, out var candidates))
                continue;
            var legacy = legacyCandidate.Trade;
            if (legacy.Subholding != "" && legacy.Subholding != legacyCandidate.CleanedSubholding)
            {
                _logger.LogWarning(
                    "Deferred congressional trade inline-metadata repair because stored and filed subholdings conflict"
                );
                continue;
            }

            var matchingSubholding = candidates
                .Where(candidate => candidate.Subholding == legacyCandidate.CleanedSubholding)
                .ToList();
            List<CongressionalTrade> selectedCandidates;
            if (!string.IsNullOrEmpty(legacy.AssetType))
            {
                selectedCandidates = matchingSubholding
                    .Where(candidate => candidate.AssetType == legacy.AssetType)
                    .ToList();
            }
            else
            {
                var candidateAssetTypes = matchingSubholding
                    .Select(candidate => candidate.AssetType)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                selectedCandidates = candidateAssetTypes.Count == 1 ? matchingSubholding : [];
            }

            if (selectedCandidates.Count == 0)
            {
                _logger.LogWarning(
                    "Deferred congressional trade inline-metadata repair because replay did not supply one authoritative account and asset type"
                );
                continue;
            }

            repairs.Add(legacy);
        }

        if (repairs.Count == 0)
            return;

        dbContext.RemoveRange(repairs);
        await dbContext.SaveChangesAsync(ct);
        _logger.LogInformation(
            "Removed {Count} legacy congressional trades whose inline House metadata was separated by source replay",
            repairs.Count
        );
    }

    private async Task<IReadOnlySet<string>> PersistTrades(
        List<CongressionalTrade> trades,
        List<CongressionalTradeAmendment> amendments,
        List<TradeTickerConflict> tickerConflicts,
        EquiblesFinancialDbContext dbContext,
        CancellationToken ct
    )
    {
        if (trades.Count == 0 && amendments.Count == 0)
            return new HashSet<string>();

        await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
        var refusedAmendmentSources = await UpsertAmendments(amendments, dbContext, ct);
        if (trades.Count > 0)
        {
            await RepairLegacyInlineSubholdingNames(trades, dbContext, ct);
            await RepairLegacyEmptyFiledMetadata(trades, dbContext, ct);
            await RepairLegacyZeroFloorAmounts(trades, dbContext, ct);
        }
        RemoveUnidentifiedMetadataDuplicates(trades);
        // Before adoption: a legacy row adopted onto a superseded key would bring the original back.
        await ApplySupersession(trades, dbContext, ct);
        var unpersistedSourceIds = await AdoptLegacyRows(trades, tickerConflicts, dbContext, ct);
        unpersistedSourceIds.UnionWith(refusedAmendmentSources);

        if (trades.Count > 0)
        {
            await dbContext
                .Set<CongressionalTrade>()
                .UpsertRange(trades)
                .On(t => new
                {
                    t.FilingKind,
                    t.SourceId,
                    t.SourceRowIndex,
                })
                .WhenMatched(
                    (existing, incoming) =>
                        new CongressionalTrade
                        {
                            EquityIssuerId = incoming.EquityIssuerId,
                            CongressMemberId = incoming.CongressMemberId,
                            TransactionDate = incoming.TransactionDate,
                            FilingDate = incoming.FilingDate,
                            TransactionType = incoming.TransactionType,
                            OwnerType = incoming.OwnerType,
                            AssetName = incoming.AssetName,
                            AssetType = incoming.AssetType,
                            Subholding = incoming.Subholding,
                            AmountFrom = incoming.AmountFrom,
                            AmountTo = incoming.AmountTo,
                        }
                )
                .RunAsync(ct);
        }

        await transaction.CommitAsync(ct);

        _logger.LogInformation(
            "Upserted {Count} congressional trades (duplicates skipped)",
            trades.Count
        );

        return unpersistedSourceIds;
    }

    // Filed facts refresh on replay; the verdict and the superseded key are the resolver's. A
    // trade stored at a deleted row's own key (written before v10 read the status) is removed.
    private async Task<HashSet<string>> UpsertAmendments(
        List<CongressionalTradeAmendment> amendments,
        EquiblesFinancialDbContext dbContext,
        CancellationToken ct
    )
    {
        var refused = new HashSet<string>(StringComparer.Ordinal);
        if (amendments.Count == 0)
            return refused;

        var unique = new List<CongressionalTradeAmendment>();
        foreach (
            var group in amendments.GroupBy(row =>
                (row.FilingKind, row.SourceId, row.SourceRowIndex)
            )
        )
        {
            if (group.Count() == 1)
                unique.Add(group.Single());
            else
                refused.Add(group.Key.SourceId);
        }

        if (unique.Count > 0)
        {
            await dbContext
                .Set<CongressionalTradeAmendment>()
                .UpsertRange(unique)
                .On(row => new
                {
                    row.FilingKind,
                    row.SourceId,
                    row.SourceRowIndex,
                })
                .WhenMatched(
                    (existing, incoming) =>
                        new CongressionalTradeAmendment
                        {
                            CongressMemberId = incoming.CongressMemberId,
                            Status = incoming.Status,
                            FilingDate = incoming.FilingDate,
                            TransactionDate = incoming.TransactionDate,
                            TransactionType = incoming.TransactionType,
                            OwnerType = incoming.OwnerType,
                            AssetName = incoming.AssetName,
                            AssetType = incoming.AssetType,
                            FiledTicker = incoming.FiledTicker,
                            Subholding = incoming.Subholding,
                            AmountFrom = incoming.AmountFrom,
                            AmountTo = incoming.AmountTo,
                        }
                )
                .RunAsync(ct);
        }

        var deleted = unique
            .Where(row => row.Status == CongressionalTradeFilingStatus.Deleted)
            .ToList();
        if (deleted.Count == 0)
            return refused;

        var sourceIds = deleted.Select(row => row.SourceId).Distinct().ToList();
        var deletedKeys = deleted.Select(TradeSourceIdentity.From).ToHashSet();
        var stale = (
            await dbContext
                .Set<CongressionalTrade>()
                .Where(trade => trade.SourceId != null && sourceIds.Contains(trade.SourceId))
                .ToListAsync(ct)
        )
            .Where(trade => deletedKeys.Contains(TradeSourceIdentity.From(trade)))
            .ToList();
        if (stale.Count > 0)
        {
            dbContext.RemoveRange(stale);
            await dbContext.SaveChangesAsync(ct);
            _logger.LogInformation(
                "Removed {Count} congressional trades stored from rows their reports mark deleted",
                stale.Count
            );
        }

        return refused;
    }

    // A matched original never returns when its filing is read again, and an amended row keeps
    // its original's filing date so the correction cannot make the trade look late.
    private static async Task ApplySupersession(
        List<CongressionalTrade> trades,
        EquiblesFinancialDbContext dbContext,
        CancellationToken ct
    )
    {
        var sourceIds = trades
            .Where(trade => trade.SourceId != null)
            .Select(trade => trade.SourceId)
            .Distinct()
            .ToList();
        if (sourceIds.Count == 0)
            return;

        var matched = await dbContext
            .Set<CongressionalTradeAmendment>()
            .AsNoTracking()
            .Where(row =>
                row.Verdict == CongressionalTradeAmendmentVerdict.Matched
                && (
                    sourceIds.Contains(row.SupersededSourceId)
                    || (
                        row.Status == CongressionalTradeFilingStatus.Amended
                        && sourceIds.Contains(row.SourceId)
                    )
                )
            )
            .ToListAsync(ct);
        if (matched.Count == 0)
            return;

        var supersededKeys = matched
            .Select(row => new TradeSourceIdentity(
                row.FilingKind,
                row.SupersededSourceId,
                row.SupersededSourceRowIndex
            ))
            .ToHashSet();
        trades.RemoveAll(trade => supersededKeys.Contains(TradeSourceIdentity.From(trade)));

        var firstDisclosed = matched
            .Where(row =>
                row.Status == CongressionalTradeFilingStatus.Amended
                && row.FirstDisclosedDate.HasValue
            )
            .ToDictionary(
                TradeSourceIdentity.From,
                row => row.FirstDisclosedDate.GetValueOrDefault()
            );
        foreach (
            var (trade, date) in trades
                .Select(trade => (Trade: trade, Key: TradeSourceIdentity.From(trade)))
                .Where(pair => firstDisclosed.ContainsKey(pair.Key))
                .Select(pair => (pair.Trade, Date: firstDisclosed[pair.Key]))
                // A match the resolver has yet to reopen never dates a trade before it happened.
                .Where(pair => pair.Date >= pair.Trade.TransactionDate)
        )
            trade.FilingDate = date;
    }

    /// <summary>
    /// Gives pre-source-identity rows their stable filing key on replay. Company identity is
    /// deliberately excluded from the match because correcting a reused ticker is the purpose of
    /// the replay. Ambiguous matches are refused and keep the filing retryable. A source row whose
    /// filed ticker changed keeps its stored row but does not hold the filing back: the parse is
    /// deterministic, so a retry would re-read the same ticker every cycle and an archive year
    /// could never complete behind it.
    /// </summary>
    private async Task<HashSet<string>> AdoptLegacyRows(
        List<CongressionalTrade> incoming,
        List<TradeTickerConflict> tickerConflicts,
        EquiblesFinancialDbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        var unpersistedSourceIds = new HashSet<string>();
        var duplicateSourceKeys = incoming
            .Where(trade => trade.SourceId != null)
            .GroupBy(trade => new
            {
                trade.FilingKind,
                trade.SourceId,
                trade.SourceRowIndex,
            })
            .Where(group => group.Count() > 1)
            .ToList();
        foreach (var duplicate in duplicateSourceKeys)
        {
            var refusedRows = duplicate.ToList();
            incoming.RemoveAll(refusedRows.Contains);
            unpersistedSourceIds.UnionWith(refusedRows.Select(trade => trade.SourceId));
            _logger.LogWarning(
                "Deferred congressional filing {SourceId} because source row {SourceRowIndex} appeared more than once",
                duplicate.Key.SourceId,
                duplicate.Key.SourceRowIndex
            );
        }

        var sourceRows = incoming.Where(trade => trade.SourceId != null).ToList();
        if (sourceRows.Count == 0)
            return unpersistedSourceIds;

        var sourceIds = sourceRows.Select(trade => trade.SourceId).Distinct().ToList();
        var storedSourceRows = await dbContext
            .Set<CongressionalTrade>()
            .AsNoTracking()
            .Where(trade => trade.SourceId != null && sourceIds.Contains(trade.SourceId))
            .ToListAsync(cancellationToken);
        var storedBySourceIdentity = storedSourceRows.ToDictionary(TradeSourceIdentity.From);
        foreach (var incomingTrade in sourceRows)
        {
            if (
                !storedBySourceIdentity.TryGetValue(
                    TradeSourceIdentity.From(incomingTrade),
                    out var storedTrade
                )
                || storedTrade.FiledTicker == incomingTrade.FiledTicker
            )
                continue;

            incoming.Remove(incomingTrade);
            tickerConflicts.Add(
                new TradeTickerConflict(
                    incomingTrade.FilingKind,
                    incomingTrade.SourceId,
                    incomingTrade.SourceRowIndex,
                    storedTrade.FiledTicker,
                    incomingTrade.FiledTicker
                )
            );
            _logger.LogWarning(
                "Kept stored congressional trade {SourceId} row {SourceRowIndex}: the replay reads ticker {IncomingTicker} where the stored row filed {StoredTicker}",
                incomingTrade.SourceId,
                incomingTrade.SourceRowIndex,
                incomingTrade.FiledTicker,
                storedTrade.FiledTicker
            );
        }

        sourceRows = incoming.Where(trade => trade.SourceId != null).ToList();
        if (sourceRows.Count == 0)
            return unpersistedSourceIds;

        var memberIds = sourceRows.Select(trade => trade.CongressMemberId).Distinct().ToList();
        var firstDate = sourceRows.Min(trade => trade.TransactionDate);
        var lastDate = sourceRows.Max(trade => trade.TransactionDate);
        var legacyRows = await dbContext
            .Set<CongressionalTrade>()
            .Where(trade =>
                trade.SourceId == null
                && memberIds.Contains(trade.CongressMemberId)
                && trade.TransactionDate >= firstDate
                && trade.TransactionDate <= lastDate
            )
            .ToListAsync(cancellationToken);
        var legacyByIdentity = legacyRows
            .GroupBy(LegacySourceIdentity.From)
            .ToDictionary(group => group.Key, group => group.ToList());
        var incomingByIdentity = sourceRows
            .GroupBy(LegacySourceIdentity.From)
            .ToDictionary(group => group.Key, group => group.ToList());
        var adopted = new List<CongressionalTrade>();
        var refused = new List<CongressionalTrade>();

        foreach (var (identity, candidates) in incomingByIdentity)
        {
            if (!legacyByIdentity.TryGetValue(identity, out var legacyCandidates))
                continue;

            if (legacyCandidates.Count != 1)
            {
                refused.AddRange(candidates);
                unpersistedSourceIds.UnionWith(candidates.Select(trade => trade.SourceId));
                _logger.LogWarning(
                    "Deferred congressional trade source adoption because {IncomingCount} source rows matched {LegacyCount} legacy rows",
                    candidates.Count,
                    legacyCandidates.Count
                );
                continue;
            }

            // The old semantic unique index could collapse two identical filed source rows into
            // one legacy row. Adopt it as the lowest source ordinal; remaining rows insert under
            // their own stable keys.
            var source = candidates
                .OrderBy(candidate => candidate.SourceRowIndex)
                .ThenBy(candidate => candidate.SourceId, StringComparer.Ordinal)
                .First();
            var legacy = legacyCandidates[0];
            legacy.EquityIssuerId = source.EquityIssuerId;
            legacy.FiledTicker = source.FiledTicker;
            legacy.FilingKind = source.FilingKind;
            legacy.SourceId = source.SourceId;
            legacy.SourceRowIndex = source.SourceRowIndex;
            legacy.FilingDate = source.FilingDate;
            legacy.AssetType = source.AssetType;
            legacy.Subholding = source.Subholding;
            adopted.Add(source);
        }

        incoming.RemoveAll(trade => adopted.Contains(trade) || refused.Contains(trade));
        if (adopted.Count > 0)
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "Adopted {Count} legacy congressional trades using stable source-row identity",
                adopted.Count
            );
        }

        return unpersistedSourceIds;
    }

    private async Task RepairLegacyEmptyFiledMetadata(
        IReadOnlyList<CongressionalTrade> incoming,
        EquiblesFinancialDbContext dbContext,
        CancellationToken ct
    )
    {
        var authoritativeIdentities = incoming
            .Where(HasFiledMetadata)
            .Select(InlineMetadataRepairIdentity.From)
            .ToHashSet();
        if (authoritativeIdentities.Count == 0)
            return;

        var stockIds = incoming.Select(t => t.EquityIssuerId).Distinct().ToList();
        var memberIds = incoming.Select(t => t.CongressMemberId).Distinct().ToList();
        var firstDate = incoming.Min(t => t.TransactionDate);
        var lastDate = incoming.Max(t => t.TransactionDate);
        var legacyRows = await dbContext
            .Set<CongressionalTrade>()
            .Where(t =>
                stockIds.Contains(t.EquityIssuerId)
                && memberIds.Contains(t.CongressMemberId)
                && t.TransactionDate >= firstDate
                && t.TransactionDate <= lastDate
                && t.AssetType == ""
                && t.Subholding == ""
            )
            .ToListAsync(ct);
        var repairs = legacyRows
            .Where(legacy =>
                authoritativeIdentities.Contains(InlineMetadataRepairIdentity.From(legacy))
            )
            .ToList();
        if (repairs.Count == 0)
            return;

        dbContext.RemoveRange(repairs);
        await dbContext.SaveChangesAsync(ct);
        _logger.LogInformation(
            "Removed {Count} legacy congressional trades whose empty filed metadata was supplied by source replay",
            repairs.Count
        );
    }

    private static void RemoveUnidentifiedMetadataDuplicates(List<CongressionalTrade> trades)
    {
        var authoritativeIdentities = trades
            .Where(HasFiledMetadata)
            .Select(InlineMetadataRepairIdentity.From)
            .ToHashSet();
        trades.RemoveAll(trade =>
            !HasFiledMetadata(trade)
            && authoritativeIdentities.Contains(InlineMetadataRepairIdentity.From(trade))
        );
    }

    private static bool HasFiledMetadata(CongressionalTrade trade) =>
        !string.IsNullOrEmpty(trade.AssetType) || !string.IsNullOrEmpty(trade.Subholding);

    private async Task RepairLegacyZeroFloorAmounts(
        List<CongressionalTrade> incoming,
        EquiblesFinancialDbContext dbContext,
        CancellationToken ct
    )
    {
        var incomingByBase = incoming
            .Where(t => t.AmountFrom > 0)
            .GroupBy(TradeBaseIdentity.From)
            .ToDictionary(
                group => group.Key,
                group =>
                    group
                        .Select(t => new TradeAmountRange(t.AmountFrom, t.AmountTo, t.FilingDate))
                        .Distinct()
                        .ToList()
            );
        if (incomingByBase.Count == 0)
            return;

        var legacyRows = await dbContext
            .Set<CongressionalTrade>()
            .Where(t => t.AmountFrom == 0 && t.AmountTo > 0)
            .ToListAsync(ct);
        var repairs = new List<CongressionalTrade>();
        foreach (var legacy in legacyRows)
        {
            if (!incomingByBase.TryGetValue(TradeBaseIdentity.From(legacy), out var candidates))
                continue;

            var matchingRanges = candidates
                .Where(current =>
                    legacy.FilingDate == current.FilingDate
                    && (
                        legacy.AmountTo == current.AmountFrom
                        || (current.AmountFrom == 1 && legacy.AmountTo == current.AmountTo)
                    )
                )
                .ToList();
            if (matchingRanges.Count == 1)
                repairs.Add(legacy);
        }
        if (repairs.Count == 0)
            return;

        dbContext.RemoveRange(repairs);
        await dbContext.SaveChangesAsync(ct);
        _logger.LogInformation(
            "Removed {Count} legacy congressional trades whose zero lower bound was corrected by source replay",
            repairs.Count
        );
    }

    private sealed record TradeBaseIdentity(
        Guid? CommonStockId,
        Guid CongressMemberId,
        DateOnly TransactionDate,
        CongressTransactionType TransactionType,
        string AssetName,
        string OwnerType
    )
    {
        public static TradeBaseIdentity From(CongressionalTrade trade) =>
            new(
                trade.EquityIssuerId,
                trade.CongressMemberId,
                trade.TransactionDate,
                trade.TransactionType,
                trade.AssetName,
                trade.OwnerType
            );
    }

    private sealed record TradeAmountRange(long AmountFrom, long AmountTo, DateOnly FilingDate);

    private sealed record InlineMetadataRepairIdentity(
        Guid? CommonStockId,
        Guid CongressMemberId,
        DateOnly TransactionDate,
        CongressTransactionType TransactionType,
        string AssetName,
        string OwnerType,
        long AmountFrom,
        long AmountTo
    )
    {
        public static InlineMetadataRepairIdentity From(CongressionalTrade trade) =>
            From(trade, trade.AssetName);

        public static InlineMetadataRepairIdentity From(
            CongressionalTrade trade,
            string assetName
        ) =>
            new(
                trade.EquityIssuerId,
                trade.CongressMemberId,
                trade.TransactionDate,
                trade.TransactionType,
                assetName,
                trade.OwnerType,
                trade.AmountFrom,
                trade.AmountTo
            );
    }

    private sealed record LegacyInlineMetadataCandidate(
        CongressionalTrade Trade,
        InlineMetadataRepairIdentity Identity,
        string CleanedSubholding
    );

    private sealed record LegacySourceIdentity(
        Guid CongressMemberId,
        DateOnly TransactionDate,
        CongressTransactionType TransactionType,
        string AssetName,
        string OwnerType,
        long AmountFrom,
        long AmountTo,
        string AssetType,
        string Subholding
    )
    {
        public static LegacySourceIdentity From(CongressionalTrade trade) =>
            new(
                trade.CongressMemberId,
                trade.TransactionDate,
                trade.TransactionType,
                trade.AssetName,
                trade.OwnerType,
                trade.AmountFrom,
                trade.AmountTo,
                trade.AssetType,
                trade.Subholding
            );
    }

    private sealed record TradeSourceIdentity(
        CongressionalFilingKind? FilingKind,
        string SourceId,
        int? SourceRowIndex
    )
    {
        public static TradeSourceIdentity From(CongressionalTrade trade) =>
            new(trade.FilingKind, trade.SourceId, trade.SourceRowIndex);

        public static TradeSourceIdentity From(CongressionalTradeAmendment row) =>
            new(row.FilingKind, row.SourceId, row.SourceRowIndex);
    }
}

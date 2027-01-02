using System.Runtime.CompilerServices;
using System.Text;
using System.Xml.Linq;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.InsiderTrading.BusinessLogic.Models;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Media.BusinessLogic;
using Equibles.Prices.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Equibles.InsiderTrading.BusinessLogic;

/// <summary>
/// Re-derives insider-transaction data for filings whose rows sit below
/// <see cref="InsiderTransaction.CurrentParserVersion"/>. For each such filing it
/// replays the parse from the cached ownership XML — fetching and caching the XML
/// from EDGAR the first time — then updates each row's authoritative
/// <see cref="InsiderTransaction.SecurityKind"/>, restores corrected dates from the
/// document's period of report, re-runs price validity from the as-filed price, and
/// stamps the current parser version.
///
/// The parser version is the single selector: once a filing's rows are stamped at
/// the current version they drop out, so the run terminates and is resumable —
/// an interrupted run continues where it left off on the next invocation. Bumping
/// <see cref="InsiderTransaction.CurrentParserVersion"/> after a parser change
/// re-enrolls every filing automatically.
/// </summary>
[Service]
public class InsiderFilingReprocessManager
{
    // Small batches so progress is committed often: the work-set is drained per batch
    // and SaveChanges runs once per batch, so a smaller size means a throttled or
    // interrupted run still persists what it managed to fetch rather than losing a
    // large in-flight batch.
    private const int BatchSize = 32;

    // A family whose save meets a concurrent write is read and reconciled again from the start.
    private const int MaxFamilyAttempts = 3;

    private const int DryRunPageSize = 500;

    // After this many failed fetch/parse attempts a filing is marked NotPresent and
    // its rows are advanced to the current version, so a permanently-unfetchable
    // filing can't keep the run from terminating.
    private const int MaxCaptureAttempts = 3;

    private readonly InsiderTransactionRepository _transactionRepository;
    private readonly InsiderFilingRepository _filingRepository;
    private readonly EquityIssuerRepository _issuerRepository;
    private readonly InsiderRowPricing _pricing;
    private readonly ISecEdgarClient _secEdgarClient;
    private readonly IFileManager _fileManager;
    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly ILogger<InsiderFilingReprocessManager> _logger;

    public InsiderFilingReprocessManager(
        InsiderTransactionRepository transactionRepository,
        InsiderFilingRepository filingRepository,
        EquityDailyStockPriceRepository dailyStockPriceRepository,
        StockSplitRepository stockSplitRepository,
        EquityIssuerRepository issuerRepository,
        InsiderTransactionPriceValidator validator,
        ISecEdgarClient secEdgarClient,
        IFileManager fileManager,
        EquiblesFinancialDbContext dbContext,
        ILogger<InsiderFilingReprocessManager> logger
    )
    {
        _transactionRepository = transactionRepository;
        _filingRepository = filingRepository;
        _issuerRepository = issuerRepository;
        _pricing = new InsiderRowPricing(
            dailyStockPriceRepository,
            stockSplitRepository,
            validator
        );
        _secEdgarClient = secEdgarClient;
        _fileManager = fileManager;
        _dbContext = dbContext;
        _logger = logger;
    }

    /// <summary>
    /// Brings every filing below the current parser version up to date. An original and its
    /// amendments are one unit: read, reconciled and committed together or not at all.
    /// </summary>
    /// <param name="plan">
    /// What a dry run (<see cref="DryRun"/>) showed. A family whose rows change in number, identity or
    /// what they count for, or whose balances will be read in another order, is committed only when it
    /// ends exactly as the plan says; any other is left untouched, still due, and counted as held.
    /// Without a plan no such change is made.
    /// </param>
    /// <param name="batchPause">
    /// Waited after each committed batch, so a drain of every stored filing leaves the database room
    /// for other writers; the backoffice run passes none.
    /// </param>
    public async Task<InsiderFilingReprocessResult> Run(
        Func<InsiderFilingReprocessResult, Task> onProgress = null,
        CancellationToken cancellationToken = default,
        TimeSpan batchPause = default,
        InsiderRepairPlan plan = null
    )
    {
        plan ??= InsiderRepairPlan.None;
        await ClearProvenCrossFamilyClaims(cancellationToken);

        // Snapshot of the work-set for the progress bar. The live ingest worker may
        // stamp new rows at the current version while this runs; harmless — Processed
        // can briefly nudge past Total and self-corrects.
        var staleTransactionFilingCount = await _transactionRepository
            .GetAll()
            .IgnoreQueryFilters()
            .Where(t => t.ParserVersion < InsiderTransaction.CurrentParserVersion)
            .Select(t => t.AccessionNumber)
            .Distinct()
            .CountAsync();
        var rowlessFilingCount = await UnreadRowlessFilings().CountAsync();
        var result = new InsiderFilingReprocessResult
        {
            Total = staleTransactionFilingCount + rowlessFilingCount,
        };

        if (result.Total == 0)
            return result;

        _dbContext.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));

        try
        {
            await ReprocessRowlessFilings(result, onProgress, cancellationToken);
            // A cancelled run ends here as it does between batches: what it committed is its result.
            if (cancellationToken.IsCancellationRequested)
                return result;
            var ownersWithAmendments = await LoadOwnersWithAmendments(CancellationToken.None);

            // No DB cursor: a reprocessed filing's rows advance to the current version and
            // drop out of the filter, so each pass takes the next batch of unprocessed
            // accessions. Drain one exact parser version at a time so the composite
            // (ParserVersion, AccessionNumber) index can stream DISTINCT accessions directly
            // into LIMIT instead of filtering current rows from the accession index (#4374).
            // Filings that fail this run are held in-memory and excluded so the run still
            // terminates; they're retried on the next run. The textual order is local to one
            // batch, not a persisted keyset boundary, so database collation cannot skip work.
            var failedThisRun = new HashSet<string>();
            while (!cancellationToken.IsCancellationRequested)
            {
                var pending = _transactionRepository
                    .GetAll()
                    .IgnoreQueryFilters()
                    .Where(t => t.ParserVersion < InsiderTransaction.CurrentParserVersion)
                    .Where(t => !failedThisRun.Contains(t.AccessionNumber));
                var oldestParserVersion = await pending
                    .Select(t => (int?)t.ParserVersion)
                    .MinAsync(cancellationToken);

                if (oldestParserVersion == null)
                    break;

                var accessions = await NextAccessionBatch(pending, oldestParserVersion.Value)
                    .ToListAsync(cancellationToken);

                if (accessions.Count == 0)
                    continue;

                await using (var turn = await TakeRepairTurn(cancellationToken))
                {
                    if (turn == null)
                        break;
                    var done = new HashSet<string>();
                    foreach (var accession in accessions)
                    {
                        if (cancellationToken.IsCancellationRequested)
                            break;
                        // Read already, with the family of an earlier filing of this batch.
                        if (done.Contains(accession))
                            continue;
                        try
                        {
                            var step = await RereadFamily(accession, plan, ownersWithAmendments);
                            result.Add(step.Result);
                            result.Processed += step.Due.Count;
                            done.UnionWith(step.Due);
                            if (step.Held)
                                failedThisRun.UnionWith(step.Due);
                        }
                        catch (Exception ex)
                        {
                            // One bad filing (e.g. a transient EDGAR 429/timeout) must not abort
                            // the whole batch. Skip it this run; it's retried on the next.
                            _logger.LogWarning(
                                ex,
                                "Insider filing reprocess failed for {AccessionNumber}; skipping this run",
                                accession
                            );
                            failedThisRun.Add(accession);
                            result.Failed++;
                            result.Processed++;
                        }
                        finally
                        {
                            _dbContext.ChangeTracker.Clear();
                        }
                    }
                }

                _logger.LogInformation(
                    "Insider filing reprocess: {Processed}/{Total} filings, reclassified={Reclassified}, repaired={Repaired}, dates corrected={DatesCorrected}, 10b5-1 stamped={Rule10b5Stamped}, rows added={RowsAdded}, removed={RowsRemoved}, families held={FamiliesHeld}, failed={Failed}",
                    result.Processed,
                    result.Total,
                    result.Reclassified,
                    result.Repaired,
                    result.DatesCorrected,
                    result.Rule10b5Stamped,
                    result.RowsAdded,
                    result.RowsRemoved,
                    result.FamiliesHeld,
                    result.Failed
                );

                if (onProgress != null)
                    await onProgress(result);

                if (batchPause > TimeSpan.Zero)
                    await Task.Delay(batchPause, cancellationToken);
            }
        }
        finally
        {
            await ClearProvenCrossFamilyClaims(CancellationToken.None);
        }

        return result;
    }

    // Names this repair to pg_advisory_lock.
    private const int RepairLockFamily = 1163282547;

    // The worker and a backoffice run can repair at once. An original and its amendments are judged
    // against each other's stored rows, so the two take turns, a batch at a time. Null when the run
    // is cancelled while it waits.
    private async Task<IAsyncDisposable> TakeRepairTurn(CancellationToken cancellationToken)
    {
        var isTaken = false;
        await _dbContext.Database.OpenConnectionAsync(CancellationToken.None);
        try
        {
            await _dbContext.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_lock({RepairLockFamily}, 0)",
                cancellationToken
            );
            isTaken = true;
            return new RepairTurn(_dbContext);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            if (!isTaken)
                await _dbContext.Database.CloseConnectionAsync();
        }
    }

    private sealed class RepairTurn(EquiblesFinancialDbContext dbContext) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await dbContext.Database.ExecuteSqlAsync(
                    $"SELECT pg_advisory_unlock({RepairLockFamily}, 0)"
                );
            }
            finally
            {
                await dbContext.Database.CloseConnectionAsync();
            }
        }
    }

    private async Task ClearProvenCrossFamilyClaims(CancellationToken cancellationToken)
    {
        var filingRows = _filingRepository.GetAll();
        var cleared = await _transactionRepository
            .GetAll()
            .Where(transaction =>
                transaction.SupersededAccessionNumber != null
                && transaction.FilingForm != InsiderOwnershipForm.Unknown
                && filingRows.Any(original =>
                    original.AccessionNumber == transaction.SupersededAccessionNumber
                    && original.FilingForm != InsiderOwnershipForm.Unknown
                    && original.FilingForm != transaction.FilingForm
                )
            )
            .ExecuteUpdateAsync(
                setters =>
                    setters.SetProperty(
                        transaction => transaction.SupersededAccessionNumber,
                        (string)null
                    ),
                cancellationToken
            );

        if (cleared > 0)
            _logger.LogInformation(
                "Cleared {Count} proven cross-family insider supersession claims",
                cleared
            );
    }

    // The next accessions of one parser version, grouped at the LIMIT's own level: PostgreSQL
    // plans a DISTINCT subquery for full retrieval and hashes every stale row of the version per
    // batch, while a top-level GROUP BY streams the (ParserVersion, AccessionNumber) index.
    internal static IQueryable<string> NextAccessionBatch(
        IQueryable<InsiderTransaction> pending,
        int parserVersion
    ) =>
        pending
            .Where(t => t.ParserVersion == parserVersion)
            .GroupBy(t => t.AccessionNumber)
            .Select(group => group.Key)
            .OrderBy(accession => accession)
            .Take(BatchSize);

    // Supersession deliberately deletes an original filing's transaction rows but
    // retains its cached XML. Those rowless filings are absent from the parser-version
    // workset, so a separate bounded pass stamps their form family, signers and holding notes.
    private IQueryable<InsiderFiling> UnreadRowlessFilings()
    {
        return _filingRepository
            .GetAll()
            .Where(f =>
                (f.FilingForm == InsiderOwnershipForm.Unknown || f.ReportingOwners == null)
                && f.CaptureStatus == InsiderFilingCaptureStatus.Captured
                && f.ContentId != null
                && !_transactionRepository
                    .GetAll()
                    .IgnoreQueryFilters()
                    .Any(t => t.AccessionNumber == f.AccessionNumber)
            );
    }

    private async Task ReprocessRowlessFilings(
        InsiderFilingReprocessResult result,
        Func<InsiderFilingReprocessResult, Task> onProgress,
        CancellationToken cancellationToken
    )
    {
        // Every filing with rows still waits for its own pass, so a batch starts behind the last one
        // rather than searching for the next rowless filing from the beginning again.
        var last = "";
        while (!cancellationToken.IsCancellationRequested)
        {
            var accessions = await UnreadRowlessFilings()
                .Where(f => string.Compare(f.AccessionNumber, last) > 0)
                .Select(f => f.AccessionNumber)
                .OrderBy(accession => accession)
                .Take(BatchSize)
                .ToListAsync(cancellationToken);
            if (accessions.Count == 0)
                break;
            last = accessions[^1];

            foreach (var accession in accessions)
            {
                if (cancellationToken.IsCancellationRequested)
                    break;

                try
                {
                    var filing = await _filingRepository
                        .GetByAccessionNumber(accession)
                        .Include(f => f.Content)
                            .ThenInclude(content => content.FileContent)
                        .SingleAsync(cancellationToken);
                    var raw = GzipCompressor.Decompress(
                        await _fileManager.GetContent(filing.Content)
                    );
                    var root = InsiderFilingParser.TryGetOwnershipRoot(
                        Encoding.UTF8.GetString(raw)
                    );
                    var filingForm = InsiderFilingParser.ParseOwnershipForm(
                        root?.Element("documentType")?.Value
                    );
                    if (filingForm == InsiderOwnershipForm.Unknown)
                    {
                        result.Failed++;
                        continue;
                    }

                    filing.FilingForm = filingForm;
                    InsiderFilingParser.StampHoldingAttribution(filing, root);
                    result.Processed++;
                }
                catch (Exception ex)
                {
                    result.Failed++;
                    _logger.LogWarning(
                        ex,
                        "Insider filing family replay failed for rowless filing {AccessionNumber}; skipping this run",
                        accession
                    );
                }
            }

            await _filingRepository.SaveChanges();
            _dbContext.ChangeTracker.Clear();
            if (onProgress != null)
                await onProgress(result);
        }
    }

    // Most owners never amend a report, and a family of one needs no pairing query.
    private async Task<HashSet<(Guid OwnerId, Guid IssuerId)>> LoadOwnersWithAmendments(
        CancellationToken cancellationToken
    )
    {
        var pairs = await _transactionRepository
            .GetAll()
            .IgnoreQueryFilters()
            .Where(t => t.IsAmendment)
            .Select(t => new { t.InsiderOwnerId, t.EquityIssuerId })
            .Distinct()
            .ToListAsync(cancellationToken);
        return pairs.Select(pair => (pair.InsiderOwnerId, pair.EquityIssuerId)).ToHashSet();
    }

    // One family's outcome: the filings that were due and are now done or held.
    private sealed record FamilyStep(
        InsiderFilingReprocessResult Result,
        IReadOnlyCollection<string> Due,
        bool Held = false
    );

    private InsiderFamilyWriter NewWriter(HashSet<(Guid, Guid)> ownersWithAmendments) =>
        new(_transactionRepository, _filingRepository, _fileManager, _logger)
        {
            OwnersWithAmendments = ownersWithAmendments,
        };

    private async Task<FamilyStep> RereadFamily(
        string accession,
        InsiderRepairPlan plan,
        HashSet<(Guid, Guid)> ownersWithAmendments
    )
    {
        for (var attempt = 1; ; attempt++)
        {
            _dbContext.ChangeTracker.Clear();
            try
            {
                return await TryRereadFamily(accession, plan, NewWriter(ownersWithAmendments));
            }
            catch (DbUpdateException ex) when (attempt < MaxFamilyAttempts)
            {
                // A concurrent ingest or run wrote a row of this family first. Its transaction is
                // rolled back whole: dropping only the refused inserts would drop restored trades
                // with them. An amendment that arrived meanwhile is not in the set read at the start.
                _logger.LogDebug(ex, "Insider family of {AccessionNumber} read again", accession);
                ownersWithAmendments = null;
            }
        }
    }

    private async Task<FamilyStep> TryRereadFamily(
        string accession,
        InsiderRepairPlan plan,
        InsiderFamilyWriter writer
    )
    {
        var result = new InsiderFilingReprocessResult();
        // Eager-load the issuer so the (possible) EDGAR re-fetch reads CommonStock.Cik
        // without a per-filing lazy-load query.
        var rows = await _transactionRepository
            .GetByAccessionNumber(accession)
            .IgnoreQueryFilters()
            .Include(t => t.Issuer)
            .OrderBy(t => t.TransactionOrder)
            .ToListAsync();
        if (rows.Count == 0)
            return new FamilyStep(result, [accession]);

        var root = await GetOwnershipRoot(accession, rows, result);
        if (root == null)
        {
            await _transactionRepository.SaveChanges();
            return new FamilyStep(result, [accession]);
        }
        // A fetched document is kept whatever becomes of the rows: no dry run can judge them without.
        if (result.Fetched > 0)
            await _filingRepository.SaveChanges();

        var seed = InsiderFamilyMember.FromStored(rows, root, renumber: true, _logger);
        var (change, due) = await Stage(seed, writer, result);
        var repair = InsiderFamilyRepair.Of(change);
        if (!plan.Approves(repair))
        {
            _logger.LogWarning(
                "Insider reprocess: family of {AccessionNumber} held, its change is not the one a dry run showed: {Added} row(s) to add, {Removed} to remove, {Withheld} to stop counting, {Released} to count again, {Corrected} to correct, {Reordered} holding(s) to read in the form's order",
                repair.Family,
                repair.Added.Count,
                repair.Removed.Count,
                repair.Withheld.Count,
                repair.Released.Count,
                repair.Corrected.Count,
                repair.Reordered.Count
            );
            // Nothing staged may reach a later save.
            _dbContext.ChangeTracker.Clear();
            return new FamilyStep(
                new InsiderFilingReprocessResult { FamiliesHeld = 1, Fetched = result.Fetched },
                due,
                Held: true
            );
        }

        result.RowsAdded += repair.Added.Count;
        result.RowsRemoved += repair.Removed.Count;
        var strategy = _dbContext.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await _dbContext.Database.BeginTransactionAsync();
            await LeaveOldPositions(change);
            await _transactionRepository.SaveChanges();
            if (repair.ChangesRows)
                await VerifyStored(change, seed, writer);
            await transaction.CommitAsync();
        });
        return new FamilyStep(result, due);
    }

    // Reads every filing that changes with the seed, brings the due ones up to date and stages the
    // reconciliation. Nothing is saved here: the dry run and the writing pass both judge what this
    // returns, so neither can do anything the other does not see.
    private async Task<(InsiderFamilyChange Change, List<string> Due)> Stage(
        InsiderFamilyMember seed,
        InsiderFamilyWriter writer,
        InsiderFilingReprocessResult result,
        bool price = true
    )
    {
        var families = await writer.FindFamilies(seed, arriving: false, renumber: true);
        var foreign = await PutUnderTheIssuerNamed(families, result);
        var members = families.SelectMany(family => family.Members).ToList();

        // A filing without readable XML waits for its own turn, which may fetch it.
        var due = members
            .Concat(foreign)
            .Where(member => member.IsStale && member.Root != null)
            .ToList();
        foreach (var member in due.Except(foreign))
        {
            LogDroppedTrades(member);
            await Refresh(member, result);
        }
        var change = writer.Apply(families, foreign);
        if (InsiderFamilyRepair.ChangesRowsOf(change))
            await writer.MarkRepeats(change);

        // Date corrections must land before close lookup so price validation uses the repaired
        // trading day rather than the impossible source typo.
        var reread = due.SelectMany(member =>
                change.After[member].Except(member.Retained).Where(member.HasSource)
            )
            .Concat(change.Added)
            .Distinct()
            .Where(row =>
                row.TransactionCode != TransactionCode.IngestMarker
                && InsiderFilingParser.IsPlausibleTransactionDate(
                    row.TransactionDate,
                    row.FilingDate
                )
            )
            .ToList();
        if (price)
            foreach (var issuer in reread.GroupBy(row => row.EquityIssuerId).ToList())
            {
                var (ticker, secondaryTickers) = await LoadTickers(issuer.Key);
                result.Repaired += await _pricing.Apply(
                    issuer.ToList(),
                    issuer.Key,
                    ticker,
                    secondaryTickers
                );
            }

        foreach (var row in due.SelectMany(member => change.After[member]))
            row.ParserVersion = InsiderTransaction.CurrentParserVersion;
        return (change, due.Select(member => member.AccessionNumber).ToList());
    }

    private void LogDroppedTrades(InsiderFamilyMember member)
    {
        foreach (var (position, date) in member.Dropped)
            _logger.LogWarning(
                "Insider reprocess: {AccessionNumber}: trade at position {Position} left out, its date {TransactionDate} cannot be read",
                member.AccessionNumber,
                position,
                date
            );
    }

    // Copies what the current parser reads onto the stored rows of one filing.
    private async Task Refresh(InsiderFamilyMember member, InsiderFilingReprocessResult result)
    {
        // Family and amendment identity are document-level facts, so stamp every stored row even
        // when some rows cannot be told apart.
        var ownerRelationship = InsiderFilingParser.ParseOwnerRelationship(member.Root);
        foreach (var row in member.Stored)
        {
            if (row.TransactionCode != TransactionCode.IngestMarker)
                row.OwnerRelationship = ownerRelationship;
            row.FilingForm = member.Form;
            row.IsAmendment = member.IsAmendment;
            row.OriginalFilingDate = member.OriginalFilingDate;
            // Older ingest code manufactured an Other/"No Securities Owned" row for every valid
            // zero-row parse; it becomes the filing's marker.
            if (
                member.FromDocument
                && member.Source.Count == 0
                && InsiderFamilyMember.IsLegacyEmptyParseMarker(row)
            )
                result.Reclassified++;
        }

        var storedFiling = await _filingRepository
            .GetByAccessionNumber(member.AccessionNumber)
            .FirstOrDefaultAsync();
        if (storedFiling != null)
        {
            storedFiling.FilingForm = member.Form;
            InsiderFilingParser.StampHoldingAttribution(storedFiling, member.Root);
        }

        foreach (var (reparsed, row) in member.StoredBySource)
        {
            if (row.TransactionDate != reparsed.TransactionDate)
            {
                row.TransactionDate = reparsed.TransactionDate;
                result.DatesCorrected++;
            }
            if (row.SecurityKind != reparsed.SecurityKind)
            {
                row.SecurityKind = reparsed.SecurityKind;
                result.Reclassified++;
            }
            // Re-tag the transaction code (v5 moved holding-only rows from Other
            // to Holding). The parser is deterministic, so a real trade's code is
            // unchanged; only mislabelled holding snapshots flip.
            if (row.TransactionCode != reparsed.TransactionCode)
            {
                row.TransactionCode = reparsed.TransactionCode;
                result.Reclassified++;
            }
            // Re-copy the Rule 10b5-1 checkbox (parsed since v4, but never copied
            // here until v7 — so pre-capture rows stayed null through every
            // reprocess). The parse is authoritative; count actual changes so a
            // backlog run reports how many rows the copy actually flagged.
            if (row.IsRule10b5One != reparsed.IsRule10b5One)
            {
                row.IsRule10b5One = reparsed.IsRule10b5One;
                result.Rule10b5Stamped++;
            }
            // Re-derive footnotes (added in parser v2); cheap to always copy.
            row.Notes = reparsed.Notes;
            // The holding vehicle (parser v13) keys each indirect balance in ownership reads.
            row.NatureOfOwnership = reparsed.NatureOfOwnership;
            row.OwnershipNatureFootnoteIds = reparsed.OwnershipNatureFootnoteIds;
            row.BalanceFootnoteIds = reparsed.BalanceFootnoteIds;
            // The exact amounts (parser v18), which can prove the order the form lists its trades in.
            row.FiledShares = reparsed.FiledShares;
            row.FiledSharesAfter = reparsed.FiledSharesAfter;
        }
    }

    private async Task<(string Ticker, List<string> SecondaryTickers)> LoadTickers(Guid issuerId)
    {
        var identity = await _dbContext
            .Set<EquityIssuer>()
            .Where(cs => cs.Id == issuerId)
            .Select(cs => new
            {
                Ticker = UsEquityDirectory.MainLine(cs).Ticker,
                SecondaryTickers = cs
                    .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
                    .Where(nativeListing =>
                        nativeListing.MarketCountryCode == "US"
                        && (
                            nativeListing.IsDirectoryListed
                            && nativeListing.Id != UsEquityDirectory.MainLine(cs).Id
                        )
                    )
                    .Select(nativeListing => nativeListing.Ticker)
                    .ToList(),
            })
            .FirstOrDefaultAsync();
        return (identity?.Ticker, identity?.SecondaryTickers ?? []);
    }

    // Moved rows take positions other rows still hold, and (accession, position) is unique, so they
    // leave through negative ones first.
    private async Task LeaveOldPositions(InsiderFamilyChange change)
    {
        if (change.Renumbered.Count == 0)
            return;
        var ids = change.Renumbered.Select(row => row.Id).ToList();
        await _transactionRepository
            .GetAll()
            .IgnoreQueryFilters()
            .Where(row => ids.Contains(row.Id))
            .ExecuteUpdateAsync(setters =>
                setters.SetProperty(row => row.TransactionOrder, row => -1 - row.TransactionOrder)
            );
    }

    // Before the commit, the database must hold what was there, less the planned removals, plus the
    // planned additions, each position once; and the family must still be the one that was read.
    private async Task VerifyStored(
        InsiderFamilyChange change,
        InsiderFamilyMember seed,
        InsiderFamilyWriter writer
    )
    {
        var accessions = change.Members.Select(member => member.AccessionNumber).ToList();
        var stored = (
            await _transactionRepository
                .GetAll()
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(row => accessions.Contains(row.AccessionNumber))
                .ToListAsync()
        )
            .Select(InsiderStoredRow.Of)
            .ToList();
        var expected = change
            .After.SelectMany(member => member.Value)
            .Select(InsiderStoredRow.Of)
            .ToHashSet();
        var survivors = change
            .Before.Select(row => row.Id)
            .Except(change.Removed.Select(row => row.Id))
            .Concat(change.Added.Select(row => row.Id))
            .ToHashSet();
        var unexplained = stored.Count(row => row.IsReported && !survivors.Contains(row.Id));
        var positions = stored
            .Select(row => (row.AccessionNumber, row.Position))
            .Distinct()
            .Count();
        if (
            stored.Count != expected.Count
            || !expected.SetEquals(stored)
            || unexplained > 0
            || positions != stored.Count
        )
            throw new InvalidOperationException(
                $"Insider family of {change.Members[0].AccessionNumber} does not hold the planned rows; rolled back"
            );

        // What the rows count for hangs on the same trades in other filings, so those must be as they
        // were judged too: one that arrived or went since would leave a trade counted twice or not.
        var counterparts = InsiderFamilyWriter.SameTrades(
            change,
            await writer.LoadCounterparts(change, asStored: true)
        );
        if (!Identities(counterparts).SequenceEqual(Identities(change.Counterparts)))
            throw new DbUpdateConcurrencyException(
                $"A filing repeating trades of {change.Members[0].AccessionNumber} changed while it was read"
            );

        // Asked of the database, as an amendment may have arrived since the pass began.
        if (change.After[seed].Count == 0)
            return;
        var families = await NewWriter(null)
            .FindFamilies(
                InsiderFamilyMember.FromStored(
                    change.After[seed],
                    seed.Root,
                    renumber: true,
                    _logger
                ),
                arriving: false,
                renumber: true
            );
        if (
            families
                .SelectMany(family => family.Members)
                .Any(member => !accessions.Contains(member.AccessionNumber))
        )
            throw new DbUpdateConcurrencyException(
                $"Insider family of {seed.AccessionNumber} changed while it was read"
            );

        static IEnumerable<string> Identities(IEnumerable<InsiderTransaction> rows) =>
            rows.Select(InsiderStoredRow.Of)
                .Select(row => row.Identity + row.Holding)
                .Order(StringComparer.Ordinal);
    }

    /// <summary>
    /// Shows what <see cref="Run"/> would do to the stored filings, from their stored XML and through
    /// the same code, and writes nothing. <paramref name="onRepair"/> receives each family that would
    /// change or needs a look; the changed ones are the writing pass's plan. EDGAR is not asked, so a
    /// filing without stored XML is only counted.
    /// </summary>
    public async Task<InsiderRepairReport> DryRun(
        Func<InsiderFamilyRepair, Task> onRepair,
        Func<InsiderRepairReport, Task> onProgress = null,
        IReadOnlyCollection<string> accessions = null,
        TimeSpan batchPause = default,
        CancellationToken cancellationToken = default
    )
    {
        var report = new InsiderRepairReport();
        var writer = NewWriter(await LoadOwnersWithAmendments(cancellationToken));
        // Filings shown already with the family of another one.
        var shown = new HashSet<string>();
        await foreach (var batch in StoredFilings(accessions, cancellationToken))
        {
            foreach (var accession in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (await PlanFamily(accession, writer, report, shown) is not { } repair)
                        continue;
                    report.Add(repair);
                    if (repair.NeedsALook)
                        await onRepair(repair);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    report.Failed++;
                    _logger.LogWarning(ex, "Dry run failed for {AccessionNumber}", accession);
                }
                finally
                {
                    // Dropping the staged entities unsaved is what makes this a dry run.
                    _dbContext.ChangeTracker.Clear();
                }
            }
            if (onProgress != null)
                await onProgress(report);
            if (batchPause > TimeSpan.Zero)
                await Task.Delay(batchPause, cancellationToken);
        }
        return report;
    }

    private async Task<InsiderFamilyRepair> PlanFamily(
        string accession,
        InsiderFamilyWriter writer,
        InsiderRepairReport report,
        HashSet<string> shown
    )
    {
        if (shown.Contains(accession))
            return null;
        report.FilingsRead++;
        var seed = await writer.LoadMember(accession, renumber: true);
        if (seed == null)
        {
            // No row tells its filing date, owner or issuer, so only ingestion can bring it back.
            var root = await writer.ReadDocument(accession);
            report.RowlessFilings++;
            report.RowlessSourceRows += new[] { "nonDerivativeTable", "derivativeTable" }.Sum(
                table => root?.Element(table)?.Elements().Count() ?? 0
            );
            return null;
        }
        if (seed.Root == null)
        {
            report.UnreadableDocuments++;
            return null;
        }
        var (change, _) = await Stage(
            seed,
            writer,
            new InsiderFilingReprocessResult(),
            price: false
        );
        // The whole family, once, whichever of its filings was asked for.
        if (change.Members.Count > 1)
            shown.UnionWith(change.Members.Select(member => member.AccessionNumber));
        report.FilingsRead += change.Members.Count - 1;
        report.TradesWithoutUsableDate += change.Members.Sum(member => member.Dropped.Count);
        report.UnmatchedFilings += change.Members.Count(member =>
            member.Root != null && !member.FromDocument
        );
        if (change.Members.Any(member => member.IsAmendment))
            report.FamiliesWithAmendments++;
        return InsiderFamilyRepair.Of(change);
    }

    // Paged by id: an accession's text order depends on the database collation.
    private async IAsyncEnumerable<List<string>> StoredFilings(
        IReadOnlyCollection<string> accessions,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        if (accessions != null)
        {
            foreach (var chunk in accessions.Distinct().Chunk(DryRunPageSize))
                yield return [.. chunk];
            yield break;
        }
        Guid? last = null;
        while (true)
        {
            var page = await _filingRepository
                .GetAll()
                .Where(filing => filing.ContentId != null && (last == null || filing.Id > last))
                .OrderBy(filing => filing.Id)
                .Select(filing => new { filing.Id, filing.AccessionNumber })
                .Take(DryRunPageSize)
                .ToListAsync(cancellationToken);
            if (page.Count == 0)
                yield break;
            last = page[^1].Id;
            yield return page.Select(filing => filing.AccessionNumber).ToList();
        }
    }

    // EDGAR lists a filing under every company it names, so before the import checked the issuer a
    // company that reported its own stake in another issuer took that issuer's rows (Shopify
    // showing a subsidiary's Klaviyo warrant exercises as its insider trades). The document names
    // the issuer: the rows move to it, an original with its amendments, or go when the directory does
    // not hold it; those filings are returned. Where the issuer already holds an amendment or original
    // these would pair with, all stay with the holder, since beside it a trade would be listed twice.
    private async Task<List<InsiderFamilyMember>> PutUnderTheIssuerNamed(
        List<InsiderFilingFamily> families,
        InsiderFilingReprocessResult result
    )
    {
        var members = families.SelectMany(family => family.Members).ToList();
        var misplaced = new List<(InsiderFamilyMember Member, EquityIssuer Holder, string Cik)>();
        foreach (var member in members.Where(member => member.Root != null))
        {
            var issuerCik = InsiderFilingParser.GetIssuerCik(member.Root);
            // Pre-XML filings name no issuer and stay with the feed that surfaced them.
            if (string.IsNullOrEmpty(issuerCik))
                continue;
            var holder = await _dbContext.Set<EquityIssuer>().FindAsync(member.IssuerId);
            if (holder == null || HasCik(holder, issuerCik))
                continue;
            // Proof of the mechanism, not just a difference: an issuer merged into its successor
            // keeps rows whose documents name the retired CIK, and those must never move or go.
            if (
                InsiderFilingParser
                    .GetReportingOwnerCiks(member.Root)
                    .Any(cik => HasCik(holder, cik))
            )
                misplaced.Add((member, holder, issuerCik));
        }

        var foreign = new List<InsiderFamilyMember>();
        foreach (var filings in misplaced.GroupBy(filing => filing.Cik))
        {
            var moving = filings.Select(filing => filing.Member).ToList();
            var accessions = string.Join(", ", moving.Select(member => member.AccessionNumber));
            var holderCik = filings.First().Holder.Cik;
            var rowCount = moving.Sum(member => member.Stored.Count);
            var named =
                await _issuerRepository.GetByAnyCik(filings.Key)
                ?? await _issuerRepository.GetByAnyCik(filings.Key.PadLeft(10, '0'));
            if (named == null)
            {
                foreach (var family in families)
                    family.Members.RemoveAll(moving.Contains);
                foreign.AddRange(moving);
                result.ForeignIssuerRowsRemoved += rowCount;
                _logger.LogInformation(
                    "Insider reprocess: {Accessions}: {RowCount} rows held under reporting owner {HolderCik} go; issuer {IssuerCik} is outside the directory",
                    accessions,
                    rowCount,
                    holderCik,
                    filings.Key
                );
                continue;
            }

            if (await PairsAtTheIssuer(moving, members, named))
            {
                result.HeldForPairing += rowCount;
                _logger.LogInformation(
                    "Insider reprocess: {Accessions}: {RowCount} rows stay under reporting owner {HolderCik}; issuer {IssuerCik} holds the amendment or original they pair with",
                    accessions,
                    rowCount,
                    holderCik,
                    filings.Key
                );
                continue;
            }

            foreach (var member in moving)
                member.MoveTo(named.Id);
            result.Reattributed += rowCount;
            _logger.LogInformation(
                "Insider reprocess: {Accessions}: {RowCount} rows move from reporting owner {HolderCik} to issuer {IssuerCik}",
                accessions,
                rowCount,
                holderCik,
                filings.Key
            );
        }
        families.RemoveAll(family => family.Members.Count == 0);
        return foreign;
    }

    // Pairing was scoped to the holder when these rows were stored, so an amendment and its original
    // taken by different companies never met; moved beside its counterpart the trade would be listed
    // twice. Filings that move together are paired already.
    private async Task<bool> PairsAtTheIssuer(
        List<InsiderFamilyMember> moving,
        List<InsiderFamilyMember> members,
        EquityIssuer named
    )
    {
        var together = members.Select(member => member.AccessionNumber).ToList();
        foreach (var member in moving)
        {
            // An amendment that states no original date pairs with nothing.
            if (member.IsAmendment && member.OriginalFilingDate == null)
                continue;
            var claimed = member
                .Before.Select(row => row.Claim)
                .Where(claim => claim != null)
                .Distinct()
                .ToList();
            var counterpart = InsiderTransactionRepository.PairingCounterpart(
                member.OwnerId,
                named.Id,
                member.Form,
                member.FilingDate,
                member.OriginalFilingDate,
                InsiderAmendmentPairing.OriginalDateShiftToleranceDays
            );
            if (
                await _transactionRepository
                    .GetAll()
                    .IgnoreQueryFilters()
                    .Where(counterpart)
                    .AnyAsync(row =>
                        !together.Contains(row.AccessionNumber)
                        && !claimed.Contains(row.AccessionNumber)
                    )
            )
                return true;
        }
        return false;
    }

    private static bool HasCik(EquityIssuer issuer, string cik) =>
        new[] { issuer.Cik }
            .Concat(issuer.SecondaryCiks ?? [])
            .Any(own =>
                !string.IsNullOrEmpty(own)
                && string.Equals(own.TrimStart('0'), cik, StringComparison.Ordinal)
            );

    // Returns the parsed ownership root for a filing — from the cached XML when
    // present, otherwise fetched from EDGAR (and cached). On failure records an
    // attempt and, past the retry ceiling, gives up: the filing is marked
    // NotPresent and its rows are advanced so the run can terminate.
    private async Task<XElement> GetOwnershipRoot(
        string accession,
        List<InsiderTransaction> rows,
        InsiderFilingReprocessResult result
    )
    {
        // Eager-load the cached blob so a cache hit is a single query, not three lazy ones.
        var filing = await _filingRepository
            .GetByAccessionNumber(accession)
            .Include(f => f.Content)
                .ThenInclude(c => c.FileContent)
            .FirstOrDefaultAsync();

        if (filing is { CaptureStatus: InsiderFilingCaptureStatus.Captured, ContentId: not null })
        {
            var raw = GzipCompressor.Decompress(await _fileManager.GetContent(filing.Content));
            var cachedRoot = InsiderFilingParser.TryGetOwnershipRoot(Encoding.UTF8.GetString(raw));
            if (cachedRoot != null)
                return cachedRoot;
            // Cached blob is corrupt/unparseable — fall through to a fresh re-fetch rather
            // than returning null forever (which would re-select this filing every run).
        }

        var issuerCik = rows[0].Issuer?.Cik;
        if (!string.IsNullOrEmpty(issuerCik))
        {
            var fetched = await _secEdgarClient.GetDocumentContent(accession, issuerCik);
            var root = InsiderFilingParser.TryGetOwnershipRoot(fetched);
            if (root != null)
            {
                result.Fetched++;
                await CacheFiling(filing, accession, root);
                return root;
            }
        }

        RecordFailure(filing, accession, rows, result);
        return null;
    }

    private async Task CacheFiling(InsiderFiling filing, string accession, XElement root)
    {
        var rawBytes = Encoding.UTF8.GetBytes(root.ToString(SaveOptions.DisableFormatting));
        var compressed = GzipCompressor.Compress(rawBytes);
        var filingForm = InsiderFilingParser.ParseOwnershipForm(
            root.Element("documentType")?.Value
        );
        var file = await _fileManager.SaveInternalFile(
            compressed,
            accession,
            "gz",
            "application/gzip"
        );

        var isNew = filing == null;
        filing ??= new InsiderFiling { AccessionNumber = accession };
        filing.FilingForm = filingForm;
        filing.Content = file;
        filing.UncompressedSize = rawBytes.Length;
        filing.CaptureStatus = InsiderFilingCaptureStatus.Captured;
        InsiderFilingParser.StampHoldingAttribution(filing, root);
        // Added once its file is attached: a file attached to a tracked row is taken for a stored one.
        if (isNew)
            _filingRepository.Add(filing);
    }

    private void RecordFailure(
        InsiderFiling filing,
        string accession,
        List<InsiderTransaction> rows,
        InsiderFilingReprocessResult result
    )
    {
        result.Failed++;

        if (filing == null)
        {
            filing = new InsiderFiling
            {
                AccessionNumber = accession,
                CaptureStatus = InsiderFilingCaptureStatus.NotChecked,
            };
            _filingRepository.Add(filing);
        }

        filing.CaptureAttempts++;
        if (filing.CaptureAttempts < MaxCaptureAttempts)
            return;

        // Out of retries — stop selecting this filing so the run can finish. Its
        // rows keep their existing (possibly Unknown) classification.
        filing.CaptureStatus = InsiderFilingCaptureStatus.NotPresent;
        foreach (var row in rows)
            row.ParserVersion = InsiderTransaction.CurrentParserVersion;
    }
}

using System.Text;
using System.Xml.Linq;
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
    private const int CloseLookbackDays = 10;

    // After this many failed fetch/parse attempts a filing is marked NotPresent and
    // its rows are advanced to the current version, so a permanently-unfetchable
    // filing can't keep the run from terminating.
    private const int MaxCaptureAttempts = 3;

    private readonly InsiderTransactionRepository _transactionRepository;
    private readonly InsiderFilingRepository _filingRepository;
    private readonly EquityDailyStockPriceRepository _dailyStockPriceRepository;
    private readonly StockSplitRepository _stockSplitRepository;
    private readonly EquityIssuerRepository _issuerRepository;
    private readonly InsiderTransactionPriceValidator _validator;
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
        _dailyStockPriceRepository = dailyStockPriceRepository;
        _stockSplitRepository = stockSplitRepository;
        _issuerRepository = issuerRepository;
        _validator = validator;
        _secEdgarClient = secEdgarClient;
        _fileManager = fileManager;
        _dbContext = dbContext;
        _logger = logger;
    }

    /// <param name="batchPause">
    /// Waited after each committed batch, so a drain of every stored filing leaves the database room
    /// for other writers; the backoffice run passes none.
    /// </param>
    public async Task<InsiderFilingReprocessResult> Run(
        Func<InsiderFilingReprocessResult, Task> onProgress = null,
        CancellationToken cancellationToken = default,
        TimeSpan batchPause = default
    )
    {
        await ReleaseLaterFiledOriginalClaims(cancellationToken);
        await ClearProvenCrossFamilyClaims(cancellationToken);

        // Snapshot of the work-set for the progress bar. The live ingest worker may
        // stamp new rows at the current version while this runs; harmless — Processed
        // can briefly nudge past Total and self-corrects.
        var staleTransactionFilingCount = await _transactionRepository
            .GetAll()
            .IgnoreQueryFilters()
            .Where(t =>
                t.TransactionCode != TransactionCode.IngestMarker
                && t.ParserVersion < InsiderTransaction.CurrentParserVersion
            )
            .Select(t => t.AccessionNumber)
            .Distinct()
            .CountAsync();
        var rowlessUnknownFilingCount = await RowlessUnknownCapturedFilings().CountAsync();
        var result = new InsiderFilingReprocessResult
        {
            Total = staleTransactionFilingCount + rowlessUnknownFilingCount,
        };

        if (result.Total == 0)
            return result;

        _dbContext.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));

        try
        {
            await ReprocessRowlessFilingForms(result, onProgress, cancellationToken);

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
                    .Where(t =>
                        t.TransactionCode != TransactionCode.IngestMarker
                        && t.ParserVersion < InsiderTransaction.CurrentParserVersion
                    )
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

                var attempted = 0;
                foreach (var accession in accessions)
                {
                    if (cancellationToken.IsCancellationRequested)
                        break;
                    attempted++;
                    try
                    {
                        await ReprocessFiling(accession, result);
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
                    }
                }

                try
                {
                    await _transactionRepository.SaveChanges();
                    // Count only filings actually attempted this batch (successes + failures).
                    // Cancellation can break the loop early, so the remaining accessions were
                    // never tried and must not be credited as processed.
                    result.Processed += attempted;
                }
                catch (DbUpdateException ex)
                {
                    // A concurrent ingest or reprocess run inserted one of these filings' cache
                    // rows first, so this batch's duplicate-accession insert is rejected by the
                    // unique index. That cache write is best-effort, but the batch's transaction
                    // updates (parser-version advances, reclassifications, price repairs) are
                    // not — detaching the pending filing/file inserts and re-saving lets the
                    // transaction work commit instead of being discarded with the conflict (#2454).
                    if (await TryCommitWithoutPendingCacheInserts())
                    {
                        result.Processed += attempted;
                    }
                    else
                    {
                        _logger.LogWarning(
                            ex,
                            "Insider filing reprocess batch save failed; retrying next run"
                        );
                        foreach (var accession in accessions)
                            failedThisRun.Add(accession);
                    }
                }
                finally
                {
                    _dbContext.ChangeTracker.Clear();
                }

                _logger.LogInformation(
                    "Insider filing reprocess: {Processed}/{Total} filings, reclassified={Reclassified}, repaired={Repaired}, dates corrected={DatesCorrected}, 10b5-1 stamped={Rule10b5Stamped}, failed={Failed}",
                    result.Processed,
                    result.Total,
                    result.Reclassified,
                    result.Repaired,
                    result.DatesCorrected,
                    result.Rule10b5Stamped,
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

    // Pairing once let an amendment claim a Form filed after it and delete that later filing's
    // trades. Both filings' rows go, so the filing-list reconciliation reads them again from
    // EDGAR: the later Form returns as its own report, and the amendment pairs with an original
    // filed no later than itself. Each cycle checks, so a claim written by a worker still on the
    // old pairing during a rollout is undone too. Retire once this finds no claim on prod and no
    // worker older than the guard can run.
    private async Task ReleaseLaterFiledOriginalClaims(CancellationToken cancellationToken)
    {
        var rows = _transactionRepository.GetAll().IgnoreQueryFilters();
        var claims = await rows.Where(amendment =>
                amendment.SupersededAccessionNumber != null
                && rows.Any(original =>
                    original.AccessionNumber == amendment.SupersededAccessionNumber
                    && original.FilingDate > amendment.FilingDate
                )
            )
            .Select(amendment => new
            {
                amendment.AccessionNumber,
                amendment.SupersededAccessionNumber,
            })
            .Distinct()
            .ToListAsync(cancellationToken);
        if (claims.Count == 0)
            return;

        var accessions = claims
            .SelectMany(claim => new[] { claim.AccessionNumber, claim.SupersededAccessionNumber })
            .Distinct()
            .ToList();
        var deleted = await rows.Where(row => accessions.Contains(row.AccessionNumber))
            .ExecuteDeleteAsync(cancellationToken);
        _logger.LogInformation(
            "Released {Count} insider amendment claim(s) on filings submitted after the amendment; {Rows} row(s) dropped for re-ingest",
            claims.Count,
            deleted
        );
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
    // workset, so stamp their authoritative form family in a separate bounded pass.
    private IQueryable<InsiderFiling> RowlessUnknownCapturedFilings()
    {
        return _filingRepository
            .GetAll()
            .Where(f =>
                f.FilingForm == InsiderOwnershipForm.Unknown
                && f.CaptureStatus == InsiderFilingCaptureStatus.Captured
                && f.ContentId != null
                && !_transactionRepository
                    .GetAll()
                    .IgnoreQueryFilters()
                    .Any(t => t.AccessionNumber == f.AccessionNumber)
            );
    }

    private async Task ReprocessRowlessFilingForms(
        InsiderFilingReprocessResult result,
        Func<InsiderFilingReprocessResult, Task> onProgress,
        CancellationToken cancellationToken
    )
    {
        var failedThisRun = new HashSet<string>();
        while (!cancellationToken.IsCancellationRequested)
        {
            var accessions = await RowlessUnknownCapturedFilings()
                .Where(f => !failedThisRun.Contains(f.AccessionNumber))
                .Select(f => f.AccessionNumber)
                .OrderBy(accession => accession)
                .Take(BatchSize)
                .ToListAsync(cancellationToken);
            if (accessions.Count == 0)
                break;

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
                        failedThisRun.Add(accession);
                        result.Failed++;
                        continue;
                    }

                    filing.FilingForm = filingForm;
                    result.Processed++;
                }
                catch (Exception ex)
                {
                    failedThisRun.Add(accession);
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

    // Re-saves the batch after detaching the best-effort filing/file cache inserts that a
    // concurrent run beat us to (the unique-accession conflict). Those cache rows are
    // regenerable — re-fetched on a later pass — but the batch's transaction updates are the
    // run's real work and must survive a duplicate filing insert. The only rows this manager
    // ever stages as inserts are the cached InsiderFiling and its File; the transaction
    // updates are tracked as modifications, so detaching the inserts leaves them intact.
    // Returns false when there is nothing pending to drop (an unrelated failure) or the
    // retry still fails, leaving the original discard-and-retry-next-run behaviour in place.
    private async Task<bool> TryCommitWithoutPendingCacheInserts()
    {
        var pendingInserts = _dbContext
            .ChangeTracker.Entries()
            .Where(e => e.State == EntityState.Added)
            .ToList();
        if (pendingInserts.Count == 0)
            return false;

        foreach (var entry in pendingInserts)
            entry.State = EntityState.Detached;

        try
        {
            await _transactionRepository.SaveChanges();
            return true;
        }
        catch (DbUpdateException)
        {
            return false;
        }
    }

    private async Task ReprocessFiling(string accession, InsiderFilingReprocessResult result)
    {
        // Eager-load the issuer so the (possible) EDGAR re-fetch reads CommonStock.Cik
        // without a per-filing lazy-load query.
        var rows = await _transactionRepository
            .GetByAccessionNumber(accession)
            .IgnoreQueryFilters()
            .Include(t => t.Issuer)
            .OrderBy(t => t.TransactionOrder)
            .ToListAsync();
        if (rows.Count == 0)
            return;

        var root = await GetOwnershipRoot(accession, rows, result);
        if (root == null)
            return;
        if (!await KeepUnderTheIssuerNamed(root, rows, accession, result))
            return;

        var first = rows[0];
        var filing = new FilingData
        {
            AccessionNumber = accession,
            FilingDate = first.FilingDate,
            Form = root.Element("documentType")?.Value?.Trim(),
            // periodOfReport is the authoritative fallback used by the parser when a
            // filer keyed an impossible transaction date. Falling back to the stored
            // date preserves legacy behavior only for malformed documents that omit it.
            ReportDate = InsiderFilingParser.ParsePeriodOfReport(root) ?? first.TransactionDate,
        };
        var filingForm = InsiderFilingParser.ParseOwnershipForm(filing.Form);
        var isAmendment = filing.Form?.Contains("/A", StringComparison.OrdinalIgnoreCase) == true;
        var originalFilingDate = isAmendment
            ? InsiderFilingParser.ParseDateOfOriginalSubmission(root)
            : null;

        // Family and amendment identity are document-level facts, so stamp every
        // stored row even when the current parser produces fewer rows than an
        // older version and some rows cannot be mapped by order.
        var ownerRelationship = InsiderFilingParser.ParseOwnerRelationship(root);
        foreach (var row in rows)
        {
            row.OwnerRelationship = ownerRelationship;
            row.FilingForm = filingForm;
            row.IsAmendment = isAmendment;
            row.OriginalFilingDate = originalFilingDate;
        }

        var storedFiling = await _filingRepository
            .GetByAccessionNumber(accession)
            .FirstOrDefaultAsync();
        if (storedFiling != null)
            storedFiling.FilingForm = filingForm;

        // Retain rejected source rows while reconstructing the filing's original positions.
        var parsed = InsiderFilingParser.ParseTransactionsForReplay(
            root,
            new InsiderOwner { Id = first.InsiderOwnerId },
            first.EquityIssuerId,
            filing,
            isAmendment
        );
        // A legacy parse may have compacted rejected rows; require immutable evidence
        // before copying any row-level field from the source.
        var matchedRows = InsiderFilingRowMatches.Match(rows, parsed);

        // Older ingest code manufactured an Other/"No Securities Owned" row for
        // every valid zero-row parse. When the cached XML confirms there are still
        // no rows, convert that fake holding into the versioned non-section marker
        // and clear any wholesale-era claim it carried.
        if (parsed.Count == 0 && rows.All(IsLegacyEmptyParseMarker))
        {
            foreach (var row in rows)
            {
                row.TransactionCode = TransactionCode.IngestMarker;
                row.SecurityTitle = null;
                row.SupersededAccessionNumber = null;
                row.ParserVersion = InsiderTransaction.CurrentParserVersion;
                result.Reclassified++;
            }
            return;
        }

        // Unmatched rows keep their row-level data and advance once, avoiding a retry storm.
        // Document identity above remains grounded even when row identity is ambiguous.
        if (matchedRows.Count != rows.Count)
        {
            _logger.LogWarning(
                "Insider reprocess: {AccessionNumber} matched {MatchedCount} of {StoredCount} rows against {ParsedCount} source rows; unmatched rows keep prior data",
                accession,
                matchedRows.Count,
                rows.Count,
                parsed.Count
            );
        }

        foreach (var row in rows)
        {
            if (matchedRows.TryGetValue(row.Id, out var reparsed))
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
                // Transient one-for-one evidence for the derivative price check below; not stored.
                row.UnderlyingShares = reparsed.UnderlyingShares;
                row.ExercisePrice = reparsed.ExercisePrice;
            }
        }

        // Date corrections must land before close lookup so price validation uses the
        // repaired trading day rather than the impossible source typo.
        var usableRows = rows.Where(row =>
                matchedRows.ContainsKey(row.Id)
                && InsiderFilingParser.IsPlausibleTransactionDate(
                    row.TransactionDate,
                    row.FilingDate
                )
            )
            .ToList();
        var bars = await FetchBars(first.EquityIssuerId, usableRows);
        var splits = await _stockSplitRepository
            .GetEffectiveByStock(first.EquityIssuerId, DateOnly.FromDateTime(DateTime.UtcNow))
            .ToListAsync();
        var identity = await _dbContext
            .Set<EquityIssuer>()
            .Where(cs => cs.Id == first.EquityIssuerId)
            .Select(cs => new
            {
                Ticker = cs.Presentation.Listing.Ticker,
                SecondaryTickers = cs
                    .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
                    .Where(nativeListing =>
                        nativeListing.MarketCountryCode == "US"
                        && (
                            nativeListing.IsDirectoryListed
                            && nativeListing.Id != cs.Presentation.EquityListingId
                        )
                    )
                    .Select(nativeListing => nativeListing.Ticker)
                    .ToList(),
            })
            .FirstOrDefaultAsync();

        foreach (var row in rows)
        {
            if (!usableRows.Contains(row))
            {
                row.ParserVersion = InsiderTransaction.CurrentParserVersion;
                continue;
            }
            bars.TryGetValue(row.TransactionDate, out var barRow);
            var bar = InsiderDailyBars.Build(
                barRow?.Close,
                barRow?.Low,
                barRow?.High,
                row.TransactionDate,
                splits,
                identity?.Ticker,
                identity?.SecondaryTickers ?? []
            );

            var evaluation = _validator.Evaluate(
                row.ReportedPricePerShare,
                row.Shares,
                row.SecurityKind,
                row.SecurityTitle,
                bar,
                row.Notes,
                row.UnderlyingShares,
                row.ExercisePrice
            );
            row.PricePerShare = evaluation.EffectivePrice;
            row.IsPriceValid = evaluation.IsPriceValid;
            row.PriceWasRepaired = evaluation.WasRepaired;
            if (evaluation.WasRepaired)
                result.Repaired++;

            row.ParserVersion = InsiderTransaction.CurrentParserVersion;
        }
    }

    // EDGAR lists a filing under every company it names, so before the import checked the issuer a
    // company that reported its own stake in another issuer took that issuer's rows (Shopify
    // showing a subsidiary's Klaviyo warrant exercises as its insider trades). The document names
    // the issuer: the rows move to it, or go when the directory does not hold it. Amendment pairing
    // is the import's: where the issuer already holds the filing's amendment or original, the rows
    // stay with the holder, since beside their counterpart the trade would be listed twice. False
    // when they went.
    private async Task<bool> KeepUnderTheIssuerNamed(
        XElement root,
        List<InsiderTransaction> rows,
        string accession,
        InsiderFilingReprocessResult result
    )
    {
        var issuerCik = InsiderFilingParser.GetIssuerCik(root);
        // Pre-XML filings name no issuer and stay with the feed that surfaced them.
        if (string.IsNullOrEmpty(issuerCik))
            return true;

        var holder = rows[0].Issuer;
        if (holder == null || HasCik(holder, issuerCik))
            return true;
        // Proof of the mechanism, not just a difference: an issuer merged into its successor
        // keeps rows whose documents name the retired CIK, and those must never move or go.
        if (!InsiderFilingParser.GetReportingOwnerCiks(root).Any(cik => HasCik(holder, cik)))
            return true;

        var named =
            await _issuerRepository.GetByAnyCik(issuerCik)
            ?? await _issuerRepository.GetByAnyCik(issuerCik.PadLeft(10, '0'));
        if (named == null)
        {
            _transactionRepository.Delete(rows);
            result.ForeignIssuerRowsRemoved += rows.Count;
            _logger.LogInformation(
                "Insider reprocess: {AccessionNumber} removed {RowCount} rows held under reporting owner {HolderCik}; issuer {IssuerCik} is outside the directory",
                accession,
                rows.Count,
                holder.Cik,
                issuerCik
            );
            return false;
        }

        if (await PairsAtTheIssuer(root, rows, accession, named))
        {
            result.HeldForPairing += rows.Count;
            _logger.LogInformation(
                "Insider reprocess: {AccessionNumber} left {RowCount} rows under reporting owner {HolderCik}; issuer {IssuerCik} holds the amendment or original they pair with",
                accession,
                rows.Count,
                holder.Cik,
                issuerCik
            );
            return true;
        }

        foreach (var row in rows)
        {
            row.EquityIssuerId = named.Id;
            row.Issuer = named;
        }
        result.Reattributed += rows.Count;
        _logger.LogInformation(
            "Insider reprocess: {AccessionNumber} moved {RowCount} rows from reporting owner {HolderCik} to issuer {IssuerCik}",
            accession,
            rows.Count,
            holder.Cik,
            issuerCik
        );
        return true;
    }

    // Pairing was scoped to the holder when these rows were stored, so an amendment and its
    // original taken by different companies never met; moved beside its counterpart the trade
    // would be listed twice. A pair the amendment already claims is settled and moves as it is.
    // A batch saves once, so rows it has already moved are read from the change tracker.
    private async Task<bool> PairsAtTheIssuer(
        XElement root,
        List<InsiderTransaction> rows,
        string accession,
        EquityIssuer named
    )
    {
        var form = root.Element("documentType")?.Value?.Trim();
        var isAmendment = form?.Contains("/A", StringComparison.OrdinalIgnoreCase) == true;
        var originalFilingDate = isAmendment
            ? InsiderFilingParser.ParseDateOfOriginalSubmission(root)
            : null;
        // An amendment that states no original date pairs with nothing.
        if (isAmendment && originalFilingDate == null)
            return false;

        var claimed = rows.Select(row => row.SupersededAccessionNumber)
            .Where(claim => claim != null)
            .Distinct()
            .ToList();
        var counterpart = InsiderTransactionRepository.PairingCounterpart(
            rows[0].InsiderOwnerId,
            named.Id,
            InsiderFilingParser.ParseOwnershipForm(form),
            rows[0].FilingDate,
            originalFilingDate,
            InsiderAmendmentPairing.OriginalDateShiftToleranceDays
        );
        var movedInThisBatch = _dbContext
            .ChangeTracker.Entries<InsiderTransaction>()
            .Where(entry => entry.State != EntityState.Deleted)
            .Select(entry => entry.Entity)
            .AsQueryable()
            .Where(counterpart)
            .Any(row => row.AccessionNumber != accession && !claimed.Contains(row.AccessionNumber));
        return movedInThisBatch
            || await _transactionRepository
                .GetAll()
                .IgnoreQueryFilters()
                .Where(counterpart)
                .AnyAsync(row =>
                    row.AccessionNumber != accession && !claimed.Contains(row.AccessionNumber)
                );
    }

    private static bool HasCik(EquityIssuer issuer, string cik) =>
        new[] { issuer.Cik }
            .Concat(issuer.SecondaryCiks ?? [])
            .Any(own =>
                !string.IsNullOrEmpty(own)
                && string.Equals(own.TrimStart('0'), cik, StringComparison.Ordinal)
            );

    private static bool IsLegacyEmptyParseMarker(InsiderTransaction row)
    {
        return row.TransactionCode == TransactionCode.Other
            && row.SecurityTitle == "No Securities Owned"
            && row.Shares == 0;
    }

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

        if (filing == null)
        {
            _filingRepository.Add(
                new InsiderFiling
                {
                    AccessionNumber = accession,
                    FilingForm = filingForm,
                    Content = file,
                    UncompressedSize = rawBytes.Length,
                    CaptureStatus = InsiderFilingCaptureStatus.Captured,
                }
            );
        }
        else
        {
            filing.FilingForm = filingForm;
            filing.Content = file;
            filing.UncompressedSize = rawBytes.Length;
            filing.CaptureStatus = InsiderFilingCaptureStatus.Captured;
        }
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

    private sealed record BarRow(decimal Close, decimal Low, decimal High);

    // The stored bars are on TODAY'S split-adjusted basis; the evaluation carries the split
    // factor so a pre-split filed price is validated on its own basis instead of "repaired".
    private async Task<Dictionary<DateOnly, BarRow>> FetchBars(
        Guid stockId,
        List<InsiderTransaction> rows
    )
    {
        if (rows.Count == 0)
            return [];
        var minDate = rows.Min(r => r.TransactionDate).AddDays(-CloseLookbackDays);
        var maxDate = rows.Max(r => r.TransactionDate);

        var prices = await _dailyStockPriceRepository
            .GetPrimarySeries()
            .Where(p =>
                p.Listing.Security.EquityIssuerId == stockId
                && p.Date >= minDate
                && p.Date <= maxDate
                && p.Volume > 0
            )
            .Select(p => new
            {
                p.Date,
                p.Close,
                p.Low,
                p.High,
            })
            .OrderByDescending(p => p.Date)
            .ToListAsync();

        var result = new Dictionary<DateOnly, BarRow>();
        foreach (var row in rows)
        {
            if (result.ContainsKey(row.TransactionDate))
                continue;
            var match = prices.FirstOrDefault(p => p.Date <= row.TransactionDate);
            if (match != null)
                result[row.TransactionDate] = new BarRow(match.Close, match.Low, match.High);
        }
        return result;
    }
}

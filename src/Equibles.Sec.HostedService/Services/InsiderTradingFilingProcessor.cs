using System.Text;
using System.Xml.Linq;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.InsiderTrading.BusinessLogic;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Media.BusinessLogic;
using Equibles.Prices.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Contracts;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Processes SEC Forms 3, 4, and 5 by parsing the ownership XML
/// into structured InsiderOwner + InsiderTransaction database records.
/// The XML→transaction parsing lives in <see cref="InsiderFilingParser"/>;
/// this processor handles fetching, owner resolution, price validity, raw-XML
/// capture, and persistence.
/// </summary>
public class InsiderTradingFilingProcessor : IFilingProcessor
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<InsiderTradingFilingProcessor> _logger;
    private readonly ErrorReporter _errorReporter;

    public InsiderTradingFilingProcessor(
        IServiceScopeFactory scopeFactory,
        ILogger<InsiderTradingFilingProcessor> logger,
        ErrorReporter errorReporter
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _errorReporter = errorReporter;
    }

    public bool CanProcess(DocumentType documentType)
    {
        return documentType == DocumentType.FormFour
            || documentType == DocumentType.FormThree
            || documentType == DocumentType.FormFive
            || documentType == DocumentType.FormFourA
            || documentType == DocumentType.FormThreeA
            || documentType == DocumentType.FormFiveA;
    }

    public async Task<HashSet<string>> FilterKnownAccessions(
        IReadOnlyCollection<string> accessionNumbers
    )
    {
        if (accessionNumbers.Count == 0)
            return [];

        await using var scope = _scopeFactory.CreateAsyncScope();
        var transactionRepository =
            scope.ServiceProvider.GetRequiredService<InsiderTransactionRepository>();

        // An accession is "known" when it has a row of its own, a marker included: the re-read
        // brings a stale marker up to date from its stored XML. A supersession claim never makes an
        // original known: older wholesale deletion may have removed rows the amendment did not
        // restate, so replay must be allowed to restore them.
        var candidates = accessionNumbers.ToList();
        var knownByOwnRows = await transactionRepository
            .GetAll()
            .IgnoreQueryFilters()
            .Where(t => candidates.Contains(t.AccessionNumber))
            .Select(t => t.AccessionNumber)
            .Distinct()
            .ToListAsync();

        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var accession in knownByOwnRows)
            result.Add(accession);
        return result;
    }

    public async Task<bool> Process(FilingData filing, EquityIssuer companyOutContext)
    {
        // Capture IDs from the outer-scope entity to avoid leaking untracked entities into inner scope
        var companyId = companyOutContext.Id;
        var companyTicker = UsEquityDirectory.MainLine(companyOutContext)?.Ticker;
        var companyCiks = new List<string> { companyOutContext.Cik };
        companyCiks.AddRange(companyOutContext.SecondaryCiks);

        await using var scope = _scopeFactory.CreateAsyncScope();
        var secEdgarClient = scope.ServiceProvider.GetRequiredService<ISecEdgarClient>();
        var ownerRepository = scope.ServiceProvider.GetRequiredService<InsiderOwnerRepository>();
        var transactionRepository =
            scope.ServiceProvider.GetRequiredService<InsiderTransactionRepository>();
        var filingRepository = scope.ServiceProvider.GetRequiredService<InsiderFilingRepository>();
        var fileManager = scope.ServiceProvider.GetRequiredService<IFileManager>();
        EquityDailyStockPriceRepository dailyStockPriceRepository =
            scope.ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>();
        var priceValidator =
            scope.ServiceProvider.GetRequiredService<InsiderTransactionPriceValidator>();
        var stockSplitRepository = scope.ServiceProvider.GetRequiredService<StockSplitRepository>();

        var existingRows = await transactionRepository
            .GetByAccessionNumber(filing.AccessionNumber)
            .IgnoreQueryFilters()
            .ToListAsync();
        var staleIngestMarkers = existingRows
            .Where(row =>
                row.TransactionCode == TransactionCode.IngestMarker
                && row.ParserVersion < InsiderTransaction.CurrentParserVersion
            )
            .ToList();
        if (existingRows.Count != staleIngestMarkers.Count)
            return false;

        var runsBefore = SecEdgarClient.TransientBackoffRuns;
        var xmlContent = await secEdgarClient.GetDocumentContent(filing);
        if (string.IsNullOrWhiteSpace(xmlContent))
        {
            _logger.LogWarning(
                "Empty content for {Ticker} Form {Form} - {AccessionNumber}",
                companyTicker,
                filing.Form,
                filing.AccessionNumber
            );
            return false;
        }

        // A fresh pass that ran while the download waited on a failing EDGAR may have stored the filing.
        if (
            SecEdgarClient.TransientBackoffRuns != runsBefore
            && await transactionRepository
                .GetByAccessionNumber(filing.AccessionNumber)
                .IgnoreQueryFilters()
                .AnyAsync(row =>
                    row.TransactionCode != TransactionCode.IngestMarker
                    || row.ParserVersion >= InsiderTransaction.CurrentParserVersion
                )
        )
            return false;

        var tombstoneRepository =
            scope.ServiceProvider.GetRequiredService<FailedFilingIngestRepository>();

        var (root, deterministicSkipReason) = await TryParseOwnershipRoot(
            xmlContent,
            filing,
            companyTicker
        );
        if (root == null)
        {
            // Only content-based verdicts (identical for every feed that
            // surfaces this accession) are tombstoned; a possibly-transient
            // parse failure retries next enumeration as before.
            if (deterministicSkipReason != null)
            {
                await FilingIngestTombstones.Record(
                    tombstoneRepository,
                    companyOutContext.Cik,
                    filing,
                    deterministicSkipReason,
                    _logger
                );
            }
            return false;
        }

        // An ownership filing appears in the EDGAR submissions feed of every CIK it references —
        // the issuer and each reporting owner. When a tracked public company (e.g.
        // Carlyle) is itself a reporting owner on another issuer's filing (e.g. its
        // sale of Medline stock), that filing surfaces in the company's own feed.
        // Attributing it here would stamp the other issuer's trade onto this ticker,
        // so skip it: the filing is imported correctly when the real issuer's feed
        // is scraped.
        if (!IssuerMatchesCompany(root, companyCiks, filing, companyTicker))
            return false;

        var owner = await TryResolveOwner(root, ownerRepository, filing, companyTicker);
        if (owner == null)
        {
            // Content-based verdict: the ownership XML itself lacks a usable
            // reporting-owner identity, regardless of which feed surfaced it.
            await FilingIngestTombstones.Record(
                tombstoneRepository,
                companyOutContext.Cik,
                filing,
                "ownership XML missing reporting-owner identity",
                _logger
            );
            return false;
        }

        var isAmendment = filing.Form.Contains("/A", StringComparison.OrdinalIgnoreCase);
        var ownershipForm = InsiderFilingParser.ParseOwnershipForm(filing.Form);
        await StampFilingForm(filingRepository, filing.AccessionNumber, ownershipForm);

        var incoming = InsiderFamilyMember.Incoming(
            root,
            owner,
            companyId,
            filing,
            staleIngestMarkers
        );
        foreach (var (position, date) in incoming.Dropped)
            _logger.LogWarning(
                "{Form} {AccessionNumber} for {Ticker}: trade at position {Position} left out, its date {TransactionDate} cannot be read",
                filing.Form,
                filing.AccessionNumber,
                companyTicker,
                position,
                date
            );

        // The family queries compare authoritative form families. Resolve rows stored before the
        // family was recorded from their captured SEC XML first, or a live filing racing the replay
        // could leave a same-family legacy row permanently duplicated.
        if (!isAmendment)
        {
            await ResolveLegacyClaimForms(
                transactionRepository,
                filingRepository,
                fileManager,
                filing.AccessionNumber,
                _logger
            );
            await PrepareLegacyOriginalCandidates(
                transactionRepository,
                filingRepository,
                fileManager,
                owner,
                companyId,
                filing.FilingDate,
                _logger
            );
            await ReleaseClaimsOfEarlierAmendments(transactionRepository, filing);
        }
        else if (incoming.OriginalFilingDate is { } originalFilingDate)
        {
            await ResolveLegacyAmendmentCandidates(
                transactionRepository,
                filingRepository,
                fileManager,
                owner,
                companyId,
                originalFilingDate,
                _logger
            );
        }
        else
        {
            _logger.LogWarning(
                "{Form} {AccessionNumber} for {Ticker} carries no parseable dateOfOriginalSubmission; ingesting without superseding the original",
                filing.Form,
                filing.AccessionNumber,
                companyTicker
            );
        }

        // Cache the raw ownership XML so the filing can be re-parsed locally when the parser
        // changes, without re-fetching from EDGAR.
        await CaptureFilingXml(root, filing, filingRepository, fileManager);

        // EDGAR lists newest-first, so an amendment routinely lands before its original. The whole
        // family is reconciled on every arrival, which makes the order irrelevant.
        var family = new InsiderFamilyWriter(
            transactionRepository,
            filingRepository,
            fileManager,
            _logger
        );
        var families = await family.FindFamilies(incoming, arriving: true, renumber: false);
        var change = family.Apply(families);
        if (change.Members.Count > 1)
            _logger.LogInformation(
                "{Form} {AccessionNumber} for {Ticker} reconciled with {Count} filing(s) of original(s) {Originals}: {Replaced} stored row(s) replaced, {Restored} restored, {Unresolved} amended trade(s) unresolved",
                filing.Form,
                filing.AccessionNumber,
                companyTicker,
                change.Members.Count - 1,
                string.Join(", ", families.Select(found => found.Original ?? "unknown")),
                change.Removed.Count,
                change.Added.Count(row => row.AccessionNumber != filing.AccessionNumber),
                change.Reconciliations.Sum(reconciled => reconciled.Unresolved.Count)
            );
        foreach (var redirect in change.Redirects)
            _logger.LogInformation(
                "Amendment {AccessionNumber} for {Ticker} names original {NamedOriginal}, but its trades are those of {Original}",
                redirect.Amendment,
                companyTicker,
                redirect.NamedOriginal,
                redirect.Original
            );

        await new InsiderRowPricing(
            dailyStockPriceRepository,
            stockSplitRepository,
            priceValidator
        ).Apply(
            change.Added,
            companyId,
            companyTicker,
            companyOutContext
                .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
                .Where(nativeListing =>
                    nativeListing.MarketCountryCode == "US"
                    && (
                        nativeListing.IsDirectoryListed
                        && nativeListing.Id != UsEquityDirectory.MainLine(companyOutContext)?.Id
                    )
                )
                .Select(nativeListing => nativeListing.Ticker)
                .ToList()
        );

        // The owner may have reported these trades in another filing already (a double
        // submission, a joint report split across accessions, a re-listing), or this filing may
        // be the earlier report of trades already stored. Marked in this same save, after the
        // reconciliation above, so a replaced trade is never the report one is kept on.
        var repeated = await family.MarkRepeats(change);
        if (repeated.Count > 0)
        {
            _logger.LogInformation(
                "{Count} insider trade row(s) around {AccessionNumber} for {Ticker} repeat an earlier filing by the same owner",
                repeated.Count,
                filing.AccessionNumber,
                companyTicker
            );
        }

        await transactionRepository.SaveChanges();
        await FilingIngestTombstones.Clear(tombstoneRepository, filing.AccessionNumber, _logger);

        var imported = change
            .After[incoming]
            .Count(row => row.TransactionCode != TransactionCode.IngestMarker);
        _logger.LogInformation(
            "Imported {Count} insider transactions for {Ticker} from {Form} - {AccessionNumber}",
            imported,
            companyTicker,
            filing.Form,
            filing.AccessionNumber
        );

        // False when other filings of the family had already restated everything this one reports.
        return imported > 0 || incoming.Source.Count == 0;
    }

    private const int OriginalDateShiftToleranceDays =
        InsiderAmendmentPairing.OriginalDateShiftToleranceDays;

    // An amendment filed before this original cannot amend it. Older pairing let one claim a later
    // original and delete its rows, so such a claim is released, not honoured: the amendment returns
    // to the unresolved pool for its own original.
    private static async Task ReleaseClaimsOfEarlierAmendments(
        InsiderTransactionRepository transactionRepository,
        FilingData filing
    )
    {
        var rows = await transactionRepository
            .GetAll()
            .IgnoreQueryFilters()
            .Where(t =>
                t.SupersededAccessionNumber == filing.AccessionNumber
                && t.FilingDate < filing.FilingDate
            )
            .ToListAsync();
        foreach (var row in rows)
            row.SupersededAccessionNumber = null;
    }

    // v8 introduced FilingForm after claims already existed. Resolve an unknown
    // claimant from its captured SEC ownership XML before deciding whether it
    // suppresses an incoming original. An unreadable claimant stays unknown and
    // is ignored: a visible duplicate is safer than deleting the wrong family.
    private static async Task ResolveLegacyClaimForms(
        InsiderTransactionRepository transactionRepository,
        InsiderFilingRepository filingRepository,
        IFileManager fileManager,
        string supersededAccessionNumber,
        ILogger<InsiderTradingFilingProcessor> logger
    )
    {
        var accessions = await transactionRepository
            .GetAll()
            .IgnoreQueryFilters()
            .Where(t =>
                t.SupersededAccessionNumber == supersededAccessionNumber
                && t.FilingForm == InsiderOwnershipForm.Unknown
            )
            .Select(t => t.AccessionNumber)
            .Distinct()
            .ToListAsync();
        await ResolveLegacyFilingForms(
            transactionRepository,
            filingRepository,
            fileManager,
            accessions,
            logger
        );
    }

    private static async Task ResolveLegacyAmendmentCandidates(
        InsiderTransactionRepository transactionRepository,
        InsiderFilingRepository filingRepository,
        IFileManager fileManager,
        InsiderOwner owner,
        Guid companyId,
        DateOnly originalFilingDate,
        ILogger<InsiderTradingFilingProcessor> logger
    )
    {
        var windowEnd = originalFilingDate.AddDays(OriginalDateShiftToleranceDays);
        var accessions = await transactionRepository
            .GetAll()
            .IgnoreQueryFilters()
            .Where(t =>
                t.InsiderOwnerId == owner.Id
                && t.EquityIssuerId == companyId
                && (
                    (
                        !t.IsAmendment
                        && t.FilingDate >= originalFilingDate
                        && t.FilingDate <= windowEnd
                    ) || (t.IsAmendment && t.OriginalFilingDate == originalFilingDate)
                )
            )
            .Select(t => t.AccessionNumber)
            .Distinct()
            .ToListAsync();
        await ResolveLegacyFilingForms(
            transactionRepository,
            filingRepository,
            fileManager,
            accessions,
            logger
        );
        await ClearProvenCrossFamilyClaims(transactionRepository, filingRepository, accessions);
    }

    private static async Task PrepareLegacyOriginalCandidates(
        InsiderTransactionRepository transactionRepository,
        InsiderFilingRepository filingRepository,
        IFileManager fileManager,
        InsiderOwner owner,
        Guid companyId,
        DateOnly filingDate,
        ILogger<InsiderTradingFilingProcessor> logger
    )
    {
        var windowStart = filingDate.AddDays(-OriginalDateShiftToleranceDays);
        var accessions = await transactionRepository
            .GetAll()
            .IgnoreQueryFilters()
            .Where(t =>
                t.InsiderOwnerId == owner.Id
                && t.EquityIssuerId == companyId
                && t.IsAmendment
                && t.OriginalFilingDate != null
                && t.OriginalFilingDate >= windowStart
                && t.OriginalFilingDate <= filingDate
            )
            .Select(t => t.AccessionNumber)
            .Distinct()
            .ToListAsync();
        await ResolveLegacyFilingForms(
            transactionRepository,
            filingRepository,
            fileManager,
            accessions,
            logger
        );
        await ClearProvenCrossFamilyClaims(transactionRepository, filingRepository, accessions);
    }

    // Pre-v8 same-day matching could attach an amendment to a sibling form family.
    // Clear only claims disproved by both authoritative documentType stamps; an
    // unknown target remains untouched until its cached XML can prove the mismatch.
    private static async Task ClearProvenCrossFamilyClaims(
        InsiderTransactionRepository transactionRepository,
        InsiderFilingRepository filingRepository,
        IReadOnlyCollection<string> amendmentAccessions
    )
    {
        if (amendmentAccessions.Count == 0)
            return;

        var claimedRows = await transactionRepository
            .GetAll()
            .IgnoreQueryFilters()
            .Where(t =>
                amendmentAccessions.Contains(t.AccessionNumber)
                && t.SupersededAccessionNumber != null
                && t.FilingForm != InsiderOwnershipForm.Unknown
            )
            .ToListAsync();
        var targetAccessions = claimedRows
            .Select(t => t.SupersededAccessionNumber)
            .Distinct()
            .ToList();
        var targetFamilies = await filingRepository
            .GetAll()
            .Where(f => targetAccessions.Contains(f.AccessionNumber))
            .Select(f => new { f.AccessionNumber, f.FilingForm })
            .ToDictionaryAsync(f => f.AccessionNumber, f => f.FilingForm);

        foreach (var row in claimedRows)
        {
            if (
                targetFamilies.TryGetValue(row.SupersededAccessionNumber, out var targetFamily)
                && targetFamily != InsiderOwnershipForm.Unknown
                && targetFamily != row.FilingForm
            )
            {
                row.SupersededAccessionNumber = null;
            }
        }

        await transactionRepository.SaveChanges();
    }

    // A pre-v8 family is trusted only when it was already stamped from documentType
    // or can be recovered from the gzip-compressed SEC ownership XML. Names, dates,
    // accession shape, and transaction content never infer a form family.
    private static async Task ResolveLegacyFilingForms(
        InsiderTransactionRepository transactionRepository,
        InsiderFilingRepository filingRepository,
        IFileManager fileManager,
        IReadOnlyCollection<string> accessionNumbers,
        ILogger<InsiderTradingFilingProcessor> logger
    )
    {
        if (accessionNumbers.Count == 0)
            return;

        foreach (var accessionNumber in accessionNumbers)
        {
            var unresolved = await transactionRepository
                .GetByAccessionNumber(accessionNumber)
                .IgnoreQueryFilters()
                .Where(t => t.FilingForm == InsiderOwnershipForm.Unknown)
                .ToListAsync();
            if (unresolved.Count == 0)
                continue;

            var stored = await filingRepository
                .GetByAccessionNumber(accessionNumber)
                .Include(f => f.Content)
                    .ThenInclude(content => content.FileContent)
                .FirstOrDefaultAsync();
            if (stored == null)
            {
                logger.LogWarning(
                    "Could not resolve legacy insider filing family for {AccessionNumber}: no cached filing row; leaving it unknown",
                    accessionNumber
                );
                continue;
            }

            var filingForm = stored.FilingForm;
            if (filingForm == InsiderOwnershipForm.Unknown)
            {
                if (
                    stored
                    is not {
                        CaptureStatus: InsiderFilingCaptureStatus.Captured,
                        ContentId: not null
                    }
                )
                {
                    logger.LogWarning(
                        "Could not resolve legacy insider filing family for {AccessionNumber}: cached XML is unavailable; leaving it unknown",
                        accessionNumber
                    );
                    continue;
                }

                try
                {
                    var compressed = await fileManager.GetContent(stored.Content);
                    if (compressed == null || compressed.Length == 0)
                    {
                        logger.LogWarning(
                            "Could not resolve legacy insider filing family for {AccessionNumber}: cached XML is empty; leaving it unknown",
                            accessionNumber
                        );
                        continue;
                    }

                    var raw = GzipCompressor.Decompress(compressed);
                    var root = InsiderFilingParser.TryGetOwnershipRoot(
                        Encoding.UTF8.GetString(raw)
                    );
                    filingForm = InsiderFilingParser.ParseOwnershipForm(
                        root?.Element("documentType")?.Value
                    );
                    if (filingForm == InsiderOwnershipForm.Unknown)
                    {
                        logger.LogWarning(
                            "Could not resolve legacy insider filing family for {AccessionNumber}: cached XML has no supported ownership documentType; leaving it unknown",
                            accessionNumber
                        );
                        continue;
                    }

                    stored.FilingForm = filingForm;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Could not resolve legacy insider filing family from cached XML for {AccessionNumber}; leaving it unknown",
                        accessionNumber
                    );
                    continue;
                }
            }

            if (filingForm == InsiderOwnershipForm.Unknown)
                continue;

            foreach (var row in unresolved)
                row.FilingForm = filingForm;
        }

        await transactionRepository.SaveChanges();
    }

    // Persist the authoritative form family before any reconciliation.
    // The filing row survives deletion of its transaction rows and remains the
    // source of truth for family-scoped amendment resolution and local replay.
    private static async Task StampFilingForm(
        InsiderFilingRepository filingRepository,
        string accessionNumber,
        InsiderOwnershipForm filingForm
    )
    {
        var stored = await filingRepository
            .GetByAccessionNumber(accessionNumber)
            .FirstOrDefaultAsync();
        if (stored == null)
        {
            filingRepository.Add(
                new InsiderFiling { AccessionNumber = accessionNumber, FilingForm = filingForm }
            );
        }
        else
        {
            stored.FilingForm = filingForm;
        }

        await filingRepository.SaveChanges();
    }

    // Stores the parsed ownership XML as a gzip-compressed internal File so the
    // filing can be re-parsed locally if the parser changes, without re-fetching
    // from EDGAR. root.ToString() re-serializes the already-parsed (well-formed,
    // SGML-envelope-stripped) document, so the stored payload is guaranteed
    // re-parseable. The File and InsiderFiling are added to the shared context
    // here; the caller's SaveChanges persists them alongside the transactions.
    private static async Task CaptureFilingXml(
        XElement root,
        FilingData filing,
        InsiderFilingRepository filingRepository,
        IFileManager fileManager
    )
    {
        var stored = await filingRepository
            .GetByAccessionNumber(filing.AccessionNumber)
            .FirstOrDefaultAsync();
        if (stored is { CaptureStatus: InsiderFilingCaptureStatus.Captured, ContentId: not null })
            return;

        var rawBytes = Encoding.UTF8.GetBytes(root.ToString(SaveOptions.DisableFormatting));
        var compressed = GzipCompressor.Compress(rawBytes);
        var file = await fileManager.SaveInternalFile(
            compressed,
            filing.AccessionNumber,
            "gz",
            "application/gzip"
        );

        if (stored == null)
        {
            filingRepository.Add(
                new InsiderFiling
                {
                    AccessionNumber = filing.AccessionNumber,
                    FilingForm = InsiderFilingParser.ParseOwnershipForm(filing.Form),
                    Content = file,
                    UncompressedSize = rawBytes.Length,
                    CaptureStatus = InsiderFilingCaptureStatus.Captured,
                }
            );
        }
        else
        {
            stored.FilingForm = InsiderFilingParser.ParseOwnershipForm(filing.Form);
            stored.Content = file;
            stored.UncompressedSize = rawBytes.Length;
            stored.CaptureStatus = InsiderFilingCaptureStatus.Captured;
        }
    }

    // Returns the parsed ownership root, or (null, reason) when the content is
    // deterministically unparseable — the reason marks it safe to tombstone
    // (the verdict is identical for every feed that surfaces the accession).
    // A possibly-transient failure returns (null, null): retry next enumeration.
    private async Task<(XElement Root, string DeterministicSkipReason)> TryParseOwnershipRoot(
        string xmlContent,
        FilingData filing,
        string companyTicker
    )
    {
        var sanitized = InsiderFilingParser.SanitizeXml(xmlContent);

        // Pre-XML-era ownership filings (Forms 3/4/5 before SEC mandated XML around
        // mid-2003) are PEM/SGML text with no <ownershipDocument> root, so XML parsing
        // always fails with "Data at the root level is invalid". They are unsupported
        // by design — skip them quietly instead of reporting a guaranteed error per file.
        if (!sanitized.Contains("<ownershipDocument", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug(
                "Skipping legacy non-XML ownership filing for {Ticker} - {AccessionNumber}",
                companyTicker,
                filing.AccessionNumber
            );
            return (null, "legacy non-XML ownership filing (pre-2003, unsupported by design)");
        }

        XDocument doc;
        try
        {
            doc = XDocument.Parse(sanitized);
        }
        catch (System.Xml.XmlException ex)
        {
            // Many legacy ownership filings are technically <ownershipDocument> XML
            // but malformed (broken <footnote>, unescaped entities, mismatched tags).
            // These are expected, non-actionable, and historically numerous — skip
            // quietly instead of flooding the Errors table with one row per filing.
            _logger.LogDebug(
                ex,
                "Skipping malformed ownership XML for {Ticker} - {AccessionNumber}",
                companyTicker,
                filing.AccessionNumber
            );
            return (null, $"malformed ownership XML: {ex.Message}");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to parse XML for {Ticker} - {AccessionNumber}",
                companyTicker,
                filing.AccessionNumber
            );
            await _errorReporter.Report(
                ErrorSource.DocumentScraper,
                "InsiderTrading.ParseXml",
                ex,
                $"ticker: {companyTicker}, accession: {filing.AccessionNumber}"
            );
            return (null, null);
        }

        var root = doc.Root;
        if (root == null)
        {
            _logger.LogWarning(
                "Parsed XML has no root element for {Ticker} - {AccessionNumber}",
                companyTicker,
                filing.AccessionNumber
            );
            return (null, null);
        }

        return (root, null);
    }

    // True when the filing's issuer is the company being processed (matched by primary
    // or secondary CIK, leading zeros ignored). Pre-XML-era filings have no issuer block,
    // so they fall back to trusting the feed that surfaced them rather than being dropped.
    private bool IssuerMatchesCompany(
        XElement root,
        IReadOnlyCollection<string> companyCiks,
        FilingData filing,
        string companyTicker
    )
    {
        var issuerCik = InsiderFilingParser.GetIssuerCik(root);
        if (string.IsNullOrEmpty(issuerCik))
            return true;

        var matches = companyCiks.Any(c =>
            !string.IsNullOrEmpty(c)
            && string.Equals(c.TrimStart('0'), issuerCik, StringComparison.Ordinal)
        );
        if (matches)
            return true;

        _logger.LogDebug(
            "Skipping Form {Form} {AccessionNumber} for {Ticker}: issuer CIK {IssuerCik} "
                + "differs from the company (surfaced via a reporting-owner feed)",
            filing.Form,
            filing.AccessionNumber,
            companyTicker,
            issuerCik
        );
        return false;
    }

    private async Task<InsiderOwner> TryResolveOwner(
        XElement root,
        InsiderOwnerRepository ownerRepository,
        FilingData filing,
        string companyTicker
    )
    {
        var ownerElement = root.Element("reportingOwner");
        if (ownerElement == null)
        {
            _logger.LogWarning(
                "Missing reportingOwner element for {Ticker} - {AccessionNumber}",
                companyTicker,
                filing.AccessionNumber
            );
            return null;
        }

        var ownerId = ownerElement.Element("reportingOwnerId");
        var ownerCik = ownerId?.Element("rptOwnerCik")?.Value?.Trim();
        var ownerName = ownerId?.Element("rptOwnerName")?.Value?.Trim();

        if (string.IsNullOrEmpty(ownerCik) || string.IsNullOrEmpty(ownerName))
        {
            _logger.LogWarning(
                "Missing owner CIK or name for {Ticker} - {AccessionNumber}",
                companyTicker,
                filing.AccessionNumber
            );
            return null;
        }

        return await EnsureInsiderOwnerExists(ownerRepository, ownerCik, ownerName, ownerElement);
    }

    private static async Task<InsiderOwner> EnsureInsiderOwnerExists(
        InsiderOwnerRepository ownerRepository,
        string ownerCik,
        string ownerName,
        XElement ownerElement
    )
    {
        var owner = await ownerRepository.GetByOwnerCik(ownerCik);
        if (owner != null)
            return owner;

        var ownerAddress = ownerElement.Element("reportingOwnerAddress");
        var ownerRelationship = ownerElement.Element("reportingOwnerRelationship");

        owner = new InsiderOwner
        {
            OwnerCik = ownerCik,
            Name = ownerName,
            City = ownerAddress?.Element("rptOwnerCity")?.Value?.Trim(),
            StateOrCountry = ownerAddress?.Element("rptOwnerStateOrCountry")?.Value?.Trim(),
            IsDirector = InsiderFilingParser.ParseBool(
                ownerRelationship?.Element("isDirector")?.Value
            ),
            IsOfficer = InsiderFilingParser.ParseBool(
                ownerRelationship?.Element("isOfficer")?.Value
            ),
            OfficerTitle = ownerRelationship?.Element("officerTitle")?.Value?.Trim(),
            IsTenPercentOwner = InsiderFilingParser.ParseBool(
                ownerRelationship?.Element("isTenPercentOwner")?.Value
            ),
        };

        ownerRepository.Add(owner);
        await ownerRepository.SaveChanges();
        return owner;
    }
}

using Equibles.CommonStocks.Data.Extensions;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.Data.Extensions;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models.Responses;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Configuration;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.Worker;
using FlexLabs.EntityFrameworkCore.Upsert;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Ingests SEC Company Facts (pre-parsed, standardized XBRL) for one company
/// into the structured <see cref="FinancialFact"/> / <see cref="FinancialConcept"/>
/// model. Idempotent: facts are upserted on their natural key so re-running a
/// company is a no-op when nothing new was filed.
/// </summary>
[Service]
public class FinancialFactsImportService
{
    // Bump whenever parsing, fiscal identity, or quality filtering changes existing rows. The
    // per-company checkpoint forces a full Company Facts replay without racing the old worker
    // during an additive migration rollout.
    internal const int CurrentImporterVersion = 9;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ISecEdgarClient _secEdgarClient;
    private readonly ILogger<FinancialFactsImportService> _logger;
    private readonly ErrorReporter _errorReporter;
    private readonly FiscalCalendarEvidenceReader _calendarReader;
    private readonly int _insertBatchSize;
    private readonly FinancialFactsImportAttempts _attempts;
    private readonly BalanceSheetRefusalGate _refusalGate;
    private readonly FiledShareGate _filedShareGate;
    private readonly CompanyFactsOwnership _ownership;

    public FinancialFactsImportService(
        IServiceScopeFactory scopeFactory,
        ISecEdgarClient secEdgarClient,
        ILogger<FinancialFactsImportService> logger,
        ErrorReporter errorReporter,
        FiscalCalendarEvidenceReader calendarReader = null,
        IOptions<FinancialFactsPersistenceOptions> persistenceOptions = null,
        TimeProvider timeProvider = null,
        BalanceSheetRefusalGate refusalGate = null,
        FiledShareGate filedShareGate = null
    )
    {
        _scopeFactory = scopeFactory;
        _refusalGate =
            refusalGate
            ?? new BalanceSheetRefusalGate(
                scopeFactory,
                NullLogger<BalanceSheetRefusalGate>.Instance,
                timeProvider
            );
        _filedShareGate =
            filedShareGate
            ?? new FiledShareGate(scopeFactory, NullLogger<FiledShareGate>.Instance, timeProvider);
        _ownership = new CompanyFactsOwnership(scopeFactory);
        _attempts = new FinancialFactsImportAttempts(
            scopeFactory,
            timeProvider ?? TimeProvider.System
        );
        _secEdgarClient = secEdgarClient;
        _logger = logger;
        _errorReporter = errorReporter;
        _calendarReader = calendarReader;
        _insertBatchSize = (
            persistenceOptions?.Value ?? new FinancialFactsPersistenceOptions()
        ).EffectiveInsertBatchSize;
    }

    public async Task Import(EquityIssuer stock, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(stock.Cik))
            return;

        var status = await GetSyncStatus(stock, cancellationToken);
        if (_attempts.IsDeferred(status))
            return;

        try
        {
            await ImportAttempt(stock, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Error importing financial facts for {Ticker} (CIK {Cik})",
                stock.Presentation?.Listing?.Ticker,
                stock.Cik
            );
            await _errorReporter.Report(
                ErrorSource.FinancialFactsScraper,
                "FinancialFactsImport.Import",
                ex,
                $"ticker: {stock.Presentation?.Listing?.Ticker}, cik: {stock.Cik}"
            );
        }
    }

    private async Task ImportAttempt(EquityIssuer stock, CancellationToken cancellationToken)
    {
        // Every attached CIK contributes to ONE fact set: a holdco reorganisation
        // moves the ticker to a NEW registrant while the entire XBRL history stays
        // on the predecessor CIK (Exxon's 2026 reorg left XOM with six documents
        // and no pre-2026 facts, GH-7041), and a co-registrant subsidiary can file
        // facts of its own. Cross-CIK duplicates are impossible downstream: the
        // natural key carries the AccessionNumber, and accessions are globally
        // unique in SEC. Any CIK failing to download skips the whole cycle so the
        // checkpoint never advances past an unread source.
        var responses = new List<CompanyFactsResponse>();
        foreach (var cik in CiksFor(stock))
        {
            CompanyFactsResponse response;
            try
            {
                response = await _secEdgarClient.GetCompanyFacts(cik, cancellationToken);
            }
            catch (HttpRequestException ex)
            {
                _logger.LogWarning(
                    ex,
                    "Company Facts download failed for {Ticker} (CIK {Cik}), skipping this cycle",
                    stock.Presentation?.Listing?.Ticker,
                    cik
                );
                return;
            }

            if (response != null && response.Facts.Count > 0)
                responses.Add(response);
        }

        // Guards GH-1591: the stock can be deleted during the network calls
        // above. Without this check, every UpsertSyncStatus and FlushFacts
        // path below trips FK_*_CommonStock_CommonStockId on Postgres. The
        // cycle is per-stock, so a single existence check covers all writes.
        if (!await CommonStockStillExists(stock, cancellationToken))
        {
            _logger.LogWarning(
                "CommonStock {Id} ({Ticker}) no longer exists; skipping financial facts import",
                stock.Id,
                stock.Presentation?.Listing?.Ticker
            );
            return;
        }

        var claim = await _attempts.TryBegin(stock.Id, cancellationToken);
        if (claim == null)
            return;
        var attemptId = claim.Value;

        // Ahead of every reader below: a refused filing's figures are another company's, so they are no evidence for
        // this one's calendar, fiscal naming or share count either.
        var ownership = await _ownership.Withhold(stock, responses, cancellationToken);
        await RemoveRefusedFacts(stock, ownership, cancellationToken);
        var coRegistrant = await ClearBorrowedShareCounts(stock.Id, cancellationToken);

        var annualSpanValues = responses
            .SelectMany(response => response.Facts.Values)
            .SelectMany(concepts => concepts.Values)
            .SelectMany(concept => concept.Units.Values)
            .SelectMany(values => values)
            .Where(value =>
                value.Start.HasValue
                && value.Form is "10-K" or "20-F" or "40-F" or "N-CSR"
                && value.End.DayNumber - value.Start.Value.DayNumber is >= 350 and <= 380
            )
            .ToList();
        // A registered fund's N-CSR closes its fiscal year as a 10-K does, so its span places the calendar; SEC states
        // no fiscal year for it, so only the company annual reports name years.
        var annualReportValues = annualSpanValues.Where(value => value.Form != "N-CSR").ToList();
        var incomingAnnualPeriods = annualSpanValues
            .Select(value => (Start: value.Start.Value, End: value.End))
            .Distinct()
            .ToArray();
        var annualReportEvidence = AnnualReportEvidenceOf(responses);
        // Only where the company names its years for the calendar year they end in. Its quarters keep the
        // SEC's year, which is the company's own name for them, so years moved onto the calendar's number
        // would stand one apart from them under any other naming.
        var readsYearsFromReports = NamesYearsForTheirEnd(
            stock,
            annualReportValues,
            annualReportEvidence
        );
        if (readsYearsFromReports)
        {
            await RecoverFiscalYearEnd(stock, annualReportEvidence, cancellationToken);
            // A source can have recorded a year end since the import read a blank one.
            readsYearsFromReports =
                stock.FiscalYearEndMonth == null || stock.FiscalYearEndFromReports;
        }
        HistoricalFiscalCalendar calendar;
        try
        {
            calendar =
                _calendarReader == null
                    ? new HistoricalFiscalCalendar(
                        [],
                        [],
                        stock.FiscalYearEndMonth,
                        stock.FiscalYearEndDay,
                        yearEndFromReports: stock.FiscalYearEndFromReports
                    )
                    : await _calendarReader.Read(
                        stock.Id,
                        incomingAnnualPeriods,
                        cancellationToken,
                        annualReportEvidence,
                        readsYearsFromReports
                    );
        }
        catch (InvalidDataException ex)
        {
            _logger.LogWarning(
                ex,
                "Fiscal calendar evidence is incomplete for {Ticker}; deferring import",
                stock.Presentation?.Listing?.Ticker
            );
            return;
        }
        // Ahead of every return below: a company that files nothing new is still read, so the
        // naming fills on the first sync after this ships and needs no replay of stored facts.
        await RecordFiscalYearNaming(
            stock,
            annualReportValues,
            calendar,
            readsYearsFromReports,
            cancellationToken
        );

        var parsed = responses
            .SelectMany(response => ParseFacts(response, stock, calendar))
            .ToList();
        // Only where the year end is this import's own reading: a recorded one placed the facts
        // before, so nothing is new to its years.
        if (stock.FiscalYearEndFromReports || calendar.HasEras)
            HoldBackComparatives(parsed, calendar);

        if (parsed.Count == 0)
        {
            // Nothing to import, but the stored balance sheets and share figures (filing-XBRL fills included) are
            // still judged.
            await using (await _refusalGate.Hold(stock.Id, cancellationToken))
            {
                await _refusalGate.JudgeFills(stock.Id, [], cancellationToken);
                await _filedShareGate.JudgeStored(stock.Id, cancellationToken);
            }
            if (coRegistrant)
                await UpdateSharesOutstanding(stock, coRegistrant, cancellationToken);
            await _attempts.Complete(
                stock.Id,
                attemptId,
                null,
                calendar.Fingerprint,
                cancellationToken
            );
            return;
        }

        var maxFiled = parsed.Max(p => p.Filed);

        var syncStatus = await GetSyncStatus(stock, cancellationToken);
        var lastSeen = syncStatus?.LastFiledDateSeen;
        // A filing SEC processed late carries an old filed date, so the watermark alone would skip
        // the Company Facts rows that supersede its filing-XBRL fills.
        if (
            syncStatus?.ImporterVersion >= CurrentImporterVersion
            && syncStatus.CalendarEvidenceFingerprint == calendar.Fingerprint
            && lastSeen.HasValue
            && lastSeen.Value >= maxFiled
            && !await HasSupersededFilingFills(stock, parsed, cancellationToken)
        )
        {
            await RefreshTransitionForms(stock, parsed, cancellationToken);
            // Facts stored before the rule existed, and those a split recorded since then decides, are judged here: it
            // costs one read of the issuer's share figures, where a raised importer version would replay every company.
            await using (await _refusalGate.Hold(stock.Id, cancellationToken))
                await _filedShareGate.JudgeStored(stock.Id, cancellationToken);

            // Nothing filed since the last successful sync — record the check
            // and skip the (expensive) re-upsert of the full history. Still re-source the share
            // count: an already-ingested cover-page fact may post-date the stale price-feed figure
            // (and this corrects existing rows the first cycle after the change ships).
            await UpdateSharesOutstanding(stock, coRegistrant, cancellationToken);
            await _attempts.Complete(
                stock.Id,
                attemptId,
                lastSeen,
                calendar.Fingerprint,
                cancellationToken
            );
            return;
        }

        await PersistFacts(stock, parsed, cancellationToken);
        await UpdateSharesOutstanding(stock, coRegistrant, cancellationToken);
        await _attempts.Complete(
            stock.Id,
            attemptId,
            maxFiled,
            calendar.Fingerprint,
            cancellationToken
        );
    }

    private async Task RemoveRefusedFacts(
        EquityIssuer stock,
        CompanyFactsOwnership.Verdict ownership,
        CancellationToken cancellationToken
    )
    {
        if (ownership.Refused.Count == 0)
            return;
        await using var hold = await _refusalGate.Hold(stock.Id, cancellationToken);
        var removed = await _ownership.RemoveRefused(stock, ownership, cancellationToken);
        if (removed > 0)
            _logger.LogWarning(
                "Removed {Count} Company Facts rows of filings another company files for {Ticker} (CIK {Cik})",
                removed,
                stock.Presentation?.Listing?.Ticker,
                stock.Cik
            );
    }

    // A company that reports inside its parent's filing lists preferred or debt, and what those lines hold as a share
    // count is the parent's common, or its own, which its parent owns. Those lines never enter the common-share
    // reconciliation, so clear the borrowed count and the market cap built on it here.
    private async Task<bool> ClearBorrowedShareCounts(
        Guid issuerId,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        // The import may just have recorded the role from another issuer's cover.
        if (
            !await dbContext
                .Set<EquityIssuer>()
                .AnyAsync(
                    row => row.Id == issuerId && row.FilesAsCoRegistrant == true,
                    cancellationToken
                )
        )
            return false;
        await dbContext
            .Set<EquitySecurity>()
            .Where(security =>
                security.EquityIssuerId == issuerId
                && security.Issuer.FilesAsCoRegistrant == true
                && security.RegistrationType != ListedSecurityType.CommonShares
                && (security.SharesOutstanding != 0 || security.MarketCapitalization != 0)
            )
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(security => security.SharesOutstanding, 0)
                        .SetProperty(security => security.MarketCapitalization, 0),
                cancellationToken
            );
        return true;
    }

    // Whether the annual reports of a company without a recorded year end show when its years close and
    // that it names them for the calendar year they end in. Where they show another naming, or none
    // settled, the company keeps the labels its filings give.
    private static bool NamesYearsForTheirEnd(
        EquityIssuer stock,
        IReadOnlyCollection<CompanyFactValue> annualReportValues,
        AnnualReportEvidence evidence
    )
    {
        if (stock.FiscalYearEndMonth != null)
            return false;
        var yearEnd = evidence.YearEnd();
        var eras = yearEnd == null ? evidence.Eras() : [];
        if (yearEnd == null && eras.Count == 0)
            return false;
        var calendar = new HistoricalFiscalCalendar(
            [],
            [],
            yearEnd?.Month,
            yearEnd?.Day,
            eras: eras,
            yearEndFromReports: yearEnd != null
        );
        return FiscalYearNaming.Read(AnnualReportFiscalYears(annualReportValues, calendar)) == 0;
    }

    // Fills a blank year end from the company's own annual reports, ahead of the calendar, so this
    // import already labels by it. A recorded year end stands, one a source records while this import runs
    // included, and the company record still replaces a filled one.
    private async Task RecoverFiscalYearEnd(
        EquityIssuer stock,
        AnnualReportEvidence evidence,
        CancellationToken cancellationToken
    )
    {
        if (stock.FiscalYearEndMonth != null || evidence.YearEnd() is not { } yearEnd)
            return;

        using var scope = _scopeFactory.CreateScope();
        var stockRepository = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var issuerRow = stockRepository.GetIssuerRows().Where(issuer => issuer.Id == stock.Id);
        // The as-reported statements parsed without a year end took the calendar quarter they
        // close in, so they are labelled again.
        DateTime? filledAt = DateTime.UtcNow;
        await issuerRow
            .Where(issuer => issuer.FiscalYearEndMonth == null)
            .ExecuteUpdateAsync(
                set =>
                    set.SetProperty(issuer => issuer.FiscalYearEndMonth, yearEnd.Month)
                        .SetProperty(issuer => issuer.FiscalYearEndDay, yearEnd.Day)
                        .SetProperty(issuer => issuer.FiscalYearEndMonthChangedAt, filledAt),
                cancellationToken
            );

        var stored = await issuerRow
            .Select(issuer => new
            {
                issuer.FiscalYearEndMonth,
                issuer.FiscalYearEndDay,
                issuer.FiscalYearEndMonthChangedAt,
                issuer.FiscalYearEndMonthBeforeChange,
            })
            .FirstOrDefaultAsync(cancellationToken);
        if (stored == null)
            return;
        stock.FiscalYearEndMonth = stored.FiscalYearEndMonth;
        stock.FiscalYearEndDay = stored.FiscalYearEndDay;
        stock.FiscalYearEndMonthChangedAt = stored.FiscalYearEndMonthChangedAt;
        stock.FiscalYearEndMonthBeforeChange = stored.FiscalYearEndMonthBeforeChange;
    }

    private static AnnualReportEvidence AnnualReportEvidenceOf(
        IEnumerable<CompanyFactsResponse> responses
    ) =>
        new([
            .. responses
                .SelectMany(response => response.Facts.Values)
                .SelectMany(concepts => concepts)
                .SelectMany(concept =>
                    concept.Value.Units.SelectMany(unit =>
                        unit.Value.Where(value =>
                                value.Form
                                    is "10-K"
                                        or "20-F"
                                        or "40-F"
                                        or "10-K/A"
                                        or "20-F/A"
                                        or "40-F/A"
                            )
                            .Select(value => new AnnualReportFigure(
                                concept.Key,
                                unit.Key,
                                value.Start ?? value.End,
                                value.End,
                                value.Val,
                                value.Accn,
                                value.Filed,
                                value.Form is "10-K/A" or "20-F/A" or "40-F/A"
                            ))
                    )
                ),
        ]);

    // Records the current filing evidence separately from the label the calendar or company disclosures settled.
    // Once recovered, a fixed calendar still names years for their end even if later reports disagree.
    private async Task RecordFiscalYearNaming(
        EquityIssuer stock,
        IReadOnlyCollection<CompanyFactValue> annualReportValues,
        HistoricalFiscalCalendar calendar,
        bool readsYearsFromReports,
        CancellationToken cancellationToken
    )
    {
        var reports = AnnualReportFiscalYears(annualReportValues, calendar);
        if (reports.Count == 0)
            return;
        var filing = FiscalYearNaming.Read(reports);
        var majority = FiscalYearNaming.ReadMajority(reports);
        var annualSourceLabel =
            readsYearsFromReports || stock.FiscalYearEndFromReports ? 0 : filing;
        if (NamingIsCurrent(stock, filing, majority, annualSourceLabel))
            return;

        using var scope = _scopeFactory.CreateScope();
        var stockRepository = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var issuerRow = stockRepository.GetIssuerRows().Where(issuer => issuer.Id == stock.Id);

        // Read the source in the update itself. A host may settle the naming while import runs.
        await issuerRow
            .Where(issuer =>
                issuer.FilingFiscalYearLabelOffset != filing
                || issuer.FilingMajorityFiscalYearLabelOffset != majority
                || (
                    issuer.FiscalYearLabelOffsetSource == FiscalYearNamingSource.AnnualReports
                    && issuer.FiscalYearLabelOffset != annualSourceLabel
                )
                || (
                    issuer.FiscalYearLabelOffsetSource == null
                    && (
                        issuer.FiscalYearLabelOffset != null
                        || annualSourceLabel != null
                        || majority != null
                    )
                )
            )
            .ExecuteUpdateAsync(
                set =>
                    set.SetProperty(issuer => issuer.FilingFiscalYearLabelOffset, filing)
                        .SetProperty(issuer => issuer.FilingMajorityFiscalYearLabelOffset, majority)
                        .SetProperty(
                            issuer => issuer.FiscalYearLabelOffset,
                            issuer =>
                                issuer.FiscalYearLabelOffsetSource == null
                                || issuer.FiscalYearLabelOffsetSource
                                    == FiscalYearNamingSource.AnnualReports
                                    ? annualSourceLabel
                                    : issuer.FiscalYearLabelOffset
                        )
                        .SetProperty(
                            issuer => issuer.FiscalYearLabelOffsetSource,
                            issuer =>
                                issuer.FiscalYearLabelOffsetSource
                                ?? FiscalYearNamingSource.AnnualReports
                        ),
                cancellationToken
            );

        var stored = await issuerRow
            .Select(issuer => new
            {
                issuer.FiscalYearLabelOffset,
                issuer.FiscalYearLabelOffsetSource,
                issuer.FilingFiscalYearLabelOffset,
                issuer.FilingMajorityFiscalYearLabelOffset,
            })
            .FirstOrDefaultAsync(cancellationToken);
        if (stored == null)
            return;
        stock.FiscalYearLabelOffset = stored.FiscalYearLabelOffset;
        stock.FiscalYearLabelOffsetSource = stored.FiscalYearLabelOffsetSource;
        stock.FilingFiscalYearLabelOffset = stored.FilingFiscalYearLabelOffset;
        stock.FilingMajorityFiscalYearLabelOffset = stored.FilingMajorityFiscalYearLabelOffset;
    }

    // An issuer with no naming or filing candidates needs no write.
    private static bool NamingIsCurrent(
        EquityIssuer issuer,
        int? filing,
        int? majority,
        int? annualSourceLabel
    )
    {
        if (
            issuer.FilingFiscalYearLabelOffset != filing
            || issuer.FilingMajorityFiscalYearLabelOffset != majority
        )
            return false;
        return issuer.FiscalYearLabelOffsetSource switch
        {
            null => issuer.FiscalYearLabelOffset == null
                && annualSourceLabel == null
                && majority == null,
            FiscalYearNamingSource.AnnualReports => issuer.FiscalYearLabelOffset
                == annualSourceLabel,
            _ => true,
        };
    }

    // One entry per annual report: the fiscal year SEC records for the filing against the year
    // this importer stamps on the report's own period, its latest-ending full-year span. Every
    // value of a filing carries the filing's fiscal year, comparatives included, so the read is
    // by accession and never by span. A report whose own period this importer cannot place as a
    // full year, or that states two fiscal years, is no evidence. A span ending after its filing
    // date is a schedule for a later year (the quality filter drops it from the stored facts too),
    // so it can never be the report's own period: taken as one, it read the next year against the
    // filing's fiscal year and named an end-year filer for its start.
    internal static List<AnnualReportFiscalYear> AnnualReportFiscalYears(
        IEnumerable<CompanyFactValue> annualReportValues,
        HistoricalFiscalCalendar calendar
    ) =>
        annualReportValues
            .Where(value =>
                value.Fy.HasValue
                && !string.IsNullOrWhiteSpace(value.Accn)
                && (value.Filed == default || value.End <= value.Filed)
            )
            .GroupBy(value => value.Accn)
            .Select(filing =>
            {
                var periodEnd = filing.Max(value => value.End);
                var own = filing.Where(value => value.End == periodEnd).ToList();
                var years = own.Select(value => value.Fy.Value).Distinct().ToList();
                var stored = calendar.Resolve(own.Min(value => value.Start.Value), periodEnd);
                return years.Count == 1 && stored is { Period: SecFiscalPeriod.FullYear }
                    ? new AnnualReportFiscalYear(
                        filing.Key,
                        own.Max(value => value.Filed),
                        periodEnd,
                        years[0],
                        stored.Value.Year
                    )
                    : (AnnualReportFiscalYear?)null;
            })
            .Where(report => report != null)
            .Select(report => report.Value)
            .ToList();

    // Sets the stock's share count from the authoritative SEC cover-page fact the import just
    // ingested, so the lagging per-share-class price-feed figure no longer drives market cap and
    // ownership percentages (#3575/#2503). Takes the more-recently-filed of the single-class
    // consolidated fact (#3575) and the summed per-class facts (#2503), so a dual-class issuer
    // whose classless series ended years ago is not frozen on a stale consolidated value (#5158).
    // No-ops when neither is on record or the value is unchanged. An unproven count clears the stored one with its cap:
    // the number that stood before would pass for the company's current count.
    // On a co-registrant's titled common line, no proven count means the inherited pair must clear too.
    private async Task UpdateSharesOutstanding(
        EquityIssuer stock,
        bool coRegistrant,
        CancellationToken cancellationToken
    )
    {
        // A company whose home listing stands in for its silent US line still files here, and its cover
        // page counts the ordinary share that listing trades.
        if (UsEquityDirectory.MainLine(stock) is not { MarketCountryCode: "US", Active: true })
            return;
        // A registered non-common line cannot take the cover count, even when the issuer files alone.
        var registration = stock.Presentation.Listing.Security.RegistrationType;
        if (
            registration.IsNonEquity()
            || (coRegistrant && registration != ListedSecurityType.CommonShares)
        )
            return;
        using var scope = _scopeFactory.CreateScope();
        var sharesProvider = scope.ServiceProvider.GetRequiredService<ISharesOutstandingProvider>();
        var shares = await sharesProvider.GetCurrentSharesOutstanding(stock, cancellationToken);
        var unproven =
            shares == null
                ? (
                    await sharesProvider.GetCurrentSharesEvidence(stock, cancellationToken)
                )?.Unproven
                : null;
        if (shares == null && unproven == null && !coRegistrant)
            return;

        EquityIssuerRepository stockRepository =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        EquityIssuer tracked = await stockRepository
            .GetCurrentUsDirectoryByIds([stock.Id])
            .FirstOrDefaultAsync(cancellationToken);
        if (tracked == null)
            return;

        var security = tracked.Presentation.Listing.Security;
        if (security.HasNoShareCount(tracked))
            return;
        if (shares == null && (unproven == null || tracked.FilesAsCoRegistrant == true))
        {
            if (
                tracked.FilesAsCoRegistrant == true
                && (security.SharesOutstanding != 0 || security.MarketCapitalization != 0)
            )
            {
                var inherited = security.SharesOutstanding;
                security.SharesOutstanding = 0;
                security.MarketCapitalization = 0;
                await stockRepository.SaveChanges();
                await sharesProvider.LogNewCorrection(
                    _logger,
                    stock,
                    inherited,
                    0,
                    cancellationToken
                );
            }
            return;
        }

        // A foreign private issuer (20-F/40-F filer) reports its cover-page count in ordinary
        // shares — a different unit from the US-listed ADR that price feeds quote and that FINRA
        // reports short interest against. Writing that count here would overwrite the correct ADR
        // share base the price importer maintains (which drops the EDGAR figure for these issuers
        // for exactly this reason, #3575/#2503) with an ordinary count off by the ADR ratio —
        // inflating shares outstanding e.g. ~2000x for Latam Airlines and burying (or exploding)
        // every ratio derived from it. Leave the ADR figure in place; the reconciliation stays in
        // force for domestic 10-K/10-Q filers.
        if (await sharesProvider.IsForeignPrivateIssuer(stock, cancellationToken))
            return;

        // Same unit problem, one step further out: a company that lost foreign private issuer
        // status files 10-K/10-Q while its US listing stays a depositary receipt, so the form
        // says domestic and the cover page still counts ordinary shares. Its registered 12(b)
        // title says what it listed, so ask that before writing. Without this the count goes back
        // onto the ordinary base every facts cycle while the price importer keeps the market cap
        // on the ADS base, and the two writers undo each other forever.
        if (ListedSecurityClassifier.IsAmericanDepositary(security.RegistrationTitle))
            return;

        if (security.SharesOutstanding == (shares ?? 0))
            return;

        // The FPI guard above can't see a DOMESTIC filer whose US listing is still an ADS (a
        // former FPI that lost the status files 10-K/10-Q while its cover page keeps counting
        // ordinary shares — AKTX: 91.6B ordinary against ~1.1M listed ADSs). Writing that count
        // would put the share count back on the ordinary base while the market cap the price
        // importer maintains stays on the ADS base, re-breaking the pair every facts cycle. So
        // when the stored figures credibly sit on the listed-security basis (their implied
        // per-share price is one a real listing could trade at) and the cover-page count is too
        // far from the stored count to be the same unit, leave the stored count alone. A stored
        // count that is itself garbage (nominal 1/100/1000-share placeholder, or a count whose
        // implied price collapses to fractions of a cent) fails the plausibility test and is
        // still repaired here, and a refusal that goes stale after a large legitimate issuance is
        // corrected by the price importer, which writes the EDGAR count once the feed's own share
        // base confirms it plausible.
        if (
            tracked.FilesAsCoRegistrant != true
            && ShareBasisPlausibility.IsUnitMismatch(
                shares ?? (long)unproven.CoverShares,
                security.SharesOutstanding
            )
            && ShareBasisPlausibility.ImpliesPlausibleSharePrice(
                security.MarketCapitalization,
                security.SharesOutstanding
            )
        )
            return;

        // Never leave a new share count paired with a market cap computed on the old share count;
        // withhold the inconsistent cap until restatement prices the new count on a valid close.
        var stored = security.SharesOutstanding;
        security.SharesOutstanding = shares ?? 0;
        security.MarketCapitalization = 0;
        await stockRepository.SaveChanges();
        await sharesProvider.LogNewCorrection(
            _logger,
            stock,
            stored,
            shares ?? 0,
            cancellationToken
        );
    }

    // The filing date stays put when a form becomes recognizable or its document
    // arrives. Neither event warrants replaying the issuer's history.
    private async Task RefreshTransitionForms(
        EquityIssuer stock,
        List<ParsedFact> parsed,
        CancellationToken cancellationToken
    )
    {
        var transitions = parsed
            .Where(p => SecForms.ForEdgarForm(p.Form)?.Family == SecFormFamily.Transition)
            .ToList();
        if (transitions.Count == 0)
            return;

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var accessions = transitions.Select(p => p.Accession).Distinct().ToList();
        var documents = await LoadDocumentsByAccession(stock, cancellationToken, accessions);
        var conceptIds = await ReadConceptIds(
            scope.ServiceProvider,
            parsed.Select(p => (p.Taxonomy, p.Tag)).ToHashSet(),
            cancellationToken
        );
        var incoming = transitions
            .Select(p => BuildFact(stock, p, conceptIds, documents))
            .Where(f => f != null)
            .ToLookup(NaturalKey);
        var keys = incoming.Select(group => group.Key).ToList();
        if (keys.Count == 0)
            return;

        var concepts = keys.Select(k => k.FinancialConceptId).Distinct().ToList();
        var units = keys.Select(k => k.Unit).Distinct().ToList();
        var starts = keys.Select(k => k.PeriodStart).Distinct().ToList();
        var ends = keys.Select(k => k.PeriodEnd).Distinct().ToList();
        var linked = incoming
            .Where(group => group.Any(f => f.DocumentId != null))
            .Select(group => group.Key.AccessionNumber)
            .Distinct()
            .ToList();
        await using var lease = await _refusalGate.Hold(stock.Id, cancellationToken);
        var stored = await db.Set<FinancialFact>()
            .Where(f =>
                f.EquityIssuerId == stock.Id
                && f.Source == FinancialFactSource.CompanyFacts
                && f.DimensionsKey == ""
                && concepts.Contains(f.FinancialConceptId)
                && units.Contains(f.Unit)
                && starts.Contains(f.PeriodStart)
                && ends.Contains(f.PeriodEnd)
                && accessions.Contains(f.AccessionNumber)
                && (
                    f.Form == DocumentType.Other
                    || (f.DocumentId == null && linked.Contains(f.AccessionNumber))
                )
            )
            .ToListAsync(cancellationToken);
        static bool CanRefresh(FinancialFact row, FinancialFact fact) =>
            row.Form == DocumentType.Other
            || (row.Form == fact.Form && row.DocumentId == null && fact.DocumentId != null);
        if (!stored.Any(row => incoming[NaturalKey(row)].Any(f => CanRefresh(row, f))))
            return;

        // A periodic filing, a balance-sheet refusal or a later observation on this
        // key can disqualify an apparent match. Judge the entire incoming set first.
        var built = parsed
            .Select(p => BuildFact(stock, p, conceptIds, documents))
            .Where(f => f != null)
            .ToList();
        var quality = await _refusalGate.JudgeCompanyFacts(
            stock.Id,
            built,
            conceptIds,
            cancellationToken,
            recordDecisions: false
        );
        var accepted = CollapseToNaturalKey(quality.Accepted.ToList())
            .Where(f => IsTransition(f.Form))
            .ToDictionary(NaturalKey);
        foreach (var row in stored)
        {
            if (accepted.TryGetValue(NaturalKey(row), out var fact) && CanRefresh(row, fact))
            {
                row.Form = fact.Form;
                row.DocumentId = fact.DocumentId;
            }
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task PersistFacts(
        EquityIssuer stock,
        List<ParsedFact> parsed,
        CancellationToken cancellationToken
    )
    {
        var conceptIds = await ResolveConcepts(parsed, cancellationToken);
        var documents = await LoadDocumentsByAccession(stock, cancellationToken);

        var built = parsed
            .Select(p => BuildFact(stock, p, conceptIds, documents))
            .Where(f => f != null)
            .ToList();

        var droppedConcepts = parsed.Count - built.Count;
        if (droppedConcepts > 0)
        {
            // A non-zero drop means concept resolution missed a tag it
            // should have inserted — surface it rather than hide it.
            _logger.LogWarning(
                "Dropped {Count} facts with unresolved concepts for {Ticker} (CIK {Cik})",
                droppedConcepts,
                stock.Presentation?.Listing?.Ticker,
                stock.Cik
            );
        }

        // Held from the judgement to the last write, so the fill lane never judges this issuer half-written.
        List<FinancialFact> facts;
        await using (await _refusalGate.Hold(stock.Id, cancellationToken))
        {
            var quality = await _refusalGate.JudgeCompanyFacts(
                stock.Id,
                built,
                conceptIds,
                cancellationToken
            );
            if (quality.Rejected.Count > 0)
            {
                await DeleteRejectedFacts(stock, quality.Rejected, cancellationToken);
                _logger.LogWarning(
                    "Rejected {Count} lower-quality Company Facts rows for {Ticker} (CIK {Cik})",
                    quality.Rejected.Count,
                    stock.Presentation?.Listing?.Ticker,
                    stock.Cik
                );
            }

            facts = await _filedShareGate.JudgeImport(
                stock.Id,
                CollapseToNaturalKey(quality.Accepted.ToList()),
                parsed.Select(fact => fact.Accession).ToHashSet(),
                cancellationToken
            );
            await BatchPersister.Persist(
                facts,
                _insertBatchSize,
                items => FlushFacts(items, cancellationToken)
            );
            await DeleteSupersededFilingFills(stock, parsed, cancellationToken);
        }

        _logger.LogInformation(
            "Imported {Count} financial facts for {Ticker} (CIK {Cik})",
            facts.Count,
            stock.Presentation?.Listing?.Ticker,
            stock.Cik
        );
    }

    private static void HoldBackComparatives(
        List<ParsedFact> parsed,
        HistoricalFiscalCalendar calendar
    )
    {
        var held = HeldComparatives.Find(
            [
                .. parsed.Select(fact => new FiledFigure(
                    fact.Taxonomy,
                    fact.Tag,
                    fact.Unit,
                    fact.PeriodStart,
                    fact.PeriodEnd,
                    fact.Value,
                    fact.Accession,
                    fact.Filed,
                    fact.Form is "10-K" or "10-K/A" or "20-F" or "20-F/A" or "40-F" or "40-F/A",
                    fact.FilingYear,
                    fact.FilingPeriod
                )),
            ],
            calendar
        );
        foreach (var (index, label) in held)
            (parsed[index].FiscalYear, parsed[index].FiscalPeriod) = label;
    }

    private IEnumerable<ParsedFact> ParseFacts(
        CompanyFactsResponse response,
        EquityIssuer stock,
        HistoricalFiscalCalendar calendar
    )
    {
        foreach (var (taxonomyKey, concepts) in response.Facts)
        {
            if (!TryMapTaxonomy(taxonomyKey, out var taxonomy))
                continue;

            foreach (var (tag, concept) in concepts)
            {
                foreach (var (unit, values) in concept.Units)
                {
                    foreach (var value in values)
                    {
                        var fact = TryBuildParsedFactWithCalendar(
                            taxonomy,
                            tag,
                            concept.Label,
                            concept.Description,
                            unit,
                            value,
                            stock,
                            calendar
                        );
                        if (fact != null)
                            yield return fact;
                    }
                }
            }
        }
    }

    private static ParsedFact TryBuildParsedFact(
        FactTaxonomy taxonomy,
        string tag,
        string label,
        string description,
        string unit,
        CompanyFactValue value,
        EquityIssuer stock
    ) =>
        TryBuildParsedFactWithCalendar(taxonomy, tag, label, description, unit, value, stock, null);

    private static ParsedFact TryBuildParsedFactWithCalendar(
        FactTaxonomy taxonomy,
        string tag,
        string label,
        string description,
        string unit,
        CompanyFactValue value,
        EquityIssuer stock,
        HistoricalFiscalCalendar calendar
    )
    {
        if (string.IsNullOrWhiteSpace(value.Accn))
            return null;

        var isInstant = value.Start == null;
        var periodStart = value.Start ?? value.End;
        if (calendar?.RefusesCalendar(periodStart, value.End) == true)
            return null;
        // SEC serves foreign private issuers' 6-K interim values with fp = null, so an
        // unmappable fp must not drop the value outright — dropping them left every
        // FPI's interim facts missing platform-wide. The date-derived identity below is
        // the primary source anyway; the SEC-supplied fp is only its fallback.
        var hasMappedFp = TryMapFiscalPeriod(value.Fp, out var fiscalPeriod);
        // Derive (FiscalYear, FiscalPeriod) from the period the fact actually
        // measures — the filing's fy/fp identifies the filing, not each
        // comparable-year value inside it (#982). Resolver returns null when
        // FYE info is missing or the duration shape is unrecognised; the
        // original SEC-supplied identity is the fallback. Instants and durations
        // must use the same date-derived year; SEC fy names the filing and can
        // differ from the calendar year in which the measured fiscal year ends.
        var resolved =
            calendar != null
                ? calendar.Resolve(periodStart, value.End)
                : FiscalPeriodResolver.Resolve(
                    periodStart,
                    value.End,
                    stock.FiscalYearEndMonth,
                    stock.FiscalYearEndDay,
                    classifyInterimInstants: true
                );
        // With neither a mappable fp nor a date-derived identity the period cannot be
        // placed — defaulting would route the fact into the annual bucket (the
        // zero-valued enum member) and corrupt the dashboards, so it is dropped.
        if (!hasMappedFp && resolved == null)
            return null;
        return new ParsedFact
        {
            Taxonomy = taxonomy,
            Tag = tag,
            Label = label,
            Description = description,
            Unit = unit,
            PeriodType = isInstant ? FactPeriodType.Instant : FactPeriodType.Duration,
            PeriodStart = periodStart,
            PeriodEnd = value.End,
            Value = value.Val,
            FiscalYear = resolved?.Year ?? value.Fy ?? value.End.Year,
            FiscalPeriod = resolved?.Period ?? fiscalPeriod,
            FilingYear = value.Fy,
            FilingPeriod = hasMappedFp ? fiscalPeriod : null,
            Form = value.Form,
            Filed = value.Filed,
            Accession = value.Accn,
            Frame = value.Frame,
        };
    }

    /// <summary>
    /// Inserts any missing <see cref="FinancialConcept"/> rows, then returns a
    /// (taxonomy, tag) → id map for the taxonomies present in the payload.
    /// </summary>
    private async Task<Dictionary<(FactTaxonomy, string), Guid>> ResolveConcepts(
        List<ParsedFact> parsed,
        CancellationToken cancellationToken
    )
    {
        var (pairs, concepts) = BuildConceptsForUpsert(parsed);

        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();

        // Compound write (insert-or-update) — kept out of the repository by
        // design; only update Label/Description when the incoming one is
        // non-empty so a later filing with a missing text can't blank a good one.
        await dbContext
            .Set<FinancialConcept>()
            .UpsertRange(concepts)
            .On(c => new { c.Taxonomy, c.Tag })
            .WhenMatched(
                (existing, incoming) =>
                    new FinancialConcept
                    {
                        Label = incoming.Label ?? existing.Label,
                        Description = incoming.Description ?? existing.Description,
                    }
            )
            .RunAsync(cancellationToken);

        var conceptIds = await ReadConceptIds(scope.ServiceProvider, pairs, cancellationToken);
        if (
            conceptIds.Count < pairs.Count
            && scope.ServiceProvider.GetService<FinancialConceptCatalog>() is { } catalog
        )
        {
            // A newly upserted standard concept can miss a warm catalog snapshot;
            // invalidate once and re-read so this import immediately links its facts.
            catalog.Invalidate();
            conceptIds = await ReadConceptIds(scope.ServiceProvider, pairs, cancellationToken);
        }

        return conceptIds;
    }

    private static async Task<Dictionary<(FactTaxonomy, string), Guid>> ReadConceptIds(
        IServiceProvider services,
        HashSet<(FactTaxonomy Taxonomy, string Tag)> pairs,
        CancellationToken cancellationToken
    )
    {
        var concepts = await services
            .GetRequiredService<FinancialConceptRepository>()
            .Resolve(
                pairs.Select(p => p.Taxonomy).Distinct().ToList(),
                pairs.Select(p => p.Tag).Distinct().ToList(),
                cancellationToken
            );
        return concepts
            .Where(c => pairs.Contains((c.Taxonomy, c.Tag)))
            .ToDictionary(c => (c.Taxonomy, c.Tag), c => c.Id);
    }

    private static (
        HashSet<(FactTaxonomy Taxonomy, string Tag)> Pairs,
        List<FinancialConcept> Concepts
    ) BuildConceptsForUpsert(List<ParsedFact> parsed)
    {
        var pairs = parsed.Select(p => (p.Taxonomy, p.Tag)).ToHashSet();

        // Pre-index labels/descriptions in one pass so the per-pair lookup is O(1); the
        // prior per-pair scan was O(pairs * parsed) on multi-thousand-fact filings.
        var firstLabelByPair = parsed
            .Where(p => !string.IsNullOrEmpty(p.Label))
            .GroupBy(p => (p.Taxonomy, p.Tag))
            .ToDictionary(g => g.Key, g => g.First().Label);
        var firstDescriptionByPair = parsed
            .Where(p => !string.IsNullOrEmpty(p.Description))
            .GroupBy(p => (p.Taxonomy, p.Tag))
            .ToDictionary(g => g.Key, g => g.First().Description);

        // Emit the rows in a stable (Taxonomy, Tag) order so the ON CONFLICT
        // row locks are taken in the same order as every other writer of this
        // shared table (notably the XBRL extractor). Without a common order,
        // two workers upserting an overlapping set of standard concepts lock
        // the same rows in opposite orders and deadlock (40P01).
        var concepts = pairs
            .OrderBy(pair => pair.Taxonomy)
            .ThenBy(pair => pair.Tag, StringComparer.Ordinal)
            .Select(pair => new FinancialConcept
            {
                Taxonomy = pair.Taxonomy,
                Tag = pair.Tag,
                Label = firstLabelByPair.GetValueOrDefault(pair),
                Description = firstDescriptionByPair.GetValueOrDefault(pair),
            })
            .ToList();

        return (pairs, concepts);
    }

    private async Task<Dictionary<string, FilingDocumentContext[]>> LoadDocumentsByAccession(
        EquityIssuer stock,
        CancellationToken cancellationToken,
        List<string> accessions = null
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var documents = scope
            .ServiceProvider.GetRequiredService<DocumentRepository>()
            .GetLiveDocuments()
            .Where(d => d.EquityIssuerId == stock.Id && d.AccessionNumber != null);
        if (accessions != null)
            documents = documents.Where(d => accessions.Contains(d.AccessionNumber));

        var rows = await documents
            .Select(d => new
            {
                d.AccessionNumber,
                Filing = new FilingDocumentContext(d.Id, d.ReportingForDate, d.DocumentType),
            })
            .ToListAsync(cancellationToken);
        return rows.GroupBy(row => row.AccessionNumber)
            .ToDictionary(g => g.Key, g => g.Select(row => row.Filing).ToArray());
    }

    private static bool IsTransition(DocumentType type) =>
        SecForms.Find(type)?.Family == SecFormFamily.Transition;

    private static FinancialFact BuildFact(
        EquityIssuer stock,
        ParsedFact p,
        Dictionary<(FactTaxonomy, string), Guid> conceptIds,
        Dictionary<string, FilingDocumentContext[]> documents
    )
    {
        if (!conceptIds.TryGetValue((p.Taxonomy, p.Tag), out var conceptId))
            return null;

        // SEC also reports forms outside the catalog. Keep the existing fallback
        // for these instead of creating unregistered types from the wire spelling.
        var form = DocumentType.FromDisplayName(p.Form) ?? DocumentType.Other;
        // An ordinary report under the same accession cannot supply a transition's link
        // or reset its fiscal year. An amendment must point to its own form, too.
        var document = documents
            .GetValueOrDefault(p.Accession)
            ?.LastOrDefault(d =>
                IsTransition(form) ? d.DocumentType == form : !IsTransition(d.DocumentType)
            );
        var fiscalIdentity = ValidateAgainstFilingDocumentPeriod(stock, p, document);

        return new FinancialFact
        {
            EquityIssuerId = stock.Id,
            FinancialConceptId = conceptId,
            DocumentId = document?.Id,
            Unit = p.Unit,
            PeriodType = p.PeriodType,
            PeriodStart = p.PeriodStart,
            PeriodEnd = p.PeriodEnd,
            Value = p.Value,
            FiscalYear = fiscalIdentity.Year,
            FiscalPeriod = fiscalIdentity.Period,
            Form = form,
            FiledDate = p.Filed,
            AccessionNumber = p.Accession,
            Frame = p.Frame,
            Source = FinancialFactSource.CompanyFacts,
        };
    }

    // The Company Facts fy/fp fields identify the filing, and old importer rows can retain that
    // high stamp. For the accession's own annual period, the stored SEC document supplies an
    // independent period anchor. Re-resolve against that exact span; if company FYE metadata is
    // unavailable or stale, a matching annual filing still establishes an FY ending in the
    // document period's calendar year. Comparable prior-year facts in the same accession do not
    // match ReportingForDate and continue through the ordinary date resolver.
    private static (int Year, SecFiscalPeriod Period) ValidateAgainstFilingDocumentPeriod(
        EquityIssuer stock,
        ParsedFact fact,
        FilingDocumentContext document
    )
    {
        var original = (fact.FiscalYear, fact.FiscalPeriod);
        if (
            document == null
            || fact.PeriodType != FactPeriodType.Duration
            || fact.PeriodEnd != document.ReportingForDate
            || fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber is < 350 or > 380
            || !IsAnnualPeriodicForm(document.DocumentType)
        )
            return original;

        var resolved = FiscalPeriodResolver.Resolve(
            fact.PeriodStart,
            document.ReportingForDate,
            stock.FiscalYearEndMonth,
            stock.FiscalYearEndDay
        );
        if (resolved is { } validated && validated.Period == SecFiscalPeriod.FullYear)
            return validated;

        return (document.ReportingForDate.Year, SecFiscalPeriod.FullYear);
    }

    internal static bool IsAnnualPeriodicForm(DocumentType form) =>
        FinancialFactSourcePriority.IsAnnualPeriodicForm(form);

    // The CIK set one facts import reads: primary first, then every attached
    // secondary. Distinct because the subsidiary-attach path writes SEC's value
    // verbatim — a duplicate would double the companyfacts download and the
    // parsed set held in memory. Internal static so the unit suite pins it.
    internal static IEnumerable<string> CiksFor(EquityIssuer stock)
    {
        return new[] { stock.Cik }.Concat(stock.SecondaryCiks ?? []).Distinct();
    }

    private async Task<bool> CommonStockStillExists(
        EquityIssuer stock,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        return await dbContext
            .Set<EquityIssuer>()
            .AsNoTracking()
            .AnyAsync(s => s.Id == stock.Id, cancellationToken);
    }

    private async Task FlushFacts(List<FinancialFact> items, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();

        await dbContext
            .Set<FinancialFact>()
            .UpsertRange(items)
            // Must name the unique index's full column list (including
            // DimensionsKey) or Postgres can't infer the ON CONFLICT target.
            .On(f => new
            {
                f.EquityIssuerId,
                f.FinancialConceptId,
                f.Unit,
                f.PeriodStart,
                f.PeriodEnd,
                f.AccessionNumber,
                f.DimensionsKey,
            })
            .WhenMatched(
                (existing, incoming) =>
                    new FinancialFact
                    {
                        Value = incoming.Value,
                        // The API carries no precision: an unchanged value keeps the stored one,
                        // a changed value drops it (it described the old value).
                        Decimals =
                            existing.Value == incoming.Value
                                ? existing.Decimals
                                : incoming.Decimals,
                        PeriodType = incoming.PeriodType,
                        FiscalYear = incoming.FiscalYear,
                        FiscalPeriod = incoming.FiscalPeriod,
                        Form = incoming.Form,
                        Frame = incoming.Frame,
                        FiledDate = incoming.FiledDate,
                        DocumentId = incoming.DocumentId,
                        Source = incoming.Source,
                    }
            )
            .UpdateIf(
                (existing, incoming) =>
                    existing.Value != incoming.Value
                    || existing.Source != incoming.Source
                    || existing.PeriodType != incoming.PeriodType
                    || existing.FiscalYear != incoming.FiscalYear
                    || existing.FiscalPeriod != incoming.FiscalPeriod
                    || existing.Form != incoming.Form
                    || existing.Frame != incoming.Frame
                    || (existing.Frame == null && incoming.Frame != null)
                    || (existing.Frame != null && incoming.Frame == null)
                    || existing.FiledDate != incoming.FiledDate
                    || existing.DocumentId != incoming.DocumentId
                    || (existing.DocumentId == null && incoming.DocumentId != null)
                    || (existing.DocumentId != null && incoming.DocumentId == null)
            )
            .RunAsync(cancellationToken);
    }

    private async Task<FinancialFactsSyncStatus> GetSyncStatus(
        EquityIssuer stock,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<FinancialFactsSyncStatusRepository>();
        return await repo.GetByIssuerId(stock.Id).FirstOrDefaultAsync(cancellationToken);
    }

    private async Task DeleteRejectedFacts(
        EquityIssuer stock,
        IReadOnlyCollection<FinancialFact> rejected,
        CancellationToken cancellationToken
    )
    {
        var keys = rejected.Select(NaturalKey).ToHashSet();
        var accessions = rejected.Select(f => f.AccessionNumber).Distinct().ToList();
        var conceptIds = rejected.Select(f => f.FinancialConceptId).Distinct().ToList();

        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var candidates = await dbContext
            .Set<FinancialFact>()
            .Where(f =>
                f.EquityIssuerId == stock.Id
                && f.DimensionsKey == ""
                && accessions.Contains(f.AccessionNumber)
                && conceptIds.Contains(f.FinancialConceptId)
                // Another source's fact under the same key was never Company Facts' to refuse.
                && BalanceSheetRefusalGate.JudgedSources.Contains(f.Source)
            )
            .ToListAsync(cancellationToken);
        var rows = candidates.Where(f => keys.Contains(NaturalKey(f))).ToList();
        if (rows.Count == 0)
            return;

        dbContext.RemoveRange(rows);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task<bool> HasSupersededFilingFills(
        EquityIssuer stock,
        List<ParsedFact> emitted,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        return await PeriodicFilingFills(dbContext, stock, emitted).AnyAsync(cancellationToken);
    }

    // The consolidated 10-Q/10-K filing-XBRL fills of the issuer on accessions Company Facts
    // emits, and a cover-page share count only where it emits that count: it can carry a filing and
    // omit its count. The form list mirrors XbrlFactExtractionService.DomesticPeriodicForms.
    private static IQueryable<FinancialFact> PeriodicFilingFills(
        EquiblesFinancialDbContext dbContext,
        EquityIssuer stock,
        List<ParsedFact> emitted
    )
    {
        var emittedAccessions = emitted.Select(p => p.Accession).Distinct().ToList();
        var coverTags = XbrlFactExtractionService.CoverShareCountTags;
        var emittedCoverAccessions = emitted
            .Where(p => p.Taxonomy == FactTaxonomy.Dei && coverTags.Contains(p.Tag))
            .Select(p => p.Accession)
            .Distinct()
            .ToList();
        return dbContext
            .Set<FinancialFact>()
            .Where(f =>
                f.EquityIssuerId == stock.Id
                && f.Source == FinancialFactSource.FilingXbrl
                && f.DimensionsKey == ""
                && f.FinancialConcept.Taxonomy != FactTaxonomy.Custom
                && (
                    f.Form == DocumentType.TenQ
                    || f.Form == DocumentType.TenQa
                    || f.Form == DocumentType.TenK
                    || f.Form == DocumentType.TenKa
                )
                && emittedAccessions.Contains(f.AccessionNumber)
                && (
                    f.FinancialConcept.Taxonomy != FactTaxonomy.Dei
                    || !coverTags.Contains(f.FinancialConcept.Tag)
                    || emittedCoverAccessions.Contains(f.AccessionNumber)
                )
            );
    }

    // A 10-Q/10-K consolidated fill stands in for Company Facts only until the API carries its
    // accession. The upsert above re-stamped every fill the API re-emitted, so a fill still on an
    // emitted accession is one the API does not state, and goes; a cover-page share count goes only
    // when the API states that filing's count. Extension concepts and dimensional rows never reach
    // the API, and foreign-form fills keep filling what it omits.
    private async Task DeleteSupersededFilingFills(
        EquityIssuer stock,
        List<ParsedFact> emitted,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var deleted = await PeriodicFilingFills(dbContext, stock, emitted)
            .ExecuteDeleteAsync(cancellationToken);
        if (deleted > 0)
            _logger.LogInformation(
                "Removed {Count} filing-XBRL fills superseded by Company Facts for {Ticker} (CIK {Cik})",
                deleted,
                stock.Presentation?.Listing?.Ticker,
                stock.Cik
            );
    }

    private static FactNaturalKey NaturalKey(FinancialFact fact) =>
        new(
            fact.EquityIssuerId,
            fact.FinancialConceptId,
            fact.Unit,
            fact.PeriodStart,
            fact.PeriodEnd,
            fact.AccessionNumber,
            fact.DimensionsKey
        );

    private static bool TryMapTaxonomy(string key, out FactTaxonomy taxonomy)
    {
        switch (key?.ToLowerInvariant())
        {
            case "us-gaap":
                taxonomy = FactTaxonomy.UsGaap;
                return true;
            case "dei":
                taxonomy = FactTaxonomy.Dei;
                return true;
            case "ifrs-full":
                taxonomy = FactTaxonomy.IfrsFull;
                return true;
            case "srt":
                taxonomy = FactTaxonomy.Srt;
                return true;
            case "invest":
                taxonomy = FactTaxonomy.Invest;
                return true;
            default:
                taxonomy = default;
                return false;
        }
    }

    private static bool TryMapFiscalPeriod(string fp, out SecFiscalPeriod fiscalPeriod)
    {
        switch (fp?.ToUpperInvariant())
        {
            case "FY":
                fiscalPeriod = SecFiscalPeriod.FullYear;
                return true;
            case "Q1":
                fiscalPeriod = SecFiscalPeriod.Q1;
                return true;
            case "Q2":
                fiscalPeriod = SecFiscalPeriod.Q2;
                return true;
            case "Q3":
                fiscalPeriod = SecFiscalPeriod.Q3;
                return true;
            case "Q4":
                fiscalPeriod = SecFiscalPeriod.Q4;
                return true;
            default:
                fiscalPeriod = default;
                return false;
        }
    }

    // SEC emits the same (concept, unit, period, accession) tuple more
    // than once (frame vs non-frame duplicates, restatement re-emits).
    // Postgres ON CONFLICT DO UPDATE rejects a batch that targets the
    // same row twice, so collapse to one row per unique-index key,
    // keeping the latest-filed value.
    internal static List<FinancialFact> CollapseToNaturalKey(List<FinancialFact> built) =>
        built
            .LatestPerGroup(
                f =>
                    (
                        f.EquityIssuerId,
                        f.FinancialConceptId,
                        f.Unit,
                        f.PeriodStart,
                        f.PeriodEnd,
                        f.AccessionNumber,
                        f.DimensionsKey
                    ),
                f => f.FiledDate
            )
            .ToList();

    private sealed class ParsedFact
    {
        public FactTaxonomy Taxonomy { get; init; }
        public string Tag { get; init; }
        public string Label { get; init; }
        public string Description { get; init; }
        public string Unit { get; init; }
        public FactPeriodType PeriodType { get; init; }
        public DateOnly PeriodStart { get; init; }
        public DateOnly PeriodEnd { get; init; }
        public decimal Value { get; init; }
        public int FiscalYear { get; set; }
        public SecFiscalPeriod FiscalPeriod { get; set; }
        public int? FilingYear { get; init; }
        public SecFiscalPeriod? FilingPeriod { get; init; }
        public string Form { get; init; }
        public DateOnly Filed { get; init; }
        public string Accession { get; init; }
        public string Frame { get; init; }
    }

    private sealed record FactNaturalKey(
        Guid CommonStockId,
        Guid FinancialConceptId,
        string Unit,
        DateOnly PeriodStart,
        DateOnly PeriodEnd,
        string AccessionNumber,
        string DimensionsKey
    );

    internal sealed record FilingDocumentContext(
        Guid Id,
        DateOnly ReportingForDate,
        DocumentType DocumentType
    );
}

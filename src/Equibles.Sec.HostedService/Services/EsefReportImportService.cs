using System.Xml;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Integrations.Common.Http;
using Equibles.Integrations.XbrlFilings;
using Equibles.Integrations.XbrlFilings.Models;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Contracts;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.Repositories;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Stores European ESEF report history for every verified issuer we hold, as documents carrying the
/// report's own XBRL envelope. Only period evidence is parsed here: the extraction sweep selects any captured
/// envelope, so storing the document is the whole of this lane's work.
/// </summary>
[Service]
public class EsefReportImportService(
    XbrlFilingsClient client,
    EquityIssuerRepository issuerRepository,
    FinancialFactRepository factRepository,
    DocumentRepository documentRepository,
    EsefOversizedReportRepository oversizedRepository,
    IDocumentPersistenceService documentPersistence,
    EquityIdentityManager identityManager,
    ISecDocumentHtmlNormalizer normalizer,
    ISecDocumentHtmlToMarkdownConverter converter,
    EsefVisualReportText visualReports,
    IOptions<EsefReportScraperOptions> options,
    ILogger<EsefReportImportService> logger
) : IImporter
{
    // The host takes about as long over a thousand rows as over a hundred, so a large page makes the walk ten times
    // shorter: fewer requests to it, and less to lose when a connection or the process stops midway.
    internal const int IndexPageSize = 1_000;

    // A guard on the enumeration rather than a budget: the whole corpus was 25,912 filings when this was
    // written, so a pass that keeps asking for pages past this is reading something other than that index.
    internal const int MaxIndexPages = 200;

    /// <summary>
    /// The largest envelope this lane stores, equal to the extraction sweep's own parse ceiling: past it a
    /// report yields no fact, so storing it would only spend the issuer's one accession on bytes nothing
    /// reads. Also the largest JSON report fetched. Pinned equal to the extractor's by test.
    /// </summary>
    internal const int MaxReportBytes = 50 * 1024 * 1024;

    /// <summary>
    /// The largest inline report fetched. One past <see cref="MaxReportBytes"/> is stored only when it
    /// proves an annual report and its figures copy fits the envelope. The host states no content length,
    /// so a refusal costs the whole download; it is recorded in <see cref="EsefOversizedReport"/> against
    /// this number, which re-opens the filing if the ceiling ever rises.
    /// </summary>
    internal const int MaxInlineReportBytes = XbrlFilingsClient.MaxReportBytes;

    // Document.SourceUrl is 500 characters wide. A longer address would throw inside the save, be caught
    // as a per-issuer failure and be retried every cycle for ever, so it is refused before the fetch.
    internal const int MaxSourceUrlLength = 500;

    public async Task Import(CancellationToken cancellationToken)
    {
        var issuers = await LoadCandidateIssuers(cancellationToken);
        if (issuers.Count == 0)
        {
            logger.LogInformation(
                "No verified issuer carries a legal entity identifier without a CIK; nothing to capture."
            );
            return;
        }

        var filings = await ReadCorpus(issuers.Keys, cancellationToken);
        var stored = await LoadStoredReferences(cancellationToken);
        var refusals = await LoadRefusals(cancellationToken);

        var budget = Math.Max(1, options.Value.MaxCapturesPerCycle);
        var captured = 0;
        var failed = 0;
        var upToDate = 0;
        var withoutFiling = 0;
        var refused = 0;
        var refusedBefore = 0;
        var skipped = 0;

        var orderedIssuers = issuers.OrderBy(pair =>
        {
            if (!filings.TryGetValue(pair.Key, out var available))
                return true;
            var latest = EsefFilingSelection.PickLatest(available, pair.Value.MarketCountryCode);
            if (latest == null)
                return true;
            var latestReference = EsefFilingSelection.FilingReference(latest);
            return stored.Contains(latestReference) || CaptureAddress(latest, refusals) == null;
        });
        foreach (var (lei, issuer) in orderedIssuers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A refusal is charged: the host states no content length, so reaching the ceiling costs the
            // ceiling's worth of transfer. It is charged safely only because it is remembered, so one
            // report spends the budget once rather than every cycle. A skip costs no request and is free.
            if (captured + failed + refused >= budget)
                break;
            if (!filings.TryGetValue(lei, out var candidates))
            {
                withoutFiling++;
                continue;
            }
            var history = EsefFilingSelection.PickHistory(candidates, issuer.MarketCountryCode);
            if (history.Count == 0)
            {
                withoutFiling++;
                continue;
            }
            var filing = history.FirstOrDefault(candidate =>
                !stored.Contains(EsefFilingSelection.FilingReference(candidate))
                && CaptureAddress(candidate, refusals) != null
            );
            if (filing == null)
            {
                if (history.Any(candidate => CaptureAddress(candidate, refusals) == null))
                    refusedBefore++;
                else
                    upToDate++;
                continue;
            }
            var reference = EsefFilingSelection.FilingReference(filing);
            try
            {
                switch (
                    await Capture(
                        issuer,
                        filing,
                        history[0].PeriodEnd.Value,
                        reference,
                        CaptureAddress(filing, refusals),
                        cancellationToken
                    )
                )
                {
                    case EsefCaptureOutcome.Stored:
                        captured++;
                        // A report refused under a lower ceiling and stored under this one leaves a row
                        // that contradicts the document, so it is cleared rather than kept.
                        if (refusals.ContainsKey(reference))
                            await ForgetOversized(reference);
                        break;
                    case EsefCaptureOutcome.Refused:
                        refused++;
                        break;
                    case EsefCaptureOutcome.Skipped:
                        skipped++;
                        break;
                    default:
                        throw new InvalidOperationException("Unhandled capture outcome.");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            // One issuer's unreadable report never stops the pass; the next cycle retries it, because
            // nothing was stored for it and the corpus read is the same either way.
            catch (Exception exception)
            {
                failed++;
                logger.LogWarning(
                    exception,
                    "Could not capture the European ESEF report {Reference} for issuer {IssuerId}.",
                    reference,
                    issuer.Id
                );
            }
            finally
            {
                // One scoped context serves the whole pass, so a failed save leaves its rows tracked and the
                // next issuer's save would flush them outside any transaction. Each issuer starts clean.
                documentRepository.ClearChangeTracker();
            }
        }

        logger.LogInformation(
            "ESEF report cycle complete: {Captured} captured, {Failed} failed, {Refused} refused as too "
                + "large, {RefusedBefore} refused on an earlier cycle, {Skipped} skipped, "
                + "{UpToDate} already current, {WithoutFiling} with no filing in the index, "
                + "{Issuers} verified issuers, {Filings} issuers matched",
            captured,
            failed,
            refused,
            refusedBefore,
            skipped,
            upToDate,
            withoutFiling,
            issuers.Count,
            filings.Count
        );
    }

    /// <summary>
    /// The issuers this lane may capture for: a legal entity identifier to match the index on, and no figures
    /// the SEC lane supplied. A CIK alone governs nothing: a registration that never filed statements, such as an
    /// over-the-counter line's, leaves the European report as the company's one source. An issuer whose CIK did
    /// supply figures is left to that lane, whose facts a later-filed European report would otherwise supersede on
    /// the readers' filed-date tie-break.
    /// </summary>
    internal async Task<Dictionary<string, EsefCandidateIssuer>> LoadCandidateIssuers(
        CancellationToken cancellationToken
    )
    {
        var facts = factRepository.GetAll();
        var rows = await issuerRepository
            .GetCurrentDirectory()
            .Where(issuer =>
                issuer.LegalEntityIdentifier != null
                && (
                    issuer.Cik == null
                    || !facts.Any(fact =>
                        fact.EquityIssuerId == issuer.Id
                        && fact.Form != DocumentType.EsefAnnualReport
                        && fact.Form != DocumentType.EsefReport
                    )
                )
            )
            .Select(issuer => new
            {
                issuer.Id,
                issuer.LegalEntityIdentifier,
                issuer.Cik,
                Presented = issuer.Presentation.Listing.MarketCountryCode,
                PresentedOnVenue = issuer.Presentation.Listing.MarketIdentifierCode != null,
                // A CIK holder presents its US line, which no European index files under; an issuer without a CIK
                // keeps the country it presents, so the filing it already stored stays the one picked.
                Venue = issuer
                    .Securities.SelectMany(security => security.Listings)
                    .Where(listing => listing.Active && listing.MarketIdentifierCode != null)
                    .OrderBy(listing => listing.MarketCountryCode)
                    .Select(listing => listing.MarketCountryCode)
                    .FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);
        var issuers = new Dictionary<string, EsefCandidateIssuer>(StringComparer.OrdinalIgnoreCase);
        // Two records of one legal entity are a duplicate the issuer queue resolves; until then the one without a
        // CIK keeps the reports, as before.
        foreach (var row in rows.OrderBy(row => row.Cik == null))
        {
            issuers[row.LegalEntityIdentifier] = new EsefCandidateIssuer(
                row.Id,
                row.LegalEntityIdentifier,
                row.Cik == null || row.PresentedOnVenue ? row.Presented : row.Venue ?? row.Presented
            );
        }
        return issuers;
    }

    private async Task<HashSet<string>> LoadStoredReferences(CancellationToken cancellationToken)
    {
        var references = await documentRepository
            .GetAll()
            .Where(document =>
                (
                    document.DocumentType == DocumentType.EsefAnnualReport
                    || document.DocumentType == DocumentType.EsefReport
                )
                && document.AccessionNumber != null
            )
            .Select(document => document.AccessionNumber)
            .ToListAsync(cancellationToken);
        return new HashSet<string>(references, StringComparer.OrdinalIgnoreCase);
    }

    private async Task<Dictionary<string, EsefOversizedReport>> LoadRefusals(
        CancellationToken cancellationToken
    )
    {
        var rows = await oversizedRepository.GetAll().AsNoTracking().ToListAsync(cancellationToken);
        return rows.ToDictionary(row => row.Reference, StringComparer.OrdinalIgnoreCase);
    }

    private static Uri CaptureAddress(
        XbrlFiling filing,
        IReadOnlyDictionary<string, EsefOversizedReport> refusals
    )
    {
        var reference = EsefFilingSelection.FilingReference(filing);
        if (!refusals.TryGetValue(reference, out var refusal))
            return filing.ReportUrl;
        var htmlRefused =
            (
                refusal.HtmlSourceUrl == filing.ReportUrl.ToString()
                && refusal.HtmlCeilingBytes >= MaxInlineReportBytes
            )
            || (
                refusal.SourceUrl == filing.ReportUrl.ToString()
                && refusal.CeilingBytes >= MaxInlineReportBytes
            );
        if (!htmlRefused)
            return filing.ReportUrl;
        if (
            filing.JsonUrl == null
            || filing.JsonUrl == filing.ReportUrl
            || (
                refusal.SourceUrl == filing.JsonUrl.ToString()
                && refusal.CeilingBytes >= MaxReportBytes
            )
        )
            return null;
        return filing.JsonUrl;
    }

    /// <summary>
    /// Reads the whole index rather than the countries our markets sit in, because a filing's country is
    /// where the report was filed and an issuer may file outside the country it is listed in. Only rows
    /// matching an issuer we hold are kept, so the corpus is read once and carried small. A page that cannot be
    /// read fails the pass: a partial index would pass off an older report as the issuer's latest, and its
    /// period as the fiscal year end, or another country's filing as its only one.
    /// </summary>
    private async Task<Dictionary<string, List<XbrlFiling>>> ReadCorpus(
        IReadOnlyCollection<string> leis,
        CancellationToken cancellationToken
    )
    {
        var wanted = new HashSet<string>(leis, StringComparer.OrdinalIgnoreCase);
        var matched = new Dictionary<string, List<XbrlFiling>>(StringComparer.OrdinalIgnoreCase);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var read = 0;
        var total = int.MaxValue;
        for (var page = 1; page <= MaxIndexPages && read < total; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = await client.GetFilings(page, IndexPageSize, cancellationToken);
            if (response.Filings.Count == 0)
                break;
            read += response.Filings.Count;
            total = response.TotalCount > 0 ? response.TotalCount : total;
            foreach (var filing in response.Filings)
            {
                if (
                    !EsefFilingSelection.IsEsefWithLegalEntityIdentifier(filing)
                    || filing.PeriodEnd > today
                    || (
                        filing.AddedAt.HasValue
                        && DateOnly.FromDateTime(filing.AddedAt.Value) > today
                    )
                    || (
                        filing.AddedAt.HasValue
                        && filing.PeriodEnd > DateOnly.FromDateTime(filing.AddedAt.Value)
                    )
                    || !wanted.Contains(filing.EntityIdentifier)
                )
                    continue;
                if (!matched.TryGetValue(filing.EntityIdentifier, out var list))
                {
                    list = [];
                    matched[filing.EntityIdentifier] = list;
                }
                list.Add(filing);
            }
        }
        logger.LogInformation(
            "Read {Read} filings of a stated {Total} from the European filing index; {Matched} issuers matched",
            read,
            total == int.MaxValue ? 0 : total,
            matched.Count
        );
        return matched;
    }

    /// <summary>
    /// Stores one filing, or declines it for a stated reason.
    /// </summary>
    private async Task<EsefCaptureOutcome> Capture(
        EsefCandidateIssuer candidate,
        XbrlFiling filing,
        DateOnly latestPeriodEnd,
        string reference,
        Uri captureAddress,
        CancellationToken cancellationToken
    )
    {
        if (filing.PeriodEnd is not { } indexedEnd)
            return EsefCaptureOutcome.Skipped;

        var sourceUrl = captureAddress.ToString();
        var isJson = captureAddress == filing.JsonUrl && captureAddress != filing.ReportUrl;
        if (sourceUrl.Length > MaxSourceUrlLength)
        {
            logger.LogWarning(
                "Skipping the European ESEF report {Reference}: its address is {Length} characters, "
                    + "past the {Limit} the document records.",
                reference,
                sourceUrl.Length,
                MaxSourceUrlLength
            );
            return EsefCaptureOutcome.Skipped;
        }

        var issuer = await issuerRepository.Get(candidate.Id);
        if (issuer == null)
        {
            logger.LogWarning(
                "Skipping the European ESEF report {Reference}: issuer {IssuerId} is gone.",
                reference,
                candidate.Id
            );
            return EsefCaptureOutcome.Skipped;
        }

        var ceiling = isJson ? MaxReportBytes : MaxInlineReportBytes;
        SameOriginPayload payload;
        try
        {
            payload = await client.GetReport(captureAddress, ceiling, cancellationToken);
        }
        // Only the ceiling, which is a property of the report rather than a fault. An off-origin address or
        // a redirect off the origin stays a failure, because it is a reason to re-verify the source.
        catch (SameOriginSizeException exception)
        {
            logger.LogWarning(
                exception,
                "Refusing the European ESEF report {Reference}: it is past the {Limit}-byte ceiling.",
                reference,
                ceiling
            );
            await RememberOversized(reference, sourceUrl, isJson);
            return EsefCaptureOutcome.Refused;
        }

        // The index states when it received the report, not when the issuer filed it. It is the only
        // date the source gives beyond the period, and it is never earlier than the filing.
        var filingDay = filing.AddedAt is { } added
            ? DateOnly.FromDateTime(added.Date)
            : indexedEnd;
        var report = payload.Bytes;
        var envelope = report;
        DateOnly? provenEnd = null;
        var large = report.Length > MaxReportBytes;
        if (large)
        {
            try
            {
                (envelope, provenEnd) = EsefReportEnvelope.Build(
                    report,
                    candidate.LegalEntityIdentifier,
                    indexedEnd,
                    filingDay
                );
            }
            // Only a proven annual report is read past the envelope limit, because the readers of a
            // stored original take annual reports alone. The refusal is a property of the report, so it
            // is remembered like the ceiling's and the JSON is tried next.
            catch (Exception exception) when (exception is InvalidDataException or XmlException)
            {
                logger.LogWarning(
                    exception,
                    "Refusing the European ESEF report {Reference}: its {Size} bytes hold no annual "
                        + "figures copy within the {Limit}-byte envelope.",
                    reference,
                    report.Length,
                    MaxReportBytes
                );
                await RememberOversized(reference, sourceUrl, isJson);
                return EsefCaptureOutcome.Refused;
            }
        }
        var html = large
            ? EsefReportEnvelope.Decode(report)
            : SameOriginTextReader.Decode(payload.CharSet, report);
        provenEnd ??= isJson
            ? EsefAnnualPeriod.Prove(
                new JsonXbrlParser().Parse(html, candidate.LegalEntityIdentifier),
                candidate.LegalEntityIdentifier,
                indexedEnd,
                filingDay
            )
            : EsefAnnualPeriod.ProveInline(
                html,
                candidate.LegalEntityIdentifier,
                indexedEnd,
                filingDay
            );
        // The index dates some reports by one figure later than their year. The reference keeps its date, since
        // that is the report's identity there.
        var periodEnd = provenEnd ?? indexedEnd;
        byte[] content;
        if (isJson)
        {
            content = EsefJsonReportContent.Build(
                html,
                candidate.LegalEntityIdentifier,
                periodEnd,
                normalizer,
                converter
            );
            // Reports before 2022 tag no notes, so their prose is only in the visual report this JSON
            // was taken in place of.
            if (
                content.Length == 0
                && filing.ReportUrl != null
                && filing.ReportUrl != captureAddress
            )
            {
                try
                {
                    content = await visualReports.FromReportAddress(
                        candidate.LegalEntityIdentifier,
                        periodEnd,
                        filing.ReportUrl,
                        cancellationToken
                    );
                }
                // A visual report naming another issuer or period does not unmake the JSON's facts, so
                // the report is still stored; a transient failure leaves the filing for the next pass.
                catch (InvalidDataException exception)
                {
                    logger.LogWarning(
                        exception,
                        "The European ESEF report {Reference} is stored without text: its visual report "
                            + "does not match it.",
                        reference
                    );
                }
            }
        }
        else
        {
            content = EsefReportContent.Build(html, normalizer, converter);
        }
        if (!isJson && content.Length == 0)
        {
            logger.LogWarning(
                "The European ESEF report {Reference} is stored with no retrieval text: its readable "
                    + "half is {Size} characters. Its facts are unaffected.",
                reference,
                html.Length
            );
        }
        // Stamp before publishing the envelope to extraction. An unread latest report or an
        // older backfill cannot prove the current calendar; ESEF also carries interim reports.
        if (
            provenEnd != null
            && indexedEnd == latestPeriodEnd
            && !await HasNewerAnnualReport(issuer.Id, periodEnd, cancellationToken)
        )
            await StampFiscalYearEnd(issuer, periodEnd);

        await documentPersistence.Save(
            issuer,
            content,
            $"{reference}.txt",
            provenEnd != null ? DocumentType.EsefAnnualReport : DocumentType.EsefReport,
            filingDay,
            periodEnd,
            sourceUrl,
            reference,
            xbrl: XbrlCaptureResult.Captured(
                isJson ? XbrlType.JsonXbrl : XbrlType.InlineIxbrl,
                reference,
                envelope
            ),
            // A figures copy may have lost its layout, so the report as served is kept beside it.
            asFiledHtml: large ? AsFiledHtmlCaptureResult.Built(report, []) : null,
            // A European report has no SEC rendering of its statements, so the capture lane that fetches
            // those is told there is nothing to fetch rather than left to discover it against EDGAR.
            reportedStatements: XbrlCaptureStatus.NotPresent,
            cancellationToken: cancellationToken
        );
        return EsefCaptureOutcome.Stored;
    }

    /// <summary>
    /// Records the refusal against the ceiling it was made under, so the report is not fetched again while
    /// that ceiling stands. Written before the pass moves on, because one scoped context serves the whole
    /// pass and the next issuer clears the change tracker.
    /// </summary>
    private async Task RememberOversized(string reference, string sourceUrl, bool isJson)
    {
        var ceiling = isJson ? MaxReportBytes : MaxInlineReportBytes;
        var existing = await oversizedRepository.Get(reference);
        if (existing == null)
        {
            oversizedRepository.Add(
                new EsefOversizedReport
                {
                    Reference = reference,
                    SourceUrl = sourceUrl,
                    CeilingBytes = ceiling,
                    HtmlSourceUrl = isJson ? null : sourceUrl,
                    HtmlCeilingBytes = isJson ? null : ceiling,
                    RefusedAt = DateTime.UtcNow,
                }
            );
        }
        else
        {
            // Already tracked by the read above, so the change is saved without re-marking the row.
            var preserveJsonRefusal =
                !isJson
                && existing.HtmlSourceUrl != null
                && existing.SourceUrl != existing.HtmlSourceUrl;
            if (isJson && existing.HtmlSourceUrl == null)
            {
                existing.HtmlSourceUrl = existing.SourceUrl;
                existing.HtmlCeilingBytes = existing.CeilingBytes;
            }
            else if (!isJson)
            {
                existing.HtmlSourceUrl = sourceUrl;
                existing.HtmlCeilingBytes = ceiling;
            }
            if (!preserveJsonRefusal)
            {
                existing.SourceUrl = sourceUrl;
                existing.CeilingBytes = ceiling;
            }
            existing.RefusedAt = DateTime.UtcNow;
        }
        await oversizedRepository.SaveChanges();
    }

    /// <summary>
    /// Clears a refusal whose report has since been stored. The document is committed either way, so a
    /// failure here leaves an untidy row rather than making the capture count as a failure too.
    /// </summary>
    private async Task ForgetOversized(string reference)
    {
        try
        {
            var existing = await oversizedRepository.Get(reference);
            if (existing == null)
                return;
            oversizedRepository.Delete(existing);
            await oversizedRepository.SaveChanges();
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Could not clear the refusal recorded for the European ESEF report {Reference}.",
                reference
            );
        }
    }

    private Task<bool> HasNewerAnnualReport(
        Guid issuerId,
        DateOnly periodEnd,
        CancellationToken cancellationToken
    ) =>
        documentRepository
            .GetAll()
            .AnyAsync(
                document =>
                    document.EquityIssuerId == issuerId
                    && document.DocumentType == DocumentType.EsefAnnualReport
                    && document.ReportingForDate > periodEnd,
                cancellationToken
            );

    /// <summary>
    /// Records the issuer's fiscal year end from the period its own annual report covers, when nothing has
    /// recorded one yet. Without it every fact this lane stores falls back to a date-derived label, which
    /// files an annual balance sheet under a quarter.
    /// </summary>
    private async Task StampFiscalYearEnd(
        Equibles.CommonStocks.Data.Models.EquityIssuer issuer,
        DateOnly periodEnd
    )
    {
        if (issuer.FiscalYearEndMonth != null)
            return;
        await identityManager.SetFiscalYearEnd(issuer, periodEnd.Month, periodEnd.Day);
    }

    internal enum EsefCaptureOutcome
    {
        /// <summary>The report was stored.</summary>
        Stored,

        /// <summary>
        /// The report was read to the ceiling and refused, which costs that many bytes of transfer; the
        /// refusal is recorded so they are not paid again.
        /// </summary>
        Refused,

        /// <summary>Nothing was fetched and nothing decided, so the next cycle looks at the filing again.</summary>
        Skipped,
    }

    internal record EsefCandidateIssuer(
        Guid Id,
        string LegalEntityIdentifier,
        string MarketCountryCode
    );
}

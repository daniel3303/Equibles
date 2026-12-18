using System.Net;
using System.Text;
using System.Xml;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Models;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Fills in cover-page details for stored 13D/13G filings that have none, newest first: the
/// history imported before details were kept, and any filing whose realtime write failed.
/// </summary>
[Service]
public class BeneficialOwnershipDetailSyncService
{
    private const string PrimaryDocument = "primary_doc.xml";

    /// <summary>
    /// Bounded automatic replay window for existing XML 13D/13G rows stored before versioned XML
    /// parsing, restricted to issuers with a corroborating closing Form 8-K (Item 2.01, 3.02 or 5.01).
    /// </summary>
    internal static readonly DateOnly XmlReplayFiledSince = new(2026, 9, 1);

    private const int Closing8KWindowDays = 14;

    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly ISecEdgarClient _edgarClient;
    private readonly Filing13DGXmlParser _parser;
    private readonly BeneficialOwnershipDetailWriter _writer;
    private readonly ILogger<BeneficialOwnershipDetailSyncService> _logger;
    private readonly TimeProvider _clock;

    public BeneficialOwnershipDetailSyncService(
        EquiblesFinancialDbContext dbContext,
        ISecEdgarClient edgarClient,
        Filing13DGXmlParser parser,
        BeneficialOwnershipDetailWriter writer,
        ILogger<BeneficialOwnershipDetailSyncService> logger,
        TimeProvider clock = null
    )
    {
        _dbContext = dbContext;
        _edgarClient = edgarClient;
        _parser = parser;
        _writer = writer;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// Reads up to <paramref name="maxFilings"/> filings without details and returns true when the
    /// worker should continue at once: more remain and this pass stored something. An EDGAR outage
    /// ends the pass and leaves the rest for the next cycle.
    /// </summary>
    public async Task<bool> SyncMissing(int maxFilings, CancellationToken cancellationToken)
    {
        var candidates = await _dbContext
            .Set<InstitutionalFiling>()
            .AsNoTracking()
            .Where(filing => filing.FilingType != FilingType.Form13F)
            .Where(filing =>
                !_dbContext
                    .Set<BeneficialOwnershipFiling>()
                    .Any(detail => detail.AccessionNumber == filing.AccessionNumber)
            )
            .OrderByDescending(filing => filing.FilingDate)
            .ThenByDescending(filing => filing.AccessionNumber)
            .Select(filing => new DetailCandidate(
                filing.AccessionNumber,
                filing.FilingType,
                filing.FilingDate,
                filing.InstitutionalHolder.Cik
            ))
            .Take(maxFilings + 1)
            .ToListAsync(cancellationToken);

        if (candidates.Count <= maxFilings)
        {
            var replaySlots = maxFilings + 1 - candidates.Count;
            var replayCandidates = await SelectXmlReplayCandidates(replaySlots, cancellationToken);
            var existingAccessions = candidates
                .Select(c => c.AccessionNumber)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var replay in replayCandidates)
            {
                if (existingAccessions.Add(replay.AccessionNumber))
                    candidates.Add(replay);
            }
        }

        var stored = 0;
        var unreadable = 0;
        var skipped = 0;
        var outageFailuresInARow = 0;
        foreach (var candidate in candidates.Take(maxFilings))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await Sync(candidate, cancellationToken))
                    stored++;
                else
                    unreadable++;
                outageFailuresInARow = 0;
            }
            catch (HttpRequestException exception) when (IsOutage(exception))
            {
                // One document answering like an outage is skipped, so it cannot hold the head of
                // the order; a second in a row is an outage and ends the pass.
                if (++outageFailuresInARow < 2)
                {
                    _logger.LogWarning(
                        exception,
                        "13D/13G detail sync skipped {Accession} this pass ({Status})",
                        candidate.AccessionNumber,
                        exception.StatusCode
                    );
                    skipped++;
                    continue;
                }

                _logger.LogWarning(
                    exception,
                    "13D/13G detail sync stopped: EDGAR is unavailable ({Status}) after {Stored} filings",
                    exception.StatusCode,
                    stored
                );
                return false;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                // A timeout or a failed write is retried on a later pass, never marked unreadable.
                _logger.LogWarning(
                    exception,
                    "13D/13G detail sync skipped {Accession} this pass",
                    candidate.AccessionNumber
                );
                skipped++;
            }
        }

        if (candidates.Count > 0)
            _logger.LogInformation(
                "13D/13G detail sync stored {Stored} filings, marked {Unreadable} unreadable and skipped {Skipped}",
                stored,
                unreadable,
                skipped
            );

        // Documents that keep failing stay at the head of the order, so a pass that stored nothing
        // waits for the next cycle instead of fetching them again at once.
        return candidates.Count > maxFilings && stored + unreadable > 0;
    }

    // Returns true when the details were stored, false when the filing was recorded as unreadable.
    private async Task<bool> Sync(DetailCandidate candidate, CancellationToken cancellationToken)
    {
        byte[] bytes;
        try
        {
            bytes = string.IsNullOrWhiteSpace(candidate.Cik)
                ? []
                : await _edgarClient.GetDocumentFileBytes(
                    candidate.Cik,
                    candidate.AccessionNumber,
                    PrimaryDocument,
                    cancellationToken
                );
        }
        catch (HttpRequestException exception) when (!IsOutage(exception))
        {
            // Any refusal other than an outage is final for the document, like a 404.
            _logger.LogInformation(
                "EDGAR refused 13D/13G {Accession} ({Status})",
                candidate.AccessionNumber,
                exception.StatusCode
            );
            bytes = [];
        }

        var filing = TryParse(
            bytes,
            candidate.AccessionNumber,
            candidate.Cik,
            candidate.FilingDate
        );
        if (candidate.IsReplay)
        {
            if (filing == null)
            {
                // Preserve the already-stored filing and reporting persons on replay failure while
                // stamping XmlParserVersion so the accession does not starve the queue.
                await _writer.MarkXmlReplayAttempted(
                    candidate.AccessionNumber,
                    Filing13DGXmlParser.CurrentVersion,
                    cancellationToken
                );
                return false;
            }

            await _writer.UpdateXmlReplayFields(filing, cancellationToken);
            return true;
        }

        if (filing == null)
        {
            // A missing or unparseable document never changes; record it so it is not refetched.
            await _writer.WriteUnreadable(
                candidate.AccessionNumber,
                candidate.FilingType,
                candidate.FilingDate,
                candidate.Cik,
                cancellationToken,
                xmlParserVersion: Filing13DGXmlParser.CurrentVersion
            );
            return false;
        }

        await _writer.Write(filing, cancellationToken);
        return true;
    }

    // Re-reads recent XML 13D/13G filings stored before XmlParserVersion when their issuer filed a
    // corroborating closing Form 8-K (Item 2.01, 3.02 or 5.01). Checks un-replayed rows first so
    // idle cycles skip 8-K scans entirely, bounds the 8-K window to the un-replayed filing date
    // span, and retires settled non-closing rows in-DB so the queue drains permanently to zero.
    private async Task<List<DetailCandidate>> SelectXmlReplayCandidates(
        int limit,
        CancellationToken cancellationToken
    )
    {
        if (limit <= 0 || _dbContext.Model.FindEntityType(typeof(Document)) == null)
            return [];

        var unReplayed = _dbContext
            .Set<BeneficialOwnershipFiling>()
            .AsNoTracking()
            .Where(filing =>
                !filing.IsUnreadable
                && filing.ParserVersion == null
                && (
                    filing.XmlParserVersion == null
                    || filing.XmlParserVersion < Filing13DGXmlParser.CurrentVersion
                )
                && filing.FilingDate >= XmlReplayFiledSince
                && filing.IssuerCik != null
                && filing.FilerCik != null
            );

        var bounds = await unReplayed
            .GroupBy(_ => 1)
            .Select(group => new
            {
                MinFilingDate = group.Min(filing => filing.FilingDate),
                MaxFilingDate = group.Max(filing => filing.FilingDate),
            })
            .FirstOrDefaultAsync(cancellationToken);
        if (bounds == null)
            return [];

        var closingFrom = bounds.MinFilingDate.AddDays(-Closing8KWindowDays);
        var closingTo = bounds.MaxFilingDate.AddDays(Closing8KWindowDays);
        var closingIssuers = await _dbContext
            .Set<Document>()
            .AsNoTracking()
            .Where(doc =>
                (
                    doc.DocumentType == DocumentType.EightK
                    || doc.DocumentType == DocumentType.EightKa
                )
                && doc.ReportingDate >= closingFrom
                && doc.ReportingDate <= closingTo
                && doc.Items != null
                && (
                    doc.Items == "2.01"
                    || doc.Items.StartsWith("2.01,")
                    || doc.Items.Contains(",2.01,")
                    || doc.Items.EndsWith(",2.01")
                    || doc.Items == "3.02"
                    || doc.Items.StartsWith("3.02,")
                    || doc.Items.Contains(",3.02,")
                    || doc.Items.EndsWith(",3.02")
                    || doc.Items == "5.01"
                    || doc.Items.StartsWith("5.01,")
                    || doc.Items.Contains(",5.01,")
                    || doc.Items.EndsWith(",5.01")
                )
            )
            .Select(doc => new { doc.Issuer.Cik, doc.Issuer.SecondaryCiks })
            .ToListAsync(cancellationToken);

        var closingCiks = closingIssuers
            .SelectMany(issuer => new[] { issuer.Cik }.Concat(issuer.SecondaryCiks ?? []))
            .Select(CikNormalizer.Canonicalize)
            .Where(cik => cik != null)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // Settled historical rows whose 14-day closing-8-K window already closed without a closing
        // 8-K can never produce a corroborated post-closing count; stamp XmlParserVersion in-DB so
        // idle cycles do not rescan them forever.
        var settledBefore = DateOnly
            .FromDateTime(_clock.GetUtcNow().UtcDateTime)
            .AddDays(-Closing8KWindowDays);
        var settledNonClosing = _dbContext
            .Set<BeneficialOwnershipFiling>()
            .Where(filing =>
                !filing.IsUnreadable
                && filing.ParserVersion == null
                && (
                    filing.XmlParserVersion == null
                    || filing.XmlParserVersion < Filing13DGXmlParser.CurrentVersion
                )
                && filing.FilingDate >= XmlReplayFiledSince
                && filing.FilingDate < settledBefore
                && filing.IssuerCik != null
                && filing.FilerCik != null
            );
        if (closingCiks.Count > 0)
            settledNonClosing = settledNonClosing.Where(filing =>
                !closingCiks.Contains(filing.IssuerCik)
            );
        await settledNonClosing.ExecuteUpdateAsync(
            setters =>
                setters.SetProperty(
                    filing => filing.XmlParserVersion,
                    Filing13DGXmlParser.CurrentVersion
                ),
            cancellationToken
        );

        if (closingCiks.Count == 0)
            return [];

        return await unReplayed
            .Where(filing => closingCiks.Contains(filing.IssuerCik))
            .OrderByDescending(filing => filing.FilingDate)
            .ThenByDescending(filing => filing.AccessionNumber)
            .Select(filing => new DetailCandidate(
                filing.AccessionNumber,
                filing.FilingType,
                filing.FilingDate,
                filing.FilerCik,
                true
            ))
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    private Parsed13DGFiling TryParse(
        byte[] bytes,
        string accessionNumber,
        string cik,
        DateOnly filingDate
    )
    {
        if (bytes.Length == 0)
            return null;

        try
        {
            return _parser.ParseFiling(
                Encoding.UTF8.GetString(bytes),
                accessionNumber,
                cik,
                filingDate
            );
        }
        catch (Exception exception) when (exception is XmlException or FormatException)
        {
            _logger.LogWarning(exception, "13D/13G {Accession} cannot be parsed", accessionNumber);
            return null;
        }
    }

    // A missing status, a server error, a throttle or a 403 (SEC's rate-limit answer) is an outage.
    private static bool IsOutage(HttpRequestException exception) =>
        exception.StatusCode
            is null
                or >= HttpStatusCode.InternalServerError
                or HttpStatusCode.TooManyRequests
                or HttpStatusCode.Forbidden;
}

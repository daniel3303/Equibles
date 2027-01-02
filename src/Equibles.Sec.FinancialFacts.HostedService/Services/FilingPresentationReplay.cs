using System.Text;
using Equibles.Data;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

internal sealed class FilingPresentationReplay(
    EquiblesFinancialDbContext db,
    IFileManager files,
    InlineXbrlParser parser,
    TimeProvider time,
    ILogger<FilingPresentationReplay> logger
)
{
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromHours(1);
    private static readonly DocumentType[] InterimForms = [DocumentType.TenQ, DocumentType.TenQa];
    private static readonly DocumentType[] AnnualForms = XbrlFactExtractionService
        .FinancialStatementForms.Except(InterimForms)
        .ToArray();

    internal async Task<(int Selected, int Completed)> Run(
        int batchSize,
        CancellationToken token,
        int ruleVersion = FilingPresentationWriter.RuleVersion
    )
    {
        if (batchSize <= 0)
            return (0, 0);

        var revenue = await ConceptIds("revenue", token);
        var income = await ConceptIds("operating-income", token);
        if (revenue.Length + income.Length == 0)
            return (0, 0);

        var retryBefore = time.GetUtcNow().UtcDateTime - RetryInterval;
        var axes = RevenueBreakdownCore.AllAxes;
        var segmentAxes = RevenueBreakdownCore.SegmentAxes;
        var checks = db.Set<FilingPresentationCheck>();
        var facts = db.Set<FinancialFact>();
        var members = db.Set<FinancialDimensionSetMember>();
        var pending = db.Set<Document>()
            .AsNoTracking()
            .Where(document =>
                document.XbrlStatus == XbrlCaptureStatus.Captured
                && document.XbrlContentId != null
                && document.AccessionNumber != null
                && (document.XbrlType == null || document.XbrlType == XbrlType.InlineIxbrl)
                && !checks.Any(check =>
                    check.DocumentId == document.Id
                    && (
                        (
                            check.XbrlContentId == document.XbrlContentId
                            && (
                                check.RuleVersion > ruleVersion
                                || (
                                    check.RuleVersion == ruleVersion
                                    && check.Reason != FilingPresentationReason.ReadFailed
                                )
                            )
                        )
                        || (
                            check.AttemptXbrlContentId == document.XbrlContentId
                            && (
                                check.AttemptRuleVersion > ruleVersion
                                || (
                                    check.AttemptRuleVersion == ruleVersion
                                    && (
                                        check.Attempts >= FilingPresentationCheck.MaxAttempts
                                        || check.AttemptedAt > retryBefore
                                    )
                                )
                            )
                        )
                    )
                )
                && facts.Any(fact =>
                    fact.DocumentId == document.Id
                    && fact.PeriodType == FactPeriodType.Duration
                    && fact.DimensionsKey != ""
                    && (
                        (
                            revenue.Contains(fact.FinancialConceptId)
                            && members.Any(member =>
                                member.DimensionSetKey == fact.DimensionsKey
                                && axes.Contains(member.Axis)
                            )
                        )
                        || (
                            income.Contains(fact.FinancialConceptId)
                            && members.Any(member =>
                                member.DimensionSetKey == fact.DimensionsKey
                                && segmentAxes.Contains(member.Axis)
                            )
                        )
                    )
                )
            );

        var batch = await pending
            .Where(document => AnnualForms.Contains(document.DocumentType))
            .OrderByDescending(document => document.ReportingDate)
            .ThenBy(document => document.Id)
            .Select(document => new { document.Id, document.XbrlContentId })
            .Take(batchSize)
            .ToListAsync(token);
        if (batch.Count < batchSize)
            batch.AddRange(
                await pending
                    .Where(document => InterimForms.Contains(document.DocumentType))
                    .OrderByDescending(document => document.ReportingDate)
                    .ThenBy(document => document.Id)
                    .Select(document => new { document.Id, document.XbrlContentId })
                    .Take(batchSize - batch.Count)
                    .ToListAsync(token)
            );

        var completed = 0;
        foreach (var work in batch)
        {
            token.ThrowIfCancellationRequested();
            var writer = new FilingPresentationWriter(db, time);
            var attempt = await writer.ClaimReplay(
                work.Id,
                work.XbrlContentId.Value,
                ruleVersion,
                token
            );
            if (attempt == 0)
                continue;
            var document = await db.Set<Document>()
                .AsNoTracking()
                .Include(row => row.Issuer)
                .Include(row => row.XbrlContent)
                    .ThenInclude(file => file.FileContent)
                .SingleOrDefaultAsync(
                    row => row.Id == work.Id && row.XbrlContentId == work.XbrlContentId,
                    token
                );
            if (document?.XbrlContent == null)
                continue;
            var (envelope, reason) = await Read(document, token);
            var reading = await ReadOwnedPresentation(document, envelope, token);
            var (filed, conceptIds) = await MatchStoredFacts(document.Id, reading, token);
            if (
                await writer.Write(
                    document,
                    reading,
                    filed,
                    conceptIds,
                    token,
                    replayAttempt: attempt,
                    failure: reason,
                    ruleVersion: ruleVersion
                )
                && reason != FilingPresentationReason.ReadFailed
            )
                completed++;
        }
        return (batch.Count, completed);
    }

    private async Task<Guid[]> ConceptIds(string alias, CancellationToken token)
    {
        if (!FinancialConceptAliases.TryResolve(alias, out var references))
            return [];
        var tags = references.Select(reference => reference.Tag).Distinct().ToArray();
        var rows = await db.Set<FinancialConcept>()
            .AsNoTracking()
            .Where(row => tags.Contains(row.Tag))
            .Select(row => new
            {
                row.Id,
                row.Taxonomy,
                row.Tag,
            })
            .ToListAsync(token);
        var exact = references.Select(reference => (reference.Taxonomy, reference.Tag)).ToHashSet();
        return rows.Where(row => exact.Contains((row.Taxonomy, row.Tag)))
            .Select(row => row.Id)
            .ToArray();
    }

    private async Task<(InlineXbrlParseResult Envelope, FilingPresentationReason? Reason)> Read(
        Document document,
        CancellationToken token
    )
    {
        if (document.XbrlUncompressedSize > XbrlFilingRead.MaxParseableEnvelopeBytes)
            return (null, FilingPresentationReason.EnvelopeTooLarge);
        try
        {
            var content = await GzipCompressor.ReadBounded(
                files,
                document.XbrlContent,
                XbrlFilingRead.MaxParseableEnvelopeBytes,
                token,
                requireStoredBytes: true
            );
            if (content == null)
                return (null, FilingPresentationReason.EnvelopeTooLarge);
            if (content.Length == 0)
                throw new InvalidDataException("The captured inline envelope is empty.");
            var result = parser.ParseEnvelope(Encoding.UTF8.GetString(content));
            token.ThrowIfCancellationRequested();
            return (result, null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Could not read inline presentation for filing {DocumentId}.",
                document.Id
            );
            return (null, FilingPresentationReason.ReadFailed);
        }
    }

    private async Task<InlinePresentationReading> ReadOwnedPresentation(
        Document document,
        InlineXbrlParseResult envelope,
        CancellationToken token
    )
    {
        if (envelope == null)
            return InlinePresentationReading.Empty;
        if (
            envelope.Presentation.Conflicts.Count == 0
            || !XbrlFactExtractionService.DomesticPeriodicForms.Contains(document.DocumentType)
        )
            return envelope.Presentation;

        var claim = await CoRegistrantFacts.Resolve(db, document, envelope.Registrants, token);
        if (
            claim?.Role == FilingRegistrantRole.CoRegistrant
            && !(
                document.StatedReportingForDate is { } date
                && RegistrantOwnership.StatesBalanceSheet(
                    RegistrantOwnership.OwnFigures(
                        envelope.Facts,
                        claim.Member,
                        document.Issuer.Cik
                    ),
                    date
                )
            )
        )
            return InlinePresentationReading.Empty;

        return envelope.Presentation.ForRegistrant(
            claim,
            envelope.Registrants,
            document.Issuer.Cik
        );
    }

    private async Task<(
        List<FinancialFact> Facts,
        Dictionary<(FactTaxonomy, string), Guid> Concepts
    )> MatchStoredFacts(Guid documentId, InlinePresentationReading reading, CancellationToken token)
    {
        if (reading.Conflicts.Count == 0)
            return ([], []);

        var facts = await db.Set<FinancialFact>()
            .AsNoTracking()
            .Where(fact => fact.DocumentId == documentId && fact.DimensionsKey != "")
            .ToListAsync(token);
        var ids = facts.Select(fact => fact.FinancialConceptId).Distinct().ToArray();
        var concepts = await db.Set<FinancialConcept>()
            .AsNoTracking()
            .Where(concept => ids.Contains(concept.Id))
            .Select(concept => new
            {
                concept.Taxonomy,
                concept.Tag,
                concept.Id,
            })
            .ToListAsync(token);
        return (
            facts,
            concepts.ToDictionary(concept => (concept.Taxonomy, concept.Tag), concept => concept.Id)
        );
    }
}

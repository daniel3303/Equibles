using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Reads the covers of stored reports that have no <see cref="IssuerCoverEvidence"/> yet, for the companies that state
/// earnings per share by class, the only ones whose class evidence a per-share line needs.
/// </summary>
/// <remarks>
/// It walks the companies in the order of their keys and keeps its place between cycles, so a cycle asks a bounded
/// number of companies about their own per-share facts and never searches all of them. A pass takes the reports stored
/// before it began, each once: new filings wait for the next pass, and so does another try at one that failed.
/// </remarks>
internal sealed class CoverEvidenceReplay(
    IServiceScopeFactory scopeFactory,
    ILogger logger,
    ErrorReporter errorReporter,
    ErrorSource errorSource
)
{
    internal const string StateName = "Cover evidence replay";

    // Companies one cycle may ask, whatever its allowance of reports. Each costs one or two short index reads.
    internal const int MaxCompaniesPerCycle = 5_000;
    private const int PageSize = 250;

    // One company failing is passed over; this many in a row is the database, and the cycle ends.
    private const int MaxFailuresInARow = 5;

    private List<Guid> _perShareConcepts;

    /// <summary>The reports that carry a cover and the per-share figures its classes explain.</summary>
    internal static DocumentType[] Forms => XbrlFactExtractionService.FinancialStatementForms;

    /// <summary>Opens up to <paramref name="allowance"/> reports from where the last cycle stopped.</summary>
    public async Task Run(int allowance, CancellationToken cancellationToken)
    {
        if (await Claim(cancellationToken) is not { } pass)
            return;
        var place = Guid.TryParse(pass.Places, out var stored) ? stored : (Guid?)null;
        int asked = 0,
            opened = 0,
            read = 0,
            failuresInARow = 0;
        var isStopped = false;
        while (!isStopped && asked < MaxCompaniesPerCycle)
        {
            var page = await NextCompanies(place, cancellationToken);
            foreach (var company in page)
            {
                cancellationToken.ThrowIfCancellationRequested();
                asked++;
                try
                {
                    var result = company.FilesWithSec
                        ? await ReadCompany(
                            company.Id,
                            pass.StartedAt.Value,
                            allowance - opened,
                            cancellationToken
                        )
                        : default;
                    failuresInARow = 0;
                    opened += result.Opened;
                    read += result.Read;
                    // The rest of this company's reports are the next cycle's.
                    if (result.HasMore)
                    {
                        isStopped = true;
                        break;
                    }
                }
                catch (Exception ex) when (IsFailure(ex, cancellationToken))
                {
                    await Report(ex, $"issuerId: {company.Id}");
                    isStopped = ++failuresInARow == MaxFailuresInARow;
                }
                place = company.Id;
                if (isStopped)
                    break;
            }
            pass.Places = place?.ToString();
            if (!isStopped && page.Count < PageSize)
            {
                pass.FinishedAt = DateTime.UtcNow;
                isStopped = true;
            }
            if (!await Save(pass, pass.RoundId, pass.RunToken, cancellationToken))
            {
                logger.LogInformation("Cover evidence replay: another worker continues the pass.");
                break;
            }
        }
        logger.LogInformation(
            "Cover evidence replay: {Asked} companies asked, {Opened} stored report(s) opened, {Read} read{End}.",
            asked,
            opened,
            read,
            pass.FinishedAt == null ? "" : "; the pass is complete"
        );
    }

    // Takes the pass over from whatever run held it: the state says where to go on, and a report is begun only once.
    private async Task<BackfillState> Claim(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var states = States(scope);
        await states.EnsureExists(StateName, cancellationToken);
        var stored = await states
            .GetAll()
            .AsNoTracking()
            .SingleAsync(row => row.Name == StateName, cancellationToken);
        var step = $"Reader {CoverEvidenceWriter.ReaderVersion}";
        var goesOn = stored.StartedAt != null && stored.FinishedAt == null && stored.Step == step;
        var pass = new BackfillState
        {
            Name = StateName,
            RoundId = goesOn ? stored.RoundId : Guid.NewGuid(),
            RunToken = Guid.NewGuid(),
            StartedAt = goesOn ? stored.StartedAt : DateTime.UtcNow,
            Step = step,
            Places = goesOn ? stored.Places : null,
        };
        return await states.ReplaceRound(pass, stored.RoundId, stored.RunToken, cancellationToken)
            ? pass
            : null;
    }

    private async Task<bool> Save(
        BackfillState pass,
        Guid? roundId,
        Guid? runToken,
        CancellationToken cancellationToken
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await States(scope).ReplaceRound(pass, roundId, runToken, cancellationToken);
    }

    private async Task<List<(Guid Id, bool FilesWithSec)>> NextCompanies(
        Guid? after,
        CancellationToken cancellationToken
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        IQueryable<EquityIssuer> companies = Database(scope).Set<EquityIssuer>();
        if (after is { } last)
            companies = companies.Where(company => company.Id.CompareTo(last) > 0);
        var page = await companies
            .OrderBy(company => company.Id)
            .Take(PageSize)
            .Select(company => new { company.Id, FilesWithSec = company.Cik != null })
            .ToListAsync(cancellationToken);
        return page.Select(company => (company.Id, company.FilesWithSec)).ToList();
    }

    private async Task<(int Opened, int Read, bool HasMore)> ReadCompany(
        Guid issuerId,
        DateTime passStartedAt,
        int allowance,
        CancellationToken cancellationToken
    )
    {
        List<Guid> due;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var dbContext = Database(scope);
            _perShareConcepts ??= await PerShareConcepts(dbContext, cancellationToken);
            if (!await StatesClasses(dbContext, issuerId, _perShareConcepts, cancellationToken))
                return default;
            due = await Unread(
                    scope
                        .ServiceProvider.GetRequiredService<DocumentRepository>()
                        .GetLiveDocuments(),
                    dbContext.Set<IssuerCoverEvidence>(),
                    issuerId,
                    passStartedAt
                )
                .OrderBy(document => document.ReportingDate)
                .ThenBy(document => document.Id)
                .Select(document => document.Id)
                .ToListAsync(cancellationToken);
        }

        int opened = 0,
            read = 0;
        foreach (var documentId in due)
        {
            if (opened >= allowance)
                return (opened, read, true);
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!await BeginAttempt(documentId, passStartedAt, cancellationToken))
                    continue;
                opened++;
                await Read(documentId, cancellationToken);
                read++;
            }
            catch (Exception ex) when (IsFailure(ex, cancellationToken))
            {
                await Report(ex, $"documentId: {documentId}");
            }
        }
        return (opened, read, false);
    }

    private async Task<bool> BeginAttempt(
        Guid documentId,
        DateTime passStartedAt,
        CancellationToken cancellationToken
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await new CoverEvidenceWriter(Database(scope)).BeginAttempt(
            documentId,
            passStartedAt,
            cancellationToken
        );
    }

    // One scope per document, so a failed reading leaves nothing tracked for the next one's save.
    private async Task Read(Guid documentId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var document = await scope
            .ServiceProvider.GetRequiredService<DocumentRepository>()
            .GetAll()
            .Include(d => d.XbrlContent)
            .SingleOrDefaultAsync(d => d.Id == documentId, cancellationToken);
        if (document?.XbrlContent == null)
            return;
        await scope
            .ServiceProvider.GetRequiredService<XbrlFactExtractionService>()
            .ReadCoverEvidence(document, cancellationToken);
    }

    internal static IQueryable<Document> Unread(
        IQueryable<Document> documents,
        IQueryable<IssuerCoverEvidence> evidence,
        Guid issuerId,
        DateTime passStartedAt
    )
    {
        var forms = Forms;
        var settled = Settled(evidence, passStartedAt);
        return Openable(documents)
            .Where(document => document.EquityIssuerId == issuerId)
            .Where(document => forms.Contains(document.DocumentType))
            .Where(document => document.CreationTime < passStartedAt)
            .Where(document => !settled.Any(row => row.DocumentId == document.Id));
    }

    // Inline captures the reader takes; CoverEvidenceWriter tests the same columns again before it stores a read.
    private static IQueryable<Document> Openable(IQueryable<Document> documents) =>
        documents
            .Where(document => document.XbrlStatus == XbrlCaptureStatus.Captured)
            .Where(document => document.XbrlContentId != null && document.AccessionNumber != null)
            .Where(document =>
                document.XbrlType == null || document.XbrlType == XbrlType.InlineIxbrl
            )
            .Where(document =>
                document.XbrlUncompressedSize == null
                || document.XbrlUncompressedSize <= XbrlFilingRead.MaxParseableEnvelopeBytes
            );

    // Read by this reader, tried in this pass, or out of tries.
    private static IQueryable<IssuerCoverEvidence> Settled(
        IQueryable<IssuerCoverEvidence> evidence,
        DateTime passStartedAt
    ) =>
        evidence.Where(row =>
            row.ReaderVersion >= CoverEvidenceWriter.ReaderVersion
            || row.AttemptedAt >= passStartedAt
            || row.AttemptVersion >= CoverEvidenceWriter.ReaderVersion
                && row.Attempts >= Document.MaxXbrlFactsAttempts
        );

    // Two reads by key instead of one join: the first stays inside the company's own range of the facts index whatever
    // the planner makes of the tables' sizes.
    internal static async Task<bool> StatesClasses(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        List<Guid> perShareConcepts,
        CancellationToken cancellationToken
    )
    {
        var keys = await PerShareKeys(dbContext, issuerId, perShareConcepts)
            .ToListAsync(cancellationToken);
        return keys.Count > 0
            && await dbContext
                .Set<FinancialDimensionSetMember>()
                .AnyAsync(
                    member =>
                        keys.Contains(member.DimensionSetKey)
                        && SharesOutstandingProvider.ClassOfStockAxes.Contains(member.Axis),
                    cancellationToken
                );
    }

    internal static IQueryable<string> PerShareKeys(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        List<Guid> perShareConcepts
    ) =>
        dbContext
            .Set<FinancialFact>()
            .Where(fact =>
                fact.EquityIssuerId == issuerId
                && perShareConcepts.Contains(fact.FinancialConceptId)
                && fact.DimensionsKey != ""
            )
            .Select(fact => fact.DimensionsKey)
            .Distinct();

    internal static async Task<List<Guid>> PerShareConcepts(
        EquiblesFinancialDbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        var names = new[] { "eps-basic", "eps-diluted" }
            .SelectMany(alias =>
                FinancialConceptAliases.TryResolve(alias, out var concepts) ? concepts : []
            )
            .ToLookup(concept => concept.Taxonomy, concept => concept.Tag);
        var ids = new List<Guid>();
        // By taxonomy and tag, the unique key of a concept.
        foreach (var taxonomy in names)
        {
            var tags = taxonomy.Distinct().ToList();
            ids.AddRange(
                await dbContext
                    .Set<FinancialConcept>()
                    .Where(concept =>
                        concept.Taxonomy == taxonomy.Key && tags.Contains(concept.Tag)
                    )
                    .Select(concept => concept.Id)
                    .ToListAsync(cancellationToken)
            );
        }
        return ids;
    }

    private static bool IsFailure(Exception exception, CancellationToken cancellationToken) =>
        exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested;

    private async Task Report(Exception exception, string subject)
    {
        logger.LogWarning(exception, "Cover evidence replay failed for {Subject}.", subject);
        await errorReporter.Report(
            errorSource,
            "XbrlFactsExtraction.CoverEvidence",
            exception,
            subject
        );
    }

    private static EquiblesFinancialDbContext Database(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();

    private static BackfillStateRepository States(IServiceScope scope) => new(Database(scope));
}

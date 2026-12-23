using System.Text;
using Equibles.Core.Extensions;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.BusinessLogic.TableLoss;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Replaces the stored text of filings whose current <see cref="FilingTableLossCheck"/> says damaged with text made
/// from their retained as-filed page, when that loses nothing, and records on the check what was replaced or why not.
/// It fetches nothing, unlike <see cref="DocumentNormalizationBackfillService"/>, which rebuilds from EDGAR.
/// </summary>
public class FilingTextReplacementService
{
    private const int MaxDetailLength = 512;

    private readonly FilingTableLossCheckRepository _checkRepository;
    private readonly DocumentRepository _documentRepository;
    private readonly FilingTextRebuilder _rebuilder;
    private readonly IFileManager _fileManager;
    private readonly IDocumentPersistenceService _persistenceService;
    private readonly FilingTextReplacementOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<FilingTextReplacementService> _logger;

    public FilingTextReplacementService(
        FilingTableLossCheckRepository checkRepository,
        DocumentRepository documentRepository,
        FilingTextRebuilder rebuilder,
        IFileManager fileManager,
        IDocumentPersistenceService persistenceService,
        IOptions<FilingTextReplacementOptions> options,
        TimeProvider timeProvider,
        ILogger<FilingTextReplacementService> logger
    )
    {
        _checkRepository = checkRepository;
        _documentRepository = documentRepository;
        _rebuilder = rebuilder;
        _fileManager = fileManager;
        _persistenceService = persistenceService;
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<FilingTextReplacementResult> ReplaceBatch(
        CancellationToken cancellationToken = default
    )
    {
        var result = new FilingTextReplacementResult();
        if (_options.BatchSize <= 0)
            return result;

        // Chunking takes the oldest document first, so replaced filings would pile up ahead of fresh ones.
        if (await _checkRepository.GetReplacedAwaitingChunks().AnyAsync(cancellationToken))
        {
            result.Yielded = true;
            return result;
        }

        var checkIds = await Pending()
            .Take(_options.BatchSize)
            .Select(check => check.Id)
            .ToListAsync(cancellationToken);

        foreach (var checkId in checkIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await FreshFilingWaits(cancellationToken))
            {
                result.Yielded = true;
                break;
            }

            var check = await Pending()
                .Include(c => c.Document)
                    .ThenInclude(d => d.Content)
                        .ThenInclude(f => f.FileContent)
                .Include(c => c.Document)
                    .ThenInclude(d => d.AsFiledHtmlContent)
                        .ThenInclude(f => f.FileContent)
                .SingleOrDefaultAsync(c => c.Id == checkId, cancellationToken);
            // Its text or page changed since the batch was read, so the check no longer speaks of them.
            if (check == null)
            {
                result.Skipped++;
                continue;
            }

            await Replace(check, cancellationToken);
            _checkRepository.ClearChangeTracker();

            if (check.Deferral is { } deferral)
                result.Deferred[deferral] = result.Deferred.GetValueOrDefault(deferral) + 1;
            else
                result.Replaced++;
        }

        return result;
    }

    private IQueryable<FilingTableLossCheck> Pending() =>
        _checkRepository.GetOrderedPendingReplacements(
            FilingTableLossDetector.Version,
            FilingTextRebuilder.Version
        );

    private Task<bool> FreshFilingWaits(CancellationToken cancellationToken)
    {
        var since = _timeProvider.GetUtcNow().UtcDateTime - FilingTableLossCheckService.FreshWindow;
        return _documentRepository.GetAwaitingChunksStoredSince(since).AnyAsync(cancellationToken);
    }

    private async Task Replace(FilingTableLossCheck check, CancellationToken cancellationToken)
    {
        if (check.RebuildVersion != FilingTextRebuilder.Version)
            check.RebuildAttempts = 0;
        check.RebuildVersion = FilingTextRebuilder.Version;

        if (check.StoredOnlyTables + check.StoredOnlyFigures + check.StoredOnlyLines > 0)
        {
            Defer(
                check,
                FilingTextDeferral.StoredOnlyContent,
                $"{check.StoredOnlyTables} tables, {check.StoredOnlyFigures} figures, {check.StoredOnlyLines} lines"
            );
            await _checkRepository.SaveChanges();
            return;
        }

        // Saved first: a filing that ends the process would otherwise be the first of every batch for good.
        check.RebuildAttempts++;
        Defer(check, FilingTextDeferral.NotFinished, null);
        await _checkRepository.SaveChanges();

        try
        {
            var document = check.Document;
            var rebuild = await Rebuild(document);
            if (rebuild.Deferral is { } deferral)
            {
                Defer(check, deferral, rebuild.Detail);
                await _checkRepository.SaveChanges();
                return;
            }

            // Saved by ReplaceContent with the text itself. The version keeps the EDGAR rebuild off the document.
            document.NormalizedContentVersion = Document.ContentBuilderVersion(
                document.DocumentType
            );
            document.NormalizedContentAttempts = 0;
            check.ReplacedAt = _timeProvider.GetUtcNow().UtcDateTime;
            check.ReplacedContentId = check.ContentId;
            check.ReplacedDetectorVersion = check.DetectorVersion;
            check.RebuildAttempts = 0;
            Defer(check, null, null);
            await _persistenceService.ReplaceContent(
                document,
                Encoding.UTF8.GetBytes(rebuild.Text),
                cancellationToken,
                check.OriginalContentId
            );
        }
        catch (DbUpdateConcurrencyException)
        {
            await DeferUnsaved(check, FilingTextDeferral.TextChanged, null, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "Replacing the damaged text of document {DocumentId} failed; it will be tried again up to the retry ceiling.",
                check.DocumentId
            );
            await DeferUnsaved(
                check,
                FilingTextDeferral.NotFinished,
                $"{ex.GetType().Name}: {ex.Message}",
                cancellationToken
            );
        }
    }

    private async Task<FilingTextRebuild> Rebuild(Document document)
    {
        var text = await _fileManager.GetContent(document.Content);
        var page = await _fileManager.GetContent(document.AsFiledHtmlContent);
        if (text is not { Length: > 0 } || page is not { Length: > 0 })
            throw new InvalidDataException("The stored text or the as-filed page is empty.");

        return _rebuilder.Rebuild(
            Encoding.UTF8.GetString(text),
            Encoding.UTF8.GetString(GzipCompressor.Decompress(page))
        );
    }

    private static void Defer(
        FilingTableLossCheck check,
        FilingTextDeferral? deferral,
        string detail
    )
    {
        check.Deferral = deferral;
        check.DeferralDetail = detail?.TruncateToFit(MaxDetailLength);
    }

    // The save that failed left half-applied changes of the document and its files in the tracker, so only the
    // reason is written, and by itself.
    private async Task DeferUnsaved(
        FilingTableLossCheck check,
        FilingTextDeferral deferral,
        string detail,
        CancellationToken cancellationToken
    )
    {
        _checkRepository.ClearChangeTracker();
        Defer(check, deferral, detail);
        await _checkRepository
            .GetByDocumentId(check.DocumentId)
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(c => c.Deferral, check.Deferral)
                        .SetProperty(c => c.DeferralDetail, check.DeferralDetail),
                cancellationToken
            );
    }
}

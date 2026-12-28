using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Configuration;
using Equibles.Sec.FinancialFacts.HostedService.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Judges stored European inline reports with <see cref="PrintedMoneyScale"/>, one at a time, and records each verdict.
/// Each record is saved by itself, so a restart resumes with the first report not yet recorded. It fetches nothing and
/// writes nothing but its own records; the reading of figures neither waits for it nor uses it.
/// </summary>
[Service]
public class PrintedMoneyScaleCheckService
{
    // Two seconds on a warm cache; a cold one reads every total from disk.
    private static readonly TimeSpan ScanTimeout = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions ExampleFormat = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly PrintedMoneyScaleCheckRepository _checkRepository;
    private readonly DocumentRepository _documentRepository;
    private readonly IFileManager _fileManager;
    private readonly PrintedMoneyScaleCheckOptions _options;
    private readonly ILogger<PrintedMoneyScaleCheckService> _logger;
    private readonly TimeProvider _timeProvider;

    public PrintedMoneyScaleCheckService(
        EquiblesFinancialDbContext dbContext,
        PrintedMoneyScaleCheckRepository checkRepository,
        DocumentRepository documentRepository,
        IFileManager fileManager,
        IOptions<PrintedMoneyScaleCheckOptions> options,
        ILogger<PrintedMoneyScaleCheckService> logger,
        TimeProvider timeProvider = null
    )
    {
        _dbContext = dbContext;
        _checkRepository = checkRepository;
        _documentRepository = documentRepository;
        _fileManager = fileManager;
        _options = options.Value;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// The reports to judge first: their stored total assets are about a thousand, a million or a billion times those
    /// another report of the company states for the same date, or that fraction of them. One concept keeps the read to
    /// seconds. It misses a report wrong elsewhere only, which then waits its turn.
    /// </summary>
    public async Task<List<Guid>> ConflictingReports(CancellationToken cancellationToken = default)
    {
        var timeout = _dbContext.Database.GetCommandTimeout();
        _dbContext.Database.SetCommandTimeout(ScanTimeout);
        try
        {
            var concepts = await _checkRepository
                .GetTotalAssetsConcepts()
                .ToListAsync(cancellationToken);
            // Compared here: joined to itself in the database, the same read ran for minutes.
            var totals = await _checkRepository
                .GetTotalAssets(concepts)
                .Select(fact => new
                {
                    fact.DocumentId,
                    fact.EquityIssuerId,
                    fact.Unit,
                    fact.PeriodEnd,
                    fact.Value,
                })
                .ToListAsync(cancellationToken);
            return totals
                .GroupBy(total => (total.EquityIssuerId, total.Unit, total.PeriodEnd))
                .SelectMany(same =>
                    same.Where(total => same.Any(other => IsOffByAScale(total.Value, other.Value)))
                )
                .Select(total => total.DocumentId)
                .OfType<Guid>()
                .Distinct()
                .ToList();
        }
        finally
        {
            _dbContext.Database.SetCommandTimeout(timeout);
        }
    }

    private static bool IsOffByAScale(decimal value, decimal other)
    {
        var ratio = Math.Max(value, other) / Math.Min(value, other);
        // The rounding of the shorter figure moves the ratio a little.
        return new[] { 1e3m, 1e6m, 1e9m }.Any(scale =>
            ratio >= scale * 0.9m && ratio <= scale * 1.1m
        );
    }

    public async Task<PrintedMoneyScaleCheckResult> CheckBatch(
        IReadOnlyCollection<Guid> first,
        CancellationToken cancellationToken = default
    )
    {
        var result = new PrintedMoneyScaleCheckResult();
        if (_options.BatchSize <= 0)
            return result;
        var documentIds = await _checkRepository
            .GetOrderedPending(PrintedMoneyScale.Version, first)
            .Take(_options.BatchSize)
            .Select(document => document.Id)
            .ToListAsync(cancellationToken);
        result.Selected = documentIds.Count;
        foreach (var documentId in documentIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (await Check(documentId, cancellationToken))
            {
                case null:
                    break;
                case PrintedMoneyScaleVerdict.NotJudged:
                    result.NotJudged++;
                    break;
                case PrintedMoneyScaleVerdict.Contradicted:
                    result.Contradicted++;
                    result.Judged++;
                    break;
                default:
                    result.Judged++;
                    break;
            }
        }
        return result;
    }

    /// <summary>How many reports hold each verdict at this rule version, over every batch.</summary>
    public Task<Dictionary<PrintedMoneyScaleVerdict, int>> Totals(
        CancellationToken cancellationToken = default
    ) =>
        _checkRepository
            .GetAll()
            .Where(check => check.RuleVersion == PrintedMoneyScale.Version)
            .GroupBy(check => check.Verdict)
            .Select(group => new { group.Key, Count = group.Count() })
            .ToDictionaryAsync(group => group.Key, group => group.Count, cancellationToken);

    // Null when the report is gone, or lost its content, since the batch was read.
    private async Task<PrintedMoneyScaleVerdict?> Check(
        Guid documentId,
        CancellationToken cancellationToken
    )
    {
        // Untracked: the files of a batch must not stay in memory through the change tracker.
        var document = await _documentRepository
            .GetAll()
            .AsNoTracking()
            .Include(row => row.XbrlContent)
                .ThenInclude(file => file.FileContent)
            .SingleOrDefaultAsync(row => row.Id == documentId, cancellationToken);
        if (document?.XbrlContent == null || document.XbrlContentId is not { } contentId)
            return null;

        var check = await _checkRepository
            .GetByDocumentId(documentId)
            .SingleOrDefaultAsync(cancellationToken);
        if (check == null)
        {
            check = new PrintedMoneyScaleCheck { DocumentId = documentId };
            _checkRepository.Add(check);
        }
        if (check.RuleVersion != PrintedMoneyScale.Version || check.XbrlContentId != contentId)
            check.Attempts = 0;
        // The unreadable placeholder can outlive the process. Retire the old observation in the same write as
        // the replacement stamp, even when the new content is too large to read.
        if (check.XbrlContentId != contentId)
        {
            check.PerShare = null;
            check.PerShareVersion = null;
            check.PerShareContentId = null;
            check.PerShareAttempts = 0;
        }
        check.RuleVersion = PrintedMoneyScale.Version;
        check.XbrlContentId = contentId;

        if (document.XbrlUncompressedSize > XbrlFactExtractionService.MaxParseableEnvelopeBytes)
            NotJudged(check, PrintedMoneyScaleReason.TooLarge);
        else
        {
            // Saved first: a report that ends the process would otherwise be the first of every batch for good.
            check.Attempts++;
            NotJudged(check, PrintedMoneyScaleReason.Unreadable);
            await _checkRepository.SaveChanges();
            await Judge(check, document, cancellationToken);
        }

        await _checkRepository.SaveChanges();
        _checkRepository.ClearChangeTracker();
        return check.Verdict;
    }

    private async Task Judge(
        PrintedMoneyScaleCheck check,
        Document document,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var stored = await _fileManager.GetContent(document.XbrlContent);
            if (stored is not { Length: > 0 })
                throw new InvalidDataException("The stored report is empty.");
            var content = GzipCompressor.Decompress(stored);
            // The recorded size can be missing, and only this one is certain.
            if (content.LongLength > XbrlFactExtractionService.MaxParseableEnvelopeBytes)
            {
                NotJudged(check, PrintedMoneyScaleReason.TooLarge);
                return;
            }
            // The clock starts once the report is in memory: a slow file store says nothing about the report.
            using var limit = new CancellationTokenSource(
                TimeSpan.FromSeconds(_options.MaxSecondsPerReport),
                _timeProvider
            );
            using var either = CancellationTokenSource.CreateLinkedTokenSource(
                limit.Token,
                cancellationToken
            );
            Record(
                check,
                EsefInlineXbrlParser.JudgePrintedMoneyScale(
                    Encoding.UTF8.GetString(content),
                    either.Token
                )
            );
            check.Attempts = 0;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            NotJudged(
                check,
                ex is OperationCanceledException or RegexMatchTimeoutException
                    ? PrintedMoneyScaleReason.TimedOut
                    : PrintedMoneyScaleReason.Unreadable
            );
            _logger.LogWarning(
                ex,
                "Printed money scale check could not judge document {DocumentId} ({Reason}, try {Attempt}).",
                document.Id,
                check.Reason,
                check.Attempts
            );
        }
    }

    private void NotJudged(PrintedMoneyScaleCheck check, PrintedMoneyScaleReason reason) =>
        Record(
            check,
            new PrintedMoneyScaleReading
            {
                Verdict = PrintedMoneyScaleVerdict.NotJudged,
                Reason = reason,
            }
        );

    private void Record(PrintedMoneyScaleCheck check, PrintedMoneyScaleReading reading)
    {
        check.Verdict = reading.Verdict;
        check.Reason = reading.Reason;
        check.Factor = reading.Factor;
        check.Figures = reading.Figures;
        check.Bound = reading.Bound;
        check.Agreeing = reading.Agreeing;
        check.Contradicting = reading.Contradicting;
        check.ContradictingStatements = reading.ContradictingStatements;
        check.ContradictingInstants = reading.ContradictingInstants;
        check.ContradictingPeriods = reading.Contradicting - reading.ContradictingInstants;
        check.Examples = Examples(reading);
        check.JudgedAt = _timeProvider.GetUtcNow().UtcDateTime;
    }

    private static string Examples(PrintedMoneyScaleReading reading)
    {
        if (reading.Evidence == null)
            return null;

        // Keep the original array of examples and its length. Aggregates belong to the first example only.
        var examples = reading.Examples.Select(PrintedMoneyExample.From).ToList();
        if (examples.Count == 0)
            examples.Add(reading.Evidence.Occurrences.First(unit => unit.Example != null).Example);
        var array = JsonSerializer.SerializeToNode(examples, ExampleFormat);
        array[0]["evidence"] = JsonSerializer.SerializeToNode(reading.Evidence, ExampleFormat);
        return array.ToJsonString();
    }
}

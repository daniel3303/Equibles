using System.Security.Cryptography;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.Repositories;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Finds the stored copies of one European report and records which one stands for the others
/// (<see cref="RepeatedReport"/>). Two documents are one report only when their texts are the same byte for
/// byte: a corrected figure keeps the line count and often the length.
/// </summary>
public class RepeatedReportMarker
{
    private readonly RepeatedReportRepository _repeatedReports;
    private readonly FileRepository _files;
    private readonly IFileManager _fileManager;
    private readonly ILogger<RepeatedReportMarker> _logger;

    public RepeatedReportMarker(
        RepeatedReportRepository repeatedReports,
        FileRepository files,
        IFileManager fileManager,
        ILogger<RepeatedReportMarker> logger
    )
    {
        _repeatedReports = repeatedReports;
        _files = files;
        _fileManager = fileManager;
        _logger = logger;
    }

    public Task Lock(ReportKey report, CancellationToken cancellationToken) =>
        _repeatedReports.Lock(report, cancellationToken);

    /// <summary>
    /// Brings the marks of one report in line with its stored copies. The caller owns the transaction, so a
    /// document and its mark appear together. <paramref name="rebuildOlderTexts"/> also sends a text to the
    /// normalization backfill when a newer converter wrote the text it differs from: such a difference does
    /// not tell a correction from a change of the converter.
    /// </summary>
    public async Task<RepeatedReportResult> Mark(
        ReportKey report,
        bool rebuildOlderTexts,
        CancellationToken cancellationToken
    )
    {
        await _repeatedReports.Lock(report, cancellationToken);
        var copies = await _repeatedReports.GetCopies(report).ToListAsync(cancellationToken);
        var marks = await _repeatedReports.GetByReport(report).ToListAsync(cancellationToken);
        if (copies.Count < 2 && marks.Count == 0)
            return new RepeatedReportResult(0, 0, 0);

        var digests = new Dictionary<Guid, string>();
        async Task<string> Digest(ReportCopy copy)
        {
            if (!digests.TryGetValue(copy.ContentId, out var digest))
                digests[copy.ContentId] = digest = await ReadDigest(
                    copy.ContentId,
                    cancellationToken
                );
            return digest;
        }

        var byId = copies.ToDictionary(copy => copy.DocumentId);
        var reports = copies.ToDictionary(copy => copy.DocumentId, copy => copy.DocumentId);
        void Join(Guid one, Guid other)
        {
            var (kept, joined) = (reports[one], reports[other]);
            foreach (var id in copies.Select(copy => copy.DocumentId))
                if (reports[id] == joined)
                    reports[id] = kept;
        }

        // Our own readers rewrite one copy at a time, and two converter versions can write one report
        // differently, so only texts of one version, newer than the mark's, can undo a mark.
        foreach (var mark in marks)
        {
            if (!byId.TryGetValue(mark.StandingDocumentId, out var standing))
                continue;
            var copy = byId[mark.DocumentId];
            if (
                copy.ContentVersion == standing.ContentVersion
                && copy.ContentVersion > mark.ContentVersion
                && await Digest(copy) is { } text
                && await Digest(standing) is { } standingText
            )
            {
                if (text != standingText)
                    continue;
                mark.ContentVersion = copy.ContentVersion;
            }
            Join(standing.DocumentId, copy.DocumentId);
        }

        // The stored hash covers the compressed bytes and differs for equal texts, so the text itself is read.
        // Line count and size only choose what is read.
        var candidates = copies
            .Where(copy => copy.TextSize > 0)
            .GroupBy(copy => (copy.LineCount, copy.TextSize))
            .Where(same => same.Select(copy => reports[copy.DocumentId]).Distinct().Count() > 1);
        foreach (var candidate in candidates.ToList())
        {
            var firstOfText = new Dictionary<string, Guid>();
            foreach (var copy in candidate)
            {
                if (await Digest(copy) is not { } digest)
                    continue;
                if (!firstOfText.TryAdd(digest, copy.DocumentId))
                    Join(firstOfText[digest], copy.DocumentId);
            }
        }

        var repeated = WriteMarks(copies, reports, marks);
        await _repeatedReports.SaveChanges();

        var apart = copies
            .GroupBy(copy => copy.LineCount)
            .Where(lines => lines.Select(copy => reports[copy.DocumentId]).Distinct().Count() > 1)
            .ToList();
        var outdated = rebuildOlderTexts
            ? apart.SelectMany(lines => Outdated(lines.ToList(), reports)).ToList()
            : [];
        if (outdated.Count > 0)
            await _repeatedReports.RequestRebuild(outdated, cancellationToken);

        return new RepeatedReportResult(
            repeated,
            outdated.Count,
            apart.Sum(lines => lines.Select(copy => reports[copy.DocumentId]).Distinct().Count())
        );
    }

    private int WriteMarks(
        List<ReportCopy> copies,
        Dictionary<Guid, Guid> reports,
        List<RepeatedReport> marks
    )
    {
        var known = marks.ToDictionary(mark => mark.DocumentId);
        var repeated = 0;
        foreach (var report in copies.GroupBy(copy => reports[copy.DocumentId]))
        {
            var first = Standing(report);
            var standing = first.DocumentId;
            foreach (var copy in report.Where(copy => copy.DocumentId != standing))
            {
                repeated++;
                var version = Math.Min(copy.ContentVersion, first.ContentVersion);
                if (!known.Remove(copy.DocumentId, out var mark))
                    _repeatedReports.Add(
                        new RepeatedReport
                        {
                            DocumentId = copy.DocumentId,
                            StandingDocumentId = standing,
                            ContentVersion = version,
                        }
                    );
                else if (mark.StandingDocumentId != standing)
                {
                    mark.StandingDocumentId = standing;
                    mark.ContentVersion = version;
                }
            }
        }
        _repeatedReports.Delete(known.Values);
        return repeated;
    }

    // The copy a reader is shown: one whose page can be opened, then the one published first.
    private static ReportCopy Standing(IEnumerable<ReportCopy> copies) =>
        copies
            .OrderByDescending(copy => copy.HasOriginal)
            .ThenBy(copy => copy.ReportingDate)
            .ThenBy(copy => copy.DocumentId)
            .First();

    private static IEnumerable<Guid> Outdated(
        List<ReportCopy> sameLines,
        Dictionary<Guid, Guid> reports
    ) =>
        sameLines
            .Where(copy =>
                copy.ContentVersion > 0
                && copy.CanBeRebuilt
                && sameLines.Any(other =>
                    other.ContentVersion > copy.ContentVersion
                    && reports[other.DocumentId] != reports[copy.DocumentId]
                )
            )
            .Select(copy => copy.DocumentId);

    // Null when the text cannot be read: an unreadable older copy must not refuse the document being saved,
    // and the next pass compares it again.
    private async Task<string> ReadDigest(Guid contentId, CancellationToken cancellationToken)
    {
        var file = await _files
            .GetAll()
            .AsNoTracking()
            .Include(f => f.FileContent)
            .SingleAsync(f => f.Id == contentId, cancellationToken);
        try
        {
            await using var text = await _fileManager.OpenRead(file);
            return Convert.ToHexString(await SHA256.HashDataAsync(text, cancellationToken));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            _logger.LogWarning(
                exception,
                "The text {ContentId} of a European report cannot be read; its copies stay apart.",
                contentId
            );
            return null;
        }
    }
}

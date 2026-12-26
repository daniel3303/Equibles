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

    internal async Task<bool> ClearInvalid(
        ReportLink candidate,
        CancellationToken cancellationToken
    )
    {
        await _repeatedReports.Lock(
            [candidate.Copy, candidate.Standing],
            [candidate.DocumentId, candidate.StandingDocumentId],
            cancellationToken
        );
        var current = await _repeatedReports
            .GetLinks(
                _repeatedReports.GetAll().Where(mark => mark.DocumentId == candidate.DocumentId)
            )
            .SingleOrDefaultAsync(cancellationToken);

        // A move, a replacement mark or a cascading delete may have won the wait. Leave
        // changed inputs to a fresh pass instead of adding new locks to this transaction.
        return current == candidate
            && !current.Valid
            && await _repeatedReports.Clear(current, cancellationToken) == 1;
    }

    /// <summary>
    /// Read comparisons before taking the caller's leases or transaction. Apply the whole batch
    /// through the returned guard, on this scope, before locking or writing any document.
    /// </summary>
    public async Task<PreparedReportMoves> PrepareMoves(
        IReadOnlyCollection<ReportMove> changes,
        CancellationToken cancellationToken
    )
    {
        var moves = new PreparedReportMoves(this, _repeatedReports, changes);
        await moves.Prepare(cancellationToken);
        return moves;
    }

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
        if (rebuildOlderTexts && copies.Count > 1)
        {
            await _repeatedReports.LockDocuments(
                copies.Select(copy => copy.DocumentId).ToArray(),
                cancellationToken
            );
            var current = await _repeatedReports.GetCopies(report).ToListAsync(cancellationToken);
            if (
                !copies
                    .OrderBy(copy => copy.DocumentId)
                    .SequenceEqual(current.OrderBy(copy => copy.DocumentId))
            )
                throw new DbUpdateConcurrencyException("Report changed before comparison.");
        }
        return await Compare(report, copies, rebuildOlderTexts, null, cancellationToken);
    }

    internal async Task<RepeatedReportResult> Compare(
        ReportKey report,
        List<ReportCopy> copies,
        bool rebuildOlderTexts,
        IReadOnlyDictionary<Guid, string> prepared,
        CancellationToken cancellationToken
    )
    {
        var marks = await _repeatedReports.GetByReport(report).ToListAsync(cancellationToken);
        var byId = copies.ToDictionary(copy => copy.DocumentId);
        var marked = marks.Select(mark => mark.DocumentId).ToHashSet();
        // Only the two-ended check can retire an invalid mark. A save in one group does
        // not hold the other group's locks and cannot use that mark as proof either.
        var invalid = marks
            .Where(mark =>
                !byId.ContainsKey(mark.StandingDocumentId)
                || marked.Contains(mark.StandingDocumentId)
            )
            .Select(mark => mark.DocumentId)
            .ToHashSet();
        copies.RemoveAll(copy => invalid.Contains(copy.DocumentId));
        marks.RemoveAll(mark => invalid.Contains(mark.DocumentId));
        if (copies.Count < 2)
            return new RepeatedReportResult(0, 0, 0);

        var digests =
            prepared
            ?? await ReadDigests(
                copies,
                marks.Select(mark =>
                    (mark.DocumentId, mark.StandingDocumentId, mark.ContentVersion)
                ),
                cancellationToken
            );
        string Digest(ReportCopy copy) => digests.GetValueOrDefault(copy.ContentId);

        var reports = copies.ToDictionary(copy => copy.DocumentId, copy => copy.DocumentId);
        var fixedStanding = new HashSet<Guid>();
        foreach (var mark in marks)
        {
            var copy = byId[mark.DocumentId];
            var standing = byId[mark.StandingDocumentId];
            var text = Digest(copy);
            var original = Digest(standing);
            if (copy.TextSize > 0 && standing.TextSize > 0 && text != null && text == original)
            {
                if (
                    copy.ContentVersion == standing.ContentVersion
                    && copy.ContentVersion > mark.ContentVersion
                )
                    mark.ContentVersion = copy.ContentVersion;
                continue;
            }

            // A reader may rewrite just one copy. Only a common newer converter can
            // disprove the pair, and this exception never proves a link to a third text.
            if (
                copy.ContentVersion == standing.ContentVersion
                && copy.ContentVersion > mark.ContentVersion
                && text != null
                && original != null
                && text != original
            )
                continue;
            reports[copy.DocumentId] = standing.DocumentId;
            fixedStanding.Add(standing.DocumentId);
        }

        foreach (
            var same in copies
                .Where(copy =>
                    copy.TextSize > 0
                    && reports[copy.DocumentId] == copy.DocumentId
                    && Digest(copy) != null
                )
                .GroupBy(Digest)
        )
        {
            // Moving an existing standing document would make the copies that still
            // depend on it point at a text they have never matched.
            var fixedCopies = same.Where(copy => fixedStanding.Contains(copy.DocumentId)).ToList();
            var first = Standing(fixedCopies.Count > 0 ? fixedCopies : same);
            foreach (var copy in same.Where(copy => !fixedStanding.Contains(copy.DocumentId)))
                reports[copy.DocumentId] = first.DocumentId;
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
            var first = report.Single(copy => copy.DocumentId == report.Key);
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

    // File hashes describe compressed bytes. Read the actual text for candidates, and for
    // previously linked pairs even if a newer converter changed their length.
    internal async Task<Dictionary<Guid, string>> ReadDigests(
        IEnumerable<ReportCopy> copies,
        IEnumerable<(Guid Copy, Guid Standing, int Version)> marks,
        CancellationToken cancellationToken
    )
    {
        var byId = copies.ToDictionary(copy => copy.DocumentId);
        var existing = marks.ToDictionary(mark => mark.Copy);
        var candidates = new HashSet<Guid>();
        var possible = byId
            .Values.Where(copy => copy.TextSize > 0)
            .GroupBy(copy => (copy.Key, copy.LineCount, copy.TextSize));
        foreach (var same in possible.Where(group => group.Count() > 1))
        {
            // Do not reopen every settled report each day. A different preferred copy,
            // just like a new arrival, needs direct proof before it can stand for others.
            var first = Standing(same).DocumentId;
            if (
                same.Any(copy =>
                    copy.DocumentId != first
                    && (
                        !existing.TryGetValue(copy.DocumentId, out var link)
                        || link.Standing != first
                    )
                )
            )
                candidates.UnionWith(same.Select(copy => copy.ContentId));
        }
        foreach (var (id, target, version) in existing.Values)
        {
            if (
                byId.TryGetValue(id, out var copy)
                && byId.TryGetValue(target, out var standing)
                && copy.Key == standing.Key
                && copy.ContentVersion == standing.ContentVersion
                && copy.ContentVersion > version
            )
            {
                candidates.Add(copy.ContentId);
                candidates.Add(standing.ContentId);
            }
        }

        var digests = new Dictionary<Guid, string>();
        foreach (var contentId in candidates)
            digests[contentId] = await ReadDigest(contentId, cancellationToken);
        return digests;
    }

    // Null when the text cannot be read: an unreadable older copy must not refuse the document being saved,
    // and the next pass compares it again.
    private async Task<string> ReadDigest(Guid contentId, CancellationToken cancellationToken)
    {
        var file = await _files
            .GetAll()
            .AsNoTracking()
            .Include(f => f.FileContent)
            .SingleOrDefaultAsync(f => f.Id == contentId, cancellationToken);
        if (file == null)
            throw new DbUpdateConcurrencyException(
                $"The text {contentId} was replaced during comparison."
            );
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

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
    private static readonly byte[] EmptyDigest = SHA256.HashData(Array.Empty<byte>());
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
    /// document and its mark appear together. The daily caller sets <paramref name="rebuildOlderTexts"/>
    /// to receive older copies for replay after committing the comparison.
    /// </summary>
    public async Task<RepeatedReportResult> Mark(
        ReportKey report,
        bool rebuildOlderTexts,
        CancellationToken cancellationToken
    )
    {
        if (!rebuildOlderTexts)
        {
            await _repeatedReports.Lock(report, cancellationToken);
            var saved = await _repeatedReports.GetCopies(report).ToListAsync(cancellationToken);
            return await Compare(report, saved, false, null, cancellationToken);
        }

        // A daily comparison can read large bodies. Take its snapshot before acquiring locks
        // and reject a changed snapshot instead of extending the lock set.
        var copies = await _repeatedReports.GetCopies(report).ToListAsync(cancellationToken);
        var links = await Links(report, cancellationToken);
        var digests = await ReadDigests(
            copies,
            links
                .Where(link => link.Valid)
                .Select(link => (link.DocumentId, link.StandingDocumentId, link.ContentVersion)),
            cancellationToken
        );
        await LockSnapshot(report, copies, links, cancellationToken);
        return await Compare(report, copies, true, digests, cancellationToken);
    }

    internal async Task<List<ReportLink>> Links(ReportKey report, CancellationToken token)
    {
        var links = await _repeatedReports
            .GetLinks(_repeatedReports.GetByReport(report))
            .ToListAsync(token);
        return links.OrderBy(link => link.DocumentId).ToList();
    }

    internal async Task LockSnapshot(
        ReportKey report,
        List<ReportCopy> copies,
        List<ReportLink> links,
        CancellationToken token
    )
    {
        await _repeatedReports.Lock(
            [report],
            copies.Select(copy => copy.DocumentId).ToArray(),
            token
        );
        var current = await _repeatedReports.GetCopies(report).ToListAsync(token);
        var currentLinks = await Links(report, token);
        if (
            !copies
                .OrderBy(copy => copy.DocumentId)
                .SequenceEqual(current.OrderBy(copy => copy.DocumentId))
            || !links.SequenceEqual(currentLinks)
        )
            throw new DbUpdateConcurrencyException("Report changed before comparison.");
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
            return new RepeatedReportResult(0, 0, []);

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
            if (
                copy.CanProveMatch
                && standing.CanProveMatch
                && copy.ContentVersion == standing.ContentVersion
                && text != null
                && text == original
            )
            {
                if (copy.ContentVersion > mark.ContentVersion)
                    mark.ContentVersion = copy.ContentVersion;
                continue;
            }

            // A reader may rewrite just one copy. Only a common newer converter can
            // disprove the pair, and this exception never proves a link to a third text.
            if (
                copy.CanProveMatch
                && standing.CanProveMatch
                && copy.ContentVersion == standing.ContentVersion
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
                    copy.CanProveMatch
                    && reports[copy.DocumentId] == copy.DocumentId
                    && Digest(copy) != null
                )
                .GroupBy(copy => (copy.ContentVersion, Text: Digest(copy)))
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
        return new RepeatedReportResult(
            repeated,
            apart.Sum(lines => lines.Select(copy => reports[copy.DocumentId]).Distinct().Count()),
            rebuildOlderTexts ? Outdated(copies, reports).ToList() : []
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
                var version = first.ContentVersion;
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

    // A linked document can lag behind its partner even after a layout change split
    // their line counts. A link alone never asks for a replay of two settled versions.
    internal static IEnumerable<ReportCopy> Outdated(
        List<ReportCopy> copies,
        Dictionary<Guid, Guid> reports
    ) =>
        copies.Where(copy =>
            copy.CanBeRebuilt
            && copy.ContentVersion >= 0
            && copy.ContentVersion < Document.ContentBuilderVersion(copy.Key.DocumentType)
            && copy.Attempts < Document.MaxNormalizedContentAttempts
            && copies.Any(other =>
                other.ContentVersion > copy.ContentVersion
                && (
                    (
                        copy.LineCount == other.LineCount
                        && reports[other.DocumentId] != reports[copy.DocumentId]
                    )
                    || reports[copy.DocumentId] == other.DocumentId
                    || reports[other.DocumentId] == copy.DocumentId
                )
            )
        );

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
            .Values.Where(copy => copy.CanProveMatch)
            .GroupBy(copy => (copy.Key, copy.ContentVersion, copy.LineCount, copy.TextSize));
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
                && copy.CanProveMatch
                && standing.CanProveMatch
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
    internal async Task<string> ReadDigest(Guid contentId, CancellationToken cancellationToken)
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
            var digest = await SHA256.HashDataAsync(text, cancellationToken);
            return digest.AsSpan().SequenceEqual(EmptyDigest) ? null : Convert.ToHexString(digest);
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

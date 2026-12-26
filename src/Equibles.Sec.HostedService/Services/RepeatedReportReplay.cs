using System.Data;
using System.Security.Cryptography;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>One retained-source comparison in a fresh scope after the daily group transaction.</summary>
internal sealed class RepeatedReportReplay(
    RepeatedReportRepository reports,
    RepeatedReportMarker marker,
    DocumentRepository documents,
    DocumentNormalizationBackfillService normalization,
    DocumentPersistenceService persistence
)
{
    internal bool Reserved { get; private set; }
    internal bool LastAttemptReserved { get; private set; }

    internal enum Outcome
    {
        Changed,
        Unchanged,
        Parked,
        Ineligible,
        Stopped,
    }

    internal async Task<Outcome> Run(
        ReportKey key,
        Guid id,
        Func<bool> beforeReservation,
        CancellationToken token
    )
    {
        // A previous turn may already have settled or parked this file. Only this ID
        // is admitted, even if a stale retry discovers a newly eligible sibling.
        var copies = await reports.GetCopies(key).ToListAsync(token);
        var links = await marker.Links(key, token);
        var assignment = copies.ToDictionary(copy => copy.DocumentId, copy => copy.DocumentId);
        foreach (var link in links)
        {
            if (!link.Valid)
                throw Changed();
            assignment[link.DocumentId] = link.StandingDocumentId;
        }
        var requested = RepeatedReportMarker
            .Outdated(copies, assignment)
            .SingleOrDefault(copy => copy.DocumentId == id);
        if (requested == null)
            return Outcome.Ineligible;

        // Commit the attempt first. A crash or failed comparison cannot restore a retry
        // or make a readable document look as if it had never been converted.
        await using (
            var reserve = await reports.CreateTransaction(IsolationLevel.ReadCommitted, token)
        )
        {
            await marker.LockSnapshot(key, copies, links, token);
            if (!beforeReservation())
                return Outcome.Stopped;
            var reserved = await documents
                .GetLiveDocuments()
                .Where(d => d.Id == id && d.NormalizedContentAttempts == requested.Attempts)
                .ExecuteUpdateAsync(
                    set =>
                        set.SetProperty(
                            d => d.NormalizedContentAttempts,
                            d => d.NormalizedContentAttempts + 1
                        ),
                    token
                );
            if (reserved != 1)
                throw Changed();
            await reserve.CommitAsync(token);
        }
        Reserved = true;
        var expected = requested with { Attempts = requested.Attempts + 1 };
        LastAttemptReserved = expected.Attempts == Document.MaxNormalizedContentAttempts;
        copies[copies.IndexOf(requested)] = expected;
        var document = await documents.GetWithContent(id, token);
        if (
            document == null
            || document.NormalizedContentAttempts != expected.Attempts
            || document.ContentId != expected.ContentId
            || document.XbrlContentId != expected.EnvelopeId
            || document.AsFiledHtmlContentId != expected.PageId
            || document.DocumentType != key.DocumentType
            || document.ReportingForDate != key.ReportingForDate
            || document.EquityIssuerId != key.EquityIssuerId
            || document.NormalizedContentVersion != expected.ContentVersion
        )
            throw Changed();

        var (body, emptyByDesign) = await normalization.BuildEsefContent(
            document,
            retainedOnly: true,
            token
        );
        if (EsefReportContent.IsBlank(body))
        {
            if (!emptyByDesign)
                throw new InvalidDataException($"No readable text in retained report {id}.");
            await using var park = await reports.CreateTransaction(
                IsolationLevel.ReadCommitted,
                token
            );
            await marker.LockSnapshot(key, copies, links, token);
            document.NormalizedContentAttempts = Document.MaxNormalizedContentAttempts;
            await documents.SaveChanges();
            await park.CommitAsync(token);
            return Outcome.Parked;
        }

        // Hash candidate peers outside the publication locks. The replacement gets its
        // file ID only when persisted, so its digest is bound to that ID below.
        var identical = await normalization.ContentMatches(document, body);
        var version = Document.ContentBuilderVersion(key.DocumentType);
        var digest = Convert.ToHexString(SHA256.HashData(body));
        var digests = await marker.ReadDigests(
            copies.Where(copy => copy.DocumentId != id),
            links.Select(link => (link.DocumentId, link.StandingDocumentId, link.ContentVersion)),
            token
        );
        // An existing link still needs the peer's text if the new output changed length.
        foreach (
            var peer in copies.Where(copy =>
                copy.DocumentId != id
                && copy.CanProveMatch
                && copy.ContentVersion == version
                && (
                    copy.TextSize == body.Length
                    || assignment[id] == copy.DocumentId
                    || assignment[copy.DocumentId] == id
                )
            )
        )
            if (!digests.ContainsKey(peer.ContentId))
                digests[peer.ContentId] = await marker.ReadDigest(peer.ContentId, token);

        await using var publish = await reports.CreateTransaction(
            IsolationLevel.ReadCommitted,
            token
        );
        await marker.LockSnapshot(key, copies, links, token);
        document.NormalizedContentVersion = version;
        document.NormalizedContentAttempts = 0;
        if (identical)
            await documents.SaveChanges();
        else
            await persistence.ReplaceInTransaction(document, body, token);
        digests[document.ContentId] = digest;
        await marker.Compare(
            key,
            await reports.GetCopies(key).ToListAsync(token),
            false,
            digests,
            token
        );
        await publish.CommitAsync(token);
        return identical ? Outcome.Unchanged : Outcome.Changed;
    }

    private static DbUpdateConcurrencyException Changed() =>
        new("The retained report or its comparison group changed.");
}

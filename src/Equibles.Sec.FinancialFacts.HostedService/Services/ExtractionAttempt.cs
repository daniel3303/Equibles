using System.Runtime.CompilerServices;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Counts a reading of a document before its file is opened and records what came of it, both only while the stored
/// document is still the one that was loaded. <see cref="XbrlFactExtractionService.BeginAttempt"/> decides whether to
/// read, <see cref="TryClaim"/> takes the attempt, and then <see cref="TrySave"/> or <see cref="Release"/> ends it.
/// </summary>
public static class ExtractionAttempt
{
    // The open claims. A document loaded again is another object and has none.
    private static readonly ConditionalWeakTable<Document, Claim> Claims = [];

    /// <summary>
    /// Takes one attempt at a tracked document <see cref="XbrlFactExtractionService.BeginAttempt"/> let begin, in one
    /// statement. False, with nothing changed, when another process has taken one since the document was loaded, or a
    /// recapture or correction changed it: the file must not be opened then.
    /// </summary>
    /// <remarks>
    /// The store counts the attempt from here on, so a process that dies while reading has spent it. The document itself
    /// keeps the count from before, which <see cref="XbrlFactExtractionService.FailAttempt"/> raises.
    /// </remarks>
    public static async Task<bool> TryClaim(
        EquiblesFinancialDbContext db,
        Document document,
        CancellationToken cancellationToken
    )
    {
        if (db.Entry(document).State == EntityState.Detached)
            throw new InvalidOperationException("Expected a tracked document.");
        var before = Loaded(db, document);
        var taken = State.Of(document) with { Attempts = document.XbrlFactsAttempts + 1 };
        cancellationToken.ThrowIfCancellationRequested();
        // Not cancelled once sent: nobody could tell then whether the attempt was counted.
        if (
            taken.Attempts > Document.MaxXbrlFactsAttempts
            || !await Write(Unchanged(db, document, before), taken, CancellationToken.None)
        )
        {
            db.Entry(document).State = EntityState.Detached;
            return false;
        }
        Claims.AddOrUpdate(document, new Claim(before, taken));
        return true;
    }

    /// <summary>
    /// Saves only the attempt fields of a claimed document, on success, failure or deferral, and only while the store
    /// still has the capture that was read and the attempt fields the claim left. Returns false when a recapture, a
    /// correction or another process's attempt came first: what is stored then stays, and the claim's own count is
    /// taken back unless the newer writer has already replaced it.
    /// </summary>
    /// <remarks>
    /// Detaches the document, so a later save of the context cannot write the fields after all. Its loaded navigations
    /// stay usable.
    /// </remarks>
    public static async Task<bool> TrySave(
        EquiblesFinancialDbContext db,
        Document document,
        CancellationToken cancellationToken
    )
    {
        var claim = ClaimOf(document);
        try
        {
            if (
                await Write(
                    Unchanged(db, document, claim.Taken),
                    State.Of(document),
                    cancellationToken
                )
            )
                return true;
            await TakeBack(db, document, claim);
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await TakeBack(db, document, claim);
            throw;
        }
        finally
        {
            Close(db, document);
        }
    }

    /// <summary>
    /// Ends a claim that came to no result, as when the caller is cancelled: the store gets back what it had before,
    /// stamp included, unless another writer has changed it since. Runs to its end whatever was cancelled.
    /// </summary>
    public static async Task Release(EquiblesFinancialDbContext db, Document document)
    {
        var claim = ClaimOf(document);
        try
        {
            await TakeBack(db, document, claim);
        }
        finally
        {
            Close(db, document);
        }
    }

    /// <summary>The attempt fields an open claim left in the store; null when the document has none.</summary>
    internal static State Taken(Document document) =>
        Claims.TryGetValue(document, out var claim) ? claim.Taken : null;

    /// <summary>The attempt fields a document was loaded with, or has when the context does not track it.</summary>
    internal static State Loaded(EquiblesFinancialDbContext db, Document document)
    {
        var entry = db?.Entry(document);
        return State.Of(
            entry == null || entry.State == EntityState.Detached
                ? document
                : (Document)entry.OriginalValues.ToObject()
        );
    }

    // Another attempt or a reset changes the count, and then the claim is no longer there to take back. A recapture that
    // loaded the document before the claim saw no count to reset, so it can leave the claim's on the new capture, which
    // was never read at the earlier version either.
    private static Task TakeBack(EquiblesFinancialDbContext db, Document document, Claim claim)
    {
        var (before, taken) = claim;
        return db.Set<Document>()
            .Where(row =>
                row.Id == document.Id
                && row.XbrlFactsAttempts == taken.Attempts
                && row.XbrlFactsAttemptVersion == taken.AttemptVersion
                && row.XbrlCalendarEvidenceFingerprint == taken.CalendarFingerprint
            )
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(
                            row => row.XbrlFactsVersion,
                            row =>
                                row.XbrlFactsVersion == taken.Version
                                && row.XbrlContentId == document.XbrlContentId
                                    ? before.Version
                                    : row.XbrlFactsVersion
                        )
                        .SetProperty(row => row.XbrlFactsAttempts, before.Attempts)
                        .SetProperty(row => row.XbrlFactsAttemptVersion, before.AttemptVersion)
                        .SetProperty(
                            row => row.XbrlCalendarEvidenceFingerprint,
                            before.CalendarFingerprint
                        ),
                CancellationToken.None
            );
    }

    private static async Task<bool> Write(
        IQueryable<Document> row,
        State state,
        CancellationToken cancellationToken
    ) =>
        await row.ExecuteUpdateAsync(
            setters =>
                setters
                    .SetProperty(stored => stored.XbrlFactsVersion, state.Version)
                    .SetProperty(stored => stored.XbrlFactsAttempts, state.Attempts)
                    .SetProperty(stored => stored.XbrlFactsAttemptVersion, state.AttemptVersion)
                    .SetProperty(
                        stored => stored.XbrlCalendarEvidenceFingerprint,
                        state.CalendarFingerprint
                    ),
            cancellationToken
        ) == 1;

    private static Claim ClaimOf(Document document) =>
        Claims.TryGetValue(document, out var claim)
            ? claim
            : throw new InvalidOperationException(
                "Take the attempt with TryClaim before the document is read."
            );

    private static void Close(EquiblesFinancialDbContext db, Document document)
    {
        Claims.Remove(document);
        db.Entry(document).State = EntityState.Detached;
    }

    // An SEC filing is the capture and the filing identity CoverWriteGuard holds its cover to. Its text and as-filed
    // page are captured by other lanes, also during a read, and say nothing of the envelope that was read.
    private static IQueryable<Document> Unchanged(
        EquiblesFinancialDbContext db,
        Document document,
        State state
    ) =>
        document.DocumentType?.IsEsef() == true
            ? EsefExtractionAttempt.Unchanged(db, document, state)
            : db.Set<Document>()
                .Where(row =>
                    row.Id == document.Id
                    && row.EquityIssuerId == document.EquityIssuerId
                    && row.AccessionNumber == document.AccessionNumber
                    && row.DocumentType == document.DocumentType
                    && row.ReportingDate == document.ReportingDate
                    && row.XbrlContentId == document.XbrlContentId
                    && row.XbrlType == document.XbrlType
                    && row.XbrlStatus == document.XbrlStatus
                    && row.XbrlUncompressedSize == document.XbrlUncompressedSize
                    && row.XbrlFactsVersion == state.Version
                    && row.XbrlFactsAttempts == state.Attempts
                    && row.XbrlFactsAttemptVersion == state.AttemptVersion
                    && row.XbrlCalendarEvidenceFingerprint == state.CalendarFingerprint
                );

    private sealed record Claim(State Before, State Taken);

    internal sealed record State(
        int Version,
        int Attempts,
        int AttemptVersion,
        string CalendarFingerprint
    )
    {
        public static State Of(Document document) =>
            new(
                document.XbrlFactsVersion,
                document.XbrlFactsAttempts,
                document.XbrlFactsAttemptVersion,
                document.XbrlCalendarEvidenceFingerprint
            );
    }
}

using Equibles.Data;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>Records what came of reading a document, unless the stored document is another one by then.</summary>
public static class ExtractionAttempt
{
    /// <summary>
    /// Saves only the attempt fields of a tracked document, on success, failure or deferral, and only while the store
    /// still has the capture that was read and the attempt fields the read began from. Returns false, and changes
    /// nothing, when a recapture, a correction or another process's attempt came first.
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
        var entry = db.Entry(document);
        if (entry.State == EntityState.Detached)
            throw new InvalidOperationException("Expected a tracked document.");
        try
        {
            var stored =
                document.DocumentType?.IsEsef() == true
                    ? EsefExtractionAttempt.Unchanged(db, document, db)
                    : Unchanged(db, document, (Document)entry.OriginalValues.ToObject());
            return await stored.ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetProperty(row => row.XbrlFactsVersion, document.XbrlFactsVersion)
                            .SetProperty(row => row.XbrlFactsAttempts, document.XbrlFactsAttempts)
                            .SetProperty(
                                row => row.XbrlFactsAttemptVersion,
                                document.XbrlFactsAttemptVersion
                            )
                            .SetProperty(
                                row => row.XbrlCalendarEvidenceFingerprint,
                                document.XbrlCalendarEvidenceFingerprint
                            ),
                    cancellationToken
                ) == 1;
        }
        finally
        {
            entry.State = EntityState.Detached;
        }
    }

    // An SEC filing is the capture and the filing identity CoverWriteGuard holds its cover to. Its text and as-filed
    // page are captured by other lanes, also during a read, and say nothing of the envelope that was read.
    private static IQueryable<Document> Unchanged(
        EquiblesFinancialDbContext db,
        Document document,
        Document loaded
    ) =>
        db.Set<Document>()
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
                && row.XbrlFactsVersion == loaded.XbrlFactsVersion
                && row.XbrlFactsAttempts == loaded.XbrlFactsAttempts
                && row.XbrlFactsAttemptVersion == loaded.XbrlFactsAttemptVersion
                && row.XbrlCalendarEvidenceFingerprint == loaded.XbrlCalendarEvidenceFingerprint
            );
}

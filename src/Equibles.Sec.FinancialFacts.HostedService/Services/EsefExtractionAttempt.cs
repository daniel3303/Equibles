using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>Guards publication and the later attempt stamp against a replaced or reopened report.</summary>
public static class EsefExtractionAttempt
{
    // BeginAttempt changes the tracked counters and fingerprint before parsing. Compare the
    // values loaded from storage, even when only the version was reset during the read.
    internal static IQueryable<Document> Unchanged(
        EquiblesFinancialDbContext db,
        Document document,
        EquiblesFinancialDbContext trackingContext
    )
    {
        var entry = trackingContext?.Entry(document);
        var loaded =
            entry == null || entry.State == EntityState.Detached
                ? document
                : (Document)entry.OriginalValues.ToObject();
        var issuer = document.Issuer;
        return db.Set<Document>()
            .Where(row =>
                row.Id == document.Id
                && row.EquityIssuerId == document.EquityIssuerId
                && db.Set<EquityIssuer>()
                    .Any(owner =>
                        owner.Id == document.EquityIssuerId
                        && owner.LegalEntityIdentifier == issuer.LegalEntityIdentifier
                        && owner.FiscalYearEndMonth == issuer.FiscalYearEndMonth
                        && owner.FiscalYearEndDay == issuer.FiscalYearEndDay
                    )
                && row.AccessionNumber == document.AccessionNumber
                && row.DocumentType == document.DocumentType
                && row.ReportingForDate == document.ReportingForDate
                && row.ReportingDate == document.ReportingDate
                && row.ContentId == document.ContentId
                && row.AsFiledHtmlContentId == document.AsFiledHtmlContentId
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

    /// <summary>
    /// Save only the attempt fields of a tracked ESEF document, on success, failure or deferral.
    /// Detaches the document so a subsequent batch save cannot overwrite a concurrent correction.
    /// Returns false if the document changed.
    /// </summary>
    public static async Task<bool> TrySave(
        EquiblesFinancialDbContext db,
        Document document,
        CancellationToken cancellationToken
    )
    {
        var entry = db.Entry(document);
        if (document.DocumentType?.IsEsef() != true || entry.State == EntityState.Detached)
            throw new InvalidOperationException("Expected a tracked European report.");
        try
        {
            return await Unchanged(db, document, db)
                    .ExecuteUpdateAsync(
                        setters =>
                            setters
                                .SetProperty(row => row.XbrlFactsVersion, document.XbrlFactsVersion)
                                .SetProperty(
                                    row => row.XbrlFactsAttempts,
                                    document.XbrlFactsAttempts
                                )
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
}

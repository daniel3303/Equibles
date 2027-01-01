using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Guards publication of a European report's facts against a replaced or reopened report.
/// <see cref="ExtractionAttempt.TrySave"/> holds the later attempt stamp to the same conditions.
/// </summary>
public static class EsefExtractionAttempt
{
    // BeginAttempt changes the tracked counters and fingerprint before parsing. Compare the values the claim left in
    // storage, or without one those loaded from it, even when only the version was reset during the read.
    internal static IQueryable<Document> Unchanged(
        EquiblesFinancialDbContext db,
        Document document,
        EquiblesFinancialDbContext trackingContext
    )
    {
        return Unchanged(
            db,
            document,
            ExtractionAttempt.Taken(document) ?? ExtractionAttempt.Loaded(trackingContext, document)
        );
    }

    internal static IQueryable<Document> Unchanged(
        EquiblesFinancialDbContext db,
        Document document,
        ExtractionAttempt.State state
    )
    {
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
                && row.XbrlFactsVersion == state.Version
                && row.XbrlFactsAttempts == state.Attempts
                && row.XbrlFactsAttemptVersion == state.AttemptVersion
                && row.XbrlCalendarEvidenceFingerprint == state.CalendarFingerprint
            );
    }
}

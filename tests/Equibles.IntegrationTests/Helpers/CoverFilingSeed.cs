using Equibles.Sec.Data.Models;

namespace Equibles.IntegrationTests.Helpers;

/// <summary>The captured filing behind a stored 12(b) row, read at the given extraction version.</summary>
public static class CoverFilingSeed
{
    public static Document Create(Guid issuerId, string accession, int xbrlFactsVersion)
    {
        var capture = new Equibles.Media.Data.Models.File
        {
            Name = "xbrl-envelope",
            Extension = "gz",
            ContentType = "application/gzip",
        };
        return new Document
        {
            EquityIssuerId = issuerId,
            Content = new Equibles.Media.Data.Models.File
            {
                Name = "filing",
                Extension = "txt",
                ContentType = "text/plain",
            },
            DocumentType = DocumentType.EightK,
            ReportingDate = new DateOnly(2026, 4, 15),
            ReportingForDate = new DateOnly(2026, 4, 15),
            AccessionNumber = accession,
            XbrlStatus = XbrlCaptureStatus.Captured,
            XbrlType = XbrlType.InlineIxbrl,
            XbrlContent = capture,
            XbrlContentId = capture.Id,
            XbrlFactsVersion = xbrlFactsVersion,
        };
    }
}

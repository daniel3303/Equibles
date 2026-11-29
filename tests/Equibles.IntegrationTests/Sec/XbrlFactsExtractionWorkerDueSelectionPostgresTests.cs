using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class XbrlFactsExtractionWorkerDueSelectionPostgresTests : ParadeDbMcpTestBase
{
    public XbrlFactsExtractionWorkerDueSelectionPostgresTests(ParadeDbFixture fixture)
        : base(fixture) { }

    // The co-registrant test runs once per captured filing the scan passes. Compared null-safely, the two
    // accessions cannot be matched through the accession index, and on a full corpus the selection never returns.
    [Fact]
    public async Task SelectDueDocuments_CoRegistrantCopies_AreMatchedByADirectAccessionComparison()
    {
        var reitCopy = await SeedCapturedFiling("SOHO", "0001193125-26-157013");
        var partnershipCopy = await SeedCapturedFiling("SOHOP", "0001193125-26-157013");
        await SeedCapturedFiling("ALONE", "0001193125-26-157099");
        var due = XbrlFactsExtractionWorker.SelectDueDocuments(
            new DocumentRepository(DbContext).GetByXbrlStatus(XbrlCaptureStatus.Captured),
            DbContext.Set<FinancialFactsSyncStatus>()
        );

        (await due.Select(d => d.Id).ToListAsync())
            .Should()
            .BeEquivalentTo([reitCopy.Id, partnershipCopy.Id]);
        due.ToQueryString().Should().NotContain("\"AccessionNumber\" IS NULL");
    }

    // An 8-K read at the periodic replay version is due only as a co-registrant copy.
    private async Task<Document> SeedCapturedFiling(string ticker, string accession)
    {
        EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: ticker,
            Cik: null
        );
        var document = new Document
        {
            EquityIssuerId = issuer.Id,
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
            XbrlFactsVersion = XbrlFactExtractionService.PeriodicReplayVersion,
        };
        DbContext.Set<EquityIssuer>().Add(issuer);
        DbContext.Add(document);
        await DbContext.SaveChangesAsync();
        return document;
    }
}

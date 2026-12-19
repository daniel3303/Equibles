using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.HostedService;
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

    [Fact]
    public async Task SelectDueDocuments_ArchiveCopies_DoNotDrainOrTriggerCoRegistrantReplay()
    {
        const string shared = "0000000001-26-000001";
        var live = await SeedCapturedFiling("LIVE", "0000000001-26-000002");
        live.XbrlFactsVersion = 0;
        await SeedCapturedFiling("SOLO", shared);
        var archived = await SeedCapturedFiling("ARCHIVE", shared);
        archived.XbrlFactsVersion = 0;
        DbContext.Add(
            new SecArchiveDocument
            {
                DocumentId = archived.Id,
                AccessionNumber = shared,
                FilingDate = archived.ReportingDate,
                Form = "8-K",
                FilerCik = "1",
            }
        );
        await DbContext.SaveChangesAsync();

        var due = XbrlFactsExtractionWorker.SelectDueDocuments(
            new DocumentRepository(DbContext),
            DbContext.Set<FinancialFactsSyncStatus>()
        );

        (await due.Select(d => d.Id).ToListAsync()).Should().Equal(live.Id);
    }

    [Fact]
    public async Task TradingPlanSelection_OnlySchedulesLiveCapturedAnnualFilings()
    {
        var live = await SeedCapturedFiling("LIVE", "0000000001-26-000001");
        var archived = await SeedCapturedFiling("ARCHIVE", "0000000002-26-000001");
        live.DocumentType = DocumentType.TenK;
        archived.DocumentType = DocumentType.TenK;
        DbContext.Add(
            new SecArchiveDocument
            {
                DocumentId = archived.Id,
                AccessionNumber = archived.AccessionNumber,
                FilingDate = archived.ReportingDate,
                Form = "10-K",
                FilerCik = "2",
            }
        );
        await DbContext.SaveChangesAsync();

        var due = InsiderTradingPlanWorker.SelectDueDocuments(new DocumentRepository(DbContext));

        (await due.Select(d => d.Id).ToListAsync()).Should().Equal(live.Id);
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

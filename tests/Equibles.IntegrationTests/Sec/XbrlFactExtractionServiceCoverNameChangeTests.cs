using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class XbrlFactExtractionServiceCoverNameChangeTests : ParadeDbMcpTestBase
{
    private const string IssuerCik = "0000798528";

    public XbrlFactExtractionServiceCoverNameChangeTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task Extract_Real8KWithCoverRename_PersistsIssuerCoverNameChange()
    {
        var stock = SeedStock(IssuerCik);
        var envelope = System.IO.File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "Sec", "8k-cover-rename-aomc.htm")
        );
        var document = await SeedDocument(
            stock,
            envelope,
            DocumentType.EightK,
            "0001193125-26-493784",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9)
        );

        await BuildSut().Extract(document, CancellationToken.None);

        var row = await DbContext.Set<IssuerCoverNameChange>().SingleAsync();
        row.EquityIssuerId.Should().Be(stock.Id);
        row.DocumentId.Should().Be(document.Id);
        row.AccessionNumber.Should().Be("0001193125-26-493784");
        row.Form.Should().Be(DocumentType.EightK);
        row.FiledDate.Should().Be(new DateOnly(2026, 12, 11));
        row.EventDate.Should().Be(new DateOnly(2026, 12, 9));
        row.RegistrantName.Should().Be("AMERICAN OCEAN MINERALS CORPORATION");
        row.FormerName.Should().Be("Odyssey Marine Exploration, Inc.");
    }

    [Fact]
    public async Task Extract_Real8KUnderDifferentIssuerCik_RecordsNothing()
    {
        var stock = SeedStock("0000320193");
        var envelope = System.IO.File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "Sec", "8k-cover-rename-aomc.htm")
        );
        var document = await SeedDocument(
            stock,
            envelope,
            DocumentType.EightK,
            "0001193125-26-493784",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9)
        );

        await BuildSut().Extract(document, CancellationToken.None);

        (await DbContext.Set<IssuerCoverNameChange>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Extract_Non8KFormWithFormerName_RecordsNothing()
    {
        var stock = SeedStock(IssuerCik);
        var envelope = System.IO.File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "Sec", "8k-cover-rename-aomc.htm")
        );
        var document = await SeedDocument(
            stock,
            envelope,
            DocumentType.TenQ,
            "0001193125-26-493785",
            new DateOnly(2026, 12, 11),
            new DateOnly(2026, 12, 9)
        );

        await BuildSut().Extract(document, CancellationToken.None);

        (await DbContext.Set<IssuerCoverNameChange>().CountAsync()).Should().Be(0);
    }

    private XbrlFactExtractionService BuildSut()
    {
        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(EquiblesFinancialDbContext), DbContext),
            (typeof(FinancialConceptRepository), new FinancialConceptRepository(DbContext)),
            (typeof(EquityIssuerRepository), new EquityIssuerRepository(DbContext)),
            (
                typeof(EquityIssuerTickerEvidenceRepository),
                new EquityIssuerTickerEvidenceRepository(DbContext)
            ),
            (
                typeof(IssuerSecurityRegistrationRepository),
                new IssuerSecurityRegistrationRepository(DbContext)
            ),
            (typeof(IssuerCoverStatementRepository), new IssuerCoverStatementRepository(DbContext)),
            (
                typeof(IssuerCoverNameChangeRepository),
                new IssuerCoverNameChangeRepository(DbContext)
            )
        );
        var fileManager = Substitute.For<IFileManager>();
        fileManager
            .OpenRead(Arg.Any<File>())
            .Returns(call => new MemoryStream(call.Arg<File>().FileContent.Bytes, writable: false));
        return new XbrlFactExtractionService(
            scopeFactory,
            new InlineXbrlParser(),
            new StandaloneXbrlParser(),
            fileManager,
            NullLogger<XbrlFactExtractionService>()
        );
    }

    private EquityIssuer SeedStock(string cik)
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AOMC",
            Name: "Odyssey Marine Exploration Inc",
            Cik: cik.TrimStart('0')
        );
        DbContext.Add(stock);
        return stock;
    }

    private async Task<Document> SeedDocument(
        EquityIssuer stock,
        string envelope,
        DocumentType form,
        string accession,
        DateOnly reportingDate,
        DateOnly reportingForDate
    )
    {
        var compressed = GzipCompressor.Compress(System.Text.Encoding.UTF8.GetBytes(envelope));
        var document = new Document
        {
            EquityIssuerId = stock.Id,
            Content = new File
            {
                Name = "primary-doc",
                Extension = "txt",
                ContentType = "text/plain",
                Size = 1,
                FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = [0x20] },
            },
            DocumentType = form,
            ReportingDate = reportingDate,
            ReportingForDate = reportingForDate,
            AccessionNumber = accession,
            XbrlStatus = XbrlCaptureStatus.Captured,
            XbrlType = XbrlType.InlineIxbrl,
            XbrlContent = new File
            {
                Name = "xbrl-envelope",
                Extension = "gz",
                ContentType = "application/gzip",
                Size = compressed.Length,
                FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = compressed },
            },
            XbrlUncompressedSize = envelope.Length,
        };

        DbContext.Add(document);
        await DbContext.SaveChangesAsync(CancellationToken.None);
        return document;
    }
}

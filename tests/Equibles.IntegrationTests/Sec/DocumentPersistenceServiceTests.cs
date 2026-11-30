using System.Text;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Data;
using Equibles.Media.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

public class DocumentPersistenceServiceTests : IDisposable
{
    private readonly EquiblesFinancialDbContext _dbContext;

    public DocumentPersistenceServiceTests()
    {
        // Production DocumentPersistenceService.Save opens an EF Core transaction via
        // BaseRepository.CreateTransaction. The InMemory provider raises
        // InMemoryEventId.TransactionIgnoredWarning by default — and the *default*
        // warning behaviour is Throw, which would surface as InvalidOperationException
        // before the test could exercise the persistence logic itself. Suppress it
        // locally (i.e. NOT in the shared TestDbContextFactory — that would silently
        // hide transaction misuse from every other test that happens not to take this
        // code path today).
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .EnableServiceProviderCaching(false)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        _dbContext = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new MediaModuleConfiguration(),
                new SecTestModuleConfiguration(),
            }
        );
        _dbContext.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _dbContext.Dispose();
    }

    [Fact]
    public async Task Save_MultiLineContent_PersistsDocumentWithLineCountFromUtf8SplitOnLf()
    {
        // DocumentPersistenceService.Save derives LineCount with the formula
        //   Encoding.UTF8.GetString(content).Split('\n').Length
        // and persists that value on the Document. Downstream consumers — most visibly
        // the SEC `ReadDocumentLines` MCP tool — paginate by `LineCount`, so a regression
        // in this formula silently breaks every line-based query against SEC filings.
        //
        // Three concrete things this test pins:
        //   (1) Split is on '\n' specifically, not Environment.NewLine — so CRLF-terminated
        //       SEC filings count the same number of "lines" on Windows and Linux runners.
        //   (2) `.Length` (not `.Length - 1`) — a content body terminated with a trailing
        //       '\n' produces an empty last element that IS counted. The test inputs the
        //       three-newline-separated string "First line\nSecond line\nThird line" and
        //       asserts LineCount == 3 (no trailing newline, 3 segments).
        //   (3) The file persisted to IFileManager is the SAME object stored on
        //       Document.Content — wiring this assignment wrong would save the bytes but
        //       point the Document at a different / null file.
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc.",
            SecondaryTickers: []
        );
        _dbContext.Set<EquityIssuer>().Add(stock);
        await _dbContext.SaveChangesAsync();

        var savedFile = new File
        {
            Id = Guid.NewGuid(),
            Name = "filing-10k",
            Extension = "html",
            ContentType = "text/html",
            Size = 42,
            FileContent = new FileContent { Bytes = [] },
        };
        var fileManager = Substitute.For<IFileManager>();
        fileManager
            .SaveInternalFile(
                Arg.Any<byte[]>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>()
            )
            .Returns(savedFile);

        var documentRepo = new DocumentRepository(_dbContext);
        var sut = new DocumentPersistenceService(
            documentRepo,
            new ChunkRepository(_dbContext),
            fileManager,
            new DocumentImageService(
                new DocumentImageRepository(_dbContext),
                new Equibles.Media.Repositories.FileRepository(_dbContext),
                Substitute.For<IBufferedFileWriter>()
            ),
            Substitute.For<IBus>()
        );

        var content = Encoding.UTF8.GetBytes("First line\nSecond line\nThird line");

        await sut.Save(
            company: stock,
            content: content,
            fileName: "filing-10k.html",
            documentType: DocumentType.TenK,
            reportingDate: new DateOnly(2025, 3, 15),
            reportingForDate: new DateOnly(2024, 12, 31),
            sourceUrl: "https://sec.gov/example",
            accessionNumber: "0001193125-25-000042"
        );

        var persisted = await _dbContext.Set<Document>().SingleAsync();
        persisted.LineCount.Should().Be(3);
        persisted.Content.Should().BeSameAs(savedFile);
        persisted.DocumentType.Should().Be(DocumentType.TenK);
        persisted.ReportingDate.Should().Be(new DateOnly(2025, 3, 15));
        persisted.ReportingForDate.Should().Be(new DateOnly(2024, 12, 31));
        persisted.SourceUrl.Should().Be("https://sec.gov/example");
        persisted.AccessionNumber.Should().Be("0001193125-25-000042");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Save_PdfPrimary_StoresThePdfAsTheOriginal(bool hasPdf)
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "IREN",
            Name: "IREN Ltd",
            SecondaryTickers: []
        );
        _dbContext.Set<EquityIssuer>().Add(stock);
        await _dbContext.SaveChangesAsync();

        var fileManager = Substitute.For<IFileManager>();
        fileManager
            .SaveInternalFile(
                Arg.Any<byte[]>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>()
            )
            .Returns(call => new File
            {
                Id = Guid.NewGuid(),
                Name = call.ArgAt<string>(1),
                Extension = call.ArgAt<string>(2),
                ContentType = call.ArgAt<string>(3),
                FileContent = new FileContent { Bytes = call.ArgAt<byte[]>(0) },
            });
        var sut = new DocumentPersistenceService(
            new DocumentRepository(_dbContext),
            new ChunkRepository(_dbContext),
            fileManager,
            new DocumentImageService(
                new DocumentImageRepository(_dbContext),
                new Equibles.Media.Repositories.FileRepository(_dbContext),
                Substitute.For<IBufferedFileWriter>()
            ),
            Substitute.For<IBus>()
        );
        var pdf = "%PDF-1.7 annual report"u8.ToArray();

        await sut.Save(
            company: stock,
            content: Encoding.UTF8.GetBytes("Annual Report 2026"),
            fileName: "IREN_ARS_2026-09-12.txt",
            documentType: DocumentType.AnnualReportToHolders,
            reportingDate: new DateOnly(2026, 9, 12),
            reportingForDate: new DateOnly(2026, 6, 30),
            sourceUrl: "https://www.sec.gov/Archives/edgar/data/1878848/x.pdf",
            accessionNumber: "0001140361-26-039453",
            asFiledPdf: hasPdf ? pdf : null
        );

        var persisted = await _dbContext.Set<Document>().SingleAsync();
        if (!hasPdf)
        {
            persisted.AsFiledPdfContent.Should().BeNull();
            return;
        }
        persisted.AsFiledPdfContent.Should().NotBeNull();
        persisted.AsFiledPdfContent.ContentType.Should().Be("application/pdf");
        persisted.AsFiledPdfContent.Extension.Should().Be("pdf");
        persisted.AsFiledPdfContent.FileContent.Bytes.Should().Equal(pdf);
        persisted.AsFiledPdfContent.Should().NotBeSameAs(persisted.Content);
    }

    // An image that failed to download leaves the page pending, so the backfill captures it again.
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, Document.AsFiledHtmlBuilderVersion)]
    public async Task UpdateAsFiledHtml_ImagesIncomplete_StoresThePageButLeavesItPending(
        bool imagesIncomplete,
        int expectedVersion
    )
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "TST",
            Name: "Test Fund",
            SecondaryTickers: []
        );
        var document = new Document
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = stock.Id,
            DocumentType = DocumentType.EightK,
            ReportingDate = new DateOnly(2026, 11, 30),
            AccessionNumber = "0001234567-26-000001",
        };
        _dbContext.AddRange(stock, document);
        await _dbContext.SaveChangesAsync();
        var fileManager = Substitute.For<IFileManager>();
        fileManager
            .SaveInternalFile(
                Arg.Any<byte[]>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>()
            )
            .Returns(call =>
            {
                // The real file manager adds the file it saves to the same unit of work.
                var file = new File
                {
                    Name = call.ArgAt<string>(1),
                    Extension = call.ArgAt<string>(2),
                    ContentType = call.ArgAt<string>(3),
                    FileContent = new FileContent { Bytes = call.ArgAt<byte[]>(0) },
                };
                _dbContext.Add(file);
                return file;
            });
        var sut = new DocumentPersistenceService(
            new DocumentRepository(_dbContext),
            new ChunkRepository(_dbContext),
            fileManager,
            new DocumentImageService(
                new DocumentImageRepository(_dbContext),
                new Equibles.Media.Repositories.FileRepository(_dbContext),
                Substitute.For<IBufferedFileWriter>()
            ),
            Substitute.For<IBus>()
        );

        await sut.UpdateAsFiledHtml(
            document,
            AsFiledHtmlCaptureResult.Built("<html></html>"u8.ToArray(), []) with
            {
                ImagesIncomplete = imagesIncomplete,
            }
        );

        var persisted = await _dbContext.Set<Document>().AsNoTracking().SingleAsync();
        persisted.AsFiledHtmlContentId.Should().NotBeNull();
        persisted.AsFiledHtmlVersion.Should().Be(expectedVersion);
    }
}

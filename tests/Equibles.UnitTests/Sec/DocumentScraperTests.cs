using System.Text;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Media.Data;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Contracts;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// End-to-end tests for <see cref="DocumentScraper"/>. The class is heavily DI-coupled
/// (8 ctor deps + per-call scoped resolves), so each test wires a real
/// <c>IServiceCollection</c> with substituted clients/normalizers/converters/persistence
/// and a real <c>EquiblesFinancialDbContext</c> on the EF Core in-memory provider for the
/// <c>CommonStockRepository</c>. <see cref="IPdfTextExtractor"/> was extracted from the
/// concrete <c>PdfTextExtractor</c> specifically to make this scaffolding mockable.
/// </summary>
[Collection(CompanySyncThrottleCollection.Name)]
public class DocumentScraperTests
{
    private static readonly DateOnly FilingDateAlpha = new(2025, 1, 14);
    private static readonly DateOnly ReportDateAlpha = new(2024, 12, 31);

    [Fact]
    public async Task ScrapeDocuments_NoCompaniesInDb_CompletesWithZeroProcessedAndNoErrors()
    {
        // Covers: ctor, BuildRetryPipeline, ScrapeDocuments outer try, CompanySyncService
        // invocation, GetAllCompaniesWithNoTracking via the GetAll().AsNoTracking() branch
        // (TickersToSync left empty), the foreach skipped because the list is empty, the
        // deferred-filings block skipped because the result has no deferrals, completion
        // logging, and finally the returned ScrapingResult shape.
        //
        // No SEC client / normalizer / converter / persistence is ever invoked because
        // there are no companies to iterate. The test substitutes them anyway so a
        // future regression that inadvertently invokes them surfaces as a verification
        // assertion failure rather than a missing-dependency exception.
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();

        var result = await harness.BuildScraper(dbContext).ScrapeDocuments();

        result.CompaniesProcessed.Should().Be(0);
        result.DocumentsFound.Should().Be(0);
        result.DocumentsAdded.Should().Be(0);
        result.DocumentsSkipped.Should().Be(0);
        result.Errors.Should().Be(0);
        result.ErrorMessages.Should().BeEmpty();
        result.DeferredFilings.Should().BeEmpty();
        await harness.CompanySync.Received(1).SyncCompaniesFromSecApi();
        await harness
            .SecEdgarClient.DidNotReceiveWithAnyArgs()
            .GetCompanyFilings(default, default, default, default);
        await harness
            .Persistence.DidNotReceiveWithAnyArgs()
            .Save(
                default,
                default,
                default,
                default,
                default,
                default,
                default,
                default,
                default,
                default,
                default
            );
    }

    // The directory sync reads the ended fund series under the scrape's token, so a host stop
    // cancels those reads instead of running them to completion.
    [Fact]
    public async Task ScrapeDocuments_CallerToken_ReachesTheDirectorySync()
    {
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        using var source = new CancellationTokenSource();

        await harness.BuildScraper(dbContext).ScrapeDocuments(source.Token);

        await harness.CompanySync.Received(1).SyncCompaniesFromSecApi(source.Token);
    }

    // An event-driven cycle reports a failed directory sync and carries on; a host stop during the
    // sync is not a failure, so the scrape stops instead of reporting it and walking filings.
    [Fact]
    public async Task ScrapeDocuments_HostStopsDuringEventDrivenDirectorySync_StopsWithoutReportingIt()
    {
        DocumentScraper.ResetCompanySyncThrottleForTests();
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        using var stopping = new CancellationTokenSource();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(stopping.Token);
        harness
            .CompanySync.SyncCompaniesFromSecApi(stopping.Token)
            .Returns<Task>(_ =>
            {
                stopping.Cancel();
                throw new OperationCanceledException(stopping.Token);
            });
        var scraper = harness.BuildScraper(
            dbContext,
            new DocumentScraperOptions { DocumentTypesToSync = [] },
            hostLifetime: lifetime
        );

        try
        {
            var scrape = () => scraper.ScrapeDocuments(stopping.Token);

            await scrape.Should().ThrowAsync<OperationCanceledException>();
            await harness
                .Discovery.DidNotReceiveWithAnyArgs()
                .DiscoverCompaniesWithNewFilings(default, default);
        }
        finally
        {
            DocumentScraper.ResetCompanySyncThrottleForTests();
        }
    }

    // SEC's directory file answering 503 once stopped every event-driven cycle before it looked
    // for filings, and each following cycle fetched the directory again.
    [Fact]
    public async Task ScrapeDocuments_EventDrivenDirectorySyncFails_StillDiscoversFilingsAndWaitsBeforeRetrying()
    {
        DocumentScraper.ResetCompanySyncThrottleForTests();
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        harness
            .CompanySync.SyncCompaniesFromSecApi()
            .Returns<Task>(_ => throw new HttpRequestException("SEC EDGAR 503"));
        harness
            .Discovery.DiscoverCompaniesWithNewFilings(default, default)
            .ReturnsForAnyArgs(new List<EquityIssuer>());
        var scraper = harness.BuildScraper(
            dbContext,
            new DocumentScraperOptions { DocumentTypesToSync = [] }
        );

        try
        {
            var first = await scraper.ScrapeDocuments();
            var second = await scraper.ScrapeDocuments();

            first.Errors.Should().Be(1);
            first.ErrorMessages.Should().ContainSingle().Which.Should().Contain("SEC EDGAR 503");
            second.Errors.Should().Be(0);
            await harness.CompanySync.Received(1).SyncCompaniesFromSecApi();
            await harness
                .Discovery.ReceivedWithAnyArgs(2)
                .DiscoverCompaniesWithNewFilings(default, default);
        }
        finally
        {
            DocumentScraper.ResetCompanySyncThrottleForTests();
        }
    }

    [Fact]
    public async Task ScrapeDocuments_OneCompanyOneFiling_PersistsViaDefaultMarkdownFlow()
    {
        // Covers: ProcessCompanyDocumentsWithScope, ProcessDocumentTypeForCompany (success
        // branch through one CIK), ProcessFiling (default flow — no specialized processor
        // matches DocumentType.TenK), Exists returning false, and CreateDocument's happy
        // path: SEC client → normalizer → converter → non-empty markdown → persistence.Save.
        //
        // The filing is a 10-K so DocumentTypeExtensions.FromFormName("10-K") returns
        // DocumentType.TenK, the FilingProcessors collection is empty so the default flow
        // runs, and the converter returns a non-whitespace markdown blob so the
        // PDF-fallback branch is skipped.
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        EquityIssuer company = SeedCompany(dbContext, ticker: "ACME", cik: "0000123456");

        harness
            .SecEdgarClient.GetCompanyFilings("0000123456", "10-K", null)
            .Returns([
                new FilingData
                {
                    Cik = "0000123456",
                    AccessionNumber = "0000123456-25-000001",
                    FilingDate = FilingDateAlpha,
                    ReportDate = ReportDateAlpha,
                    Form = "10-K",
                    PrimaryDocument = "acme-10k.htm",
                    DocumentUrl = "https://sec.gov/acme-10k.htm",
                },
            ]);
        harness
            .SecEdgarClient.GetDocumentContent(Arg.Any<FilingData>())
            .Returns(
                "<SEC-HEADER>0000123456-25-000001.hdr.sgml : 20250114\n<ACCEPTANCE-DATETIME>20250114163015\n</SEC-HEADER>\n<html><body>raw 10-K</body></html>"
            );
        harness
            .Normalizer.Normalize(Arg.Any<string>())
            .Returns("<html><body>normalized 10-K</body></html>");
        harness
            .Converter.Convert(Arg.Any<string>())
            .Returns("# ACME Annual Report\n\nNormalized markdown content.");
        harness
            .Persistence.Exists(
                Arg.Any<EquityIssuer>(),
                Arg.Any<DocumentType>(),
                Arg.Any<DateOnly>(),
                Arg.Any<DateOnly>(),
                Arg.Any<string>()
            )
            .Returns(false);

        var options = new DocumentScraperOptions
        {
            DocumentTypesToSync = [DocumentType.TenK],
        };
        var result = await harness.BuildScraper(dbContext, options: options).ScrapeDocuments();

        result.CompaniesProcessed.Should().Be(1);
        result.DocumentsFound.Should().Be(1);
        result.DocumentsAdded.Should().Be(1);
        result.DocumentsSkipped.Should().Be(0);
        result.Errors.Should().Be(0);
        await harness
            .Persistence.Received(1)
            .Save(
                Arg.Is<EquityIssuer>(c => c.Id == company.Id),
                Arg.Is<byte[]>(b => Encoding.UTF8.GetString(b).Contains("ACME Annual Report")),
                $"ACME_{DocumentType.TenK.DisplayName}_{FilingDateAlpha:yyyy-MM-dd}.txt",
                DocumentType.TenK,
                FilingDateAlpha,
                ReportDateAlpha,
                "https://sec.gov/acme-10k.htm",
                "0000123456-25-000001",
                Arg.Any<string>(),
                Arg.Any<XbrlCaptureResult>(),
                Arg.Any<AsFiledHtmlCaptureResult>(),
                Arg.Any<XbrlCaptureStatus>(),
                // The header stamps 16:30:15 EST, stored as UTC.
                new DateTime(2025, 1, 14, 21, 30, 15, DateTimeKind.Utc),
                // An HTML primary has no PDF original.
                null,
                Arg.Any<CancellationToken>()
            );
        harness.PdfTextExtractor.DidNotReceiveWithAnyArgs().Extract(default);
    }

    [Fact]
    public async Task ScrapeDocuments_PdfPrimary_StoresThePdfAsTheOriginal()
    {
        // An annual report to holders is one uuencoded PDF: the HTML path yields no text, so the
        // scraper fetches the standalone PDF, extracts its text, and keeps the PDF for readers.
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        EquityIssuer company = SeedCompany(dbContext, ticker: "ACME", cik: "0000123456");

        harness
            .SecEdgarClient.GetCompanyFilings("0000123456", "ARS", null)
            .Returns([
                new FilingData
                {
                    Cik = "0000123456",
                    AccessionNumber = "0000123456-26-000007",
                    FilingDate = new DateOnly(2026, 4, 2),
                    Form = "ARS",
                    PrimaryDocument = "acme_ars.pdf",
                    DocumentUrl = "https://sec.gov/acme_ars.pdf",
                },
            ]);
        harness
            .SecEdgarClient.GetDocumentContent(Arg.Any<FilingData>())
            .Returns(
                "<DOCUMENT>\n<TYPE>ARS\n<SEQUENCE>1\n<FILENAME>acme_ars.pdf\n<TEXT>\n<PDF>\nbegin 644 acme_ars.pdf\n</PDF>\n</TEXT>\n</DOCUMENT>"
            );
        harness.Normalizer.Normalize(Arg.Any<string>()).Returns("");
        harness.Converter.Convert(Arg.Any<string>()).Returns("");
        var pdf = "%PDF-1.7 ACME annual report"u8.ToArray();
        harness
            .SecEdgarClient.GetDocumentFileBytes(
                "0000123456",
                "0000123456-26-000007",
                "acme_ars.pdf",
                Arg.Any<CancellationToken>()
            )
            .Returns(pdf);
        harness.PdfTextExtractor.Extract(pdf).Returns("ACME Annual Report 2025");
        harness
            .Persistence.Exists(
                Arg.Any<EquityIssuer>(),
                Arg.Any<DocumentType>(),
                Arg.Any<DateOnly>(),
                Arg.Any<DateOnly>(),
                Arg.Any<string>()
            )
            .Returns(false);

        var options = new DocumentScraperOptions
        {
            DocumentTypesToSync = [DocumentType.AnnualReportToHolders],
        };
        var result = await harness.BuildScraper(dbContext, options: options).ScrapeDocuments();

        result.DocumentsAdded.Should().Be(1);
        await harness
            .Persistence.Received(1)
            .Save(
                Arg.Is<EquityIssuer>(c => c.Id == company.Id),
                Arg.Is<byte[]>(b => Encoding.UTF8.GetString(b) == "ACME Annual Report 2025"),
                Arg.Any<string>(),
                DocumentType.AnnualReportToHolders,
                Arg.Any<DateOnly>(),
                Arg.Any<DateOnly>(),
                Arg.Any<string>(),
                "0000123456-26-000007",
                Arg.Any<string>(),
                Arg.Any<XbrlCaptureResult>(),
                Arg.Any<AsFiledHtmlCaptureResult>(),
                Arg.Any<XbrlCaptureStatus>(),
                Arg.Any<DateTime?>(),
                pdf,
                Arg.Any<CancellationToken>()
            );
    }

    [Theory]
    // An image-only PDF primary keeps its original with no text, so the sweep never fetches it again.
    [InlineData(true, "")]
    // A PDF exhibit behind an HTML primary that yields no text gives text, never an original.
    [InlineData(false, "ACME exhibit text")]
    public async Task ScrapeDocuments_PdfFallback_KeepsOnlyAPrimaryPdfAsTheOriginal(
        bool pdfIsPrimary,
        string extractedText
    )
    {
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        SeedCompany(dbContext, ticker: "ACME", cik: "0000123456");
        harness
            .SecEdgarClient.GetCompanyFilings("0000123456", "ARS", null)
            .Returns([
                new FilingData
                {
                    Cik = "0000123456",
                    AccessionNumber = "0000123456-26-000008",
                    FilingDate = new DateOnly(2026, 4, 2),
                    Form = "ARS",
                    PrimaryDocument = pdfIsPrimary ? "acme_ars.pdf" : "acme_ars.htm",
                    DocumentUrl = "https://sec.gov/acme_ars",
                },
            ]);
        var pdfBlock =
            "<DOCUMENT>\n<TYPE>ARS\n<FILENAME>acme_ars.pdf\n<TEXT>\n<PDF>\nbegin 644 acme_ars.pdf\n</PDF>\n</TEXT>\n</DOCUMENT>";
        var htmlBlock =
            "<DOCUMENT>\n<TYPE>ARS\n<FILENAME>acme_ars.htm\n<TEXT>\n<html><body><img src='cover.jpg'></body></html>\n</TEXT>\n</DOCUMENT>\n";
        harness
            .SecEdgarClient.GetDocumentContent(Arg.Any<FilingData>())
            .Returns(pdfIsPrimary ? pdfBlock : htmlBlock + pdfBlock);
        harness.Normalizer.Normalize(Arg.Any<string>()).Returns("");
        harness.Converter.Convert(Arg.Any<string>()).Returns("");
        var pdf = "%PDF-1.7 ACME"u8.ToArray();
        harness
            .SecEdgarClient.GetDocumentFileBytes(
                "0000123456",
                "0000123456-26-000008",
                "acme_ars.pdf",
                Arg.Any<CancellationToken>()
            )
            .Returns(pdf);
        harness.PdfTextExtractor.Extract(pdf).Returns(extractedText);
        harness
            .Persistence.Exists(
                Arg.Any<EquityIssuer>(),
                Arg.Any<DocumentType>(),
                Arg.Any<DateOnly>(),
                Arg.Any<DateOnly>(),
                Arg.Any<string>()
            )
            .Returns(false);

        var result = await harness
            .BuildScraper(
                dbContext,
                options: new DocumentScraperOptions
                {
                    DocumentTypesToSync = [DocumentType.AnnualReportToHolders],
                }
            )
            .ScrapeDocuments();

        result.DocumentsAdded.Should().Be(1);
        await harness
            .Persistence.Received(1)
            .Save(
                Arg.Any<EquityIssuer>(),
                Arg.Is<byte[]>(b => Encoding.UTF8.GetString(b) == extractedText),
                Arg.Any<string>(),
                Arg.Any<DocumentType>(),
                Arg.Any<DateOnly>(),
                Arg.Any<DateOnly>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<XbrlCaptureResult>(),
                Arg.Any<AsFiledHtmlCaptureResult>(),
                Arg.Any<XbrlCaptureStatus>(),
                Arg.Any<DateTime?>(),
                Arg.Is<byte[]>(b => pdfIsPrimary ? b == pdf : b == null),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task ScrapeDocuments_FilingKnownToBatchPrefilter_SkipsWithoutPerFilingChecks()
    {
        // Covers: FilterAlreadyIngested's plain-document branch. The batched
        // GetKnownFilingKeys lookup reports the filing's accession as already stored, so
        // the filing must be counted skipped WITHOUT reaching the per-filing Exists check
        // or the ingest flow — that per-filing round-trip is exactly what the prefilter
        // exists to remove for re-enumerated history.
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        SeedCompany(dbContext, ticker: "ACME", cik: "0000123456");

        harness
            .SecEdgarClient.GetCompanyFilings("0000123456", "10-K", null)
            .Returns([
                new FilingData
                {
                    Cik = "0000123456",
                    AccessionNumber = "0000123456-25-000001",
                    FilingDate = FilingDateAlpha,
                    ReportDate = ReportDateAlpha,
                    Form = "10-K",
                    PrimaryDocument = "acme-10k.htm",
                    DocumentUrl = "https://sec.gov/acme-10k.htm",
                },
            ]);
        harness
            .Persistence.GetKnownFilingKeys(
                Arg.Any<EquityIssuer>(),
                Arg.Any<DocumentType>(),
                Arg.Any<IReadOnlyCollection<string>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                (
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    {
                        "0000123456-25-000001",
                    },
                    new HashSet<(DateOnly, DateOnly)>()
                )
            );

        var options = new DocumentScraperOptions
        {
            DocumentTypesToSync = [DocumentType.TenK],
        };
        var result = await harness.BuildScraper(dbContext, options: options).ScrapeDocuments();

        result.DocumentsFound.Should().Be(1);
        result.DocumentsSkipped.Should().Be(1);
        result.DocumentsAdded.Should().Be(0);
        await harness
            .Persistence.DidNotReceiveWithAnyArgs()
            .Exists(default, default, default, default, default);
        await harness
            .Persistence.DidNotReceiveWithAnyArgs()
            .Save(
                default,
                default,
                default,
                default,
                default,
                default,
                default,
                default,
                default,
                default,
                default,
                default
            );
    }

    [Fact]
    public async Task ScrapeDocuments_FilingHandledByCustomProcessor_DelegatesToProcessorAndSkipsDefaultFlow()
    {
        // Covers: ProcessFiling's specialized-processor branch. The InsiderTrading filing
        // is a Form 4, the substitute IFilingProcessor reports CanProcess=true for
        // FormFour, so its Process is invoked and the default Exists/Save flow is
        // bypassed entirely. A Process result of true increments DocumentsAdded.
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        EquityIssuer company = SeedCompany(dbContext, ticker: "TSLA", cik: "0001318605");

        var processor = Substitute.For<IFilingProcessor>();
        processor.CanProcess(DocumentType.FormFour).Returns(true);
        processor.Process(Arg.Any<FilingData>(), Arg.Any<EquityIssuer>()).Returns(true);
        harness.FilingProcessors = [processor];

        harness
            .SecEdgarClient.GetCompanyFilings("0001318605", "4", null)
            .Returns([
                new FilingData
                {
                    Cik = "0001318605",
                    AccessionNumber = "0001318605-25-000007",
                    FilingDate = FilingDateAlpha,
                    ReportDate = ReportDateAlpha,
                    Form = "4",
                    PrimaryDocument = "form4.xml",
                    DocumentUrl = "https://sec.gov/form4.xml",
                },
            ]);

        var options = new DocumentScraperOptions
        {
            DocumentTypesToSync = [DocumentType.FormFour],
        };
        var result = await harness.BuildScraper(dbContext, options: options).ScrapeDocuments();

        result.DocumentsFound.Should().Be(1);
        result.DocumentsAdded.Should().Be(1);
        await processor
            .Received(1)
            .Process(
                Arg.Is<FilingData>(f => f.AccessionNumber == "0001318605-25-000007"),
                Arg.Is<EquityIssuer>(c => c.Id == company.Id)
            );
        await harness
            .Persistence.DidNotReceiveWithAnyArgs()
            .Exists(default, default, default, default, default);
        await harness
            .Persistence.DidNotReceiveWithAnyArgs()
            .Save(
                default,
                default,
                default,
                default,
                default,
                default,
                default,
                default,
                default,
                default,
                default
            );
        harness.Converter.DidNotReceiveWithAnyArgs().Convert(default);
    }

    [Fact]
    public async Task ScrapeDocuments_TwoCompaniesEachWithTwoFilings_PersistsAllFourDocumentsViaDefaultFlow()
    {
        // Bulk-save assertion. Covers the foreach loop inside ProcessDocumentTypeForCompany
        // (multiple filings per company) AND the outer foreach inside ScrapeDocuments
        // (multiple companies per run). Each filing follows the default markdown flow,
        // so persistence.Save must be invoked exactly four times — once per (company, filing)
        // pair. The DocumentsAdded counter must therefore also be 4, and the
        // CompaniesProcessed counter 2.
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        EquityIssuer acme = SeedCompany(dbContext, ticker: "ACME", cik: "0000111111");
        EquityIssuer beta = SeedCompany(dbContext, ticker: "BETA", cik: "0000222222");

        harness
            .SecEdgarClient.GetCompanyFilings("0000111111", "10-K", null)
            .Returns([
                BuildFiling("0000111111", "ACC-A1", "10-K"),
                BuildFiling("0000111111", "ACC-A2", "10-K"),
            ]);
        harness
            .SecEdgarClient.GetCompanyFilings("0000222222", "10-K", null)
            .Returns([
                BuildFiling("0000222222", "ACC-B1", "10-K"),
                BuildFiling("0000222222", "ACC-B2", "10-K"),
            ]);
        harness
            .SecEdgarClient.GetDocumentContent(Arg.Any<FilingData>())
            .Returns(call => $"<html>{call.Arg<FilingData>().AccessionNumber}</html>");
        harness.Normalizer.Normalize(Arg.Any<string>()).Returns(call => call.Arg<string>());
        harness
            .Converter.Convert(Arg.Any<string>())
            .Returns(call => $"# Document\n\nContent for {call.Arg<string>()}");
        harness
            .Persistence.Exists(
                Arg.Any<EquityIssuer>(),
                Arg.Any<DocumentType>(),
                Arg.Any<DateOnly>(),
                Arg.Any<DateOnly>(),
                Arg.Any<string>()
            )
            .Returns(false);

        var options = new DocumentScraperOptions
        {
            DocumentTypesToSync = [DocumentType.TenK],
        };
        var result = await harness.BuildScraper(dbContext, options: options).ScrapeDocuments();

        result.CompaniesProcessed.Should().Be(2);
        result.DocumentsFound.Should().Be(4);
        result.DocumentsAdded.Should().Be(4);
        result.DocumentsSkipped.Should().Be(0);
        result.Errors.Should().Be(0);
        await harness
            .Persistence.Received(4)
            .Save(
                Arg.Any<EquityIssuer>(),
                Arg.Any<byte[]>(),
                Arg.Any<string>(),
                Arg.Any<DocumentType>(),
                Arg.Any<DateOnly>(),
                Arg.Any<DateOnly>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<XbrlCaptureResult>(),
                Arg.Any<AsFiledHtmlCaptureResult>(),
                Arg.Any<XbrlCaptureStatus>(),
                Arg.Any<DateTime?>(),
                Arg.Any<byte[]>(),
                Arg.Any<CancellationToken>()
            );
        await harness
            .Persistence.Received(2)
            .Save(
                Arg.Is<EquityIssuer>(c => c.Id == acme.Id),
                Arg.Any<byte[]>(),
                Arg.Any<string>(),
                Arg.Any<DocumentType>(),
                Arg.Any<DateOnly>(),
                Arg.Any<DateOnly>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<XbrlCaptureResult>(),
                Arg.Any<AsFiledHtmlCaptureResult>(),
                Arg.Any<XbrlCaptureStatus>(),
                Arg.Any<DateTime?>(),
                Arg.Any<byte[]>(),
                Arg.Any<CancellationToken>()
            );
        await harness
            .Persistence.Received(2)
            .Save(
                Arg.Is<EquityIssuer>(c => c.Id == beta.Id),
                Arg.Any<byte[]>(),
                Arg.Any<string>(),
                Arg.Any<DocumentType>(),
                Arg.Any<DateOnly>(),
                Arg.Any<DateOnly>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<XbrlCaptureResult>(),
                Arg.Any<AsFiledHtmlCaptureResult>(),
                Arg.Any<XbrlCaptureStatus>(),
                Arg.Any<DateTime?>(),
                Arg.Any<byte[]>(),
                Arg.Any<CancellationToken>()
            );
    }

    // A fund trust's first sweep read its reports for over an hour while a CEO change 8-K filed meanwhile
    // waited, because the feed was polled only between companies.
    [Fact]
    public async Task ScrapeDocuments_FilingFlaggedMidSweep_IsStoredBeforeTheSweepsNextFiling()
    {
        DocumentScraper.ResetCompanySyncThrottleForTests();
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        SeedCompany(dbContext, ticker: "TRST", cik: "0000111111");
        EquityIssuer nvda = SeedCompany(dbContext, ticker: "NVDA", cik: "0000222222");
        dbContext
            .Set<CompanyFilingSyncState>()
            .Add(
                new CompanyFilingSyncState
                {
                    EquityIssuerId = nvda.Id,
                    LastSyncedAt = DateTime.UtcNow,
                }
            );
        dbContext.SaveChanges();

        harness
            .SecEdgarClient.GetCompanyFilings("0000111111", "10-K", null)
            .Returns([
                BuildFiling("0000111111", "TRUST-1", "10-K"),
                BuildFiling("0000111111", "TRUST-2", "10-K"),
            ]);
        harness
            .SecEdgarClient.GetCompanyFilings("0000222222", "10-K", null)
            .Returns([Recent(BuildFiling("0000222222", "NVDA-1", "10-K"))]);
        var stored = new List<string>();
        harness
            .SecEdgarClient.GetDocumentContent(Arg.Any<FilingData>())
            .Returns(call =>
            {
                stored.Add(call.Arg<FilingData>().AccessionNumber);
                return "<html>filing</html>";
            });
        harness.Normalizer.Normalize(Arg.Any<string>()).Returns(call => call.Arg<string>());
        harness.Converter.Convert(Arg.Any<string>()).Returns("# Document");
        harness
            .Discovery.DiscoverCompaniesWithNewFilings(default, default)
            .ReturnsForAnyArgs(new List<EquityIssuer>());
        // Before the sweep, before its first filing, then the 8-K arrives before its second.
        var polls = new Queue<List<EquityIssuer>>([
            [],
            [],
            [nvda],
        ]);
        harness
            .Discovery.DiscoverCompaniesFromRecentFeed(default, default)
            .ReturnsForAnyArgs(_ => polls.Count > 0 ? polls.Dequeue() : []);

        try
        {
            await harness
                .BuildScraper(
                    dbContext,
                    new DocumentScraperOptions
                    {
                        DocumentTypesToSync = [DocumentType.TenK],
                    }
                )
                .ScrapeDocuments();
        }
        finally
        {
            DocumentScraper.ResetCompanySyncThrottleForTests();
        }

        stored.Should().Equal("TRUST-1", "NVDA-1", "TRUST-2");
    }

    // A discovered fund trust's never-read reports waited in front of today's filing; the recent one now goes
    // first and the backlog follows in a full pass, which alone marks the company synced.
    [Fact]
    public async Task ScrapeDocuments_DiscoveredCompanyWithABacklog_StoresItsRecentFilingFirst()
    {
        DocumentScraper.ResetCompanySyncThrottleForTests();
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        EquityIssuer trust = SeedCompany(dbContext, ticker: "TRST", cik: "0000111111");
        harness
            .SecEdgarClient.GetCompanyFilings("0000111111", "10-K", null)
            .Returns([
                BuildFiling("0000111111", "OLD-1", "10-K"),
                Recent(BuildFiling("0000111111", "TODAY-1", "10-K")),
            ]);
        var stored = new List<string>();
        var stampedWhenStored = new List<bool>();
        harness
            .SecEdgarClient.GetDocumentContent(Arg.Any<FilingData>())
            .Returns(call =>
            {
                stored.Add(call.Arg<FilingData>().AccessionNumber);
                stampedWhenStored.Add(dbContext.Set<CompanyFilingSyncState>().Any());
                return "<html>filing</html>";
            });
        harness
            .Persistence.Exists(
                Arg.Any<EquityIssuer>(),
                Arg.Any<DocumentType>(),
                Arg.Any<DateOnly>(),
                Arg.Any<DateOnly>(),
                Arg.Any<string>()
            )
            .Returns(call => stored.Contains(call.ArgAt<string>(4)));
        harness.Normalizer.Normalize(Arg.Any<string>()).Returns(call => call.Arg<string>());
        harness.Converter.Convert(Arg.Any<string>()).Returns("# Document");
        harness
            .Discovery.DiscoverCompaniesWithNewFilings(default, default)
            .ReturnsForAnyArgs(new List<EquityIssuer> { trust });
        harness
            .Discovery.DiscoverCompaniesFromRecentFeed(default, default)
            .ReturnsForAnyArgs(new List<EquityIssuer>());

        try
        {
            await harness
                .BuildScraper(
                    dbContext,
                    new DocumentScraperOptions
                    {
                        DocumentTypesToSync = [DocumentType.TenK],
                    }
                )
                .ScrapeDocuments();
        }
        finally
        {
            DocumentScraper.ResetCompanySyncThrottleForTests();
        }

        stored.Should().Equal("TODAY-1", "OLD-1");
        stampedWhenStored.Should().Equal(false, false);
        dbContext.Set<CompanyFilingSyncState>().Should().ContainSingle();
    }

    [Fact]
    public async Task ScrapeDocuments_FilingHasUnknownFormType_SkipsWithoutPersisting()
    {
        // Covers ProcessFiling's unknown-form guard (zero-hit): a filing whose
        // Form maps to no DocumentType must be counted skipped and never reach
        // CreateDocument/persistence — a regression dropping the guard would NRE
        // on the null DocumentType for every junk form SEC ever emits.
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        SeedCompany(dbContext, ticker: "ACME", cik: "0000123456");

        harness
            .SecEdgarClient.GetCompanyFilings("0000123456", "10-K", null)
            .Returns([BuildFiling("0000123456", "0000123456-25-000009", "NOT-A-FORM")]);

        var options = new DocumentScraperOptions
        {
            DocumentTypesToSync = [DocumentType.TenK],
        };
        var result = await harness.BuildScraper(dbContext, options: options).ScrapeDocuments();

        result.DocumentsFound.Should().Be(1);
        result.DocumentsSkipped.Should().Be(1);
        result.DocumentsAdded.Should().Be(0);
        result.Errors.Should().Be(0);
        await harness
            .Persistence.DidNotReceiveWithAnyArgs()
            .Save(
                default,
                default,
                default,
                default,
                default,
                default,
                default,
                default,
                default,
                default,
                default
            );
    }

    [Fact]
    public async Task ScrapeDocuments_PersistenceExistsThrows_RecordsErrorAndContinues()
    {
        // Covers ProcessFiling's generic catch (zero-hit): an unexpected fault
        // from the persistence layer must increment Errors and be recorded, not
        // abort the whole scrape — pins per-filing fault isolation.
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        SeedCompany(dbContext, ticker: "ACME", cik: "0000123456");

        harness
            .SecEdgarClient.GetCompanyFilings("0000123456", "10-K", null)
            .Returns([BuildFiling("0000123456", "0000123456-25-000010", "10-K")]);
        harness
            .Persistence.Exists(
                Arg.Any<EquityIssuer>(),
                Arg.Any<DocumentType>(),
                Arg.Any<DateOnly>(),
                Arg.Any<DateOnly>(),
                Arg.Any<string>()
            )
            .Returns<bool>(_ => throw new Exception("persistence down"));

        var options = new DocumentScraperOptions
        {
            DocumentTypesToSync = [DocumentType.TenK],
        };
        var result = await harness.BuildScraper(dbContext, options: options).ScrapeDocuments();

        result.DocumentsFound.Should().Be(1);
        result.Errors.Should().Be(1);
        result
            .ErrorMessages.Should()
            .ContainSingle()
            .Which.Should()
            .Contain("0000123456-25-000010");
        result.DocumentsAdded.Should().Be(0);
    }

    [Fact]
    public async Task ScrapeDocuments_GetCompanyFilingsThrowsHttp_RecordsPerCikErrorAndContinues()
    {
        // Covers ProcessDocumentTypeForCompany's per-CIK HttpRequestException
        // catch (zero-hit): one CIK's filing fetch failing must be logged +
        // counted, not abort the company — the loop continues to the next CIK.
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        SeedCompany(dbContext, ticker: "ACME", cik: "0000123456");

        harness
            .SecEdgarClient.GetCompanyFilings("0000123456", "10-K", null)
            .Returns<List<FilingData>>(_ => throw new HttpRequestException("SEC EDGAR 503"));

        var options = new DocumentScraperOptions
        {
            DocumentTypesToSync = [DocumentType.TenK],
        };
        var result = await harness.BuildScraper(dbContext, options: options).ScrapeDocuments();

        result.CompaniesProcessed.Should().Be(1);
        result.DocumentsFound.Should().Be(0);
        result.Errors.Should().Be(1);
        result.ErrorMessages.Should().ContainSingle().Which.Should().Contain("0000123456");
    }

    [Fact]
    public async Task ScrapeDocuments_PersistenceExistsThrowsHttp_HitsHttpCatchAndRecordsError()
    {
        // Covers ProcessFiling's HttpRequestException catch (zero-hit), distinct
        // from the generic catch: Exists throws BEFORE CreateDocument so the
        // Polly pipeline is never entered — the HTTP-specific branch records the
        // error without the deferred-retry path.
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        SeedCompany(dbContext, ticker: "ACME", cik: "0000123456");

        harness
            .SecEdgarClient.GetCompanyFilings("0000123456", "10-K", null)
            .Returns([BuildFiling("0000123456", "0000123456-25-000011", "10-K")]);
        harness
            .Persistence.Exists(
                Arg.Any<EquityIssuer>(),
                Arg.Any<DocumentType>(),
                Arg.Any<DateOnly>(),
                Arg.Any<DateOnly>(),
                Arg.Any<string>()
            )
            .Returns<bool>(_ => throw new HttpRequestException("persistence HTTP fault"));

        var options = new DocumentScraperOptions
        {
            DocumentTypesToSync = [DocumentType.TenK],
        };
        var result = await harness.BuildScraper(dbContext, options: options).ScrapeDocuments();

        result.DocumentsFound.Should().Be(1);
        result.Errors.Should().Be(1);
        result
            .ErrorMessages.Should()
            .ContainSingle()
            .Which.Should()
            .Contain("0000123456-25-000011");
        result.DocumentsAdded.Should().Be(0);
    }

    [Fact]
    public async Task ScrapeDocuments_SecReportsFiscalYearEnd_PersistsItOnTheStock()
    {
        // Covers the fiscal-year-end wiring: GetCompanyMetadata returns an
        // off-calendar "MMDD", and ProcessCompanyDocumentsWithScope persists
        // it via CommonStockManager before the (empty) document-type loop.
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        EquityIssuer company = SeedCompany(dbContext, ticker: "AAPL", cik: "0000320193");
        harness
            .SecEdgarClient.GetCompanyMetadata("0000320193")
            .Returns(new CompanyMetadata { FiscalYearEnd = "0928" });

        await harness.BuildScraper(dbContext).ScrapeDocuments();

        EquityIssuer persisted = await dbContext
            .Set<EquityIssuer>()
            .SingleAsync(c => c.Id == company.Id);
        persisted.FiscalYearEndMonth.Should().Be(9);
        persisted.FiscalYearEndDay.Should().Be(28);
    }

    [Theory]
    [InlineData(null, 12, 31)]
    [InlineData(1, 2, 28)]
    [InlineData(3, 12, 31)]
    public async Task ScrapeDocuments_RecordedFiscalYearEnd_IsReplacedOnlyByACurrentAnnualFiler(
        int? annualReportYearsAgo,
        int month,
        int day
    )
    {
        // A Form D filer's EDGAR record (or one whose 40-F is years old) states a year end its
        // Canadian annual statements contradict; only a current annual filer replaces it.
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        EquityIssuer company = SeedCompany(dbContext, ticker: "AGX", cik: "0001482436");
        company.FiscalYearEndMonth = 12;
        company.FiscalYearEndDay = 31;
        await dbContext.SaveChangesAsync();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        harness
            .SecEdgarClient.GetCompanyMetadata("0001482436")
            .Returns(
                new CompanyMetadata
                {
                    FiscalYearEnd = "0228",
                    LatestAnnualReportFiledOn = annualReportYearsAgo is { } years
                        ? today.AddYears(-years)
                        : null,
                }
            );

        await harness.BuildScraper(dbContext).ScrapeDocuments();

        EquityIssuer persisted = await dbContext
            .Set<EquityIssuer>()
            .AsNoTracking()
            .SingleAsync(c => c.Id == company.Id);
        persisted.FiscalYearEndMonth.Should().Be(month);
        persisted.FiscalYearEndDay.Should().Be(day);
    }

    [Fact]
    public async Task ScrapeDocuments_AnnualReportsContradictTheCompanyRecord_RecordTheReportsYearEnd()
    {
        // Brown & Brown's company record states January 19; its annual reports close December 31.
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        EquityIssuer company = SeedCompany(dbContext, ticker: "BRO", cik: "0000079282");
        company.FiscalYearEndMonth = 1;
        company.FiscalYearEndDay = 19;
        await dbContext.SaveChangesAsync();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var newestYearEnd = new DateOnly(today.Year - 1, 12, 31);
        harness
            .SecEdgarClient.GetCompanyMetadata("0000079282")
            .Returns(
                new CompanyMetadata
                {
                    FiscalYearEnd = "0119",
                    LatestAnnualReportFiledOn = newestYearEnd.AddDays(45),
                    AnnualReportPeriodEnds = [newestYearEnd, newestYearEnd.AddYears(-1)],
                }
            );

        await harness.BuildScraper(dbContext).ScrapeDocuments();

        EquityIssuer persisted = await dbContext
            .Set<EquityIssuer>()
            .AsNoTracking()
            .SingleAsync(c => c.Id == company.Id);
        persisted.FiscalYearEndMonth.Should().Be(12);
        persisted.FiscalYearEndDay.Should().Be(31);
        persisted.FiscalYearEndMonthChangedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task ScrapeDocuments_UnclassifiedFilerWithArchives_ReadsTheArchivedElectionOnce()
    {
        // An N-54A filed long ago can sit on an archived page. A filer SEC never gave an
        // industry code, whose recent list shows no election, has its whole history read
        // once; the stored read date stops the walk on later cycles.
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        EquityIssuer company = SeedCompany(dbContext, ticker: "BDCX", cik: "0000777001");
        harness
            .SecEdgarClient.GetCompanyMetadata("0000777001")
            .Returns(
                new CompanyMetadata
                {
                    Sic = "",
                    StateOfIncorporation = "MD",
                    BusinessStateOrCountry = "NY",
                    PeriodicReportFileNumber = "001-35000",
                    HasArchivedFilings = true,
                }
            );
        harness
            .SecEdgarClient.GetCompanyFilings("0000777001")
            .Returns([
                new FilingData { Form = "10-Q", FilingDate = new DateOnly(2026, 8, 1) },
                new FilingData { Form = "N-54A", FilingDate = new DateOnly(2004, 2, 3) },
            ]);

        await harness.BuildScraper(dbContext).ScrapeDocuments();
        var stamp = await dbContext.Set<CompanyFilingSyncState>().SingleAsync();
        stamp.LastSyncedAt = DateTime.UtcNow.AddHours(-25);
        await dbContext.SaveChangesAsync();
        await harness.BuildScraper(dbContext).ScrapeDocuments();

        EquityIssuer persisted = await dbContext
            .Set<EquityIssuer>()
            .SingleAsync(c => c.Id == company.Id);
        persisted.BdcElectionFiledOn.Should().Be(new DateOnly(2004, 2, 3));
        persisted.BdcHistoryReadOn.Should().NotBeNull();
        persisted.StateOfIncorporation.Should().Be("MD");
        persisted.BusinessStateOrCountry.Should().Be("NY");
        persisted.PeriodicReportFileNumber.Should().Be("001-35000");
        persisted.SecRegistrantProfileReadOn.Should().Be(DateOnly.FromDateTime(DateTime.UtcNow));
        await harness.SecEdgarClient.Received(2).GetCompanyMetadata("0000777001");
        await harness.SecEdgarClient.Received(1).GetCompanyFilings("0000777001");
    }

    [Fact]
    public async Task ScrapeDocuments_CompleteRecentHistory_RecordsTheReadDateOnce()
    {
        // A filer without archived pages has its whole history in the recent list; the read
        // date is recorded once so later cycles persist nothing for an unchanged header.
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        EquityIssuer company = SeedCompany(dbContext, ticker: "SMAL", cik: "0000777002");
        company.BdcHistoryReadOn = new DateOnly(2026, 1, 2);
        company.BusinessStateOrCountry = "TX";
        await dbContext.SaveChangesAsync();
        harness
            .SecEdgarClient.GetCompanyMetadata("0000777002")
            .Returns(new CompanyMetadata { BusinessStateOrCountry = "TX" });

        await harness.BuildScraper(dbContext).ScrapeDocuments();

        EquityIssuer persisted = await dbContext
            .Set<EquityIssuer>()
            .SingleAsync(c => c.Id == company.Id);
        persisted.BdcHistoryReadOn.Should().Be(new DateOnly(2026, 1, 2));
    }

    [Fact]
    public async Task ScrapeDocuments_ClassifiedFilerWithArchives_NeverWalksTheArchive()
    {
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        EquityIssuer company = SeedCompany(dbContext, ticker: "GM", cik: "0001467858");
        harness
            .SecEdgarClient.GetCompanyMetadata("0001467858")
            .Returns(
                new CompanyMetadata
                {
                    Sic = "3711",
                    BusinessStateOrCountry = "MI",
                    HasArchivedFilings = true,
                }
            );

        await harness.BuildScraper(dbContext).ScrapeDocuments();

        EquityIssuer persisted = await dbContext
            .Set<EquityIssuer>()
            .SingleAsync(c => c.Id == company.Id);
        persisted.BusinessStateOrCountry.Should().Be("MI");
        persisted.BdcHistoryReadOn.Should().BeNull();
        await harness.SecEdgarClient.DidNotReceive().GetCompanyFilings("0001467858");
    }

    [Fact]
    public async Task ScrapeDocuments_SecReportsNoFiscalYearEnd_LeavesStockUnchanged()
    {
        // The substitute returns null metadata by default and no 10-K filings
        // exist; the stock's fiscal-year columns must stay null.
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        EquityIssuer company = SeedCompany(dbContext, ticker: "ACME", cik: "0000123456");

        var result = await harness.BuildScraper(dbContext).ScrapeDocuments();

        result.CompaniesProcessed.Should().Be(1);
        result.Errors.Should().Be(0);
        EquityIssuer persisted = await dbContext
            .Set<EquityIssuer>()
            .SingleAsync(c => c.Id == company.Id);
        persisted.FiscalYearEndMonth.Should().BeNull();
        persisted.FiscalYearEndDay.Should().BeNull();
    }

    [Fact]
    public async Task ScrapeDocuments_SecReportsNoFiscalYearEnd_InfersFiscalYearEndFromTenK()
    {
        // When the SEC metadata API returns null fiscal year-end, the scraper
        // falls back to the most recent 10-K filing's period-end date.
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        EquityIssuer company = SeedCompany(dbContext, ticker: "BY", cik: "0001712762");

        SeedDocument(dbContext, company, DocumentType.TenK, new DateOnly(2024, 12, 31));
        SeedDocument(dbContext, company, DocumentType.TenK, new DateOnly(2023, 12, 31));
        SeedDocument(dbContext, company, DocumentType.TenQ, new DateOnly(2024, 9, 30));

        await harness.BuildScraper(dbContext).ScrapeDocuments();

        EquityIssuer persisted = await dbContext
            .Set<EquityIssuer>()
            .SingleAsync(c => c.Id == company.Id);
        persisted.FiscalYearEndMonth.Should().Be(12);
        persisted.FiscalYearEndDay.Should().Be(31);
    }

    [Fact]
    public async Task ScrapeDocuments_SecReportsNoFiscalYearEnd_InfersFiscalYearEndFromTwentyF()
    {
        // Foreign filers have no 10-K filings — the scraper falls back to the
        // most recent 20-F report date from the cached SEC submissions JSON.
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        EquityIssuer company = SeedCompany(dbContext, ticker: "BABA", cik: "0001577552");

        harness
            .SecEdgarClient.GetMostRecentReportDate("0001577552", "20-F")
            .Returns(new DateOnly(2024, 3, 31));

        await harness.BuildScraper(dbContext).ScrapeDocuments();

        EquityIssuer persisted = await dbContext
            .Set<EquityIssuer>()
            .SingleAsync(c => c.Id == company.Id);
        persisted.FiscalYearEndMonth.Should().Be(3);
        persisted.FiscalYearEndDay.Should().Be(31);
    }

    [Fact]
    public async Task ScrapeDocuments_SecReportsNoFiscalYearEnd_InfersFiscalYearEndFromFortyF()
    {
        // Canadian cross-listed companies file 40-F instead of 20-F. The scraper
        // tries 20-F first, then falls back to 40-F.
        var harness = new Harness();
        await using var dbContext = harness.CreateDbContext();
        EquityIssuer company = SeedCompany(dbContext, ticker: "CNQ", cik: "0001193125");

        harness
            .SecEdgarClient.GetMostRecentReportDate("0001193125", "20-F")
            .Returns((DateOnly?)null);
        harness
            .SecEdgarClient.GetMostRecentReportDate("0001193125", "40-F")
            .Returns(new DateOnly(2024, 12, 31));

        await harness.BuildScraper(dbContext).ScrapeDocuments();

        EquityIssuer persisted = await dbContext
            .Set<EquityIssuer>()
            .SingleAsync(c => c.Id == company.Id);
        persisted.FiscalYearEndMonth.Should().Be(12);
        persisted.FiscalYearEndDay.Should().Be(31);

        await harness.SecEdgarClient.Received(1).GetMostRecentReportDate("0001193125", "20-F");
    }

    // ── helpers ──

    private static FilingData BuildFiling(string cik, string accession, string form) =>
        new()
        {
            Cik = cik,
            AccessionNumber = accession,
            FilingDate = FilingDateAlpha,
            ReportDate = ReportDateAlpha,
            Form = form,
            PrimaryDocument = $"{accession}.htm",
            DocumentUrl = $"https://sec.gov/{accession}.htm",
        };

    private static FilingData Recent(FilingData filing)
    {
        filing.FilingDate = DateOnly.FromDateTime(DateTime.UtcNow);
        return filing;
    }

    private static EquityIssuer SeedCompany(
        EquiblesFinancialDbContext dbContext,
        string ticker,
        string cik
    )
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: $"{ticker} Inc",
            Cik: cik
        );
        dbContext.Set<EquityIssuer>().Add(stock);
        dbContext.SaveChanges();
        return stock;
    }

    private static void SeedDocument(
        EquiblesFinancialDbContext dbContext,
        EquityIssuer company,
        DocumentType documentType,
        DateOnly reportingForDate
    )
    {
        dbContext
            .Set<Document>()
            .Add(
                new Document
                {
                    EquityIssuerId = company.Id,
                    DocumentType = documentType,
                    ReportingDate = reportingForDate,
                    ReportingForDate = reportingForDate,
                    ContentId = Guid.NewGuid(),
                }
            );
        dbContext.SaveChanges();
    }

    private sealed class Harness
    {
        public ICompanySyncService CompanySync { get; } = Substitute.For<ICompanySyncService>();
        public ISecEdgarClient SecEdgarClient { get; } = Substitute.For<ISecEdgarClient>();
        public ISecDocumentHtmlNormalizer Normalizer { get; } =
            Substitute.For<ISecDocumentHtmlNormalizer>();
        public ISecDocumentHtmlToMarkdownConverter Converter { get; } =
            Substitute.For<ISecDocumentHtmlToMarkdownConverter>();
        public IDocumentPersistenceService Persistence { get; } =
            Substitute.For<IDocumentPersistenceService>();
        public IPdfTextExtractor PdfTextExtractor { get; } = Substitute.For<IPdfTextExtractor>();
        public IServiceScopeFactory ScopeFactory { get; private set; }
        public IFilingDiscoveryService Discovery { get; } =
            Substitute.For<IFilingDiscoveryService>();
        public List<IFilingProcessor> FilingProcessors { get; set; } = [];

        public Harness()
        {
            DocumentScraper.ResetCompanySyncThrottleForTests();
            Discovery
                .DiscoverCompaniesWithNewFilings(default, default)
                .ReturnsForAnyArgs(new List<EquityIssuer>());
            Discovery
                .DiscoverCompaniesFromRecentFeed(default, default)
                .ReturnsForAnyArgs(new List<EquityIssuer>());
        }

        public EquiblesFinancialDbContext CreateDbContext()
        {
            var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .EnableServiceProviderCaching(false)
                .Options;
            var modules = new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new DocumentOnlyModuleConfiguration(),
                new MediaModuleConfiguration(),
            };
            var dbContext = new EquiblesFinancialDbContext(options, modules);
            dbContext.Database.EnsureCreated();
            return dbContext;
        }

        public DocumentScraper BuildScraper(
            EquiblesFinancialDbContext dbContext,
            DocumentScraperOptions options = null,
            WorkerOptions workerOptions = null,
            IHostApplicationLifetime hostLifetime = null
        )
        {
            // Wire a real ServiceCollection so DocumentScraper's per-call CreateAsyncScope
            // resolves the same substitute references we configure on `Harness`. Repository
            // and DbContext are scoped to keep EF Core change-tracking semantics intact.
            var services = new ServiceCollection();
            // Register the EF in-memory context as a singleton INSTANCE so MS.DI doesn't
            // dispose it when each per-call scope ends — DocumentScraper creates many
            // short-lived scopes inside one ScrapeDocuments run, and a scoped factory
            // registration would invalidate the context after the first scope.
            services.AddSingleton(dbContext);
            services.AddScoped<EquityIssuerRepository>();
            services.AddScoped<DocumentRepository>();
            services.AddScoped<CompanyFilingSyncStateRepository>();
            // DocumentScraper now resolves CommonStockManager per scope to
            // persist the SEC-sourced fiscal year-end. IBus is an
            // unrelated CommonStockManager ctor dep (SetCusip outbox event);
            // substituted because fiscal-year detection never publishes.
            services.AddSingleton(Substitute.For<IBus>());
            services.AddScoped<EquityIdentityManager>();
            services.AddScoped<SecRegistrantProfileReader>();
            services.AddSingleton(SecEdgarClient);
            services.AddSingleton(Normalizer);
            services.AddSingleton(Converter);
            services.AddSingleton(PdfTextExtractor);
            services.AddSingleton(Persistence);
            // DocumentScraper resolves the XBRL capture service per scope. These tests
            // exercise the default markdown-persistence flow, so capture stays disabled
            // (default options) and resolves to NotChecked without reading the submission.
            services.AddLogging();
            services.AddSingleton<IOptions<XbrlCaptureOptions>>(
                Options.Create(new XbrlCaptureOptions())
            );
            services.AddScoped<XbrlEnvelopeCaptureService>();
            // The as-filed HTML stitcher is resolved per scope only for 8-K filings; these tests
            // exercise non-8-K forms, but register it (with default options) so an 8-K test added
            // later resolves it instead of throwing.
            services.AddSingleton<IOptions<AsFiledHtmlCaptureOptions>>(
                Options.Create(new AsFiledHtmlCaptureOptions())
            );
            services.AddScoped<AsFiledHtmlCaptureService>();

            var provider = services.BuildServiceProvider();
            ScopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

            var errorReporter = new ErrorReporter(
                ScopeFactory,
                Substitute.For<ILogger<ErrorReporter>>()
            );

            return new DocumentScraper(
                ScopeFactory,
                CompanySync,
                Discovery,
                FilingProcessors,
                Options.Create(
                    options
                        ?? new DocumentScraperOptions
                        {
                            DocumentTypesToSync = [],
                        }
                ),
                Options.Create(workerOptions ?? new WorkerOptions()),
                Substitute.For<ILogger<DocumentScraper>>(),
                errorReporter,
                hostLifetime
            );
        }
    }
}

// The directory sync throttle is one static stamp that every scraper run in the process writes, so
// the class asserting on it runs apart from the other test classes.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CompanySyncThrottleCollection
{
    public const string Name = "Company sync throttle";
}

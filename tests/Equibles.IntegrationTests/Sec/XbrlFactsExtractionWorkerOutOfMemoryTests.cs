using System.Reflection;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.HostedService.Configuration;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class XbrlFactsExtractionWorkerOutOfMemoryTests : ParadeDbMcpTestBase
{
    public XbrlFactsExtractionWorkerOutOfMemoryTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task DrainDocuments_OutOfMemory_KeepsPreClaimedAttemptAndLeavesTheRestUntouched()
    {
        var first = await SeedCapturedFiling(
            "OOM1",
            "0000000001-26-000001",
            new DateOnly(2026, 6, 2)
        );
        var second = await SeedCapturedFiling(
            "OOM2",
            "0000000002-26-000002",
            new DateOnly(2026, 6, 1)
        );

        var act = () => Drain(ThrowingFileManager(new OutOfMemoryException()));

        await act.Should().ThrowAsync<OutOfMemoryException>();
        await DbContext.Entry(first).ReloadAsync();
        await DbContext.Entry(second).ReloadAsync();
        first.XbrlFactsAttempts.Should().Be(1, "TryClaim already counted the interrupted read");
        second.XbrlFactsAttempts.Should().Be(0, "the rest of the batch must stay untouched");
    }

    [Fact]
    public async Task DrainDocuments_EfWrappedOutOfMemory_KeepsPreClaimedAttemptAndLeavesTheRestUntouched()
    {
        var first = await SeedCapturedFiling(
            "WRAP1",
            "0000000003-26-000003",
            new DateOnly(2026, 6, 2)
        );
        var second = await SeedCapturedFiling(
            "WRAP2",
            "0000000004-26-000004",
            new DateOnly(2026, 6, 1)
        );

        var act = () =>
            Drain(
                ThrowingFileManager(
                    new InvalidOperationException(
                        "An error occurred while iterating over the results of a query.",
                        new OutOfMemoryException()
                    )
                )
            );

        await act.Should().ThrowAsync<InvalidOperationException>();
        await DbContext.Entry(first).ReloadAsync();
        await DbContext.Entry(second).ReloadAsync();
        first.XbrlFactsAttempts.Should().Be(1);
        second.XbrlFactsAttempts.Should().Be(0);
    }

    private async Task Drain(IFileManager fileManager)
    {
        var extraction = new XbrlFactExtractionService(
            ServiceScopeSubstitute.Create((typeof(EquiblesFinancialDbContext), DbContext)),
            new InlineXbrlParser(),
            new StandaloneXbrlParser(),
            fileManager,
            NullLogger<XbrlFactExtractionService>(),
            trackingContext: DbContext
        );
        var scopes = ServiceScopeSubstitute.Create(
            (typeof(EquiblesFinancialDbContext), DbContext),
            (typeof(DocumentRepository), new DocumentRepository(DbContext)),
            (typeof(XbrlFactExtractionService), extraction)
        );
        var worker = new XbrlFactsExtractionWorker(
            NullLogger<XbrlFactsExtractionWorker>(),
            scopes,
            new ErrorReporter(scopes, NullLogger<ErrorReporter>()),
            Options.Create(new XbrlFactsExtractionOptions { BatchSize = 10 })
        );
        await (Task)
            typeof(XbrlFactsExtractionWorker)
                .GetMethod("DrainDocuments", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(worker, [CancellationToken.None])!;
    }

    private static IFileManager ThrowingFileManager(Exception exception)
    {
        var fileManager = Substitute.For<IFileManager>();
        fileManager.GetContent(Arg.Any<File>()).Returns(_ => Task.FromException<byte[]>(exception));
        fileManager.OpenRead(Arg.Any<File>()).Returns(_ => Task.FromException<Stream>(exception));
        return fileManager;
    }

    private async Task<Document> SeedCapturedFiling(
        string ticker,
        string accession,
        DateOnly reportingDate
    )
    {
        EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: ticker,
            Cik: accession.Replace("-", "")[..10]
        );
        var document = new Document
        {
            EquityIssuerId = issuer.Id,
            Content = new File
            {
                Name = "filing",
                Extension = "txt",
                ContentType = "text/plain",
            },
            DocumentType = DocumentType.TenK,
            ReportingDate = reportingDate,
            ReportingForDate = reportingDate,
            AccessionNumber = accession,
            XbrlStatus = XbrlCaptureStatus.Captured,
            XbrlType = XbrlType.InlineIxbrl,
            XbrlContent = new File
            {
                Name = "xbrl-envelope",
                Extension = "gz",
                ContentType = "application/gzip",
            },
            XbrlFactsVersion = 0,
            XbrlFactsAttempts = 0,
        };
        DbContext.Set<EquityIssuer>().Add(issuer);
        DbContext.Add(document);
        await DbContext.SaveChangesAsync();
        return document;
    }
}

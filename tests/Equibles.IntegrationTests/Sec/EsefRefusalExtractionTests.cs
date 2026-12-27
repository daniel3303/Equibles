using System.Reflection;
using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Errors.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.HostedService.Configuration;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>How the sweep treats a European report its parser refuses, against one whose reading merely failed.</summary>
[Collection(ParadeDbCollection.Name)]
public class EsefRefusalExtractionTests : ParadeDbMcpTestBase
{
    private const string Lei = "549300JUGBT2EH17X827";
    private const string Issuer = "https://issuer.example";
    private const string CaseOnly =
        $"xmlns:ref=\"http://www.xbrl.org/2006/ref\" xmlns:REF=\"{Issuer}\"";
    private const string NeverDeclared = "xmlns:other=\"https://issuer.example\"";

    public EsefRefusalExtractionTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task Sweep_RefusedReport_LogsOneErrorAndIsNotReadAgain()
    {
        var document = await Seed(NeverDeclared);

        await Sweep(Files());
        await Sweep(Files());

        var error = (await Errors()).Should().ContainSingle().Which;
        error.RequestSummary.Should().Contain(document.Id.ToString());
        var saved = await Stored(document);
        saved.XbrlFactsAttempts.Should().Be(Document.MaxXbrlFactsAttempts);
        saved.XbrlFactsAttemptVersion.Should().Be(XbrlFactExtractionService.CurrentVersion);
        saved.XbrlFactsVersion.Should().Be(0);
    }

    // An earlier version took ref and REF for one prefix and left such a report without tries.
    [Fact]
    public async Task Sweep_ReportAnEarlierVersionRefused_IsReadOnceThisVersionRuns()
    {
        var document = await Seed(CaseOnly);
        document.XbrlFactsVersion = 8;
        document.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
        document.XbrlFactsAttemptVersion = XbrlFactExtractionService.CurrentVersion - 1;
        await DbContext.SaveChangesAsync();

        await Sweep(Files());

        (await Errors()).Should().BeEmpty();
        var saved = await Stored(document);
        saved.XbrlFactsVersion.Should().Be(XbrlFactExtractionService.CurrentVersion);
        saved.XbrlFactsAttempts.Should().Be(0);
        await using var reader = Fixture.CreateDbContext();
        var facts = await reader
            .Set<FinancialFact>()
            .Include(fact => fact.FinancialConcept)
            .Where(fact => fact.DocumentId == document.Id)
            .ToListAsync();
        facts.Should().HaveCount(3);
        facts.Should().OnlyContain(fact => fact.Decimals == -3);
        var own = facts
            .Should()
            .ContainSingle(fact => fact.FinancialConcept.Taxonomy == FactTaxonomy.Custom)
            .Which;
        own.FinancialConcept.Tag.Should().Be("ref:NetRevenue");
        own.Value.Should().Be(3_759_000m);
    }

    [Fact]
    public async Task Sweep_ReportStillRefusedByANewerVersion_LogsOneMoreErrorOnly()
    {
        var document = await Seed(NeverDeclared);
        document.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
        document.XbrlFactsVersion = 8;
        document.XbrlFactsAttemptVersion = XbrlFactExtractionService.CurrentVersion - 1;
        await DbContext.SaveChangesAsync();

        await Sweep(Files());
        await Sweep(Files());

        (await Errors()).Should().ContainSingle();
        (await Stored(document))
            .XbrlFactsAttemptVersion.Should()
            .Be(XbrlFactExtractionService.CurrentVersion);
    }

    [Fact]
    public async Task Sweep_FailureThatPasses_IsRetried()
    {
        var document = await Seed("xmlns:REF=\"https://issuer.example\"");
        var files = Substitute.For<IFileManager>();
        var reads = 0;
        files
            .GetContent(Arg.Any<File>())
            .Returns(call =>
                ++reads == 1
                    ? throw new IOException("The store did not answer.")
                    : ((File)call[0]).FileContent.Bytes
            );

        await Sweep(files);

        reads.Should().Be(2);
        (await Errors()).Should().ContainSingle();
        (await Stored(document))
            .XbrlFactsVersion.Should()
            .Be(XbrlFactExtractionService.CurrentVersion);
    }

    // The report as a release that raised the version leaves it: read by the one before, without tries.
    [Fact]
    public async Task Sweep_ReplayedReportWhoseReadingFailsOnce_IsReadAgain()
    {
        var document = await SeedForReplay();
        var reads = 0;
        var files = Substitute.For<IFileManager>();
        files
            .GetContent(Arg.Any<File>())
            .Returns(call =>
                ++reads == 1
                    ? throw new IOException("The store did not answer.")
                    : ((File)call[0]).FileContent.Bytes
            );

        await Sweep(files);
        await Sweep(files);

        reads.Should().Be(2);
        (await Errors()).Should().ContainSingle();
        var saved = await Stored(document);
        saved.XbrlFactsVersion.Should().Be(XbrlFactExtractionService.CurrentVersion);
        await using var reader = Fixture.CreateDbContext();
        (await reader.Set<FinancialFact>().CountAsync(fact => fact.DocumentId == document.Id))
            .Should()
            .Be(3);
    }

    [Fact]
    public async Task Sweep_ReplayedReportWhoseReadingKeepsFailing_StopsAtTheLimit()
    {
        var document = await SeedForReplay();
        var reads = 0;
        var files = Substitute.For<IFileManager>();
        files
            .GetContent(Arg.Any<File>())
            .Returns<byte[]>(_ =>
            {
                reads++;
                throw new IOException("The store did not answer.");
            });

        await Sweep(files);
        await Sweep(files);

        reads.Should().Be(Document.MaxXbrlFactsAttempts);
        (await Stored(document)).XbrlFactsAttempts.Should().Be(Document.MaxXbrlFactsAttempts);
    }

    private async Task<Document> SeedForReplay()
    {
        var document = await Seed(CaseOnly);
        document.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion - 1;
        document.XbrlFactsAttemptVersion = XbrlFactExtractionService.CurrentVersion - 1;
        document.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
        await DbContext.SaveChangesAsync();
        return document;
    }

    private static IFileManager Files()
    {
        var files = Substitute.For<IFileManager>();
        files.GetContent(Arg.Any<File>()).Returns(call => ((File)call[0]).FileContent.Bytes);
        return files;
    }

    private async Task<List<Error>> Errors()
    {
        await using var reader = Fixture.CreateDbContext();
        return await reader.Set<Error>().ToListAsync();
    }

    private async Task<Document> Stored(Document document)
    {
        await using var reader = Fixture.CreateDbContext();
        return await reader.Set<Document>().SingleAsync(row => row.Id == document.Id);
    }

    private async Task Sweep(IFileManager files)
    {
        await using var context = Fixture.CreateDbContext();
        await using var errors = Fixture.CreateDbContext();
        // The extraction writes through contexts of its own, as in production: it holds the document's row while it
        // works, so the sweep's unsaved attempt stamp must not be flushed with the facts.
        await using var writes = Fixture.CreateDbContext();
        var data = ServiceScopeSubstitute.Create(
            (typeof(EquiblesFinancialDbContext), writes),
            (typeof(FinancialConceptRepository), new FinancialConceptRepository(writes)),
            (typeof(EquityListingRepository), new EquityListingRepository(writes))
        );
        var service = new XbrlFactExtractionService(
            data,
            new InlineXbrlParser(),
            new StandaloneXbrlParser(),
            files,
            NullLogger<XbrlFactExtractionService>(),
            trackingContext: context
        );
        var scopes = ServiceScopeSubstitute.Create(
            (typeof(EquiblesFinancialDbContext), context),
            (typeof(DocumentRepository), new DocumentRepository(context)),
            (typeof(XbrlFactExtractionService), service),
            (
                typeof(BalanceSheetRefusalGate),
                new BalanceSheetRefusalGate(data, NullLogger<BalanceSheetRefusalGate>())
            )
        );
        var reporter = new ErrorReporter(
            ServiceScopeSubstitute.Create(
                (typeof(ErrorManager), new ErrorManager(new ErrorRepository(errors)))
            ),
            NullLogger<ErrorReporter>()
        );
        // One document a batch, so a sweep reads a report again for as long as it stays due.
        var worker = new XbrlFactsExtractionWorker(
            NullLogger<XbrlFactsExtractionWorker>(),
            scopes,
            reporter,
            Options.Create(new XbrlFactsExtractionOptions { BatchSize = 1 })
        );
        await (Task)
            typeof(XbrlFactsExtractionWorker)
                .GetMethod("DoWork", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(worker, [CancellationToken.None])!;
    }

    private async Task<Document> Seed(string declarations)
    {
        var html = $"""
            <html xmlns="http://www.w3.org/1999/xhtml"
              xmlns:ix="http://www.xbrl.org/2013/inlineXBRL"
              xmlns:xbrli="http://www.xbrl.org/2003/instance"
              xmlns:ifrs-full="http://xbrl.ifrs.org/taxonomy/2025/ifrs-full"
              xmlns:iso4217="http://www.xbrl.org/2003/iso4217" {declarations}>
            <head><title>Annual report</title></head><body>
            <ix:header><ix:resources>
              <xbrli:context id="year"><xbrli:entity><xbrli:identifier scheme="http://standards.iso.org/iso/17442">{Lei}</xbrli:identifier></xbrli:entity>
                <xbrli:period><xbrli:startDate>2025-01-01</xbrli:startDate><xbrli:endDate>2025-12-31</xbrli:endDate></xbrli:period></xbrli:context>
              <xbrli:context id="point"><xbrli:entity><xbrli:identifier scheme="http://standards.iso.org/iso/17442">{Lei}</xbrli:identifier></xbrli:entity>
                <xbrli:period><xbrli:instant>2025-12-31</xbrli:instant></xbrli:period></xbrli:context>
              <xbrli:unit id="eur"><xbrli:measure>iso4217:EUR</xbrli:measure></xbrli:unit>
            </ix:resources></ix:header>
            <div><ix:nonFraction name="ifrs-full:ProfitLoss" contextRef="year" unitRef="eur" decimals="-3" scale="3">160</ix:nonFraction>
            <ix:nonFraction name="REF:NetRevenue" contextRef="year" unitRef="eur" decimals="-3" scale="3">3759</ix:nonFraction>
            <ix:nonFraction name="ifrs-full:Assets" contextRef="point" unitRef="eur" decimals="-3" scale="3">3779</ix:nonFraction></div>
            </body></html>
            """;
        var envelope = GzipCompressor.Compress(Encoding.UTF8.GetBytes(html));
        var document = new Document
        {
            Issuer = new EquityIssuer
            {
                Name = "Dutch issuer",
                LegalEntityIdentifier = Lei,
                FiscalYearEndMonth = 12,
                FiscalYearEndDay = 31,
            },
            Content = Blob("report", "txt", [0x20]),
            XbrlContent = Blob("envelope", "gz", envelope),
            XbrlUncompressedSize = html.Length,
            XbrlStatus = XbrlCaptureStatus.Captured,
            XbrlType = XbrlType.InlineIxbrl,
            DocumentType = DocumentType.EsefAnnualReport,
            ReportingForDate = new(2025, 12, 31),
            ReportingDate = new(2026, 3, 1),
            AccessionNumber = $"{Lei}-20251231-NL",
        };
        DbContext.Add(document);
        await DbContext.SaveChangesAsync();
        return document;
    }

    private static File Blob(string name, string extension, byte[] bytes) =>
        new()
        {
            Name = name,
            Extension = extension,
            ContentType = "application/octet-stream",
            Size = bytes.Length,
            FileContent = new() { Bytes = bytes },
        };
}

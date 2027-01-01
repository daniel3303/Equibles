using System.IO.Compression;
using System.Net;
using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class XbrlDocumentSetRecapturePostgresTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string Cik = "1061574";
    private const string PdfName = "report.PDF";
    private const string PdfBody = "<PDF>\nbegin 644 report.PDF\nM02<IX:ABC\n`\nend\n</PDF>";
    private readonly ISecEdgarClient _edgar = Substitute.For<ISecEdgarClient>();
    private FileManager _files;
    private XbrlDocumentSetRecaptureService _service;
    private EquityIssuer _issuer;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        _files = FileManagerTestFactory.Create(new FileRepository(DbContext));
        _service = new XbrlDocumentSetRecaptureService(
            new DocumentRepository(DbContext),
            new FinancialFactRepository(DbContext),
            _edgar,
            _files,
            NullLogger<XbrlDocumentSetRecaptureService>()
        );
        _issuer = new EquityIssuer { Name = "Replay issuer", Cik = Cik };
    }

    [Fact]
    public async Task Recapture_ParkedPdfWithoutXbrl_ReplaysItOnceAndLeavesOtherParkedRowsAlone()
    {
        var pdf = await Seed(1, PdfName);
        var jpg = await Seed(2, "slide.jpg");
        var exhausted = await Seed(
            3,
            "exhausted.pdf",
            attempts: XbrlDocumentSetRecaptureService.WrappedMisreadAttemptCeiling
        );
        var archived = await Seed(4, "archive.pdf");
        DbContext.Add(
            new SecArchiveDocument
            {
                Document = archived,
                AccessionNumber = archived.AccessionNumber,
                FilingDate = archived.ReportingDate,
                Form = "6-K",
                FilerCik = Cik,
            }
        );
        await DbContext.SaveChangesAsync();
        var pdfFileId = pdf.XbrlContentId;
        Read(pdf).Returns(Submission(Block(PdfName, PdfBody, "6-K")));

        var result = await _service.Recapture(batchSize: 10);

        result.Processed.Should().Be(1);
        result.Absent.Should().Be(1);
        pdf.XbrlStatus.Should().Be(XbrlCaptureStatus.NotPresent);
        pdf.XbrlType.Should().BeNull();
        pdf.XbrlContentId.Should().BeNull();
        (await DbContext.Set<File>().AnyAsync(f => f.Id == pdfFileId)).Should().BeFalse();
        jpg.XbrlStatus.Should().Be(XbrlCaptureStatus.Captured);
        exhausted.XbrlStatus.Should().Be(XbrlCaptureStatus.Captured);
        archived.XbrlStatus.Should().Be(XbrlCaptureStatus.Captured);
        (await _service.Recapture(batchSize: 10)).Processed.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recapture_CaptureWithStoredCoverEvidence_WithdrawsItWithTheOldCapture(
        bool replaced
    )
    {
        var document = await Seed(1, PdfName);
        await using (var context = Fixture.CreateDbContext())
            await new CoverEvidenceWriter(context).Write(
                document,
                new InlineXbrlParser().ParseEnvelope(
                    Encoding.UTF8.GetString(
                        GzipCompressor.Decompress(
                            System.IO.File.ReadAllBytes(
                                Path.Combine(
                                    "TestAssets",
                                    "Sec",
                                    "AttachedRights",
                                    "regis-8k-2026-12-07.htm.gz"
                                )
                            )
                        )
                    )
                ),
                CancellationToken.None
            );
        (await DbContext.Set<IssuerCoverEvidence>().CountAsync()).Should().Be(1);
        var markup = Block("form.htm", "<html><ix:nonNumeric>Cover</ix:nonNumeric></html>", "6-K");
        Read(document)
            .Returns(Submission((replaced ? markup : "") + Block(PdfName, PdfBody, "EX-99.1")));

        await _service.Recapture(batchSize: 10);

        document
            .XbrlStatus.Should()
            .Be(replaced ? XbrlCaptureStatus.Captured : XbrlCaptureStatus.NotPresent);
        await using var reader = Fixture.CreateDbContext();
        (await reader.Set<IssuerCoverEvidence>().CountAsync()).Should().Be(0);
        (await reader.Set<IssuerCoverRegistration>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Recapture_ParkedPdfBesideTaggedMarkup_StoresTheRealPrimaryAndFullSet()
    {
        var document = await Seed(1, PdfName);
        var previous = document.XbrlContentId;
        const string cover = "<html><ix:nonNumeric>Cover</ix:nonNumeric></html>";
        const string exhibit = "<html><ix:nonFraction>1</ix:nonFraction></html>";
        Read(document)
            .Returns(
                Submission(
                    Block("form.txt", cover, "6-K")
                        + Block(PdfName, PdfBody, "EX-99.1")
                        + Block("statements.htm", exhibit, "EX-99.2")
                )
            );

        var result = await _service.Recapture(batchSize: 10);

        result.Grown.Should().Be(1);
        document.XbrlContentId.Should().NotBe(previous!.Value);
        document.XbrlContent.Name.Should().Be("form.txt");
        document.XbrlFactsVersion.Should().Be(0);
        document.XbrlFactsAttempts.Should().Be(0);
        var stored = await _files.GetContent(document.XbrlContent);
        await using var gzip = new GZipStream(new MemoryStream(stored), CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        (await reader.ReadToEndAsync()).Should().Be(cover + "\n" + exhibit);
        (await _service.Recapture(batchSize: 10)).Processed.Should().Be(0);
    }

    // The recapture loads the filing and then waits for EDGAR. A reader that takes an attempt at the old capture or
    // finishes it meanwhile must not leave its count or its version on the new one, which nobody has read.
    [Theory]
    [InlineData(0, 1)]
    [InlineData(XbrlFactExtractionService.CurrentVersion, 0)]
    public async Task Recapture_OldCaptureReadWhileTheNewOneIsFetched_StartsTheNewOneAfresh(
        int version,
        int attempts
    )
    {
        var document = await Seed(1, PdfName);
        var previous = document.XbrlContentId;
        document.XbrlFactsVersion = 0;
        document.XbrlFactsAttempts = 0;
        await DbContext.SaveChangesAsync();
        Read(document)
            .Returns(async _ =>
            {
                await using var reader = Fixture.CreateDbContext();
                await reader
                    .Set<Document>()
                    .Where(d => d.Id == document.Id)
                    .ExecuteUpdateAsync(set =>
                        set.SetProperty(d => d.XbrlFactsVersion, version)
                            .SetProperty(d => d.XbrlFactsAttempts, attempts)
                    );
                return Submission(
                    Block("form.htm", "<html><ix:nonNumeric>Cover</ix:nonNumeric></html>", "6-K")
                );
            });

        await _service.Recapture(batchSize: 10);

        await using var verify = Fixture.CreateDbContext();
        var stored = await verify.Set<Document>().SingleAsync(d => d.Id == document.Id);
        stored.XbrlContentId.Should().NotBeNull();
        (stored.XbrlContentId == previous).Should().BeFalse();
        (stored.XbrlFactsVersion, stored.XbrlFactsAttempts).Should().Be((0, 0));
    }

    [Fact]
    public async Task Recapture_ParkedPdfNamedWithLegitimateMarkup_KeepsTheUnchangedCapture()
    {
        const string markup = "<html><ix:nonNumeric>Cover</ix:nonNumeric></html>";
        var document = await Seed(1, PdfName, body: markup);
        var previous = document.XbrlContentId;
        Read(document).Returns(Submission(Block(PdfName, markup, "6-K")));

        (await _service.Recapture(batchSize: 10)).Unchanged.Should().Be(1);

        document.XbrlStatus.Should().Be(XbrlCaptureStatus.Captured);
        document.XbrlContentId.Should().Be(previous);
        document.XbrlFactsVersion.Should().Be(8);
        (await _service.Recapture(batchSize: 10)).Processed.Should().Be(0);
    }

    [Fact]
    public async Task Recapture_ParkedXmlInstance_ChangesTheCaptureTypeAndQueuesExtraction()
    {
        const string filename = "instance.xml";
        const string instance =
            "<XBRL>\n<xbrli:xbrl xmlns:xbrli=\"http://www.xbrl.org/2003/instance\" xmlns:ix=\"urn:issuer\"><ix:Revenue>1</ix:Revenue></xbrli:xbrl>\n</XBRL>";
        var document = await Seed(1, filename, body: instance);
        Read(document)
            .Returns(
                Submission(
                    Block("form.htm", "<html>Cover</html>", "6-K")
                        + Block(filename, instance, "EX-101.INS")
                )
            );

        (await _service.Recapture(batchSize: 10)).Grown.Should().Be(1);

        document.XbrlType.Should().Be(XbrlType.StandaloneXbrl);
        document.XbrlContent.Name.Should().Be(filename);
        document.XbrlFactsVersion.Should().Be(0);
        document.XbrlFactsAttempts.Should().Be(0);
        (await _service.Recapture(batchSize: 10)).Processed.Should().Be(0);
    }

    // The first release gave these filenames one replay, which a failed read spent.
    [Fact]
    public async Task Recapture_PdfWhoseOnlyReplayFailed_IsReadAgainAndMarkedAsCarryingNone()
    {
        var pdf = await Seed(
            1,
            PdfName,
            attempts: XbrlDocumentSetRecaptureService.MisreadAttemptCeiling + 1
        );
        Read(pdf).Returns(Submission(Block(PdfName, PdfBody, "ARS")));

        (await _service.Recapture(batchSize: 10)).Absent.Should().Be(1);

        pdf.XbrlStatus.Should().Be(XbrlCaptureStatus.NotPresent);
        pdf.XbrlContentId.Should().BeNull();
        pdf.XbrlCaptureAttempts.Should().Be(XbrlDocumentSetRecaptureService.FinishedAttempts);
        (await _service.Recapture(batchSize: 10)).Processed.Should().Be(0);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, null)]
    [InlineData(null, "<DOCUMENT>")]
    [InlineData(null, null)]
    public async Task Recapture_ParkedPdfWithFailedRead_SpendsTheLastAttempt(
        HttpStatusCode? failureStatus,
        string trailingBlock
    )
    {
        var document = await Seed(
            1,
            PdfName,
            attempts: XbrlDocumentSetRecaptureService.WrappedMisreadAttemptCeiling - 1
        );
        var previous = document.XbrlContentId;
        if (failureStatus.HasValue)
            Read(document)
                .Returns<Task<string>>(_ =>
                    throw new HttpRequestException("Filing unavailable", null, failureStatus)
                );
        else
        {
            var submission =
                trailingBlock == null
                    ? null
                    : "<SEC-DOCUMENT>\n" + Block(PdfName, PdfBody, "6-K") + trailingBlock;
            Read(document).Returns(submission);
        }

        (await _service.Recapture(batchSize: 10)).Failed.Should().Be(1);

        var stored = await DbContext.Set<Document>().SingleAsync(d => d.Id == document.Id);
        stored.XbrlStatus.Should().Be(XbrlCaptureStatus.Captured);
        stored.XbrlContentId.Should().Be(previous);
        stored
            .XbrlCaptureAttempts.Should()
            .Be(XbrlDocumentSetRecaptureService.WrappedMisreadAttemptCeiling);
        (await _service.Recapture(batchSize: 10)).Processed.Should().Be(0);
        await _edgar
            .Received(1)
            .GetDocumentContent(document.AccessionNumber, Cik, Arg.Any<CancellationToken>());
    }

    private static readonly DateTime Refused = XbrlDocumentSetRecaptureService.RefusedFrom.AddHours(
        1
    );
    private static readonly DateTime LongStored = new(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc);
    private const string WrappedInline =
        "<XBRL>\n<?xml version='1.0'?>\n<html xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\"><ix:nonFraction>1</ix:nonFraction></html>\n</XBRL>";

    [Fact]
    public async Task RefusedPending_SelectsWhatTheRefusingParserRecordedAndNothingElse()
    {
        var beforeRelease = XbrlDocumentSetRecaptureService.RefusedFrom.AddSeconds(-1);
        var fresh = await SeedAbsent(1, Refused);
        var emptiedCover = await SeedAbsent(2, LongStored, Document.MaxXbrlCaptureAttempts);
        var emptiedFirstRelease = await SeedAbsent(3, LongStored, attempts: 11);
        var emptiedSecondRelease = await SeedAbsent(4, LongStored, attempts: 13);
        var standalone = await Seed(5, "instance.xml", attempts: 0);
        standalone.XbrlType = XbrlType.StandaloneXbrl;
        standalone.CreationTime = Refused;

        await SeedAbsent(6, beforeRelease);
        await SeedAbsent(7, XbrlDocumentSetRecaptureService.RefusedUntil);
        await SeedAbsent(8, LongStored, XbrlDocumentSetRecaptureService.MisreadAttemptCeiling);
        await SeedAbsent(9, Refused, XbrlDocumentSetRecaptureService.FinishedAttempts);
        var foreign = await SeedAbsent(10, Refused);
        foreign.SourceUrl = "https://issuer.example/report.pdf";
        await DbContext.SaveChangesAsync();

        (await _service.RefusedPending().Select(d => d.Id).ToListAsync())
            .Should()
            .BeEquivalentTo(
                new[]
                {
                    fresh.Id,
                    emptiedCover.Id,
                    emptiedFirstRelease.Id,
                    emptiedSecondRelease.Id,
                    standalone.Id,
                }
            );
    }

    [Fact]
    public async Task Recapture_RefusedFilings_ReadsTheNewestFirstAndQueuesFactExtraction()
    {
        var older = await SeedAbsent(1, Refused, filed: new DateOnly(2020, 2, 3));
        var newest = await SeedAbsent(2, Refused, filed: new DateOnly(2026, 12, 21));
        var misread = await Seed(3, PdfName);
        Read(newest).Returns(Submission(Block("report.htm", WrappedInline, "10-Q")));
        Read(older).Returns(Submission(Block("report.htm", "<html>Untagged</html>", "10-Q")));
        Read(misread).Returns(Submission(Block(PdfName, PdfBody, "6-K")));

        (await _service.Recapture(batchSize: 1)).Grown.Should().Be(1);

        newest.XbrlStatus.Should().Be(XbrlCaptureStatus.Captured);
        newest.XbrlType.Should().Be(XbrlType.InlineIxbrl);
        newest.XbrlContent.Name.Should().Be("report.htm");
        newest.XbrlUncompressedSize.Should().Be(WrappedInline.Length);
        (
            await XbrlFactsExtractionWorker
                .SelectDueDocuments(
                    new DocumentRepository(DbContext),
                    DbContext.Set<FinancialFactsSyncStatus>(),
                    DbContext.Set<IssuerSecurityRegistration>(),
                    DbContext.Set<FinancialFact>()
                )
                .Select(d => d.Id)
                .ToListAsync()
        )
            .Should()
            .Contain(newest.Id);

        var rest = await _service.Recapture(batchSize: 10);

        rest.Processed.Should().Be(2);
        rest.Absent.Should().Be(2);
        older.XbrlStatus.Should().Be(XbrlCaptureStatus.NotPresent);
        (await _service.Recapture(batchSize: 10)).Processed.Should().Be(0);
    }

    [Fact]
    public async Task Recapture_RefusedFilingWithFailedReads_StopsAtItsCeiling()
    {
        var document = await SeedAbsent(1, Refused);
        Read(document)
            .Returns<Task<string>>(_ => throw new HttpRequestException("Filing unavailable"));
        var tries =
            XbrlDocumentSetRecaptureService.RefusedAttemptCeiling
            - XbrlDocumentSetRecaptureService.WrappedMisreadAttemptCeiling;

        for (var i = 0; i < tries; i++)
            (await _service.Recapture(batchSize: 10)).Failed.Should().Be(1);

        (await _service.Recapture(batchSize: 10)).Processed.Should().Be(0);
    }

    private async Task<Document> SeedAbsent(
        int number,
        DateTime stored,
        int attempts = 0,
        DateOnly? filed = null
    )
    {
        var accession = $"0001061574-26-{number:D6}";
        var document = new Document
        {
            Issuer = _issuer,
            Content = new File
            {
                Name = "filing",
                Extension = "txt",
                ContentType = "text/plain",
            },
            DocumentType = DocumentType.TenQ,
            ReportingDate = filed ?? new DateOnly(2026, 12, 21),
            AccessionNumber = accession,
            SourceUrl = $"https://www.sec.gov/Archives/edgar/data/{Cik}/{accession}.txt",
            CreationTime = stored,
            XbrlStatus = XbrlCaptureStatus.NotPresent,
            XbrlCaptureAttempts = attempts,
        };
        DbContext.Add(document);
        await DbContext.SaveChangesAsync();
        return document;
    }

    private async Task<Document> Seed(
        int number,
        string captureName,
        int attempts = XbrlDocumentSetRecaptureService.MisreadAttemptCeiling,
        string body = PdfBody
    )
    {
        var accession = $"0001061574-26-{number:D6}";
        var raw = Encoding.UTF8.GetBytes(body);
        var document = new Document
        {
            Issuer = _issuer,
            Content = new File
            {
                Name = "filing",
                Extension = "txt",
                ContentType = "text/plain",
            },
            DocumentType = DocumentType.SixK,
            ReportingDate = new DateOnly(2026, 12, 1),
            AccessionNumber = accession,
            SourceUrl = $"https://www.sec.gov/Archives/edgar/data/{Cik}/{accession}.txt",
            XbrlStatus = XbrlCaptureStatus.Captured,
            XbrlType = XbrlType.InlineIxbrl,
            XbrlContent = await _files.SaveInternalFile(
                GzipCompressor.Compress(raw),
                captureName,
                "gz",
                "application/gzip"
            ),
            XbrlUncompressedSize = raw.Length,
            XbrlCaptureAttempts = attempts,
            XbrlFactsVersion = 8,
            XbrlFactsAttempts = 2,
        };
        DbContext.Add(document);
        await DbContext.SaveChangesAsync();
        return document;
    }

    private Task<string> Read(Document document) =>
        _edgar.GetDocumentContent(document.AccessionNumber, Cik, Arg.Any<CancellationToken>());

    private static string Submission(string blocks) => $"<SEC-DOCUMENT>\n{blocks}</SEC-DOCUMENT>";

    private static string Block(string name, string body, string type) =>
        $"<DOCUMENT>\n<TYPE>{type}\n<FILENAME>{name}\n<TEXT>\n{body}\n</TEXT>\n</DOCUMENT>\n";
}

using System.IO.Compression;
using System.Net;
using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Repositories;
using Equibles.Sec.Data.Models;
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
        pdf
            .XbrlCaptureAttempts.Should()
            .Be(XbrlDocumentSetRecaptureService.WrappedMisreadAttemptCeiling);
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

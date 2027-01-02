using System.Text;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.ReportedStatements;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using NSubstitute;
using MediaFile = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class ReportedStatementOwnershipTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    [Fact]
    public async Task LegacySingleCopy_RecognizesTheStoredEntityHeadingAndReplaysLocalBundleOnce()
    {
        var files = new[] { "FilingSummary.xml", "R4.htm", "R10.htm" }.ToDictionary(
            name => name,
            name => Encoding.UTF8.GetString(GzipCompressor.Decompress(Recorded(name)))
        );
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "FIRST", Cik: "827052");
        var envelope = new MediaFile
        {
            StorageProvider = StorageProvider.FileSystem,
            RelativePath = "xbrl/cover.gz",
        };
        var bundle = new MediaFile
        {
            StorageProvider = StorageProvider.FileSystem,
            RelativePath = "xbrl/statements.gz",
        };
        var document = new Document
        {
            Issuer = issuer,
            Content = envelope,
            XbrlContent = envelope,
            ReportedStatementsContent = bundle,
            AccessionNumber = "0000827052-26-000059",
            DocumentType = DocumentType.TenQ,
            ReportingDate = new DateOnly(2026, 7, 30),
            ReportingForDate = new DateOnly(2026, 6, 30),
            ReportedStatementsStatus = XbrlCaptureStatus.Captured,
            ReportedStatementsParseVersion = Document.ReportedStatementsParserVersion,
            ReportedStatementsParseAttemptVersion = Document.ReportedStatementsParserVersion,
        };
        var legacy = RFileStatementParser.Parse(files["R10.htm"]);
        legacy
            .Payload.Rows.Where(row => row.Concept == "Assets")
            .Select(row => row.Values[0])
            .Should()
            .Equal(96_171m, 96_018m);
        DbContext.AddRange(
            document,
            new IssuerCoverStatement
            {
                Document = document,
                EquityIssuerId = issuer.Id,
                AccessionNumber = document.AccessionNumber,
                Form = document.DocumentType,
                RegistrantRole = FilingRegistrantRole.Filer,
            },
            new ReportedFinancialStatement
            {
                Document = document,
                EquityIssuerId = issuer.Id,
                AccessionNumber = document.AccessionNumber,
                Form = document.DocumentType,
                RoleUri = "balance",
                Payload = JsonConvert.SerializeObject(legacy.Payload),
            }
        );
        await DbContext.SaveChangesAsync();

        var statements = new ReportedFinancialStatementRepository(DbContext);
        var ownership = statements.GetOwnership(DbContext.Set<Document>());
        IQueryable<Document> Due() => ReportedStatementsParseWorker.DueOwnership(ownership);
        (await statements.HasTrackedOwnership(issuer.Id, CancellationToken.None)).Should().BeTrue();
        (await statements.GetAll().CountAsync()).Should().Be(0);
        (await Due().Select(row => row.Id).ToListAsync()).Should().Equal(document.Id);

        var blobs = Substitute.For<IFileManager>();
        blobs.GetContent(bundle).Returns(ReportedStatementsBundle.Pack(files).Compressed);
        var cover = Recorded("cover.htm");
        blobs.OpenRead(envelope).Returns(_ => new MemoryStream(cover, writable: false));
        var service = new ReportedStatementsParseService(statements, blobs);
        (await service.Parse(document, CancellationToken.None)).Should().Be(1);
        ReportedStatementsParseWorker.CompleteCurrentParserAttempt(document);
        await DbContext.SaveChangesAsync();

        var visible = await statements.GetAll().SingleAsync();
        visible.ReportFileName.Should().Be("R4.htm");
        visible.Payload.Should().Contain("96171").And.NotContain("96018");
        (await Due().CountAsync()).Should().Be(0);
    }

    // The 2025 revenue the page prints is not the one the filing tags, so that column has no owner. What is left of the
    // income statement says nothing of the filing's own year, and the balance sheet keeps the year the filing reports.
    [Theory]
    [InlineData(450)]
    [InlineData(451)]
    public async Task Parse_IncomeStatementWithoutItsOwnYear_LeavesTheBalanceSheetTheFilingsYear(
        int taggedComparativeRevenue
    )
    {
        var files = new Dictionary<string, string>
        {
            ["FilingSummary.xml"] = """
                <FilingSummary><MyReports>
                  <Report><MenuCategory>Statements</MenuCategory><Position>2</Position>
                    <HtmlFileName>R2.htm</HtmlFileName><ShortName>Statements of Income</ShortName></Report>
                  <Report><MenuCategory>Statements</MenuCategory><Position>4</Position>
                    <HtmlFileName>R4.htm</HtmlFileName><ShortName>Balance Sheets</ShortName></Report>
                </MyReports></FilingSummary>
                """,
            ["R2.htm"] = """
                <table class="report">
                  <tr><th class="tl" rowspan="2">Statements of Income - USD ($)</th>
                    <th class="th" colspan="2">12 Months Ended</th></tr>
                  <tr><th class="th">Dec. 31, 2025</th><th class="th">Dec. 31, 2024</th></tr>
                  <tr class="re"><td class="pl">
                    <a onclick="Show.showAR( this, 'defref_us-gaap_Revenues', window );">Revenue</a>
                  </td><td class="nump">500</td><td class="nump">450</td></tr>
                </table>
                """,
            ["R4.htm"] = """
                <table class="report">
                  <tr><th class="tl">Balance Sheets - USD ($)</th>
                    <th class="th">Dec. 31, 2025</th><th class="th">Dec. 31, 2024</th></tr>
                  <tr class="re"><td class="pl">
                    <a onclick="Show.showAR( this, 'defref_us-gaap_Assets', window );">Assets</a>
                  </td><td class="nump">900</td><td class="nump">800</td></tr>
                </table>
                """,
        };
        static string Context(string id, string period) =>
            $"""
                <xbrli:context id="{id}"><xbrli:entity>
                  <xbrli:identifier scheme="http://www.sec.gov/CIK">0000000001</xbrli:identifier>
                </xbrli:entity><xbrli:period>{period}</xbrli:period></xbrli:context>
                """;
        static string Year(int year) =>
            $"<xbrli:startDate>{year}-01-01</xbrli:startDate><xbrli:endDate>{year}-12-31</xbrli:endDate>";
        static string Fact(string tag, string context, int value) =>
            $"""<ix:nonFraction name="us-gaap:{tag}" contextRef="{context}" unitRef="usd" decimals="0">{value}</ix:nonFraction>""";
        var cover = $"""
            <html xmlns="http://www.w3.org/1999/xhtml" xmlns:ix="http://www.xbrl.org/2013/inlineXBRL"
              xmlns:xbrli="http://www.xbrl.org/2003/instance" xmlns:iso4217="http://www.xbrl.org/2003/iso4217"
              xmlns:dei="http://xbrl.sec.gov/dei/2025" xmlns:us-gaap="http://fasb.org/us-gaap/2025"><body>
            <ix:header><ix:resources>
              {Context("y2025", Year(2025))}{Context("y2024", Year(2024))}
              {Context("e2025", "<xbrli:instant>2025-12-31</xbrli:instant>")}
              {Context("e2024", "<xbrli:instant>2024-12-31</xbrli:instant>")}
              <xbrli:unit id="usd"><xbrli:measure>iso4217:USD</xbrli:measure></xbrli:unit>
            </ix:resources></ix:header>
            <ix:nonNumeric name="dei:EntityCentralIndexKey" contextRef="y2025">0000000001</ix:nonNumeric>
            {Fact("Revenues", "y2025", 510)}{Fact("Revenues", "y2024", taggedComparativeRevenue)}
            {Fact("Assets", "e2025", 900)}{Fact("Assets", "e2024", 800)}
            </body></html>
            """;
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "FIRST", Cik: "1");
        var second = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "SECOND", Cik: "2");
        MediaFile Local(string path) =>
            new() { StorageProvider = StorageProvider.FileSystem, RelativePath = path };
        var envelope = Local("xbrl/cover.gz");
        var bundle = Local("xbrl/statements.gz");
        Document Copy(Guid issuerId) =>
            new()
            {
                EquityIssuerId = issuerId,
                Content = envelope,
                XbrlContent = envelope,
                ReportedStatementsContent = bundle,
                AccessionNumber = "0000000001-26-000003",
                DocumentType = DocumentType.TenK,
                ReportingDate = new DateOnly(2026, 2, 20),
                ReportingForDate = new DateOnly(2025, 12, 31),
                ReportedStatementsStatus = XbrlCaptureStatus.Captured,
            };
        var document = Copy(issuer.Id);
        DbContext.AddRange(
            issuer,
            second,
            document,
            Copy(second.Id),
            new IssuerCoverStatement
            {
                Document = document,
                EquityIssuerId = issuer.Id,
                AccessionNumber = document.AccessionNumber,
                Form = document.DocumentType,
                RegistrantRole = FilingRegistrantRole.Filer,
            }
        );
        await DbContext.SaveChangesAsync();
        var blobs = Substitute.For<IFileManager>();
        blobs.GetContent(bundle).Returns(ReportedStatementsBundle.Pack(files).Compressed);
        var compressedCover = GzipCompressor.Compress(Encoding.UTF8.GetBytes(cover));
        blobs.OpenRead(envelope).Returns(_ => new MemoryStream(compressedCover, writable: false));
        var statements = new ReportedFinancialStatementRepository(DbContext);

        await new ReportedStatementsParseService(statements, blobs).Parse(
            document,
            CancellationToken.None
        );
        ReportedStatementsParseWorker.CompleteCurrentParserAttempt(document);
        await DbContext.SaveChangesAsync();

        var stored = await statements.GetAll().ToListAsync();
        stored
            .Select(row => (row.ReportFileName, row.FiscalYear, row.FiscalPeriod))
            .Should()
            .Equal(("R4.htm", 2025, SecFiscalPeriod.FullYear));
        // Otherwise it would answer for the 2024 report's own statement, being filed later.
        (
            await statements
                .GetPrimaryByPeriodEnd(
                    issuer.Id,
                    ReportedStatementKind.Income,
                    new DateOnly(2024, 12, 31)
                )
                .AnyAsync()
        )
            .Should()
            .BeFalse();
    }

    private static byte[] Recorded(string name) =>
        System.IO.File.ReadAllBytes(
            Path.Combine("TestAssets", "ReportedStatements", "combined", name + ".gz")
        );

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CurrentStatements_UseFilingSpecificEvidenceAndReopenOnlyWhenItsBasisChanges(
        bool secondCopy
    )
    {
        const string accession = "0000000001-26-000001";
        var firstIssuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "FIRST", Cik: "1");
        var secondIssuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "SECOND", Cik: "2");
        var local = new MediaFile
        {
            StorageProvider = StorageProvider.FileSystem,
            RelativePath = "xbrl/local.gz",
        };
        Document MakeDocument(Guid issuer, string filing) =>
            new()
            {
                EquityIssuerId = issuer,
                Content = local,
                XbrlContent = local,
                ReportedStatementsContent = local,
                AccessionNumber = filing,
                DocumentType = DocumentType.TenQ,
                ReportedStatementsStatus = XbrlCaptureStatus.Captured,
                ReportedStatementsParseVersion = Document.ReportedStatementsParserVersion,
                ReportedStatementsParseAttemptVersion = Document.ReportedStatementsParserVersion,
            };
        var shared = MakeDocument(firstIssuer.Id, accession);
        var ordinary = MakeDocument(firstIssuer.Id, "0000000001-26-000002");
        ReportedFinancialStatement Statement(Document document) =>
            new()
            {
                Document = document,
                EquityIssuerId = document.EquityIssuerId,
                AccessionNumber = document.AccessionNumber,
                Form = document.DocumentType,
                RoleUri = "balance",
                Kind = ReportedStatementKind.BalanceSheet,
                Payload = "{}",
            };
        var sharedStatement = Statement(shared);
        var ordinaryStatement = Statement(ordinary);
        ordinaryStatement.Payload = """
            {"Rows":[{},null,{"PresentationContext":null},{"PresentationContext":{}},
            {"PresentationContext":["defref_dei_LegalEntityAxis=example"]}]}
            """;
        DbContext.AddRange(firstIssuer, secondIssuer, sharedStatement, ordinaryStatement);
        await DbContext.SaveChangesAsync();

        var statements = new ReportedFinancialStatementRepository(DbContext);
        var facts = new FinancialFactRepository(DbContext);
        var ownership = statements.GetOwnership(DbContext.Set<Document>());
        IQueryable<Document> Due() => ReportedStatementsParseWorker.DueOwnership(ownership);
        Task<List<Guid>> Visible() =>
            statements.GetAll().Select(row => row.DocumentId).ToListAsync();
        (await Visible()).Should().BeEquivalentTo(new[] { shared.Id, ordinary.Id });
        (await statements.HasTrackedOwnership(firstIssuer.Id, CancellationToken.None))
            .Should()
            .BeFalse();

        if (secondCopy)
        {
            DbContext.Add(MakeDocument(secondIssuer.Id, accession));
        }
        else
        {
            DbContext.AddRange(
                new[] { "1", "2" }.Select(
                    (cik, ordinal) =>
                        new SecSubmissionParty
                        {
                            AccessionNumber = accession,
                            Cik = cik,
                            Role = SecSubmissionPartyRole.Filer,
                            BlockOrdinal = ordinal,
                            Form = "10-Q",
                            HeaderSource = accession,
                            EvidenceDigest = "digest",
                        }
                )
            );
        }
        await DbContext.SaveChangesAsync();
        (await Visible()).Should().Equal(ordinary.Id);
        (await facts.GetReportedStatements().Select(row => row.DocumentId).ToListAsync())
            .Should()
            .Equal(ordinary.Id);
        (await Due().Select(row => row.Id).ToListAsync()).Should().Contain(shared.Id);

        shared.ReportedStatementsOwnershipKey = ReportedStatementOwnership.AwaitingCover;
        // The second copy also waits for its own cover in the shared-accession case.
        if (secondCopy)
            (
                await DbContext
                    .Set<Document>()
                    .SingleAsync(row => row.EquityIssuerId == secondIssuer.Id)
            ).ReportedStatementsOwnershipKey = ReportedStatementOwnership.AwaitingCover;
        await DbContext.SaveChangesAsync();
        (await Due().ToListAsync()).Should().BeEmpty();

        var cover = new IssuerCoverStatement
        {
            DocumentId = shared.Id,
            EquityIssuerId = shared.EquityIssuerId,
            AccessionNumber = accession,
            Form = shared.DocumentType,
            RegistrantRole = FilingRegistrantRole.CoRegistrant,
            RegistrantMember = "filer:OwnMember",
        };
        DbContext.Add(cover);
        await DbContext.SaveChangesAsync();
        (await Due().Select(row => row.Id).ToListAsync()).Should().Equal(shared.Id);
        (await Visible()).Should().Equal(ordinary.Id);

        shared.ReportedStatementsOwnershipKey = await ownership
            .Where(state => state.Document.Id == shared.Id)
            .Select(state => state.Key)
            .SingleAsync();
        shared.ReportedStatementsParseAttempts = Document.MaxReportedStatementsParseAttempts;
        await DbContext.SaveChangesAsync();
        (await Due().ToListAsync()).Should().BeEmpty();
        (await Visible()).Should().Equal(ordinary.Id);

        shared.ReportedStatementsParseAttempts = 0;
        sharedStatement.OwnershipKey = shared.ReportedStatementsOwnershipKey;
        await DbContext.SaveChangesAsync();
        (await Due().ToListAsync()).Should().BeEmpty();
        (await Visible()).Should().BeEquivalentTo(new[] { shared.Id, ordinary.Id });

        sharedStatement.OwnershipKey = null;
        await DbContext.SaveChangesAsync();
        (await Visible()).Should().Equal(ordinary.Id);
        (await Due().Select(row => row.Id).ToListAsync()).Should().Equal(shared.Id);

        sharedStatement.OwnershipKey = shared.ReportedStatementsOwnershipKey;
        cover.RegistrantMember = "filer:CorrectedMember";
        await DbContext.SaveChangesAsync();
        (await Visible()).Should().Equal(ordinary.Id);
        (await Due().Select(row => row.Id).ToListAsync()).Should().Equal(shared.Id);
    }
}

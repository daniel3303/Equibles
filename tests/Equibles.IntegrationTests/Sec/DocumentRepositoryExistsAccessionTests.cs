using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class DocumentRepositoryExistsAccessionTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string Cik = "0001234567";
    private const string Accession = "0001234567-25-000001";
    private static readonly DateOnly FilingDate = new(2025, 3, 10);
    private static readonly DateOnly ReportDate = new(2025, 3, 10);

    private async Task<Document> SeedDocument(string accessionNumber)
    {
        var issuer = new EquityIssuer { Name = "Fixture Filer", Cik = Cik };
        var file = new File
        {
            Name = "doc",
            Extension = "txt",
            ContentType = "text/plain",
            Size = 1,
            FileContent = new FileContent { Bytes = [0x01] },
        };
        var document = new Document
        {
            EquityIssuerId = issuer.Id,
            Content = file,
            DocumentType = DocumentType.EightK,
            ReportingDate = FilingDate,
            ReportingForDate = ReportDate,
            AccessionNumber = accessionNumber,
        };
        DbContext.Add(issuer);
        DbContext.Add(document);
        await DbContext.SaveChangesAsync();
        return document;
    }

    [Fact]
    public async Task Exists_SameAccession_MatchesOnlyForSameIssuerRegardlessOfTypeAndDates()
    {
        var document = await SeedDocument(Accession);
        var sut = new DocumentRepository(DbContext);
        var sameIssuer = await sut.Exists(
            document.EquityIssuerId,
            DocumentType.TenK,
            FilingDate.AddDays(1),
            ReportDate.AddDays(1),
            Accession
        );
        var otherIssuer = await sut.Exists(
            Guid.NewGuid(),
            DocumentType.EightK,
            FilingDate,
            ReportDate,
            Accession
        );

        sameIssuer.Should().BeTrue();
        otherIssuer.Should().BeFalse();
    }

    [Fact]
    public async Task Exists_SameDayKeyButDifferentAccession_ReturnsFalse()
    {
        var document = await SeedDocument(Accession);
        var sut = new DocumentRepository(DbContext);

        var exists = await sut.Exists(
            document.EquityIssuerId,
            DocumentType.EightK,
            FilingDate,
            ReportDate,
            "0001234567-25-000002"
        );

        exists.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Exists_LegacyRowWithoutAccession_RequiresTypeAndBothDates(string accession)
    {
        var document = await SeedDocument(accession);
        var sut = new DocumentRepository(DbContext);
        var issuerId = document.EquityIssuerId;
        var type = document.DocumentType;

        var exact = await sut.Exists(issuerId, type, FilingDate, ReportDate, Accession);
        var differentType = await sut.Exists(
            issuerId,
            DocumentType.TenK,
            FilingDate,
            ReportDate,
            Accession
        );
        var differentFilingDate = await sut.Exists(
            issuerId,
            type,
            FilingDate.AddDays(1),
            ReportDate,
            Accession
        );
        var differentReportDate = await sut.Exists(
            issuerId,
            type,
            FilingDate,
            ReportDate.AddDays(1),
            Accession
        );

        exact.Should().BeTrue();
        differentType.Should().BeFalse();
        differentFilingDate.Should().BeFalse();
        differentReportDate.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Exists_NoAccessionSupplied_UsesFourFieldKey(string accession)
    {
        var document = await SeedDocument(Accession);
        var sut = new DocumentRepository(DbContext);

        var exists = await sut.Exists(
            document.EquityIssuerId,
            DocumentType.EightK,
            FilingDate,
            ReportDate,
            accession
        );

        exists.Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Accession)]
    public async Task ExistsLive_ArchiveDocumentMatches_ExcludesIt(string accession)
    {
        var document = await SeedDocument(Accession);
        DbContext.Add(
            new SecArchiveDocument
            {
                DocumentId = document.Id,
                AccessionNumber = Accession,
                FilerCik = Cik,
                Form = DocumentType.EightK.DisplayName,
                FilingDate = FilingDate,
            }
        );
        await DbContext.SaveChangesAsync();
        var sut = new DocumentRepository(DbContext);
        var issuerId = document.EquityIssuerId;
        var type = document.DocumentType;

        var exists = await sut.Exists(issuerId, type, FilingDate, ReportDate, accession);
        var existsLive = await sut.ExistsLive(issuerId, type, FilingDate, ReportDate, accession);

        exists.Should().BeTrue();
        existsLive.Should().BeFalse();
    }
}

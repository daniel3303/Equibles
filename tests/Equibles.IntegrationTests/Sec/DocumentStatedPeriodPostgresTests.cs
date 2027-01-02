using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// A filing that states no period stores -infinity in ReportingForDate, which no date part converts to
/// an integer; StatedReportingForDate is the column that groups by period.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class DocumentStatedPeriodPostgresTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private static readonly DateOnly Normal = new(2025, 12, 31);
    private static readonly DateOnly Future = new(2028, 6, 30);

    [Fact]
    public async Task GetRecentDocuments_NeptuneRegistrationsAndProxies_KeepTheirStatedPeriods()
    {
        var filings = await SeedDocuments(
            "NEPT",
            (DocumentType.SOneA, "0001213900-25-091935", new(2025, 9, 26), DateOnly.MinValue),
            (DocumentType.SOne, "0001628280-26-033573", new(2026, 5, 11), DateOnly.MinValue),
            (DocumentType.Def14A, null, new(2026, 3, 1), Future)
        );

        var rows = await DocumentService().GetRecentDocuments("NEPT");

        rows.Select(row => (row.Id, row.ReportingDate, row.ReportingForDate))
            .Should()
            .Equal(
                (filings[1].Id, new DateOnly(2026, 5, 11), (DateOnly?)null),
                (filings[2].Id, new DateOnly(2026, 3, 1), Future),
                (filings[0].Id, new DateOnly(2025, 9, 26), null)
            );
    }

    [Fact]
    public async Task GetRecentDocuments_FirstSeenPeriods_SortsMissingLastAndExcludesItFromDateRanges()
    {
        var firstSeen = new DocumentType(
            "StatedPeriodTestReport",
            "Test report",
            datedByFirstSeen: true
        );
        var filings = await SeedDocuments(
            "PERIOD",
            (firstSeen, null, new(2026, 3, 1), DateOnly.MinValue),
            (firstSeen, null, new(2026, 3, 1), Normal)
        );
        var service = DocumentService();
        var all = await service.GetRecentDocuments(documentType: firstSeen, includeFirstSeen: true);
        var bounded = await service.GetRecentDocuments(
            documentType: firstSeen,
            includeFirstSeen: true,
            endDate: new DateTime(2026, 1, 1)
        );

        all.Select(row => row.Id).Should().Equal(filings[1].Id, filings[0].Id);
        bounded.Select(row => row.Id).Should().Equal(filings[1].Id);
    }

    private SecDocumentService DocumentService() =>
        new(new DocumentRepository(DbContext), NullLogger<SecDocumentService>());

    [Fact]
    public async Task ReportingForDate_YearBucketOverUnstatedPeriod_Raises()
    {
        await Seed(DateOnly.MinValue, Normal, Future);

        var sql = () =>
            DbContext
                .Database.SqlQuery<int>(
                    $"""SELECT extract(year from "ReportingForDate")::int AS "Value" FROM "Document" """
                )
                .ToListAsync();
        var linq = () =>
            DbContext
                .Set<Document>()
                .GroupBy(document => document.ReportingForDate.Year)
                .Select(year => new { year.Key, Count = year.Count() })
                .ToListAsync();

        (await sql.Should().ThrowAsync<PostgresException>()).WithMessage(
            "*cannot convert infinity to integer*"
        );
        await linq.Should().ThrowAsync<PostgresException>();
    }

    [Fact]
    public async Task StatedReportingForDate_YearBucketOverUnstatedPeriod_CountsEveryRow()
    {
        await Seed(DateOnly.MinValue, Normal, Normal, Future);

        var linq = await DbContext
            .Set<Document>()
            .GroupBy(document => (int?)document.StatedReportingForDate.Value.Year)
            .Select(year => new { year.Key, Count = year.Count() })
            .ToListAsync();
        var sql = await DbContext
            .Database.SqlQuery<int?>(
                $"""SELECT extract(year from "StatedReportingForDate")::int AS "Value" FROM "Document" """
            )
            .ToListAsync();

        linq.Select(year => (year.Key, year.Count))
            .Should()
            .BeEquivalentTo([((int?)null, 1), (2025, 2), (2028, 1)]);
        sql.Should().BeEquivalentTo(new int?[] { null, 2025, 2025, 2028 });
    }

    [Fact]
    public async Task StatedReportingForDate_ReadInSql_AgreesWithTheMemberOnEveryPeriod()
    {
        await Seed(DateOnly.MinValue, DateOnly.MinValue.AddDays(1), Normal, Future);

        var rows = await DbContext
            .Set<Document>()
            .Select(document => new { document.ReportingForDate, document.StatedReportingForDate })
            .ToListAsync();

        rows.Should().HaveCount(4);
        rows.Should()
            .OnlyContain(row =>
                row.StatedReportingForDate == Document.StatedPeriod(row.ReportingForDate)
            );
        rows.Where(row => row.StatedReportingForDate == null)
            .Should()
            .ContainSingle()
            .Which.ReportingForDate.Should()
            .Be(DateOnly.MinValue);
    }

    // PostgreSQL refuses any value written to a generated column, so each save proves EF sends none.
    [Fact]
    public async Task SaveChanges_InsertAndUpdate_NeverWritesTheColumnAndItFollowsThePeriod()
    {
        var id = (await Seed(DateOnly.MinValue)).Single().Id;
        var document = await DbContext.Set<Document>().SingleAsync(row => row.Id == id);
        document.StatedReportingForDate.Should().BeNull();

        document.ReportingForDate = Normal;
        await DbContext.SaveChangesAsync();
        document.StatedReportingForDate.Should().Be(Normal);
        (await StoredPeriod(id)).Should().Be(Normal);

        document.LineCount = 7;
        await DbContext.SaveChangesAsync();
        DbContext.Update(document);
        await DbContext.SaveChangesAsync();
        (await StoredPeriod(id)).Should().Be(Normal);

        document.ReportingForDate = DateOnly.MinValue;
        await DbContext.SaveChangesAsync();
        (await StoredPeriod(id)).Should().BeNull();
    }

    private Task<DateOnly?> StoredPeriod(Guid id) =>
        DbContext
            .Set<Document>()
            .Where(document => document.Id == id)
            .Select(document => document.StatedReportingForDate)
            .SingleAsync();

    private Task<Document[]> Seed(params DateOnly[] periods) =>
        SeedDocuments(
            "PERIOD",
            periods
                .Select(period =>
                    (DocumentType.Def14A, (string)null, new DateOnly(2026, 3, 1), period)
                )
                .ToArray()
        );

    private async Task<Document[]> SeedDocuments(
        string ticker,
        params (DocumentType Type, string Accession, DateOnly Filed, DateOnly Period)[] filings
    )
    {
        EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: ticker == "NEPT" ? "Neptune Insurance Holdings Inc." : "Period issuer",
            Cik: ticker == "NEPT" ? "0002067129" : "0000004862"
        );
        var documents = filings
            .Select(filing => new Document
            {
                Issuer = issuer,
                Content = new File
                {
                    Name = "filing",
                    Extension = "txt",
                    ContentType = "text/plain",
                },
                DocumentType = filing.Type,
                AccessionNumber = filing.Accession,
                ReportingDate = filing.Filed,
                ReportingForDate = filing.Period,
            })
            .ToArray();
        DbContext.AddRange(documents);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        return documents;
    }
}

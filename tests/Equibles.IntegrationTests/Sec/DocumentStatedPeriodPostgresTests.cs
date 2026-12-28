using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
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

    private async Task<List<Document>> Seed(params DateOnly[] periods)
    {
        EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "PERIOD",
            Name: "Period issuer",
            Cik: "0000004862"
        );
        var documents = periods
            .Select(period => new Document
            {
                Issuer = issuer,
                Content = new File
                {
                    Name = "filing",
                    Extension = "txt",
                    ContentType = "text/plain",
                },
                DocumentType = DocumentType.Def14A,
                ReportingDate = new DateOnly(2026, 3, 1),
                ReportingForDate = period,
            })
            .ToList();
        DbContext.AddRange(documents);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        return documents;
    }
}

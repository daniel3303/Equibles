using System.Text.RegularExpressions;
using Equibles.Data;
using Equibles.Fred.Data;
using Equibles.Fred.Data.Models;
using Equibles.Fred.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.UnitTests.Fred;

/// <summary>
/// The observations table keeps every series' whole history, so the snapshot of all series must look
/// each one's date up in index order and stop there. Grouping the observations instead took more than
/// a second at production size. <c>ToQueryString</c> runs the full Npgsql translation offline.
/// </summary>
public class FredObservationRepositoryQueryTranslationTests
{
    [Fact]
    public void LatestAndPreviousPerSeries_ReadOneObservedDatePerSeriesInIndexOrder()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseNpgsql("Host=localhost;Database=translation-only")
            .Options;
        using var context = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[] { new FredModuleConfiguration() }
        );
        var repository = new FredObservationRepository(context);

        foreach (
            var query in new IQueryable<FredObservation>[]
            {
                repository.GetLatestPerSeries(),
                repository.GetPreviousPerSeries(),
            }
        )
        {
            var sql = Regex.Replace(query.ToQueryString(), @"\s+", " ");

            sql.Should()
                .MatchRegex(
                    "\"Date\" = \\( SELECT \\w+\\.\"Date\" FROM \"FredObservation\" AS \\w+ "
                        + "WHERE \\w+\\.\"FredSeriesId\" = \\w+\\.\"Id\" AND \\w+\\.\"Value\" IS NOT NULL "
                        + "AND \\w+\\.\"Date\" <= @\\w+ ORDER BY \\w+\\.\"Date\" DESC LIMIT 1 OFFSET @\\w+\\)"
                );
        }
    }

    // The calendar reads a whole page's series in one statement; a shape Npgsql cannot translate throws here.
    [Fact]
    public void ForReleaseValues_ReadsTheGivenSeriesInOneStatement()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseNpgsql("Host=localhost;Database=translation-only")
            .Options;
        using var context = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[] { new FredModuleConfiguration() }
        );

        var sql = new FredObservationRepository(context)
            .GetForReleaseValues([Guid.NewGuid()])
            .ToQueryString();

        Regex.Matches(sql, "UNION ALL").Should().HaveCount(2);
        Regex.Matches(sql, "LIMIT 1").Should().HaveCount(3);
    }
}

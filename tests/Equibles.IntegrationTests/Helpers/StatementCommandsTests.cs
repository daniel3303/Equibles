using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Equibles.IntegrationTests.Helpers;

/// <summary>The commands <see cref="StatementCommands"/> tells apart, as the repositories write them.</summary>
[Collection(ParadeDbCollection.Name)]
public class StatementCommandsTests(ParadeDbFixture fixture)
{
    private static readonly Guid Issuer = Guid.NewGuid();

    // The figures' own check names the statements and their filings, and loads neither.
    [Fact]
    public void AFactReadThatLooksIntoTheStatements_IsNoLoad()
    {
        using var db = fixture.CreateDbContext();
        var facts = new FinancialFactRepository(db).GetConsolidatedByIssuerId(Issuer);

        foreach (
            var sql in new[]
            {
                facts.ToQueryString(),
                facts.OrderBy(f => f.PeriodEnd).Take(5).Select(f => f.Value).ToQueryString(),
                facts.GroupBy(f => f.FiscalYear).Select(g => g.Max(f => f.Value)).ToQueryString(),
                facts.Select(f => f.Id).Union(facts.Select(f => f.Id)).ToQueryString(),
                db.Set<FinancialConcept>()
                    .Where(c => facts.Any(f => f.FinancialConceptId == c.Id))
                    .ToQueryString(),
                $"SELECT EXISTS ({facts.Select(f => f.Id).ToQueryString()})",
            }
        )
        {
            sql.Should().Contain("\"ReportedFinancialStatement\"").And.Contain("\"Document\"");
            StatementCommands.LoadsStatements(sql).Should().BeFalse(sql);
            StatementCommands.LoadsOnlyDocuments(sql).Should().BeFalse(sql);
        }
    }

    [Fact]
    public void AQueryThatTakesRowsFromTheStatements_IsALoadWhateverElseItReads()
    {
        using var db = fixture.CreateDbContext();
        var repository = new FinancialFactRepository(db);
        var facts = repository.GetConsolidatedByIssuerId(Issuer);
        var statements = repository.GetReportedStatements();
        var tracked = repository.GetTrackedReportedStatementOwnership([Issuer], ["accession"]);
        var held = ReportedStatementOwnership.AwaitingCurrentStatement(tracked);

        foreach (
            var sql in new[]
            {
                statements.ToQueryString(),
                statements.Where(s => facts.Any(f => f.DocumentId == s.DocumentId)).ToQueryString(),
                // The readable rows and the held filings in one command, and the held ones alone.
                statements
                    .Select(s => s.DocumentId)
                    .Concat(held.Select(d => d.Id))
                    .ToQueryString(),
                held.Select(d => d.Id).ToQueryString(),
                new ReportedFinancialStatementRepository(db)
                    .GetOwnership(db.Set<Document>())
                    .ToQueryString(),
                (
                    from fact in facts
                    join statement in statements on fact.DocumentId equals statement.DocumentId
                    select statement.Payload
                ).ToQueryString(),
                $"SELECT EXISTS ({statements.Select(s => s.Id).ToQueryString()})",
            }
        )
        {
            StatementCommands.LoadsStatements(sql).Should().BeTrue(sql);
            StatementCommands.LoadsOnlyDocuments(sql).Should().BeFalse(sql);
        }
    }

    [Fact]
    public void AQueryOfTheFilingsAlone_LoadsOnlyDocuments()
    {
        using var db = fixture.CreateDbContext();
        var sql = db.Set<Document>()
            .Where(d => d.EquityIssuerId == Issuer)
            .Select(d => d.AccessionNumber)
            .ToQueryString();

        StatementCommands.LoadsOnlyDocuments(sql).Should().BeTrue(sql);
        StatementCommands.LoadsStatements(sql).Should().BeFalse(sql);
    }
}

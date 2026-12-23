using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Captures;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// The statement tool and a many-period reader over <see cref="BroadcomAnnualReportSeed"/>, whose
/// note total covers two parts the income statement states.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinancialStatementToolsOffStatementTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string Amortization = "amortization-of-intangibles";

    private static readonly IReadOnlyList<StatementLine> Template = FinancialStatementConcepts.For(
        FinancialStatementType.IncomeStatement
    );

    [Fact]
    public async Task GetFinancialStatement_ListsTheNoteTotalAfterTheStatement_Marked()
    {
        await Seed();

        using var scope = McpResultCapture.Begin();
        var income = await Tool().GetFinancialStatement("AVGO", statement: "income");

        income
            .Should()
            .Contain(
                "| Amortization of Intangibles | $8,062,000,000 | USD | Outside the statement |"
            )
            .And.Contain("$6,031,000,000 | USD | Reported |")
            .And.Contain("$2,031,000,000 | USD | Reported |")
            .And.Contain(OffStatementFigures.Note);
        var captured = scope.Get<FinancialStatementCapture>().Lines;
        captured[^1].Label.Should().Be("Amortization of Intangibles");
        captured[^1].Concept.Should().Be(Amortization);
        captured.Count(line => line.Basis == OffStatementFigures.Basis).Should().Be(1);
    }

    [Fact]
    public async Task ForStatement_AQuarterWithNoColumnOfItsOwn_FollowsTheYearItIsCutFrom()
    {
        var issuer = await Seed();
        var conceptIds = DbContext
            .Set<FinancialConcept>()
            .ToDictionary(concept => concept.Tag, concept => concept.Id);
        var quarterStart = new DateOnly(2025, 8, 4);
        var revenue = BroadcomAnnualReportSeed.Fact(
            issuer,
            conceptIds["RevenueFromContractWithCustomerExcludingAssessedTax"],
            18_015,
            quarterStart
        );
        var amortization = BroadcomAnnualReportSeed.Fact(
            issuer,
            conceptIds["AmortizationOfIntangibleAssets"],
            2_000,
            quarterStart
        );

        var statement = await FilerStatementLineFacts.ForStatement(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new ReportedFinancialStatementRepository(DbContext),
            issuer.Id,
            FinancialStatementType.IncomeStatement,
            SecFiscalPeriod.Q4,
            Template,
            [revenue, amortization]
        );

        statement.Lines[^1].Alias.Should().Be(Amortization);
        statement.Lines[^1].IsOffStatement.Should().BeTrue();
        // A caller that fills lines only from this result still finds the moved line's figure.
        StatementLineFacts
            .PickFact(statement.Lines[^1], statement.ConceptIdByKey, statement.Facts)
            .Should()
            .BeSameAs(amortization);
    }

    [Fact]
    public async Task OffStatementPeriods_NamesThePeriodAReaderOfManyShowsTheFigureFor()
    {
        var issuer = await Seed();
        var facts = DbContext.Set<FinancialFact>().ToList();
        var conceptIdByKey = DbContext
            .Set<FinancialConcept>()
            .ToDictionary(concept => (concept.Taxonomy, concept.Tag), concept => concept.Id);

        var periods = await FilerStatementLineFacts.OffStatementPeriods(
            new ReportedFinancialStatementRepository(DbContext),
            issuer.Id,
            FinancialStatementType.IncomeStatement,
            Template,
            conceptIdByKey,
            facts
        );

        periods.Keys.Should().Equal(Amortization);
        periods[Amortization]
            .Should()
            .BeEquivalentTo(
                new[] { (BroadcomAnnualReportSeed.YearStart, BroadcomAnnualReportSeed.YearEnd) }
            );
    }

    private FinancialStatementTools Tool() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>(),
            reportedStatementRepository: new ReportedFinancialStatementRepository(DbContext)
        );

    private Task<EquityIssuer> Seed() => BroadcomAnnualReportSeed.Add(DbContext);
}

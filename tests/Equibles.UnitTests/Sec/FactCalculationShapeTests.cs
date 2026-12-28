using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Captures;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// A host builds and takes apart these types by position. The calls below are the ones it could write before figures
/// carried a calculation: a member added to a parameter list, or to a record's positional part, stops them compiling.
/// What a compiled host finds is <see cref="FactCalculationConstructionTests"/>'s to check.
/// </summary>
public class FactCalculationShapeTests
{
    [Fact]
    public void Records_BuiltAndDeconstructedByPosition_HoldNoCalculation()
    {
        var issuer = Guid.NewGuid();
        var fact = new FinancialFact { EquityIssuerId = issuer };
        var reading = new NetIncomeReading(
            [fact],
            new Dictionary<Guid, FinancialConceptAliases.ConceptRef>(),
            new HashSet<FinancialFact>()
        );
        var (facts, concepts, derived) = reading;
        var comparison = new FinancialFactComparison(
            new Dictionary<Guid, FinancialFact> { [issuer] = fact },
            new HashSet<Guid>(),
            new Dictionary<Guid, FinancialConceptAliases.ConceptRef>()
        );
        var (best, mistagged, conceptsById) = comparison;
        var day = new DateOnly(2024, 12, 31);
        var row = new FinancialFactCaptureRow(
            2024,
            SecFiscalPeriod.FullYear,
            day,
            day,
            1m,
            "USD",
            false,
            false,
            "10-K",
            day,
            false,
            false,
            null,
            null,
            null,
            null,
            false
        );
        var (_, _, _, _, value, _, _, _, _, _, isDerived, _, _, _, _, _, asFirstFiled) = row;
        var line = new FinancialStatementCaptureLine("Net Income", "net-income", "Reported", row);
        var (_, _, basis, lineFact) = line;
        var statement = new FinancialStatementCapture(
            new EquityIssuer(),
            FinancialStatementType.IncomeStatement,
            2024,
            SecFiscalPeriod.FullYear,
            [line],
            []
        );
        var (_, _, _, _, lines, notes) = statement;

        facts.Should().Equal(fact);
        (concepts.Count, derived.Count, mistagged.Count, conceptsById.Count, notes.Count)
            .Should()
            .Be((0, 0, 0, 0, 0));
        (value, isDerived, asFirstFiled, basis).Should().Be((1m, false, false, "Reported"));
        lines.Should().Equal(line);
        lineFact.Should().BeSameAs(row);
        reading.Calculations.Should().BeNull();
        reading.WithheldFromComparison.Should().BeNull();
        row.Calculation.Should().BeNull();
        comparison.CalculationOf(best[issuer]).Should().BeNull();
    }

    [Fact]
    public void Readers_BuiltWithEveryEarlierArgumentByPosition_StillBuild()
    {
        new FinancialFactComparisonReader(null, null, null, null, null, null, null, null, null)
            .Should()
            .NotBeNull();
        new FinancialFactsTools(
            null,
            null,
            null,
            null,
            null,
            NullLogger<FinancialFactsTools>.Instance,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null
        )
            .Should()
            .NotBeNull();
        new FinancialStatementTools(
            null,
            null,
            null,
            null,
            null,
            NullLogger<FinancialStatementTools>.Instance,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null
        )
            .Should()
            .NotBeNull();
    }
}

using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Repositories;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.BusinessLogic.Calculations;
using Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Contracts;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The three readers as their hosts build them: through the constructor signatures a host was compiled against before
/// the calculation reader existed, and through a container with and without that reader.
/// </summary>
public sealed class FactCalculationConstructionTests : FactCalculationTestBase
{
    // Written out, since a compiled call names every parameter type: a source call cannot show that one was added.
    public static readonly TheoryData<Type, Type[]> EarlierSignatures = new()
    {
        {
            typeof(FinancialFactComparisonReader),
            [
                typeof(StatementFactRepository),
                typeof(FinancialConceptRepository),
                typeof(INetIncomeFactsReader),
                typeof(FinancialConceptAnchorRepository),
                typeof(IEnumerable<IStandInFactSource>),
                typeof(FinancialConceptCalculationRepository),
                typeof(IAnnualFinancialFactsReader),
                typeof(ReportedFinancialStatementRepository),
                typeof(RevenueTotalsOptIn),
            ]
        },
        {
            typeof(FinancialFactsTools),
            [
                typeof(StatementFactRepository),
                typeof(FinancialConceptRepository),
                typeof(EquityIssuerRepository),
                typeof(StockSplitRepository),
                typeof(ErrorManager),
                typeof(ILogger<FinancialFactsTools>),
                typeof(DocumentRepository),
                typeof(ReleaseStatementFigureRepository),
                typeof(INetIncomeFactsReader),
                typeof(FinancialConceptAnchorRepository),
                typeof(IEnumerable<IStandInFactSource>),
                typeof(FinancialConceptCalculationRepository),
                typeof(IAnnualFinancialFactsReader),
                typeof(ReportedFinancialStatementRepository),
                typeof(RevenueTotalsOptIn),
                typeof(InterimReportForms),
                typeof(AsFirstFiledRevenueQuarterOptIn),
                typeof(ReleaseStatedRevenueRepository),
                typeof(IDirectFinancialFact),
            ]
        },
        {
            typeof(FinancialStatementTools),
            [
                typeof(StatementFactRepository),
                typeof(FinancialConceptRepository),
                typeof(EquityIssuerRepository),
                typeof(StockSplitRepository),
                typeof(ErrorManager),
                typeof(ILogger<FinancialStatementTools>),
                typeof(DocumentRepository),
                typeof(ReleaseStatementFigureRepository),
                typeof(FinancialConceptAnchorRepository),
                typeof(IEnumerable<IStandInFactSource>),
                typeof(ReportedFinancialStatementRepository),
                typeof(FinancialConceptCalculationRepository),
                typeof(IAnnualFinancialFactsReader),
                typeof(RevenueTotalsOptIn),
                typeof(InterimReportForms),
                typeof(AsFirstFiledRevenueQuarterOptIn),
                typeof(ReleaseStatedRevenueRepository),
            ]
        },
    };

    [Theory]
    [MemberData(nameof(EarlierSignatures))]
    public async Task EarlierSignature_IsStillThereAndItsReaderAnswers(Type type, Type[] signature)
    {
        var issuer = QuarterlyCompany("ACME", "2024 FullYear");
        await Db.SaveChangesAsync();
        var constructor = type.GetConstructor(signature);

        constructor.Should().NotBeNull("a compiled host looks it up by these exact types");
        await using var provider = Container(calculations: null);
        // As such a host calls it: what it does not have is passed as null.
        var reader = constructor.Invoke([
            .. signature.Select(parameter => provider.GetService(parameter)),
        ]);
        (await NetIncomeIsCalculated(reader, issuer)).Should().BeFalse();
    }

    [Theory]
    [InlineData(typeof(FinancialFactComparisonReader))]
    [InlineData(typeof(FinancialFactsTools))]
    [InlineData(typeof(FinancialStatementTools))]
    public async Task Container_WithAndWithoutAReader_BuildsTheOneThatReadsIt(Type type)
    {
        var issuer = QuarterlyCompany("ACME", "2024 FullYear");
        await Db.SaveChangesAsync();

        foreach (var marks in new MarkReader[] { null, new() })
        {
            await using var provider = Container(marks);
            await using var scope = provider.CreateAsyncScope();
            // A registered service, and the way the MCP server builds a tool type.
            foreach (
                var reader in new[]
                {
                    scope.ServiceProvider.GetRequiredService(type),
                    ActivatorUtilities.CreateInstance(scope.ServiceProvider, type),
                }
            )
                (await NetIncomeIsCalculated(reader, issuer)).Should().Be(marks != null);
        }
    }

    private static async Task<bool> NetIncomeIsCalculated(object reader, EquityIssuer issuer)
    {
        if (reader is FinancialFactComparisonReader comparisons)
        {
            FinancialConceptAliases.TryResolve("net-income", out var concepts);
            var comparison = await comparisons.Compare(
                concepts,
                [issuer],
                2024,
                SecFiscalPeriod.FullYear,
                calendar: false
            );
            var fact = comparison.BestByIssuer[issuer.Id];
            fact.Value.Should().Be(55_000_000m);
            return comparison.CalculationOf(fact) != null;
        }
        var answer = reader is FinancialFactsTools facts
            ? await facts.GetFinancialFact("ACME", "net-income")
            : await ((FinancialStatementTools)reader).GetFinancialStatement(
                "ACME",
                "income",
                2024,
                "FY"
            );
        answer.Should().Contain("$55,000,000");
        return answer.Contains("alculated", StringComparison.Ordinal);
    }

    private ServiceProvider Container(IFactCalculationReader calculations)
    {
        var services = new ServiceCollection()
            .AddSingleton(new StatementFactRepository(Db))
            .AddSingleton(new FinancialConceptRepository(Db))
            .AddSingleton(new EquityIssuerRepository(Db))
            .AddSingleton(new StockSplitRepository(Db))
            .AddSingleton(new ErrorManager(new ErrorRepository(Db)))
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
            .AddScoped<FinancialFactComparisonReader>()
            .AddScoped<FinancialFactsTools>()
            .AddScoped<FinancialStatementTools>();
        if (calculations != null)
            services.AddSingleton(calculations);
        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
        );
    }
}

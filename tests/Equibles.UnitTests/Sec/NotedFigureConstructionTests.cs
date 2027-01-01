using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Repositories;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.BusinessLogic.Calculations;
using Equibles.Sec.FinancialFacts.BusinessLogic.NotedFigures;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Captures;
using Equibles.Sec.FinancialFacts.Mcp.Contracts;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The two tools as their hosts build them: through the constructor signatures a host was compiled against before a
/// noted figure source existed (<see cref="FactCalculationConstructionTests"/> holds the ones before those), and
/// through a container with and without a source. The history capture still builds and comes apart by position.
/// </summary>
public sealed class NotedFigureConstructionTests : NotedFigureTestBase
{
    // Written out, since a compiled call names every parameter type: a source call cannot show that one was added.
    public static readonly TheoryData<Type, Type[]> EarlierSignatures = new()
    {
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
                typeof(IFactCalculationReader),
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
                typeof(IFactCalculationReader),
            ]
        },
    };

    [Theory]
    [MemberData(nameof(EarlierSignatures))]
    public async Task EarlierSignature_IsStillThereAndPassesItsCalculationReader(
        Type type,
        Type[] signature
    )
    {
        QuarterlyCompany("ACME", "2024 FullYear");
        await Db.SaveChangesAsync();
        var constructor = type.GetConstructor(signature);

        constructor.Should().NotBeNull("a compiled host looks it up by these exact types");
        await using var provider = Container(noted: null, new MarkReader());
        // As such a host calls it: what it does not have is passed as null.
        var tool = constructor.Invoke([
            .. signature.Select(parameter => provider.GetService(parameter)),
        ]);
        (await NetIncomeOf(tool)).Should().Contain("$55,000,000").And.Contain(Calculated.Note);
    }

    [Theory]
    [InlineData(typeof(FinancialFactsTools))]
    [InlineData(typeof(FinancialStatementTools))]
    public async Task Container_WithAndWithoutASource_BuildsTheOneThatReadsIt(Type type)
    {
        YearlyCompany();
        await Db.SaveChangesAsync();

        foreach (var noted in new NotedHost[] { null, new(Noted(NetIncome)) })
        {
            await using var provider = Container(noted, calculations: null);
            await using var scope = provider.CreateAsyncScope();
            // A registered service, and the way the MCP server builds a tool type.
            foreach (
                var tool in new[]
                {
                    scope.ServiceProvider.GetRequiredService(type),
                    ActivatorUtilities.CreateInstance(scope.ServiceProvider, type),
                }
            )
                (await NetIncomeOf(tool)).Contains(Note).Should().Be(noted != null);
        }
    }

    [Fact]
    public void Tools_BuiltWithEveryEarlierArgumentByPosition_StillBuild()
    {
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
            null,
            null
        )
            .Should()
            .NotBeNull();
    }

    [Fact]
    public void HistoryCapture_BuiltAndDeconstructedByPosition_HoldsNoNotedRow()
    {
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
            day
        );
        var history = new FinancialFactHistoryCapture(
            new EquityIssuer(),
            "net-income",
            false,
            [row],
            1,
            []
        );
        var (_, concept, original, rows, periods, notes) = history;

        (concept, original, periods, notes.Count).Should().Be(("net-income", false, 1, 0));
        rows.Should().Equal(row);
        row.Noted.Should().BeNull();
        history.NotedRows.Should().BeEmpty();
    }

    private static Task<string> NetIncomeOf(object tool) =>
        tool is FinancialFactsTools facts
            ? facts.GetFinancialFact("ACME", "net-income")
            : ((FinancialStatementTools)tool).GetFinancialStatement("ACME", "income", 2024, "FY");

    private ServiceProvider Container(INotedFigureSource noted, IFactCalculationReader calculations)
    {
        var services = new ServiceCollection()
            .AddSingleton(new StatementFactRepository(Db))
            .AddSingleton(new FinancialConceptRepository(Db))
            .AddSingleton(new EquityIssuerRepository(Db))
            .AddSingleton(new StockSplitRepository(Db))
            .AddSingleton(new ErrorManager(new ErrorRepository(Db)))
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
            .AddScoped<FinancialFactsTools>()
            .AddScoped<FinancialStatementTools>();
        if (noted != null)
            services.AddSingleton(noted);
        if (calculations != null)
            services.AddSingleton(calculations);
        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
        );
    }
}

using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.TestSupport;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// Two companies' own filed figures and year-end releases through both tools. Each restated the year since, and
/// each has a quarter some route reads as first filed that its release states at another figure.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class ReleaseStatedRevenueCompaniesTests : ReleaseStatedRevenueTestBase
{
    private readonly FinancialConcept _contract = Concept(
        "RevenueFromContractWithCustomerExcludingAssessedTax"
    );
    private readonly FinancialConcept _interest = Concept("InterestIncomeExpenseNet");
    private readonly FinancialConcept _noninterest = Concept("NoninterestIncome");

    public ReleaseStatedRevenueCompaniesTests(ParadeDbFixture fixture)
        : base(fixture) { }

    /// <summary>
    /// Peoples Bancorp's release states $50.809M for Q4 2020, contradicting the $35.660M sum
    /// as first filed. The $128,000 quarter covers only part of revenue, so neither reading
    /// shows a revenue line. Net interest income keeps its own derived quarter.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Peoples2020_TheReleaseContradictsTheQuarterFirstFiled_AnswersAsWithoutTheOption(
        bool yearsFromReports
    )
    {
        var stock = AddCompany("PEBO", "Peoples Bancorp Inc.", "0000318300");
        if (yearsFromReports)
        {
            stock.FiscalYearEndMonth = 12;
            stock.FiscalYearEndDay = 31;
            stock.FiscalYearEndMonthChangedAt = DateTime.UtcNow;
        }
        stock.FiscalYearsFromReports.Should().Be(yearsFromReports);
        AddYear(stock, 2020, _interest, [34_636, 34_860, 35_119, 138_923], new(2021, 3, 1));
        AddYear(stock, 2020, _noninterest, [437, 422, 534, 2_745], new(2021, 3, 1));
        AddYear(stock, 2020, Revenues, [175, 116, 228, 647], new(2021, 3, 1));
        Restate(stock, 2020, _interest, 138_923, new(2023, 2, 27));
        Restate(stock, 2020, _noninterest, 63_672, new(2023, 2, 27));
        await SeedRelease(stock, YearEndReleases.PeoplesRevenue, new(2021, 1, 26));
        var statement = await Statement("PEBO", 2020, optedIn: false);
        var facts = await Facts(false).GetFinancialFact("PEBO", "revenue");
        statement
            .Should()
            .NotContain("| Revenue |")
            .And.Contain("| Net Interest Income | $34,308,000 | USD | Derived quarter |");
        facts.Should().Contain("| 2020 | Q3 |").And.NotContain("| 2020 | Q4 |");

        (await LookUp(stock)).Should().Be(1);

        foreach (var showsUnchecked in new[] { false, true })
        {
            (await Statement("PEBO", 2020, optedIn: true, showsUnchecked)).Should().Be(statement);
            (await Facts(true, showsUnchecked).GetFinancialFact("PEBO", "revenue"))
                .Should()
                .Be(facts);
        }
    }

    /// <summary>
    /// Xponential tags equipment and merchandise revenue as Revenues beside the contract tag's total, and the
    /// quarters read off it are not the ones the releases state.
    /// </summary>
    [Theory]
    [InlineData(2022, "$3,763,000", "$71,269,000")]
    [InlineData(2023, "$3,060,000", "$90,195,000")]
    public async Task Xponential_TheTagCoversAPart_IsNotAddedInEitherTool(
        int year,
        string part,
        string total
    )
    {
        var stock = AddCompany("XPOF", "Xponential Fitness, Inc.", "0001802156");
        AddYear(stock, 2022, _contract, [50_362, 59_560, 63_763, 244_954], new(2023, 3, 6));
        AddYear(stock, 2022, Revenues, [3_380, 2_576, 3_104, 12_823], new(2023, 3, 6));
        AddYear(stock, 2023, _contract, [70_690, 77_340, 80_435, 318_660], new(2024, 3, 4));
        AddYear(stock, 2023, Revenues, [2_980, 4_007, 3_351, 13_398], new(2024, 3, 4));
        Restate(stock, 2022, _contract, 243_199, new(2025, 3, 14));
        Restate(stock, 2022, Revenues, 12_249, new(2025, 3, 14));
        Restate(stock, 2023, _contract, 317_937, new(2025, 3, 14));
        Restate(stock, 2023, Revenues, 13_361, new(2025, 3, 14));
        await SeedRelease(
            stock,
            YearEndReleases
                .XponentialRevenue.Replace("2022", "2021")
                .Replace("2023", "2022")
                .Replace("90,195", "71,269")
                .Replace("318,660", "244,954"),
            new(2023, 3, 2)
        );
        await SeedRelease(stock, YearEndReleases.XponentialRevenue);

        (await LookUp(stock)).Should().Be(2);

        foreach (var showsUnchecked in new[] { false, true })
        {
            var facts = await Facts(true, showsUnchecked).GetFinancialFact("XPOF", "revenue");
            facts.Should().NotContain(part).And.NotContain($"| {year} | Q4 |");
            (await Statement("XPOF", year, optedIn: true, showsUnchecked))
                .Should()
                .NotContain("| Revenue |");
        }
        // Without the option neither tool states the whole quarter either.
        (await Facts(false).GetFinancialFact("XPOF", "revenue"))
            .Should()
            .NotContain(total);
    }

    /// <summary>A host that runs no release lane asked for the quarters and can check none.</summary>
    [Fact]
    public async Task AToolBuiltWithoutTheStore_ShowsOnlyAQuarterAtTodaysFigure()
    {
        var stock = AddCompany("XPOF", "Xponential Fitness, Inc.", "0001802156");
        AddYear(stock, 2023, Revenues, [70_690, 77_340, 80_435, 318_660], new(2024, 3, 4));
        Restate(stock, 2023, Revenues, 317_660, new(2025, 3, 14));
        await DbContext.SaveChangesAsync();
        (await Statement("XPOF", 2023, optedIn: true, showsUnchecked: true, withStore: false))
            .Should()
            .NotContain("| Revenue |");
        (await Facts(true, true, withStore: false).GetFinancialFact("XPOF", "revenue"))
            .Should()
            .NotContain("| 2023 | Q4 |");

        // A second tag states the year at one figure throughout, so the statement has the quarter anyway.
        AddYear(stock, 2023, Sales, [70_690, 77_340, 80_435, 318_660], new(2024, 3, 4));
        await DbContext.SaveChangesAsync();
        (await Statement("XPOF", 2023, optedIn: true, withStore: false))
            .Should()
            .Contain("$90,195,000");
    }

    // The three quarters from their 10-Qs and the year from its 10-K, in thousands.
    private void AddYear(
        EquityIssuer stock,
        int year,
        FinancialConcept concept,
        int[] figures,
        DateOnly annualReport
    )
    {
        var filed = new DateOnly[] { new(year, 5, 5), new(year, 8, 5), new(year, 11, 5) };
        for (var quarter = 0; quarter < 3; quarter++)
        {
            var start = new DateOnly(year, 3 * quarter + 1, 1);
            AddFact(
                stock,
                start,
                start.AddMonths(3).AddDays(-1),
                figures[quarter],
                SecFiscalPeriod.Q1 + quarter,
                filed[quarter],
                concept: concept
            );
        }
        Restate(stock, year, concept, figures[3], annualReport);
    }

    private void Restate(
        EquityIssuer stock,
        int year,
        FinancialConcept concept,
        int thousands,
        DateOnly filed
    ) =>
        AddFact(
            stock,
            new(year, 1, 1),
            new(year, 12, 31),
            thousands,
            SecFiscalPeriod.FullYear,
            filed,
            concept: concept
        );
}

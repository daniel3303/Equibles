using System.Text.Json;
using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// An operating income a filing tagged with its own expense total, or with its result before
/// depreciation and amortization (OperatingIncomeMistag), on real
/// Postgres so the gate's SQL is what runs. Figures are the filers' own, in thousands.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinancialFactRepositoryOperatingIncomeMistagTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string Vici2019 = "0001705696-19-000064";
    private const string Vici2020 = "0001705696-20-000048";
    private const string Vici2021 = "0001705696-21-000030";

    // VICI's FY2020 10-K tagged OperatingIncomeLoss with its total operating expenses for every
    // year it states, segments included; its earlier 10-Ks stated the operating income.
    [Fact]
    public async Task Consolidated_ViciOperatingIncomeTaggedWithItsExpenses_LeavesTheEarlierFilings()
    {
        var seed = await Seed("VICI");
        seed.Year(Vici2019, 2018, revenue: 897_977, operatingExpenses: 140_023, income: 757_954);
        seed.Year(Vici2020, 2018, revenue: 897_977, operatingCosts: 140_023, income: 757_954);
        seed.Year(Vici2020, 2019, revenue: 894_798, operatingCosts: 52_299, income: 842_499);
        seed.Year(Vici2021, 2018, revenue: 897_977, operatingCosts: 140_023, income: 140_023);
        seed.Year(Vici2021, 2019, revenue: 894_798, operatingCosts: 52_299, income: 52_299);
        seed.Year(Vici2021, 2020, revenue: 1_225_574, operatingCosts: 321_018, income: 321_018);
        seed.Income(Vici2021, 2020, 299_771, dimension: "real-property");
        await SaveAsync();
        var repository = new FinancialFactRepository(DbContext);

        var incomes = await Incomes(seed.Issuer);
        var withheld = await repository.GetWithheldConsolidatedIds(seed.Issuer.Id).ToListAsync();

        incomes
            .Should()
            .BeEquivalentTo([
                (Vici2019, 2018, 757_954_000m),
                (Vici2020, 2018, 757_954_000m),
                (Vici2020, 2019, 842_499_000m),
            ]);
        withheld.Should().HaveCount(3);
        // The segment cut leaves with its refused total for a reader that loads every dimension.
        var everything = await repository.GetByIssuerId(seed.Issuer.Id).ToListAsync();
        FinancialFactRepository
            .WithoutWithheld(everything, withheld.ToHashSet())
            .Where(f => f.AccessionNumber == Vici2021 && f.FinancialConceptId == seed.IncomeId)
            .Should()
            .BeEmpty();
    }

    // Hallador FY2022 tagged its operating income (30,430) as OperatingExpenses too; its costs and
    // expenses of 331,561 against revenue of 361,991 prove the income right, so it stays.
    [Fact]
    public async Task Consolidated_AnotherTotalReconcilesTheIncome_KeepsIt()
    {
        var seed = await Seed("HNRG");
        seed.Year(
            "0001437749-24-007870",
            2022,
            revenue: 361_991,
            operatingExpenses: 30_430,
            income: 30_430,
            costsAndExpenses: 331_561
        );
        await SaveAsync();

        var incomes = await Incomes(seed.Issuer);

        incomes.Should().ContainSingle();
    }

    // Andeavor Logistics' 2018 10-K recast Q4 2017 to 179M of operating income beside 179M of
    // operating costs and expenses, a coincidence: its other columns differ, so no mis-tag.
    [Fact]
    public async Task Consolidated_EqualInOneColumnOnly_KeepsIt()
    {
        var seed = await Seed("ANDX");
        seed.Year("andx-10k", 2017, revenue: 1_114, operatingCosts: 179, income: 179);
        seed.Year("andx-10k", 2018, revenue: 1_200, operatingCosts: 170, income: 190);
        await SaveAsync();

        var incomes = await Incomes(seed.Issuer);

        incomes.Should().HaveCount(2);
    }

    // A loss equal to a negative "expense total" is that total's mis-tag (Palatin FY2020), and a
    // filing stating no revenue gives no proof either way.
    [Fact]
    public async Task Consolidated_NegativeOrWithoutRevenue_KeepsIt()
    {
        var seed = await Seed("PTN");
        seed.Year("ptn-10k", 2020, revenue: 118, operatingExpenses: -23_607, income: -23_607);
        seed.Year("no-revenue-10k", 2021, revenue: null, operatingExpenses: 9_868, income: 9_868);
        await SaveAsync();

        var incomes = await Incomes(seed.Issuer);

        incomes.Should().HaveCount(2);
    }

    // Rogers' 40-F for 2025 tags its adjusted EBITDA as the operating income. Each column is judged
    // on its own lines: FY2024 reconciles to the profit before tax once the depreciation is
    // deducted, and FY2025 misses by a 69M gain under Rogers' own tag, so its facts prove nothing.
    [Fact]
    public async Task Consolidated_RogersEbitda_IsRefusedOnlyInTheColumnItsFactsProve()
    {
        var seed = await Seed("RCI");
        Rogers2025(seed, Rogers2026);
        Rogers2024(seed, Rogers2026);
        await SaveAsync();

        (await Incomes(seed.Issuer)).Should().BeEquivalentTo([(Rogers2026, 2025, 9_820_000_000m)]);
    }

    // The filing's own income statement prints the 69M gain, and its rows place the depreciation
    // beside the operating costs, in FY2025's own column.
    [Fact]
    public async Task Consolidated_RogersEbitda_IsRefusedWhereItsStatementProvesTheColumn()
    {
        var seed = await Seed("RCI");
        Rogers2025(seed, Rogers2026);
        Rogers2024(seed, Rogers2026);
        seed.Statement(Rogers2026, RogersStatement());
        await SaveAsync();

        (await Incomes(seed.Issuer)).Should().BeEmpty();
    }

    public static TheoryData<string> StatementsThatProveNothing =>
        [
            "another filing",
            "another issuer",
            "limited scope",
            "parenthetical",
            "another currency",
            "another duration",
            "another year",
            "no gain row",
            "charge below the result",
            "charge that is not the fact",
            "costs that are not the fact",
            "revenue that is not the fact",
            "a segment's cost",
            "a segment's revenue",
            "a segment's result",
            "a subtotal between",
        ];

    [Theory]
    [MemberData(nameof(StatementsThatProveNothing))]
    public async Task Consolidated_StatementThatDoesNotProveTheColumn_KeepsIt(string flaw)
    {
        var seed = await Seed("RCI");
        var other = new EquityIssuer { Name = "Other" };
        DbContext.Add(other);
        Rogers2025(seed, Rogers2026);
        var payload = RogersStatement();
        var column = payload.Columns[0];
        ReportedStatementRow Row(string concept) => payload.Rows.Single(r => r.Concept == concept);
        switch (flaw)
        {
            case "another currency":
                column.Currency = "EUR";
                break;
            case "another duration":
                column.Duration = "9 Months Ended";
                break;
            case "another year":
                column.PeriodEnd = new DateOnly(2023, 12, 31);
                break;
            case "no gain row":
                payload.Rows.RemoveAll(r => r.Taxonomy == "rci");
                break;
            case "charge below the result":
                var charge = Row("DepreciationAndAmortisationExpense");
                payload.Rows.Remove(charge);
                payload.Rows.Add(charge);
                break;
            case "charge that is not the fact":
                Row("DepreciationAndAmortisationExpense").Values[0] -= 1;
                Row("FinanceCosts").Values[0] += 1;
                break;
            case "costs that are not the fact":
                Row("CostOfSales").Values[0] -= 1;
                Row("FinanceCosts").Values[0] += 1;
                break;
            case "revenue that is not the fact":
                Row("RevenueFromContractsWithCustomers").Values[0] += 1;
                Row("FinanceCosts").Values[0] += 1;
                break;
            case "a segment's cost":
                Row("FinanceCosts").PresentationContext = "rci_WirelessMember";
                break;
            case "a segment's revenue":
                Row("RevenueFromContractsWithCustomers").PresentationContext = "rci_WirelessMember";
                break;
            case "a segment's result":
                Row("ProfitLossBeforeTax").PresentationContext = "rci_WirelessMember";
                break;
            case "a subtotal between":
                payload.Rows.Insert(
                    4,
                    Line("ProfitLossFromOperatingActivities", 0, 0, isTotal: true)
                );
                break;
        }
        seed.Statement(
            flaw == "another filing" ? "0000733099-25-000006" : Rogers2026,
            payload,
            limitedScope: flaw == "limited scope",
            parenthetical: flaw == "parenthetical",
            issuer: flaw == "another issuer" ? other : null
        );
        await SaveAsync();

        (await Incomes(seed.Issuer)).Should().ContainSingle();
    }

    // Without a charge the figure is the operating income as much as the result before depreciation,
    // and a statement that adds up to the unit tells the two apart no better than the facts do.
    [Fact]
    public async Task Consolidated_StatementWithAChargeOfZero_KeepsIt()
    {
        var seed = await Seed("RCI");
        seed.Ifrs(
            Rogers2026,
            2025,
            ("RevenueFromContractsWithCustomers", 21_712_000),
            ("CostOfSales", 11_892_000),
            ("ProfitLossFromOperatingActivities", 9_820_000),
            ("DepreciationAndAmortisationExpense", 0),
            ("AdjustmentsForDepreciationAndAmortisationExpense", 0),
            ("ExpenseOfRestructuringActivities", 439_000),
            ("FinanceCosts", 2_043_000),
            ("OtherOperatingIncomeExpense", 5_021_000),
            ("ProfitLossBeforeTax", 12_428_000)
        );
        var payload = RogersStatement();
        payload.Rows.Single(r => r.Concept == "DepreciationAndAmortisationExpense").Values[0] = 0;
        payload.Rows.Single(r => r.Concept == "ProfitLossBeforeTax").Values[0] = 12_428;
        seed.Statement(Rogers2026, payload);
        await SaveAsync();

        (await Incomes(seed.Issuer)).Should().ContainSingle();
    }

    // A filing several companies share states figures of each. Its statement proves this company's
    // figure only once its cover says whose it is and it was read again on that evidence. Rogers'
    // column stands in for one such filing, as a 10-K: a form the ownership rule covers.
    [Theory]
    [InlineData("no cover read", false)]
    [InlineData("unresolved cover", false)]
    [InlineData("statement of an earlier read", false)]
    [InlineData("filing of an earlier read", false)]
    [InlineData("failed read", false)]
    [InlineData("current", true)]
    public async Task Consolidated_StatementOfASharedFiling_ProvesOnlyWhenItsOwnerIsProven(
        string ownership,
        bool refused
    )
    {
        var seed = await Seed("RCI");
        var other = new EquityIssuer { Name = "Other registrant" };
        DbContext.Add(other);
        Rogers2025(seed, Rogers2026);
        var statement = seed.Statement(Rogers2026, RogersStatement(), form: DocumentType.TenK);
        var document = statement.Document;
        document.XbrlContent = document.Content;
        var copy = FactDocumentSeed.Filing(other, DocumentType.TenK, "the other registrant's copy");
        copy.AccessionNumber = Rogers2026;
        copy.ReportingDate = document.ReportingDate;
        copy.ReportingForDate = document.ReportingForDate;
        DbContext.Add(copy);
        await SaveAsync();
        if (ownership != "no cover read")
            await new IssuerCoverStatementRepository(DbContext).Upsert(
                new IssuerCoverStatement
                {
                    DocumentId = document.Id,
                    EquityIssuerId = document.EquityIssuerId,
                    AccessionNumber = document.AccessionNumber,
                    Form = document.DocumentType,
                    FiledDate = document.ReportingDate,
                    RegistrantRole =
                        ownership == "unresolved cover"
                            ? FilingRegistrantRole.Unresolved
                            : FilingRegistrantRole.Filer,
                },
                CancellationToken.None
            );
        var state = await new ReportedFinancialStatementRepository(DbContext)
            .GetOwnership(document)
            .SingleAsync();
        state.RequiresProof.Should().BeTrue();
        (state.Key == null).Should().Be(ownership is "no cover read" or "unresolved cover");
        ReportedStatementsParseWorker.CompleteCurrentParserAttempt(document);
        document.ReportedStatementsOwnershipKey = state.Key;
        statement.OwnershipKey = state.Key;
        switch (ownership)
        {
            case "statement of an earlier read":
                statement.OwnershipKey = ReportedStatementOwnership.AwaitingCover;
                break;
            case "filing of an earlier read":
                document.ReportedStatementsOwnershipKey = ReportedStatementOwnership.AwaitingCover;
                break;
            case "failed read":
                document.ReportedStatementsParseAttempts = 1;
                break;
        }
        await SaveAsync();

        (await Incomes(seed.Issuer)).Should().HaveCount(refused ? 0 : 1);
    }

    // The statements of a filing can be filed after its facts, as an amendment of its exhibits is.
    // Read as of a day between the two, nothing filed by then proves the figure wrong.
    [Fact]
    public async Task Consolidated_StatementFiledAfterItsFacts_ProvesOnlyFromItsOwnDay()
    {
        var seed = await Seed("RCI");
        Rogers2025(seed, Rogers2026);
        seed.Statement(Rogers2026, RogersStatement());
        await SaveAsync();
        var factsFiled = await DbContext.Set<FinancialFact>().MaxAsync(f => f.FiledDate);
        factsFiled.Should().BeBefore(StatementFiled.AddDays(-1));
        using var catalog = await WarmCatalogAsync();
        var line = await new FinancialConceptRepository(DbContext).Resolve(
            [FactTaxonomy.IfrsFull],
            ["ProfitLossFromOperatingActivities"]
        );

        foreach (
            var facts in new[]
            {
                new FinancialFactRepository(DbContext),
                new FinancialFactRepository(DbContext, catalog),
            }
        )
        {
            foreach (
                var (day, kept) in new[]
                {
                    (factsFiled, 1),
                    (StatementFiled.AddDays(-1), 1),
                    (StatementFiled, 0),
                }
            )
            {
                var then = facts.KnownOn(day);
                foreach (
                    var read in new[]
                    {
                        then.GetConsolidatedByIssuerId(seed.Issuer.Id),
                        then.GetConsolidatedByIssuerIds([seed.Issuer.Id]),
                        then.GetConsolidatedByIssuerId(seed.Issuer.Id, line),
                        then.GetConsolidatedByIssuerIds([seed.Issuer.Id], line),
                    }
                )
                    (await Incomes(read)).Should().HaveCount(kept, "read as of {0}", day);
                (await then.GetOperatingIncomeMistagIds(seed.Issuer.Id).CountAsync())
                    .Should()
                    .Be(1 - kept);
            }
        }
    }

    // The rows Rogers' 40-F for 2025 prints, in millions.
    private static ReportedStatementPayload RogersStatement() =>
        new()
        {
            Columns =
            [
                .. new[] { 2025, 2024 }.Select(year => new ReportedStatementColumn
                {
                    Label = $"Dec. 31, {year}",
                    PeriodEnd = new DateOnly(year, 12, 31),
                    Duration = "12 Months Ended",
                    Currency = "USD",
                    Scale = 1_000_000,
                }),
            ],
            Rows =
            [
                Line("RevenueFromContractsWithCustomers", 21_712, 20_604),
                new()
                {
                    Label = "Operating expenses:",
                    Taxonomy = "ifrs-full",
                    Concept = "ExpenseByNatureAbstract",
                    IsAbstract = true,
                    Values = [null, null],
                },
                Line("CostOfSales", 11_892, 10_987),
                Line("DepreciationAndAmortisationExpense", 4_802, 4_616),
                Line("ExpenseOfRestructuringActivities", 439, 406),
                Line("FinanceCosts", 2_043, 2_295),
                Line(
                    "GainLossOnDisposalOfNonCurrentAssetOrDisposalGroupHeldForSale",
                    -69,
                    0,
                    taxonomy: "rci"
                ),
                Line("OtherOperatingIncomeExpense", -5_021, -6),
                Line("ProfitLossBeforeTax", 7_626, 2_306, isTotal: true),
                Line("IncomeTaxExpenseContinuingOperations", 720, 572),
            ],
        };

    private static ReportedStatementRow Line(
        string concept,
        decimal current,
        decimal previous,
        string taxonomy = "ifrs-full",
        bool isTotal = false
    ) =>
        new()
        {
            Label = concept,
            Taxonomy = taxonomy,
            Concept = concept,
            IsTotal = isTotal,
            Values = [current, previous],
        };

    // PharmaNutra states its costs by nature, in five lines beside other income, and tags the
    // result before depreciation. In FY2024 the charge it states is 260 above the one in its income
    // statement, so nothing in that column proves the figure.
    [Fact]
    public async Task Consolidated_EbitdaOfCostsByNature_IsRefusedOnlyInTheColumnItsFactsProve()
    {
        var seed = await Seed("PHN");
        PharmaNutra(seed, 2025, 34_212, pretax: 30_189);
        seed.Ifrs(
            PharmaNutraReport,
            2024,
            ("Revenue", 115_498),
            ("OtherIncome", 1_413),
            ("RawMaterialsAndConsumablesUsed", 4_965),
            ("ChangesInInventoriesOfFinishedGoodsAndWorkInProgress", 1_415),
            ("ServicesExpense", 69_166),
            ("EmployeeBenefitsExpense", 8_036),
            ("OtherExpenseByNature", 2_288),
            ("ProfitLossFromOperatingActivities", 31_041),
            ("AdjustmentsForDepreciationAndAmortisationExpense", 3_928),
            ("FinanceCosts", 1_622),
            ("FinanceIncome", 1_410),
            ("ProfitLossBeforeTax", 27_161)
        );
        await SaveAsync();

        (await Incomes(seed.Issuer))
            .Should()
            .BeEquivalentTo([(PharmaNutraReport, 2024, 31_041_000m)]);
    }

    // The same statement with the depreciation above the operating profit, as IFRS has it.
    [Fact]
    public async Task Consolidated_CostsByNatureWithDepreciationAboveTheProfit_KeepsIt()
    {
        var seed = await Seed("PHN");
        PharmaNutra(seed, 2025, 30_312, pretax: 30_189);
        await SaveAsync();

        (await Incomes(seed.Issuer)).Should().ContainSingle();
    }

    // B Communications' cost of sales holds its depreciation: revenue less it is the operating
    // profit, and the profit reaches the profit before tax without the charge (USD column, 2017).
    [Fact]
    public async Task Consolidated_DepreciationInsideCostOfSales_KeepsIt()
    {
        var seed = await Seed("BCOM");
        seed.Ifrs(
            "0001213900-18-006381",
            2017,
            ("Revenue", 2_823_000),
            ("CostOfSales", 2_360_000),
            ("ProfitLossFromOperatingActivities", 463_000),
            ("DepreciationAndAmortisationExpense", 611_000),
            ("FinanceCosts", 169_000),
            ("FinanceIncome", 20_000),
            ("OtherOperatingIncomeExpense", -43_000),
            ("ProfitLossBeforeTax", 313_000)
        );
        await SaveAsync();

        (await Incomes(seed.Issuer)).Should().ContainSingle();
    }

    // Nutrien's total expenses by nature hold its depreciation.
    [Fact]
    public async Task Consolidated_DepreciationInsideTotalExpensesByNature_KeepsIt()
    {
        var seed = await Seed("NTR");
        foreach (
            var (year, revenue, expenses, income, charge, finance, other, pretax) in new[]
            {
                (2022, 37_884, 27_075, 10_809, 2_012, 563, -204, 10_246),
                (2023, 29_056, 26_311, 2_745, 2_169, 793, -548, 1_952),
            }
        )
            seed.Ifrs(
                "0001193125-24-055096",
                year,
                ("RevenueFromContractsWithCustomers", revenue * 1_000m),
                ("ExpenseByNature", expenses * 1_000m),
                ("ProfitLossFromOperatingActivities", income * 1_000m),
                ("DepreciationAndAmortisationExpense", charge * 1_000m),
                ("AdjustmentsForDepreciationAndAmortisationExpense", charge * 1_000m),
                ("FinanceCosts", finance * 1_000m),
                ("OtherOperatingIncomeExpense", other * 1_000m),
                ("ProfitLossBeforeTax", pretax * 1_000m)
            );
        await SaveAsync();

        (await Incomes(seed.Issuer)).Should().HaveCount(2);
    }

    // Revenue less costs equals the figure in the first column and not in the second, so the line
    // is not that difference, whatever the first column's other lines add up to.
    [Fact]
    public async Task Consolidated_RevenueLessCostsInOneColumnOnly_KeepsIt()
    {
        var seed = await Seed("ONE-COLUMN");
        Rogers2024(seed, "one-column");
        seed.Ifrs(
            "one-column",
            2023,
            ("RevenueFromContractsWithCustomers", 19_308_000),
            ("CostOfSales", 10_727_000),
            ("ProfitLossFromOperatingActivities", 4_460_000)
        );
        await SaveAsync();

        (await Incomes(seed.Issuer)).Should().HaveCount(2);
    }

    // A concept does not say where its line stands. Here the gain, or the cost below the profit, is
    // as large as the depreciation the expenses already hold, and the genuine profit of 200 would
    // pass for one before depreciation: 200 - 20 + 30 - 30 is the profit before tax either way.
    [Theory]
    [InlineData("OtherOperatingIncomeExpense", 30, 20, 180)]
    [InlineData("GainsOnDisposalsOfPropertyPlantAndEquipment", 30, 20, 180)]
    [InlineData("FinanceIncome", 30, 20, 180)]
    [InlineData("ImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLoss", 30, 20, 150)]
    [InlineData(
        "ShareOfProfitLossOfAssociatesAndJointVenturesAccountedForUsingEquityMethod",
        -30,
        20,
        150
    )]
    [InlineData("OtherGainsLosses", -30, 20, 150)]
    [InlineData("InterestExpense", 30, 0, 170)]
    [InlineData("FinanceIncomeCost", -30, 0, 170)]
    public async Task Consolidated_LineAsLargeAsTheChargeWithoutAProvenPlace_KeepsTheProfit(
        string tag,
        int amount,
        int financeCosts,
        int pretax
    )
    {
        var seed = await Seed("PLACEMENT");
        seed.Ifrs(
            "placement",
            2024,
            ("Revenue", 1_000),
            ("ExpenseByNature", 800),
            ("ProfitLossFromOperatingActivities", 200),
            ("DepreciationAndAmortisationExpense", 30),
            ("FinanceCosts", financeCosts),
            (tag, amount),
            ("ProfitLossBeforeTax", pretax)
        );
        await SaveAsync();

        (await Incomes(seed.Issuer)).Should().ContainSingle();
    }

    // Two such lines can add up to the charge as well.
    [Fact]
    public async Task Consolidated_LinesThatAddUpToTheCharge_KeepTheProfit()
    {
        var seed = await Seed("PLACEMENT");
        seed.Ifrs(
            "placement",
            2024,
            ("Revenue", 1_000),
            ("ExpenseByNature", 800),
            ("ProfitLossFromOperatingActivities", 200),
            ("DepreciationAndAmortisationExpense", 30),
            ("FinanceCosts", 20),
            ("FinanceIncome", 18),
            ("OtherOperatingIncomeExpense", 12),
            ("ProfitLossBeforeTax", 180)
        );
        await SaveAsync();

        (await Incomes(seed.Issuer)).Should().ContainSingle();
    }

    // Stated to the unit, a difference of 400 on 1,000,000 is not rounding, in either sum.
    [Theory]
    [InlineData(0, 0.4, 0)]
    [InlineData(0, 0, 0.4)]
    [InlineData(int.MaxValue, 0.001, 0)]
    [InlineData(int.MaxValue, 0, 0.001)]
    [InlineData(null, 0.001, 0)]
    [InlineData(null, 0, 0.001)]
    [InlineData(-28, 0.001, 0)]
    // In thousands, the five or so figures of a sum miss by less than three units between them.
    [InlineData(-3, 4, 0)]
    [InlineData(-3, 0, 4)]
    // As coarse as the charge itself, the figures tell nothing apart.
    [InlineData(-6, 0, 0)]
    public async Task Consolidated_DifferenceBeyondTheStatedPrecision_KeepsIt(
        int? decimals,
        double costGap,
        double pretaxGap
    )
    {
        var seed = await Seed("PRECISION");
        Ebitda(seed, decimals, (decimal)costGap, (decimal)pretaxGap);
        await SaveAsync();

        (await Incomes(seed.Issuer)).Should().ContainSingle();
    }

    [Theory]
    [InlineData(0, 0.001, 0.001)]
    [InlineData(-3, 1, 1)]
    [InlineData(-3, -1, -1)]
    [InlineData(int.MaxValue, 0, 0)]
    [InlineData(null, 0, 0)]
    [InlineData(-28, 0, 0)]
    public async Task Consolidated_DifferenceWithinTheStatedPrecision_RefusesIt(
        int? decimals,
        double costGap,
        double pretaxGap
    )
    {
        var seed = await Seed("PRECISION");
        Ebitda(seed, decimals, (decimal)costGap, (decimal)pretaxGap);
        await SaveAsync();

        (await Incomes(seed.Issuer)).Should().BeEmpty();
    }

    // Each figure brings its own precision: one coarse line widens the sum by its half unit only,
    // and a line stated as zero by none it does not declare.
    [Theory]
    [InlineData("FinanceCosts", 100, -4, 5, true)]
    [InlineData("FinanceCosts", 100, -4, 6, false)]
    [InlineData("OtherOperatingIncomeExpense", 0, null, 1, false)]
    [InlineData("OtherOperatingIncomeExpense", 0, 0, 0, true)]
    [InlineData("OtherOperatingIncomeExpense", -7, 0, 0, true)]
    public async Task Consolidated_OneLinesPrecision_CountsForThatLine(
        string tag,
        int amount,
        int? decimals,
        int gap,
        bool refused
    )
    {
        var seed = await Seed("PRECISION");
        var gain = tag == "OtherOperatingIncomeExpense" ? amount : 0;
        Ebitda(seed, 0, 0, gain + gap, financeCosts: tag != "FinanceCosts");
        seed.IfrsFact("ebitda", 2024, tag, amount, decimals: decimals);
        await SaveAsync();

        (await Incomes(seed.Issuer)).Should().HaveCount(refused ? 0 : 1);
    }

    // A charge tagged below zero is still a charge.
    [Fact]
    public async Task Consolidated_ChargeTaggedBelowZero_IsDeducted()
    {
        var seed = await Seed("NEGATIVE");
        Ebitda(seed, 0, 0, 0, charge: -300);
        await SaveAsync();

        (await Incomes(seed.Issuer)).Should().BeEmpty();
    }

    // Revenue 3,000 less costs of 2,000 is the 1,000 tagged, and 300 of depreciation and 100 of
    // finance costs part it from a profit before tax of 600; all in thousands, off by the gaps.
    private static void Ebitda(
        Seeder seed,
        int? decimals,
        decimal costGap,
        decimal pretaxGap,
        bool financeCosts = true,
        decimal charge = 300
    )
    {
        foreach (
            var (tag, value) in new[]
            {
                ("Revenue", 3_000m),
                ("CostOfSales", 2_000m + costGap),
                ("ProfitLossFromOperatingActivities", 1_000m),
                ("DepreciationAndAmortisationExpense", charge),
                ("ProfitLossBeforeTax", 600m + pretaxGap),
            }
        )
            seed.IfrsFact("ebitda", 2024, tag, value, decimals: decimals);
        if (financeCosts)
            seed.IfrsFact("ebitda", 2024, "FinanceCosts", 100, decimals: decimals);
    }

    // A bank or an insurer states no operating cost line, so nothing shows what its figure is,
    // even where it stands above a depreciation line.
    [Fact]
    public async Task Consolidated_BankWithoutOperatingCosts_KeepsIt()
    {
        var seed = await Seed("BANK");
        seed.Ifrs(
            "bank",
            2024,
            ("Revenue", 5_000),
            ("ProfitLossFromOperatingActivities", 2_000),
            ("DepreciationAndAmortisationExpense", 300),
            ("ProfitLossBeforeTax", 1_700)
        );
        await SaveAsync();

        (await Incomes(seed.Issuer)).Should().ContainSingle();
    }

    // The charge has to be the consolidated one, in the figure's own unit, filing and issuer.
    [Theory]
    [InlineData("segment", "USD", Rogers2026, false)]
    [InlineData("", "EUR", Rogers2026, false)]
    [InlineData("", "USD", "another-filing", false)]
    [InlineData("", "USD", Rogers2026, true)]
    public async Task Consolidated_ChargeOfAnotherScope_ProvesNothing(
        string dimension,
        string unit,
        string accession,
        bool anotherIssuer
    )
    {
        var seed = await Seed("RCI");
        var other = new EquityIssuer { Name = "Other" };
        DbContext.Add(other);
        Rogers2024(seed, Rogers2026, charge: false);
        seed.IfrsFact(
            accession,
            2024,
            "DepreciationAndAmortisationExpense",
            4_616_000,
            dimension,
            unit,
            anotherIssuer ? other.Id : null
        );
        await SaveAsync();

        (await Incomes(seed.Issuer)).Should().ContainSingle();
    }

    private const string Rogers2026 = "0000733099-26-000009";
    private static readonly DateOnly StatementFiled = new(2026, 3, 6);
    private const string PharmaNutraReport = "pharmanutra-2025";

    private static void Rogers2025(Seeder seed, string accession) =>
        seed.Ifrs(
            accession,
            2025,
            ("RevenueFromContractsWithCustomers", 21_712_000),
            ("CostOfSales", 11_892_000),
            ("ProfitLossFromOperatingActivities", 9_820_000),
            ("DepreciationAndAmortisationExpense", 4_802_000),
            ("AdjustmentsForDepreciationAndAmortisationExpense", 4_802_000),
            ("ExpenseOfRestructuringActivities", 439_000),
            ("FinanceCosts", 2_043_000),
            ("OtherOperatingIncomeExpense", 5_021_000),
            ("ProfitLossBeforeTax", 7_626_000)
        );

    private static void Rogers2024(Seeder seed, string accession, bool charge = true)
    {
        seed.Ifrs(
            accession,
            2024,
            ("RevenueFromContractsWithCustomers", 20_604_000),
            ("CostOfSales", 10_987_000),
            ("ProfitLossFromOperatingActivities", 9_617_000),
            ("ExpenseOfRestructuringActivities", 406_000),
            ("FinanceCosts", 2_295_000),
            ("OtherOperatingIncomeExpense", 6_000),
            ("ProfitLossBeforeTax", 2_306_000)
        );
        if (charge)
            seed.Ifrs(accession, 2024, ("DepreciationAndAmortisationExpense", 4_616_000));
    }

    private static void PharmaNutra(Seeder seed, int year, decimal income, decimal pretax) =>
        seed.Ifrs(
            PharmaNutraReport,
            year,
            ("Revenue", 131_687),
            ("OtherIncome", 2_281),
            ("RawMaterialsAndConsumablesUsed", 6_240),
            ("ChangesInInventoriesOfFinishedGoodsAndWorkInProgress", -1_841),
            ("ServicesExpense", 84_407),
            ("EmployeeBenefitsExpense", 9_268),
            ("OtherExpenseByNature", 1_682),
            ("ProfitLossFromOperatingActivities", income),
            ("AdjustmentsForDepreciationAndAmortisationExpense", 3_900),
            ("FinanceCosts", 1_088),
            ("FinanceIncome", 965),
            ("ProfitLossBeforeTax", pretax)
        );

    [Fact]
    public async Task WarmCatalogAndFallback_MatchOnMultiIssuerBatchWithCrossIssuerCollisions()
    {
        var concepts = await SeedAllMistagConcepts();
        var vici = new EquityIssuer { Name = "VICI-Mistag" };
        var aapl = new EquityIssuer { Name = "AAPL-Clean" };
        var collision = new EquityIssuer { Name = "Collision-NoExpenseTotal" };
        var ifrsIssuer = new EquityIssuer { Name = "IFRS-Issuer" };
        DbContext.AddRange(vici, aapl, collision, ifrsIssuer);
        await SaveAsync();

        var viciSeed = new Seeder(DbContext, vici, concepts);
        var aaplSeed = new Seeder(DbContext, aapl, concepts);
        var collisionSeed = new Seeder(DbContext, collision, concepts);
        var ifrsSeed = new Seeder(DbContext, ifrsIssuer, concepts);

        // Same accession and same values across distinct issuers: issuer A's expense total must
        // never refuse issuer C's operating income, and issuer B's clean income stays.
        const string sharedAcc = "0009999999-21-000001";
        viciSeed.Year(sharedAcc, 2020, revenue: 1_000, operatingCosts: 300, income: 300);
        viciSeed.Year("0009999999-20-000001", 2019, revenue: 900, operatingCosts: 250, income: 650);

        aaplSeed.Year(sharedAcc, 2020, revenue: 1_000, operatingCosts: 300, income: 700);
        collisionSeed.Year(sharedAcc, 2020, revenue: 1_000, income: 300);

        // IFRS filer: one mis-tagged filing and one clean filing.
        ifrsSeed.IfrsYear("ifrs-mistag", 2020, revenue: 500, operatingExpenses: 120, income: 120);
        ifrsSeed.IfrsYear("ifrs-clean", 2021, revenue: 550, operatingExpenses: 120, income: 430);
        await SaveAsync();

        using var catalog = await WarmCatalogAsync();
        var cold = new FinancialFactRepository(DbContext);
        var warm = new FinancialFactRepository(DbContext, catalog);
        var coldStatement = new StatementFactRepository(DbContext);
        var warmStatement = new StatementFactRepository(DbContext, catalog);

        var issuerIds = new[] { vici.Id, aapl.Id, collision.Id, ifrsIssuer.Id };
        var incomeLines = await new FinancialConceptRepository(DbContext).Resolve(
            [FactTaxonomy.UsGaap, FactTaxonomy.IfrsFull],
            ["OperatingIncomeLoss", "ProfitLossFromOperatingActivities"]
        );

        var expectedBatch = await BatchIncomes(cold.GetConsolidatedByIssuerIds(issuerIds));
        expectedBatch
            .Should()
            .BeEquivalentTo([
                (vici.Id, "0009999999-20-000001", 2019, 650_000m),
                (aapl.Id, sharedAcc, 2020, 700_000m),
                (collision.Id, sharedAcc, 2020, 300_000m),
                (ifrsIssuer.Id, "ifrs-clean", 2021, 430_000m),
            ]);

        foreach (
            var read in new[]
            {
                warm.GetConsolidatedByIssuerIds(issuerIds),
                cold.GetConsolidatedByIssuerIds(issuerIds, incomeLines),
                warm.GetConsolidatedByIssuerIds(issuerIds, incomeLines),
                coldStatement.GetConsolidatedByIssuerIds(issuerIds),
                warmStatement.GetConsolidatedByIssuerIds(issuerIds),
                warmStatement.GetConsolidatedByIssuerIds(issuerIds, incomeLines),
            }
        )
        {
            (await BatchIncomes(read)).Should().BeEquivalentTo(expectedBatch);
        }

        foreach (var issuerId in issuerIds)
        {
            var coldWithheld = await cold.GetWithheldConsolidatedIds(issuerId).ToListAsync();
            var warmWithheld = await warm.GetWithheldConsolidatedIds(issuerId).ToListAsync();
            warmWithheld.Should().BeEquivalentTo(coldWithheld);

            var coldMistag = await cold.GetOperatingIncomeMistagIds(issuerId).ToListAsync();
            var warmMistag = await warm.GetOperatingIncomeMistagIds(issuerId).ToListAsync();
            warmMistag.Should().BeEquivalentTo(coldMistag);
        }
    }

    [Fact]
    public async Task WarmCatalogAndFallback_MatchOnDimensionalExpenseSpanUnitKnownOnAndSixK()
    {
        var concepts = await SeedAllMistagConcepts();
        var issuer = new EquityIssuer { Name = "EdgeCases" };
        DbContext.Add(issuer);
        await SaveAsync();
        var seed = new Seeder(DbContext, issuer, concepts);

        // 1. Dimensional-only expense total matching consolidated operating income: must NOT refuse.
        seed.CustomFact("dim-only", "Revenues", 2020, 1_000, dimensionsKey: "");
        seed.CustomFact("dim-only", "OperatingIncomeLoss", 2020, 300, dimensionsKey: "");
        seed.CustomFact("dim-only", "OperatingCostsAndExpenses", 2020, 300, dimensionsKey: "seg-a");

        // 2. Different span for expense total (Q4 instead of full year): must NOT refuse.
        seed.CustomFact("diff-span", "Revenues", 2021, 1_000);
        seed.CustomFact("diff-span", "OperatingIncomeLoss", 2021, 300);
        seed.CustomFact(
            "diff-span",
            "OperatingCostsAndExpenses",
            2021,
            300,
            periodStart: new DateOnly(2021, 10, 1),
            periodEnd: new DateOnly(2021, 12, 31)
        );

        // 3. Different unit for expense total (EUR vs USD): must NOT refuse.
        seed.CustomFact("diff-unit", "Revenues", 2022, 1_000, unit: "USD");
        seed.CustomFact("diff-unit", "OperatingIncomeLoss", 2022, 300, unit: "USD");
        seed.CustomFact("diff-unit", "OperatingCostsAndExpenses", 2022, 300, unit: "EUR");

        // 4. KnownOn: revenue evidence filed after the as-of date. Before the revenue filing date,
        // there is no revenue proof so the operating income stands; after it, the mis-tag is refused.
        var beforeEvidence = new DateOnly(2024, 3, 1);
        seed.CustomFact(
            "asof-filing",
            "OperatingIncomeLoss",
            2023,
            300,
            filedDate: new DateOnly(2024, 2, 20)
        );
        seed.CustomFact(
            "asof-filing",
            "OperatingCostsAndExpenses",
            2023,
            300,
            filedDate: new DateOnly(2024, 2, 20)
        );
        seed.CustomFact(
            "asof-filing",
            "Revenues",
            2023,
            1_000,
            filedDate: new DateOnly(2024, 3, 15)
        );

        // 5. 6-K statement-table rows: excluded by FinancialFactRepository, included and gated by
        // StatementFactRepository.
        seed.CustomFact("sixk-mistag", "Revenues", 2023, 800, form: StatementTableForms.SixK);
        seed.CustomFact(
            "sixk-mistag",
            "OperatingCostsAndExpenses",
            2023,
            250,
            form: StatementTableForms.SixK
        );
        seed.CustomFact(
            "sixk-mistag",
            "OperatingIncomeLoss",
            2023,
            250,
            form: StatementTableForms.SixK
        );
        seed.CustomFact("sixk-clean", "Revenues", 2024, 900, form: StatementTableForms.SixK);
        seed.CustomFact(
            "sixk-clean",
            "OperatingCostsAndExpenses",
            2024,
            250,
            form: StatementTableForms.SixK
        );
        seed.CustomFact(
            "sixk-clean",
            "OperatingIncomeLoss",
            2024,
            650,
            form: StatementTableForms.SixK
        );
        await SaveAsync();

        using var catalog = await WarmCatalogAsync();
        var incomeLine = await new FinancialConceptRepository(DbContext).Resolve(
            [FactTaxonomy.UsGaap],
            ["OperatingIncomeLoss"]
        );

        var cold = new FinancialFactRepository(DbContext);
        var warm = new FinancialFactRepository(DbContext, catalog);
        var coldStatement = new StatementFactRepository(DbContext);
        var warmStatement = new StatementFactRepository(DbContext, catalog);

        // Full date range on FinancialFactRepository: asof-filing refused, 6-K excluded, 1-3 kept.
        var coldAll = await Incomes(cold.GetConsolidatedByIssuerId(issuer.Id));
        coldAll
            .Select(r => r.Item1)
            .Should()
            .BeEquivalentTo(["dim-only", "diff-span", "diff-unit"]);
        (await Incomes(warm.GetConsolidatedByIssuerId(issuer.Id))).Should().BeEquivalentTo(coldAll);
        (await Incomes(warm.GetConsolidatedByIssuerId(issuer.Id, incomeLine)))
            .Should()
            .BeEquivalentTo(coldAll);
        (await warm.GetOperatingIncomeMistagIds(issuer.Id).ToListAsync())
            .Should()
            .BeEquivalentTo(await cold.GetOperatingIncomeMistagIds(issuer.Id).ToListAsync());

        // KnownOn before revenue evidence: asof-filing kept on both cold and warm!
        var coldAsOf = await Incomes(
            cold.KnownOn(beforeEvidence).GetConsolidatedByIssuerId(issuer.Id)
        );
        coldAsOf
            .Select(r => r.Item1)
            .Should()
            .BeEquivalentTo(["dim-only", "diff-span", "diff-unit", "asof-filing"]);
        (await Incomes(warm.KnownOn(beforeEvidence).GetConsolidatedByIssuerId(issuer.Id)))
            .Should()
            .BeEquivalentTo(coldAsOf);
        (
            await Incomes(
                warm.KnownOn(beforeEvidence).GetConsolidatedByIssuerId(issuer.Id, incomeLine)
            )
        )
            .Should()
            .BeEquivalentTo(coldAsOf);
        (await warm.KnownOn(beforeEvidence).GetOperatingIncomeMistagIds(issuer.Id).ToListAsync())
            .Should()
            .BeEmpty();

        // StatementFactRepository includes 6-K and refuses only sixk-mistag (plus asof-filing).
        var coldStmt = await Incomes(coldStatement.GetConsolidatedByIssuerId(issuer.Id));
        coldStmt
            .Select(r => r.Item1)
            .Should()
            .BeEquivalentTo(["dim-only", "diff-span", "diff-unit", "sixk-clean"]);
        (await Incomes(warmStatement.GetConsolidatedByIssuerId(issuer.Id)))
            .Should()
            .BeEquivalentTo(coldStmt);
        (await Incomes(warmStatement.GetConsolidatedByIssuerId(issuer.Id, incomeLine)))
            .Should()
            .BeEquivalentTo(coldStmt);
        (await warmStatement.GetOperatingIncomeMistagIds(issuer.Id).ToListAsync())
            .Should()
            .BeEquivalentTo(
                await coldStatement.GetOperatingIncomeMistagIds(issuer.Id).ToListAsync()
            );
    }

    [Fact]
    public async Task WarmCatalog_InsideActiveEfTransaction_BypassesCatalogAndSeesUncommittedFacts()
    {
        var seed = await Seed("TxIssuer");
        using var catalog = await WarmCatalogAsync();

        await using var tx = await DbContext.Database.BeginTransactionAsync();
        seed.IfrsYear("tx-ifrs-mistag", 2024, revenue: 500, operatingExpenses: 120, income: 120);
        await SaveAsync();

        var cold = new FinancialFactRepository(DbContext);
        var warm = new FinancialFactRepository(DbContext, catalog);

        // Even with a fresh, complete catalog snapshot, an active EF transaction must
        // bypass the catalog and use SQL concept subqueries.
        warm.GetOperatingIncomeMistagIds(seed.Issuer.Id)
            .ToQueryString()
            .Should()
            .Contain("\"FinancialConcept\"");

        var coldMistag = await cold.GetOperatingIncomeMistagIds(seed.Issuer.Id).ToListAsync();
        var warmMistag = await warm.GetOperatingIncomeMistagIds(seed.Issuer.Id).ToListAsync();
        coldMistag.Should().ContainSingle();
        warmMistag.Should().BeEquivalentTo(coldMistag);

        await tx.RollbackAsync();
    }

    [Fact]
    public async Task WarmCatalog_OnPartialUsGaapSnapshot_FallsBackToSqlWhenIfrsMistagCommittedLater()
    {
        var issuer = new EquityIssuer { Name = "PartialCatalogIfrs" };
        var usGaapConcepts = OperatingIncomeMistag
            .StandardConceptPairs.Where(pair => pair.Taxonomy == FactTaxonomy.UsGaap)
            .Select(pair => new FinancialConcept
            {
                Taxonomy = pair.Taxonomy,
                Tag = pair.Tag,
                Label = pair.Tag,
            })
            .ToList();
        DbContext.Add(issuer);
        DbContext.AddRange(usGaapConcepts);
        await SaveAsync();

        // Warm the catalog while only US-GAAP concepts exist: snapshot is fresh, but incomplete
        // across the standard pairs so TryResolveConceptIds must return false.
        using var catalog = await WarmCatalogAsync();
        catalog.TryGetSnapshot(out var snapshot).Should().BeTrue();
        OperatingIncomeMistag
            .TryResolveConceptIds(snapshot, static k => k.Id, out _)
            .Should()
            .BeFalse();

        // Commit IFRS concepts and an IFRS mis-tag + clean filing outside any transaction,
        // without invalidating the catalog.
        var ifrsConcepts = new[]
        {
            "Revenue",
            "ProfitLossFromOperatingActivities",
            "OperatingExpenseExcludingCostOfSales",
        }
            .Select(tag => new FinancialConcept
            {
                Taxonomy = FactTaxonomy.IfrsFull,
                Tag = tag,
                Label = tag,
            })
            .ToDictionary(c => (c.Taxonomy, c.Tag));
        DbContext.AddRange(ifrsConcepts.Values);
        await SaveAsync();

        var seed = new Seeder(DbContext, issuer, ifrsConcepts);
        seed.IfrsYear("ifrs-mistag", 2024, revenue: 500, operatingExpenses: 120, income: 120);
        seed.IfrsYear("ifrs-clean", 2025, revenue: 550, operatingExpenses: 120, income: 430);
        await SaveAsync();

        var cold = new FinancialFactRepository(DbContext);
        var warm = new FinancialFactRepository(DbContext, catalog);
        var ifrsIncomeLine = await new FinancialConceptRepository(DbContext).Resolve(
            [FactTaxonomy.IfrsFull],
            ["ProfitLossFromOperatingActivities"]
        );

        warm.GetOperatingIncomeMistagIds(issuer.Id)
            .ToQueryString()
            .Should()
            .Contain("\"FinancialConcept\"");

        var expected = await BatchIncomes(cold.GetConsolidatedByIssuerId(issuer.Id));
        expected.Should().BeEquivalentTo([(issuer.Id, "ifrs-clean", 2025, 430_000m)]);

        foreach (
            var read in new[]
            {
                warm.GetConsolidatedByIssuerId(issuer.Id),
                warm.GetConsolidatedByIssuerIds([issuer.Id]),
                warm.GetConsolidatedByIssuerId(issuer.Id, ifrsIncomeLine),
                warm.GetConsolidatedByIssuerIds([issuer.Id], ifrsIncomeLine),
            }
        )
        {
            (await BatchIncomes(read)).Should().BeEquivalentTo(expected);
        }

        var coldMistag = await cold.GetOperatingIncomeMistagIds(issuer.Id).ToListAsync();
        coldMistag.Should().ContainSingle();
        (await warm.GetOperatingIncomeMistagIds(issuer.Id).ToListAsync())
            .Should()
            .BeEquivalentTo(coldMistag);
        (await warm.GetWithheldConsolidatedIds(issuer.Id).ToListAsync())
            .Should()
            .BeEquivalentTo(await cold.GetWithheldConsolidatedIds(issuer.Id).ToListAsync());
    }

    // The issuer's operating incomes. The reads of one issuer and of several agree, and so do those
    // that name only this line, both on the cold fallback path and with a warm concept catalog.
    private async Task<List<(string, int, decimal)>> Incomes(EquityIssuer issuer)
    {
        using var catalog = await WarmCatalogAsync();
        var cold = new FinancialFactRepository(DbContext);
        var warm = new FinancialFactRepository(DbContext, catalog);
        var warmStatement = new StatementFactRepository(DbContext, catalog);
        var line = await new FinancialConceptRepository(DbContext).Resolve(
            [FactTaxonomy.UsGaap, FactTaxonomy.IfrsFull],
            ["OperatingIncomeLoss", "ProfitLossFromOperatingActivities"]
        );
        // Confirm the seeded test DB exercises the warm uuid[] path rather than silently falling back.
        warm.GetConsolidatedByIssuerId(issuer.Id, line)
            .ToQueryString()
            .Should()
            .NotContain("\"FinancialConcept\"");
        var incomes = await Incomes(cold.GetConsolidatedByIssuerId(issuer.Id));
        foreach (
            var read in new[]
            {
                cold.GetConsolidatedByIssuerIds([issuer.Id]),
                cold.GetConsolidatedByIssuerId(issuer.Id, line),
                cold.GetConsolidatedByIssuerIds([issuer.Id], line),
                warm.GetConsolidatedByIssuerId(issuer.Id),
                warm.GetConsolidatedByIssuerIds([issuer.Id]),
                warm.GetConsolidatedByIssuerId(issuer.Id, line),
                warm.GetConsolidatedByIssuerIds([issuer.Id], line),
                warmStatement.GetConsolidatedByIssuerId(issuer.Id, line),
            }
        )
            (await Incomes(read)).Should().BeEquivalentTo(incomes);
        (await warm.GetWithheldConsolidatedIds(issuer.Id).ToListAsync())
            .Should()
            .BeEquivalentTo(await cold.GetWithheldConsolidatedIds(issuer.Id).ToListAsync());
        (await warm.GetOperatingIncomeMistagIds(issuer.Id).ToListAsync())
            .Should()
            .BeEquivalentTo(await cold.GetOperatingIncomeMistagIds(issuer.Id).ToListAsync());
        return incomes;
    }

    private async Task<FinancialConceptCatalog> WarmCatalogAsync()
    {
        var catalog = new FinancialConceptCatalog(async ct =>
        {
            await using var ctx = Fixture.CreateDbContext();
            var taxonomies = FinancialConceptCatalog.StandardTaxonomies;
            return await ctx.Set<FinancialConcept>()
                .AsNoTracking()
                .Where(c => taxonomies.Contains(c.Taxonomy))
                .Select(c => new ConceptKey(c.Id, c.Taxonomy, c.Tag))
                .ToListAsync(ct);
        });
        _ = await catalog.GetSnapshotAsync();
        return catalog;
    }

    private static async Task<List<(Guid, string, int, decimal)>> BatchIncomes(
        IQueryable<FinancialFact> facts
    )
    {
        var rows = await facts
            .Where(f =>
                f.FinancialConcept.Tag == "OperatingIncomeLoss"
                || f.FinancialConcept.Tag == "ProfitLossFromOperatingActivities"
            )
            .Select(f => new
            {
                f.EquityIssuerId,
                f.AccessionNumber,
                f.FiscalYear,
                f.Value,
            })
            .ToListAsync();
        return rows.Select(f => (f.EquityIssuerId, f.AccessionNumber, f.FiscalYear, f.Value))
            .ToList();
    }

    private static async Task<List<(string, int, decimal)>> Incomes(IQueryable<FinancialFact> facts)
    {
        var rows = await facts
            .Where(f =>
                f.FinancialConcept.Tag == "OperatingIncomeLoss"
                || f.FinancialConcept.Tag == "ProfitLossFromOperatingActivities"
            )
            .Select(f => new
            {
                f.AccessionNumber,
                f.FiscalYear,
                f.Value,
            })
            .ToListAsync();
        return rows.Select(f => (f.AccessionNumber, f.FiscalYear, f.Value)).ToList();
    }

    private async Task SaveAsync() => await DbContext.SaveChangesAsync();

    private async Task<
        Dictionary<(FactTaxonomy Taxonomy, string Tag), FinancialConcept>
    > SeedAllMistagConcepts()
    {
        var concepts = OperatingIncomeMistag
            .StandardConceptPairs.Select(pair => new FinancialConcept
            {
                Taxonomy = pair.Taxonomy,
                Tag = pair.Tag,
                Label = pair.Tag,
            })
            .ToDictionary(c => (c.Taxonomy, c.Tag));
        DbContext.AddRange(concepts.Values);
        await DbContext.SaveChangesAsync();
        return concepts;
    }

    // The fixture resets the database before each test, so every test adds every standard mistag
    // concepts to exercise the warm catalog path alongside the cold SQL fallback.
    private async Task<Seeder> Seed(string name)
    {
        var issuer = new EquityIssuer { Name = name };
        DbContext.Add(issuer);
        var concepts = await SeedAllMistagConcepts();
        return new Seeder(DbContext, issuer, concepts);
    }

    // An SEC accession carries its filing year ("0001705696-21-000030" was filed in 2021).
    private static DateOnly FiledOn(string accession, int year)
    {
        var parts = accession.Split('-');
        return parts.Length == 3 && int.TryParse(parts[1], out var filed)
            ? new DateOnly(2000 + filed, 2, 20)
            : new DateOnly(year + 1, 2, 20);
    }

    private sealed class Seeder(
        DbContext context,
        EquityIssuer issuer,
        Dictionary<(FactTaxonomy Taxonomy, string Tag), FinancialConcept> concepts
    )
    {
        public EquityIssuer Issuer => issuer;

        public Guid IncomeId => concepts[(FactTaxonomy.UsGaap, "OperatingIncomeLoss")].Id;

        public void Year(
            string accession,
            int year,
            decimal? revenue,
            decimal income,
            decimal? operatingCosts = null,
            decimal? operatingExpenses = null,
            decimal? costsAndExpenses = null
        )
        {
            Add(FactTaxonomy.UsGaap, "Revenues", accession, year, revenue);
            Add(FactTaxonomy.UsGaap, "OperatingIncomeLoss", accession, year, income);
            Add(FactTaxonomy.UsGaap, "OperatingCostsAndExpenses", accession, year, operatingCosts);
            Add(FactTaxonomy.UsGaap, "OperatingExpenses", accession, year, operatingExpenses);
            Add(FactTaxonomy.UsGaap, "CostsAndExpenses", accession, year, costsAndExpenses);
        }

        public void Income(string accession, int year, decimal value, string dimension) =>
            Add(FactTaxonomy.UsGaap, "OperatingIncomeLoss", accession, year, value, dimension);

        public void IfrsYear(
            string accession,
            int year,
            decimal revenue,
            decimal operatingExpenses,
            decimal income
        )
        {
            Add(FactTaxonomy.IfrsFull, "Revenue", accession, year, revenue);
            Add(
                FactTaxonomy.IfrsFull,
                "OperatingExpenseExcludingCostOfSales",
                accession,
                year,
                operatingExpenses
            );
            Add(
                FactTaxonomy.IfrsFull,
                "ProfitLossFromOperatingActivities",
                accession,
                year,
                income
            );
        }

        public void Ifrs(
            string accession,
            int year,
            params (string Tag, decimal Thousands)[] figures
        )
        {
            foreach (var (tag, thousands) in figures)
                IfrsFact(accession, year, tag, thousands);
        }

        public ReportedFinancialStatement Statement(
            string accession,
            ReportedStatementPayload payload,
            bool limitedScope = false,
            bool parenthetical = false,
            EquityIssuer issuer = null,
            DocumentType form = null
        )
        {
            var filed = StatementFiled;
            form ??= DocumentType.FortyF;
            var content = new FileContent { Bytes = [1] };
            var statement = new ReportedFinancialStatement
            {
                EquityIssuerId = (issuer ?? Issuer).Id,
                Document = new Document
                {
                    Issuer = issuer ?? Issuer,
                    Content = new File
                    {
                        Name = accession,
                        Extension = "txt",
                        ContentType = "text/plain",
                        Size = content.Bytes.Length,
                        FileContent = content,
                    },
                    DocumentType = form,
                    AccessionNumber = accession,
                    ReportingDate = filed,
                    ReportingForDate = new DateOnly(2025, 12, 31),
                    LineCount = 1,
                },
                AccessionNumber = accession,
                Kind = ReportedStatementKind.Income,
                IsLimitedScope = limitedScope,
                IsParenthetical = parenthetical,
                RoleUri = "http://www.example.com/role/income",
                FiscalYear = 2025,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                PrimaryPeriodEnd = new DateOnly(2025, 12, 31),
                Form = form,
                FiledDate = filed,
                Scale = 1_000_000,
                Payload = JsonSerializer.Serialize(payload),
            };
            context.Add(statement);
            return statement;
        }

        public void IfrsFact(
            string accession,
            int year,
            string tag,
            decimal thousands,
            string dimension = "",
            string unit = "USD",
            Guid? issuerId = null,
            int? decimals = null
        ) =>
            Add(
                FactTaxonomy.IfrsFull,
                tag,
                accession,
                year,
                thousands,
                dimension,
                unit,
                issuerId,
                decimals
            );

        public void CustomFact(
            string accession,
            string tag,
            int year,
            decimal thousands,
            string dimensionsKey = "",
            string unit = "USD",
            DateOnly? periodStart = null,
            DateOnly? periodEnd = null,
            DateOnly? filedDate = null,
            DocumentType form = null
        )
        {
            context.Add(
                new FinancialFact
                {
                    EquityIssuerId = issuer.Id,
                    FinancialConceptId = concepts[(FactTaxonomy.UsGaap, tag)].Id,
                    Unit = unit,
                    Value = thousands * 1_000,
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = periodStart ?? new DateOnly(year, 1, 1),
                    PeriodEnd = periodEnd ?? new DateOnly(year, 12, 31),
                    FiscalYear = year,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    Form = form ?? DocumentType.TenK,
                    FiledDate = filedDate ?? FiledOn(accession, year),
                    AccessionNumber = accession,
                    DimensionsKey = dimensionsKey,
                }
            );
        }

        private void Add(
            FactTaxonomy taxonomy,
            string tag,
            string accession,
            int year,
            decimal? thousands,
            string dimension = "",
            string unit = "USD",
            Guid? issuerId = null,
            int? decimals = null
        )
        {
            if (thousands is not { } value)
                return;
            if (!concepts.ContainsKey((taxonomy, tag)))
            {
                concepts[(taxonomy, tag)] = new FinancialConcept { Taxonomy = taxonomy, Tag = tag };
                context.Add(concepts[(taxonomy, tag)]);
            }
            context.Add(
                new FinancialFact
                {
                    EquityIssuerId = issuerId ?? issuer.Id,
                    FinancialConceptId = concepts[(taxonomy, tag)].Id,
                    Unit = unit,
                    Value = value * 1_000,
                    Decimals = decimals,
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = new DateOnly(year, 1, 1),
                    PeriodEnd = new DateOnly(year, 12, 31),
                    FiscalYear = year,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    Form = DocumentType.TenK,
                    FiledDate = FiledOn(accession, year),
                    AccessionNumber = accession,
                    DimensionsKey = dimension,
                }
            );
        }
    }
}

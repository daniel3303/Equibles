using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// An operating income a filing tagged with its own expense total (OperatingIncomeMistag), on real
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

    // The issuer's operating incomes. The reads of one issuer and of several agree, and so do those that name only this
    // line: they return none of the totals that prove a figure wrong, yet are judged by them.
    private async Task<List<(string, int, decimal)>> Incomes(EquityIssuer issuer)
    {
        var facts = new FinancialFactRepository(DbContext);
        var line = await new FinancialConceptRepository(DbContext).Resolve(
            [FactTaxonomy.UsGaap],
            ["OperatingIncomeLoss"]
        );
        var incomes = await Incomes(facts.GetConsolidatedByIssuerId(issuer.Id));
        foreach (
            var read in new[]
            {
                facts.GetConsolidatedByIssuerIds([issuer.Id]),
                facts.GetConsolidatedByIssuerId(issuer.Id, line),
                facts.GetConsolidatedByIssuerIds([issuer.Id], line),
            }
        )
            (await Incomes(read)).Should().BeEquivalentTo(incomes);
        return incomes;
    }

    private static async Task<List<(string, int, decimal)>> Incomes(IQueryable<FinancialFact> facts)
    {
        var rows = await facts
            .Where(f => f.FinancialConcept.Tag == "OperatingIncomeLoss")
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

    // The fixture resets the database before each test, so every test adds its own concepts.
    private async Task<Seeder> Seed(string name)
    {
        var issuer = new EquityIssuer { Name = name };
        var concepts = new[]
        {
            "Revenues",
            "OperatingIncomeLoss",
            "OperatingCostsAndExpenses",
            "OperatingExpenses",
            "CostsAndExpenses",
        }
            .Select(tag => new FinancialConcept
            {
                Taxonomy = FactTaxonomy.UsGaap,
                Tag = tag,
                Label = tag,
            })
            .ToDictionary(c => c.Tag);
        DbContext.Add(issuer);
        DbContext.AddRange(concepts.Values);
        await DbContext.SaveChangesAsync();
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
        IReadOnlyDictionary<string, FinancialConcept> concepts
    )
    {
        public EquityIssuer Issuer => issuer;

        public Guid IncomeId => concepts["OperatingIncomeLoss"].Id;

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
            Add("Revenues", accession, year, revenue);
            Add("OperatingIncomeLoss", accession, year, income);
            Add("OperatingCostsAndExpenses", accession, year, operatingCosts);
            Add("OperatingExpenses", accession, year, operatingExpenses);
            Add("CostsAndExpenses", accession, year, costsAndExpenses);
        }

        public void Income(string accession, int year, decimal value, string dimension) =>
            Add("OperatingIncomeLoss", accession, year, value, dimension);

        private void Add(
            string tag,
            string accession,
            int year,
            decimal? thousands,
            string dimension = ""
        )
        {
            if (thousands is not { } value)
                return;
            context.Add(
                new FinancialFact
                {
                    EquityIssuerId = issuer.Id,
                    FinancialConceptId = concepts[tag].Id,
                    Unit = "USD",
                    Value = value * 1_000,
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

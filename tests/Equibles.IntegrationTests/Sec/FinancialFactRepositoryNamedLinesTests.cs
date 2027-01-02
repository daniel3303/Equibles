using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// A consolidated read of named lines leaves out the checks that cannot concern them, so it must hold for each line what
/// the read of every line holds. Every line an alias names is filed here at one figure, where every check that can
/// refuse a figure finds a reason to: a check that withheld a line it is not known to concern would tell the two apart.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinancialFactRepositoryNamedLinesTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    // One figure on every standard line makes each operating income equal to an expense total.
    // These are SEC filings, so no regulator-specific line is admissible in any of them.
    private const string OneFigure = "one-figure";

    // The same without the lines that show expenses by function, so its IFRS cost of sales is no whole cost either.
    private const string ByNature = "by-nature";

    // Operating incomes of their own, filed last: all standard lines stand.
    private const string Sound = "sound";

    private static readonly DateOnly BeforeSound = new(2025, 12, 31);

    private static readonly string[] ByFunctionTags =
    [
        "GrossProfit",
        "DistributionCosts",
        "AdministrativeExpense",
        "SellingGeneralAndAdministrativeExpense",
        "SalesAndMarketingExpense",
        "GeneralAndAdministrativeExpense",
    ];

    [Fact]
    public async Task Consolidated_OfOneNamedLine_HoldsWhatTheReadOfEveryLineHoldsOfIt()
    {
        var (issuerId, lines) = await Seed();
        var repository = new FinancialFactRepository(DbContext);
        var tagById = lines.ToDictionary(line => line.Id, line => line.Tag);

        var stored = await Read(repository.GetByIssuerId(issuerId));
        var whole = await Read(repository.GetConsolidatedByIssuerId(issuerId));

        var regulatorLines = lines
            .Where(line => RegulatorBalances.IsReserved(line.Taxonomy, line.Tag))
            .Select(line => line.Id)
            .ToHashSet();
        whole.Should().NotContain(fact => regulatorLines.Contains(fact.Line));
        stored
            .Where(fact => !regulatorLines.Contains(fact.Line))
            .Except(whole)
            .Select(fact => (fact.Filing, tagById[fact.Line]))
            .Should()
            .BeEquivalentTo([
                (OneFigure, "OperatingIncomeLoss"),
                (OneFigure, "ProfitLossFromOperatingActivities"),
                (ByNature, "OperatingIncomeLoss"),
                (ByNature, "ProfitLossFromOperatingActivities"),
                (ByNature, "CostOfSales"),
            ]);
        var wholeByLine = whole.ToLookup(fact => fact.Line);
        foreach (var line in lines)
            (await Read(repository.GetConsolidatedByIssuerId(issuerId, [line])))
                .Should()
                .Equal(wholeByLine[line.Id], "{0} {1} was asked for", line.Taxonomy, line.Tag);
    }

    [Fact]
    public async Task Consolidated_OfNamedLinesAsOfADay_HoldsWhatTheReadOfEveryLineHeldThen()
    {
        var (issuerId, lines) = await Seed();
        var asOf = new FinancialFactRepository(DbContext).KnownOn(BeforeSound);

        var whole = await Read(asOf.GetConsolidatedByIssuerId(issuerId));

        whole.Select(fact => fact.Filing).Distinct().Should().Equal(ByNature, OneFigure);
        (await Read(asOf.GetConsolidatedByIssuerId(issuerId, lines))).Should().Equal(whole);
        (await Read(asOf.GetConsolidatedByIssuerIds([issuerId], lines))).Should().Equal(whole);
    }

    // A line no filing had stated yet is judged from its first figure on: that nothing was found is never remembered.
    [Fact]
    public async Task Consolidated_OfALineStoredAfterAReadFoundNone_JudgesItInTheNextRead()
    {
        var issuer = new EquityIssuer { Name = "VICI" };
        var revenue = Concept(FactTaxonomy.UsGaap, "Revenues");
        var costs = Concept(FactTaxonomy.UsGaap, "OperatingCostsAndExpenses");
        DbContext.AddRange(issuer, revenue, costs);
        // Each annual report's own year, in thousands: the second tagged its costs as its operating income.
        Add(issuer, revenue, "fy2019", 894_798m, filed: new DateOnly(2020, 2, 20));
        Add(issuer, costs, "fy2019", 52_299m, filed: new DateOnly(2020, 2, 20));
        Add(issuer, revenue, "fy2020", 1_225_574m, filed: new DateOnly(2021, 2, 18));
        Add(issuer, costs, "fy2020", 321_018m, filed: new DateOnly(2021, 2, 18));
        await DbContext.SaveChangesAsync();
        var facts = new FinancialFactRepository(DbContext);
        var concepts = new FinancialConceptRepository(DbContext);
        async Task<IEnumerable<string>> Incomes()
        {
            var line = await concepts.Resolve([FactTaxonomy.UsGaap], ["OperatingIncomeLoss"]);
            var read = await Read(facts.GetConsolidatedByIssuerId(issuer.Id, line));
            return read.Select(fact => fact.Filing);
        }
        (await Incomes()).Should().BeEmpty();

        var income = Concept(FactTaxonomy.UsGaap, "OperatingIncomeLoss");
        DbContext.Add(income);
        Add(issuer, income, "fy2019", 842_499m, filed: new DateOnly(2020, 2, 20));
        Add(issuer, income, "fy2020", 321_018m, filed: new DateOnly(2021, 2, 18));
        await DbContext.SaveChangesAsync();

        (await Incomes()).Should().Equal("fy2019");
    }

    [Fact]
    public async Task Consolidated_OfNamedLinesWithWarmCatalog_MatchesColdFallbackAcrossRepositoriesAndKnownOn()
    {
        var (issuerId, lines) = await Seed();
        await AddConceptsNoAliasNames(lines);
        using var catalog = await WarmCatalogAsync();
        var cold = new FinancialFactRepository(DbContext);
        var warm = new FinancialFactRepository(DbContext, catalog);
        var warmStatement = new StatementFactRepository(DbContext, catalog);

        var coldWhole = await Read(cold.GetConsolidatedByIssuerId(issuerId));
        var warmWhole = await Read(warm.GetConsolidatedByIssuerId(issuerId));
        warmWhole.Should().Equal(coldWhole);
        (await Read(warmStatement.GetConsolidatedByIssuerId(issuerId))).Should().Equal(coldWhole);

        var operatingIncomeLines = lines
            .Where(line => line.Tag is "OperatingIncomeLoss" or "ProfitLossFromOperatingActivities")
            .ToList();
        warm.GetConsolidatedByIssuerId(issuerId, operatingIncomeLines)
            .ToQueryString()
            .Should()
            .NotContain("\"FinancialConcept\"");
        var coldNamed = await Read(cold.GetConsolidatedByIssuerId(issuerId, operatingIncomeLines));
        (await Read(warm.GetConsolidatedByIssuerId(issuerId, operatingIncomeLines)))
            .Should()
            .Equal(coldNamed);
        (await Read(warm.GetConsolidatedByIssuerIds([issuerId], operatingIncomeLines)))
            .Should()
            .Equal(coldNamed);
        (await Read(warmStatement.GetConsolidatedByIssuerId(issuerId, operatingIncomeLines)))
            .Should()
            .Equal(coldNamed);

        var coldAsOf = await Read(
            cold.KnownOn(BeforeSound).GetConsolidatedByIssuerId(issuerId, operatingIncomeLines)
        );
        (
            await Read(
                warm.KnownOn(BeforeSound).GetConsolidatedByIssuerId(issuerId, operatingIncomeLines)
            )
        )
            .Should()
            .Equal(coldAsOf);
    }

    [Fact]
    public async Task Consolidated_WithWarmCatalogMissingOperatingIncome_FallsBackWhenConceptInsertedLater()
    {
        var issuer = new EquityIssuer { Name = "VICI" };
        var revenue = Concept(FactTaxonomy.UsGaap, "Revenues");
        var costs = Concept(FactTaxonomy.UsGaap, "OperatingCostsAndExpenses");
        DbContext.AddRange(issuer, revenue, costs);
        Add(issuer, revenue, "fy2019", 894_798m, filed: new DateOnly(2020, 2, 20));
        Add(issuer, costs, "fy2019", 52_299m, filed: new DateOnly(2020, 2, 20));
        Add(issuer, revenue, "fy2020", 1_225_574m, filed: new DateOnly(2021, 2, 18));
        Add(issuer, costs, "fy2020", 321_018m, filed: new DateOnly(2021, 2, 18));
        await DbContext.SaveChangesAsync();

        // Warm catalog BEFORE OperatingIncomeLoss exists: incomeIds is empty, so the repository
        // must fall back to the SQL concept subqueries rather than binding an empty array.
        using var catalog = await WarmCatalogAsync();
        var warmFacts = new FinancialFactRepository(DbContext, catalog);

        var income = Concept(FactTaxonomy.UsGaap, "OperatingIncomeLoss");
        DbContext.Add(income);
        Add(issuer, income, "fy2019", 842_499m, filed: new DateOnly(2020, 2, 20));
        Add(issuer, income, "fy2020", 321_018m, filed: new DateOnly(2021, 2, 18));
        await DbContext.SaveChangesAsync();

        var line = await new FinancialConceptRepository(DbContext).Resolve(
            [FactTaxonomy.UsGaap],
            ["OperatingIncomeLoss"]
        );
        var filings = (await Read(warmFacts.GetConsolidatedByIssuerId(issuer.Id, line))).Select(
            fact => fact.Filing
        );
        filings.Should().Equal("fy2019");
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

    // The operating-income check also reads standard concepts no alias names, and binds ids only
    // from a catalog that holds them all. Definitions alone: no filing here states them.
    private async Task AddConceptsNoAliasNames(IReadOnlyCollection<ConceptKey> lines)
    {
        DbContext.AddRange(
            OperatingIncomeMistag
                .StandardConceptPairs.Except(lines.Select(line => (line.Taxonomy, line.Tag)))
                .Select(pair => Concept(pair.Taxonomy, pair.Tag))
        );
        await DbContext.SaveChangesAsync();
    }

    private async Task<(Guid IssuerId, List<ConceptKey> Lines)> Seed()
    {
        var issuer = new EquityIssuer { Name = "Every line" };
        var concepts = FinancialConceptAliases
            .SupportedAliases.SelectMany(alias =>
                FinancialConceptAliases.TryResolve(alias, out var refs) ? refs : []
            )
            .Select(line => (line.Taxonomy, line.Tag))
            .Distinct()
            .Select(line => Concept(line.Taxonomy, line.Tag))
            .ToList();
        DbContext.Add(issuer);
        DbContext.AddRange(concepts);
        foreach (var concept in concepts)
        {
            Add(issuer, concept, OneFigure, 100m, filed: new DateOnly(2024, 2, 20));
            if (concept.Taxonomy != FactTaxonomy.IfrsFull || !ByFunctionTags.Contains(concept.Tag))
                Add(issuer, concept, ByNature, 100m, filed: new DateOnly(2025, 2, 20));
            var isOperatingIncome =
                concept.Tag is "OperatingIncomeLoss" or "ProfitLossFromOperatingActivities";
            Add(
                issuer,
                concept,
                Sound,
                isOperatingIncome ? 150m : 100m,
                filed: new DateOnly(2026, 2, 20)
            );
        }
        await DbContext.SaveChangesAsync();
        var lines = await new FinancialConceptRepository(DbContext).Resolve(
            concepts.Select(concept => concept.Taxonomy).Distinct().ToList(),
            concepts.Select(concept => concept.Tag).Distinct().ToList()
        );
        return (issuer.Id, lines);
    }

    private static FinancialConcept Concept(FactTaxonomy taxonomy, string tag) =>
        new()
        {
            Taxonomy = taxonomy,
            Tag = tag,
            Label = tag,
        };

    private void Add(
        EquityIssuer issuer,
        FinancialConcept concept,
        string filing,
        decimal value,
        DateOnly filed
    ) =>
        DbContext.Add(
            new FinancialFact
            {
                EquityIssuerId = issuer.Id,
                FinancialConceptId = concept.Id,
                Unit = "USD",
                Value = value,
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new DateOnly(filed.Year - 1, 1, 1),
                PeriodEnd = new DateOnly(filed.Year - 1, 12, 31),
                FiscalYear = filed.Year - 1,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                Form = DocumentType.TenK,
                FiledDate = filed,
                AccessionNumber = filing,
            }
        );

    private static async Task<List<(string Filing, Guid Line)>> Read(
        IQueryable<FinancialFact> facts
    )
    {
        var rows = await facts
            .Select(f => new { f.AccessionNumber, f.FinancialConceptId })
            .ToListAsync();
        return rows.Select(f => (f.AccessionNumber, f.FinancialConceptId)).Order().ToList();
    }
}

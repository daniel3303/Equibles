using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.NotedFigures;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// A made-up host proves that a year ending on 28 and on 31 December is one period. The facts stored for the line are
/// read from the database for every day in between, as of the day asked for, and come before the host's figures.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinancialToolsNotedFigureDatesTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string Note = "Two pages of the filing give this amount differently.";
    private const string BeforeTheFact = "2026-03-09";
    private const string OnItsDay = "2026-03-10";

    // The stored figure is stamped with another year, so no statement of this one shows it. The host's filing of the
    // 28th comes first by its form, and its line keeps that day beside a statement of the 31st.
    [Theory]
    [InlineData("NetIncomeLoss", "2025-12-28", true)]
    [InlineData("NetIncomeLoss", "2025-12-31", true)]
    [InlineData("ProfitLoss", "2025-12-28", true)]
    [InlineData("ProfitLoss", "2025-12-30", true)]
    [InlineData("NetIncomeLoss", "2025-12-27", false)]
    [InlineData("NetIncomeLoss", "2026-01-01", false)]
    [InlineData("IncomeTaxExpenseBenefit", "2025-12-30", false)]
    public async Task Statement_AFactOfAnotherOfTheDays_ReplacesTheNotedFigureOnceFiled(
        string tag,
        string end,
        bool replaces
    )
    {
        await Seed(tag, end);
        var noted = new DatedHost(DateOnly.MaxValue, Annual(), Release());

        (await Statement(noted, BeforeTheFact))
            .Should()
            .Contain(
                "| Net Income | $100,000,000 | USD | Not confirmed | 2025-01-01 | 2025-12-28 |"
            )
            .And.NotContain("$99,000,000");
        foreach (var asOf in new[] { OnItsDay, null })
        {
            var statement = await Statement(noted, asOf);
            statement.Should().Contain("| Revenue | $500,000,000 |");
            statement.Contains("$100,000,000").Should().Be(!replaces);
            if (replaces)
                statement.Should().Be(await Statement(null, asOf));
        }
        noted.KnownOn.Should().Equal(DateOnly.Parse(BeforeTheFact), DateOnly.Parse(OnItsDay), null);
    }

    // The next report's group is for a year from 11 January, so neither its figure nor a fact stored for its near day
    // is this statement's.
    [Theory]
    [InlineData(null)]
    [InlineData("NetIncomeLoss")]
    [InlineData("ProfitLoss")]
    public async Task Statement_AnotherLabelsGroup_ChangesNothing(string stored)
    {
        await Seed(stored, "2025-12-28");
        var from = new DateOnly(2025, 1, 11);
        var own = Release() with { Form = DocumentType.TenK, PeriodGroup = null };
        var noted = new DatedHost(
            DateOnly.MaxValue,
            own,
            Annual() with
            {
                FiscalYear = 2026,
                PeriodStart = from,
                FiledDate = new DateOnly(2026, 2, 20),
            },
            Release() with
            {
                FiscalYear = 2026,
                PeriodStart = from,
                Concept = new(FactTaxonomy.UsGaap, "IncomeTaxExpenseBenefit"),
            }
        );

        foreach (var asOf in new[] { BeforeTheFact, OnItsDay, null })
            (await Statement(noted, asOf))
                .Should()
                .Contain(
                    "| Net Income | $99,000,000 | USD | Not confirmed | 2025-01-01 | 2025-12-31 |"
                )
                .And.NotContain("$100,000,000");
    }

    [Fact]
    public async Task Statement_AHostThatChoosesByTheDay_IsAskedWithIt()
    {
        await Seed();
        var noted = new DatedHost(new DateOnly(2026, 3, 1), Annual(), Release());

        (await Statement(noted, "2026-02-28")).Should().Contain("$100,000,000").And.Contain(Note);
        (await Statement(noted, "2026-03-01"))
            .Should()
            .Be(await Statement(null, "2026-03-01"))
            .And.NotContain("Net Income");
    }

    [Fact]
    public async Task Statement_AFigureFiledAfterTheDay_IsNotShown()
    {
        await Seed();
        var noted = new DatedHost(
            DateOnly.MaxValue,
            Release(),
            Annual() with
            {
                FiledDate = new DateOnly(2026, 2, 20),
            }
        );

        (await Statement(noted, "2026-02-19"))
            .Should()
            .Contain(
                "| Net Income | $99,000,000 | USD | Not confirmed | 2025-01-01 | 2025-12-31 |"
            );
        (await Statement(noted, "2026-02-20")).Should().Contain("$100,000,000");
    }

    [Fact]
    public async Task History_ReadsTheSameGroupByForm_AndTheStoredFactFirst()
    {
        await Seed();
        var noted = new DatedHost(DateOnly.MaxValue, Annual(), Release());

        (await History(noted)).Should().Contain("| 2025-12-28 | 2025 | FY | $100,000,000 ");
        (await History(noted, "10-K")).Should().Contain("| 2025-12-28 | 2025 | FY | $100,000,000 ");
        (await History(noted, "8-K")).Should().Contain("| 2025-12-31 | 2025 | FY | $99,000,000 ");

        await Store("ProfitLoss", "2025-12-30");
        foreach (var form in new[] { null, "10-K", "8-K" })
            (await History(noted, form)).Should().Be(await History(null, form));
    }

    private Task<string> Statement(INotedFigureSource noted, string asOf) =>
        new FinancialStatementTools(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>(),
            notedFigureSource: noted
        ).GetFinancialStatement("NOTED", "income", 2025, "FY", asOf);

    private Task<string> History(INotedFigureSource noted, string form = null) =>
        new FinancialFactsTools(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>(),
            notedFigureSource: noted
        ).GetFinancialFact("NOTED", "net-income", form);

    private static NotedFigure Annual() =>
        Noted(100m, "2025-12-28", DocumentType.TenK, new DateOnly(2026, 1, 20));

    private static NotedFigure Release() =>
        Noted(99m, "2025-12-31", DocumentType.EightK, new DateOnly(2026, 1, 25));

    private static NotedFigure Noted(
        decimal millions,
        string end,
        DocumentType form,
        DateOnly filed
    ) =>
        new()
        {
            Concept = new FinancialConceptAliases.ConceptRef(FactTaxonomy.UsGaap, "NetIncomeLoss"),
            PeriodStart = new DateOnly(2025, 1, 1),
            PeriodEnd = DateOnly.Parse(end),
            FiscalYear = 2025,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            PeriodGroup = "2025",
            Value = millions * 1_000_000m,
            Unit = "USD",
            Form = form,
            FiledDate = filed,
            AccessionNumber = $"0001999997-26-{filed.DayOfYear:000000}",
            Note = Note,
        };

    /// <summary>Revenue of the year, which dates the statement, and one more figure filed later.</summary>
    private async Task Seed(string tag = null, string end = null)
    {
        DbContext.Add(
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Id: Guid.NewGuid(),
                Ticker: "NOTED",
                Name: "Two year ends",
                Cik: "0001999997"
            )
        );
        await DbContext.SaveChangesAsync();
        await Store("Revenues", "2025-12-31", 500m, 2025, "2026-01-20");
        if (tag != null)
            await Store(tag, end);
    }

    private async Task Store(
        string tag,
        string end,
        decimal millions = 55m,
        int fiscalYear = 2026,
        string filed = OnItsDay
    )
    {
        var issuer = DbContext.ChangeTracker.Entries<EquityIssuer>().Single().Entity;
        var concept = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = tag,
            Label = tag,
        };
        DbContext.Add(concept);
        DbContext.Add(
            new FinancialFact
            {
                Id = Guid.NewGuid(),
                EquityIssuerId = issuer.Id,
                FinancialConceptId = concept.Id,
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new DateOnly(2025, 1, 1),
                PeriodEnd = DateOnly.Parse(end),
                Value = millions * 1_000_000m,
                FiscalYear = fiscalYear,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                Form = DocumentType.TenK,
                FiledDate = DateOnly.Parse(filed),
                AccessionNumber = $"0001999997-{filed}",
            }
        );
        await DbContext.SaveChangesAsync();
    }

    /// <summary>Holds its figures until a filing of the day given settles them.</summary>
    private sealed class DatedHost(DateOnly settled, params NotedFigure[] figures)
        : INotedFigureSource
    {
        public List<DateOnly?> KnownOn { get; } = [];

        public Task<IReadOnlyCollection<NotedFigure>> Read(
            EquityIssuer issuer,
            IReadOnlyCollection<FinancialConceptAliases.ConceptRef> concepts,
            CancellationToken cancellationToken
        ) => Read(issuer, concepts, new NotedFigureReadContext(), cancellationToken);

        public Task<IReadOnlyCollection<NotedFigure>> Read(
            EquityIssuer issuer,
            IReadOnlyCollection<FinancialConceptAliases.ConceptRef> concepts,
            NotedFigureReadContext context,
            CancellationToken cancellationToken
        )
        {
            KnownOn.Add(context.KnownOn);
            return Task.FromResult<IReadOnlyCollection<NotedFigure>>(
                settled == DateOnly.MaxValue || context.KnownOn < settled ? figures : []
            );
        }
    }
}

using System.Transactions;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data;
using Equibles.Data;
using Equibles.Media.Data;
using Equibles.Sec.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Pins that the two queries dating a balance sheet reach SQL at all, with the shape that
/// keeps them on the [CommonStockId, FiscalYear, FiscalPeriod] index. <c>ToQueryString</c>
/// runs the full Npgsql translation offline, so a provider or refactor that stops translating
/// the granularity predicate fails here instead of on every statement render.
/// </summary>
public class FinancialFactRepositoryQueryTranslationTests
{
    private static EquiblesFinancialDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseNpgsql("Host=localhost;Database=translation-only", o => o.UseVector())
            .EnableServiceProviderCaching(false)
            .Options;
        return new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
                new MediaModuleConfiguration(),
                new SecModuleConfiguration(),
                new FinancialFactsModuleConfiguration(),
            }
        );
    }

    private static readonly EquityIssuer Stock = Equibles.TestSupport.EquityIssuerSeed.Create(
        Id: Guid.NewGuid(),
        Ticker: "HD"
    );

    [Fact]
    public void ReadStatements_TranslatesTheOwnershipGuardAndTargetedReplay()
    {
        using var context = CreateContext();
        var statements = new ReportedFinancialStatementRepository(context);
        var facts = new FinancialFactRepository(context);
        var outcomes = statements.GetOwnership(context.Set<Document>());

        statements.GetByIssuerId(Stock.Id).ToQueryString().Should().Contain("NOT EXISTS");
        facts.GetReportedStatements().ToQueryString().Should().Contain("IssuerCoverStatement");
        ReportedStatementsParseWorker
            .DueOwnership(outcomes)
            .ToQueryString()
            .Should()
            .Contain("ReportedStatementsOwnershipKey")
            .And.Contain("SecSubmissionParty");
    }

    [Fact]
    public void GetMeasuredFlows_FullYear_TranslatesTheAnnualBoundsAgainstThePeriodStart()
    {
        using var ctx = CreateContext();
        var repository = new FinancialFactRepository(ctx);

        var where = WhereClause(
            repository
                .GetMeasuredFlows(Stock.Id, 2025, SecFiscalPeriod.FullYear, [Guid.NewGuid()])
                .ToQueryString()
        );

        where
            .Should()
            .Contain("\"DimensionsKey\" = ''", "only the consolidated flows date a sheet");
        where.Should().Contain("\"FiscalYear\" = @");
        where.Should().Contain("\"FiscalPeriod\" = @");
        where
            .Should()
            .Contain(
                "\"FinancialConceptId\" = ANY (@flowConceptIds)",
                "only a flow-statement concept may end the period; without this any consolidated span would"
            );
        // Both annual bounds ride against PeriodStart (a Postgres date plus an integer is that
        // many days later), so the span rule is the one the in-memory gate applies, 350..380
        // days, and never a plain PeriodEnd range.
        where.Should().Contain("\"PeriodEnd\" >= f.\"PeriodStart\" + 350");
        where.Should().Contain("\"PeriodEnd\" <= f.\"PeriodStart\" + 380");
    }

    [Fact]
    public void GetMeasuredFlows_Quarter_TranslatesTheDiscreteQuarterBounds()
    {
        using var ctx = CreateContext();
        var repository = new FinancialFactRepository(ctx);

        var where = WhereClause(
            repository
                .GetMeasuredFlows(Stock.Id, 2025, SecFiscalPeriod.Q2, [Guid.NewGuid()])
                .ToQueryString()
        );

        where.Should().Contain("\"PeriodEnd\" >= f.\"PeriodStart\" + 1 ");
        where.Should().Contain("\"PeriodEnd\" <= f.\"PeriodStart\" + 119");
        where.Should().NotContain("350", "a quarter bucket is never gated by the annual bounds");
    }

    [Fact]
    public void GetStatedNear_TranslatesToConsolidatedPointsInADateWindow_FromAnyFiscalStamp()
    {
        using var ctx = CreateContext();
        var repository = new FinancialFactRepository(ctx);

        var where = WhereClause(
            repository
                .GetStatedNear(Stock.Id, [Guid.NewGuid()], new DateOnly(2025, 2, 2), 7)
                .ToQueryString()
        );

        where
            .Should()
            .Contain("\"DimensionsKey\" = ''", "a segment's instant is not the company's");
        where.Should().Contain("\"PeriodEnd\" = f.\"PeriodStart\"", "only a point states a date");
        where.Should().Contain("\"PeriodEnd\" >= @");
        where.Should().Contain("\"PeriodEnd\" <= @");
        where
            .Should()
            .NotContain(
                "\"FiscalYear\"",
                "the sheet is loaded from whichever bucket holds it; the stamp is the defect"
            );
        where.Should().NotContain("\"FiscalPeriod\"");
        where.Should().NotContain(" OR ");
    }

    [Fact]
    public void GetConsolidated_GatesIfrsCostOfSalesOnSameFilingFunctionOfExpenseEvidence()
    {
        using var ctx = CreateContext();
        var repository = new FinancialFactRepository(ctx);

        foreach (
            var sql in new[]
            {
                repository.GetConsolidatedByIssuerId(Stock.Id).ToQueryString(),
                repository.GetConsolidatedByIssuerIds([Stock.Id]).ToQueryString(),
            }
        )
        {
            var where = WhereClause(sql);
            where.Should().Contain("'CostOfSales'");
            where.Should().Contain("f.\"Id\" NOT IN (", "the excluded ids are one hashed subplan");
            where.Should().Contain("NOT EXISTS (", "the evidence is a sibling fact, loaded in SQL");
            where
                .Should()
                .MatchRegex(
                    @"\.""AccessionNumber"" = \w+\.""AccessionNumber""",
                    "only the same filing proves it"
                );
            where.Should().MatchRegex(@"\.""PeriodStart"" = \w+\.""PeriodStart""");
            where.Should().MatchRegex(@"\.""PeriodEnd"" = \w+\.""PeriodEnd""");
            WithoutStatementLookup(where)
                .Should()
                .NotContain(" OR ", "a per-row OR joined the concept table and ran 35 s on prod");
            foreach (
                var tag in new[]
                {
                    "GrossProfit",
                    "DistributionCosts",
                    "AdministrativeExpense",
                    "SellingGeneralAndAdministrativeExpense",
                    "SellingExpense",
                    "SalesAndMarketingExpense",
                    "GeneralAndAdministrativeExpense",
                    "OtherExpenseByFunction",
                }
            )
                where.Should().Contain($"'{tag}'");
        }
    }

    [Fact]
    public void GetConsolidated_AsksTheOperatingIncomeVerdictOnlyOfAnOperatingIncomeRow()
    {
        using var ctx = CreateContext();
        var repository = new FinancialFactRepository(ctx);

        foreach (
            var sql in new[]
            {
                repository.GetConsolidatedByIssuerId(Stock.Id).ToQueryString(),
                repository.GetConsolidatedByIssuerIds([Stock.Id]).ToQueryString(),
            }
        )
        {
            var where = WhereClause(sql);
            // An unconditional verdict was built for every read: a 500-issuer P/E batch took 3.1 s
            // on prod against 44 ms. Behind the CASE it is built only once an operating income
            // reaches it.
            where.Should().Contain("CASE WHEN f.\"FinancialConceptId\" IN (");
            where.Should().Contain(" THEN f.\"Id\" NOT IN (");
        }
    }

    // Planning both checks costs a read more than reading, so a read of named lines carries only the checks that can
    // withhold one of them. The full checks name DistributionCosts and the CASE, as pinned above.
    [Theory]
    [InlineData(FactTaxonomy.UsGaap, "Assets", false, false)]
    [InlineData(FactTaxonomy.UsGaap, "CostOfRevenue", false, false)]
    [InlineData(FactTaxonomy.IfrsFull, "CostOfSales", true, false)]
    [InlineData(FactTaxonomy.UsGaap, "OperatingIncomeLoss", false, true)]
    [InlineData(FactTaxonomy.IfrsFull, "ProfitLossFromOperatingActivities", false, true)]
    public async Task GetConsolidated_OfANamedLine_CarriesOnlyTheChecksThatConcernIt(
        FactTaxonomy taxonomy,
        string tag,
        bool costOfSales,
        bool operatingIncome
    )
    {
        var line = await Key(taxonomy, tag);
        using var ctx = CreateContext();
        var repository = new FinancialFactRepository(ctx);

        foreach (
            var sql in new[]
            {
                repository.GetConsolidatedByIssuerId(Stock.Id, [line]).ToQueryString(),
                repository.GetConsolidatedByIssuerIds([Stock.Id], [line]).ToQueryString(),
            }
        )
        {
            var where = WhereClause(sql);
            where.Should().Contain("f.\"FinancialConceptId\" = ANY (@lineIds)");
            where.Contains("'DistributionCosts'").Should().Be(costOfSales);
            where.Contains("CASE WHEN f.\"FinancialConceptId\" IN (").Should().Be(operatingIncome);
            where
                .Contains("SELECT")
                .Should()
                .Be(costOfSales || operatingIncome, "a line no check concerns reads one table");
        }
    }

    // A caller whose lines are unknown must never lose a check.
    [Fact]
    public void GetConsolidated_WithoutALine_KeepsBothChecks()
    {
        using var ctx = CreateContext();
        var repository = new FinancialFactRepository(ctx);

        foreach (var lines in new ConceptKey[][] { null, [] })
        {
            var where = WhereClause(
                repository.GetConsolidatedByIssuerId(Stock.Id, lines).ToQueryString()
            );
            where.Should().Contain("'DistributionCosts'");
            where.Should().Contain("CASE WHEN f.\"FinancialConceptId\" IN (");
        }
    }

    [Fact]
    public async Task GetConsolidated_WithWarmCatalog_BindsConceptIdArraysWithoutConceptSubqueries()
    {
        var allMistagKeys = AllMistagConceptKeys();
        var income = allMistagKeys.Single(k =>
            k.Taxonomy == FactTaxonomy.UsGaap && k.Tag == "OperatingIncomeLoss"
        );
        using var catalog = await WarmCatalog(allMistagKeys);
        using var ctx = CreateContext();
        var repository = new FinancialFactRepository(ctx, catalog);
        var issuerIds = new[] { Stock.Id, Guid.NewGuid() };

        foreach (
            var sql in new[]
            {
                repository.GetConsolidatedByIssuerId(Stock.Id, [income]).ToQueryString(),
                repository.GetConsolidatedByIssuerIds(issuerIds, [income]).ToQueryString(),
                repository
                    .KnownOn(new DateOnly(2025, 12, 31))
                    .GetConsolidatedByIssuerIds(issuerIds, [income])
                    .ToQueryString(),
                new StatementFactRepository(ctx, catalog)
                    .GetConsolidatedByIssuerIds(issuerIds, [income])
                    .ToQueryString(),
            }
        )
        {
            var where = WhereClause(sql);
            where.Should().Contain("CASE WHEN f.\"FinancialConceptId\" = ANY (@incomeIds)");
            where.Should().Contain(" THEN f.\"Id\" NOT IN (");
            where.Should().NotContain("\"FinancialConcept\"");
            where.Should().NotContain(" OR ");
        }

        // Batch read uses `all.Any` for the first probe, so @issuerIds appears only on outer `f` and
        // each verdict's candidate `c`, never repeated inside an `EXISTS` probe. The cold path keeps
        // the FinancialConcept subquery and repeats @issuerIds inside each verdict's first probe. A US
        // operating income carries one verdict, an IFRS one both.
        var ifrsIncome = allMistagKeys.Single(k =>
            k.Taxonomy == FactTaxonomy.IfrsFull && k.Tag == "ProfitLossFromOperatingActivities"
        );
        foreach (
            var (line, warmFilters, coldFilters) in new[] { (income, 2, 3), (ifrsIncome, 3, 5) }
        )
        {
            IssuerFilters(repository, line).Should().Be(warmFilters);
            var cold = new FinancialFactRepository(ctx);
            WhereClause(cold.GetConsolidatedByIssuerIds(issuerIds, [line]).ToQueryString())
                .Should()
                .Contain("\"FinancialConcept\"");
            IssuerFilters(cold, line).Should().Be(coldFilters);
        }

        int IssuerFilters(FinancialFactRepository reads, ConceptKey line) =>
            System
                .Text.RegularExpressions.Regex.Matches(
                    WhereClause(
                        reads.GetConsolidatedByIssuerIds(issuerIds, [line]).ToQueryString()
                    ),
                    @"= ANY \(@issuerIds\)"
                )
                .Count;
    }

    // The before-depreciation verdict reads the filed statements and who owns them. It can refuse an
    // IFRS operating income alone, so a read that names other lines never plans it, while one that
    // names a US operating income keeps the expense-total verdict.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetConsolidated_ReadsStatementsOnlyWhereAnIfrsOperatingIncomeCanBeRead(
        bool warm
    )
    {
        var keys = AllMistagConceptKeys();
        ConceptKey Line(FactTaxonomy taxonomy, string tag) =>
            keys.Single(k => k.Taxonomy == taxonomy && k.Tag == tag);
        var us = Line(FactTaxonomy.UsGaap, "OperatingIncomeLoss");
        var ifrs = Line(FactTaxonomy.IfrsFull, "ProfitLossFromOperatingActivities");
        var revenue = Line(FactTaxonomy.UsGaap, "Revenues");
        var assets = new ConceptKey(Guid.NewGuid(), FactTaxonomy.UsGaap, "Assets");
        using var catalog = await WarmCatalog(keys);
        using var ctx = CreateContext();
        var repository = warm
            ? new FinancialFactRepository(ctx, catalog)
            : new FinancialFactRepository(ctx);

        foreach (
            var (lines, verdict, statements) in new (ConceptKey[], bool, bool)[]
            {
                (null, true, true),
                ([], true, true),
                ([ifrs], true, true),
                ([us, ifrs], true, true),
                ([assets, ifrs], true, true),
                ([us], true, false),
                ([us, revenue], true, false),
                ([revenue], false, false),
                ([assets], false, false),
            }
        )
        {
            foreach (
                var sql in new[]
                {
                    repository.GetConsolidatedByIssuerId(Stock.Id, lines).ToQueryString(),
                    repository.GetConsolidatedByIssuerIds([Stock.Id], lines).ToQueryString(),
                }
            )
            {
                var names = lines == null ? "no list" : string.Join(", ", lines.Select(l => l.Tag));
                var where = WhereClause(sql);
                where.Contains(" THEN f.\"Id\" NOT IN (").Should().Be(verdict, names);
                // The line that proves a figure is an expense total stays wherever the verdict does.
                (warm ? sql.Contains("@totalIds") : sql.Contains("'CostsAndExpenses'"))
                    .Should()
                    .Be(verdict, names);
                where.Contains("\"ReportedFinancialStatement\"").Should().Be(statements, names);
                where.Contains("\"IssuerCoverStatement\"").Should().Be(statements, names);
            }
        }
    }

    [Fact]
    public async Task GetConsolidated_WhenCatalogColdIncompleteExpiredOrInAmbientTransaction_FallsBackToConceptSubqueries()
    {
        var allMistagKeys = AllMistagConceptKeys();
        var income = allMistagKeys.Single(k =>
            k.Taxonomy == FactTaxonomy.UsGaap && k.Tag == "OperatingIncomeLoss"
        );
        using var ctx = CreateContext();

        // 1. Cold catalog never blocks and falls back to SQL subqueries.
        using var coldCatalog = new FinancialConceptCatalog(_ =>
            Task.FromResult<IReadOnlyList<ConceptKey>>(allMistagKeys)
        );
        var coldWhere = WhereClause(
            new FinancialFactRepository(ctx, coldCatalog)
                .GetConsolidatedByIssuerId(Stock.Id, [income])
                .ToQueryString()
        );
        coldWhere.Should().Contain("CASE WHEN f.\"FinancialConceptId\" IN (");
        coldWhere.Should().Contain("\"FinancialConcept\"");

        // 2. Partial warm catalog (e.g. US-GAAP only, missing IFRS pairs) falls back to SQL.
        var usGaapOnly = allMistagKeys.Where(k => k.Taxonomy == FactTaxonomy.UsGaap).ToArray();
        using var incompleteCatalog = await WarmCatalog(usGaapOnly);
        var incompleteWhere = WhereClause(
            new FinancialFactRepository(ctx, incompleteCatalog)
                .GetConsolidatedByIssuerId(Stock.Id, [income])
                .ToQueryString()
        );
        incompleteWhere.Should().Contain("CASE WHEN f.\"FinancialConceptId\" IN (");
        incompleteWhere.Should().Contain("\"FinancialConcept\"");

        // 3. Expired warm catalog falls back to SQL without blocking or triggering refresh.
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        using var expiringCatalog = await WarmCatalog(allMistagKeys, clock);
        clock.Advance(FinancialConceptCatalog.DefaultRefreshInterval);
        var expiredWhere = WhereClause(
            new FinancialFactRepository(ctx, expiringCatalog)
                .GetConsolidatedByIssuerId(Stock.Id, [income])
                .ToQueryString()
        );
        expiredWhere.Should().Contain("CASE WHEN f.\"FinancialConceptId\" IN (");
        expiredWhere.Should().Contain("\"FinancialConcept\"");

        // 4. Ambient TransactionScope bypasses even a fresh complete catalog.
        using var warmCatalog = await WarmCatalog(allMistagKeys);
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            var txWhere = WhereClause(
                new FinancialFactRepository(ctx, warmCatalog)
                    .GetConsolidatedByIssuerId(Stock.Id, [income])
                    .ToQueryString()
            );
            txWhere.Should().Contain("CASE WHEN f.\"FinancialConceptId\" IN (");
            txWhere.Should().Contain("\"FinancialConcept\"");
        }
    }

    [Fact]
    public void OperatingIncomeMistag_PreResolvedIdsWithEmptyArrays_TranslatesCleanly()
    {
        using var ctx = CreateContext();
        var facts = ctx.Set<FinancialFact>();
        var consolidated = facts.Where(f => f.EquityIssuerId == Stock.Id && f.DimensionsKey == "");

        var sql = OperatingIncomeMistag
            .Ids(
                consolidated,
                facts,
                new OperatingIncomeMistagConceptIds { IncomeIds = [Guid.NewGuid()] }
            )
            .ToQueryString();

        sql.Should().NotContain("\"FinancialConcept\"");
        sql.Should().Contain("= ANY (@totalIds)");
        sql.Should().Contain("= ANY (@revenueIds)");
        sql.Should().Contain("= ANY (@topLineIds)");
    }

    private static ConceptKey[] AllMistagConceptKeys() =>
        OperatingIncomeMistag
            .StandardConceptPairs.Select(pair => new ConceptKey(
                Guid.NewGuid(),
                pair.Taxonomy,
                pair.Tag
            ))
            .ToArray();

    private static async Task<FinancialConceptCatalog> WarmCatalog(
        ConceptKey[] keys,
        TimeProvider clock = null
    )
    {
        var catalog = new FinancialConceptCatalog(
            _ => Task.FromResult<IReadOnlyList<ConceptKey>>(keys),
            clock
        );
        _ = await catalog.GetSnapshotAsync();
        return catalog;
    }

    // Only a stored concept has a key.
    private static async Task<ConceptKey> Key(FactTaxonomy taxonomy, string tag)
    {
        await using var db = new EquiblesFinancialDbContext(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new FinancialFactsTestModuleConfiguration(),
            }
        );
        db.Add(new FinancialConcept { Taxonomy = taxonomy, Tag = tag });
        await db.SaveChangesAsync();
        return (await new FinancialConceptRepository(db).Resolve([taxonomy], [tag])).Single();
    }

    // The predicate alone: the projection lists every column, stamp included.
    // The read without the one condition that looks into the filed statements, which has the
    // ownership rule's own terms and runs for a single filing at a time.
    private static string WithoutStatementLookup(string where)
    {
        var statements = where.IndexOf("\"ReportedFinancialStatement\"", StringComparison.Ordinal);
        statements.Should().BeGreaterThan(-1);
        var start = where.LastIndexOf("EXISTS (", statements, StringComparison.Ordinal);
        var end = where.IndexOf('(', start);
        for (var depth = 0; ; end++)
        {
            depth += where[end] switch
            {
                '(' => 1,
                ')' => -1,
                _ => 0,
            };
            if (depth == 0)
                break;
        }
        var rest = where[..start] + where[(end + 1)..];
        rest.Should().NotContain("\"ReportedFinancialStatement\"");
        return rest;
    }

    private static string WhereClause(string sql)
    {
        var flat = System.Text.RegularExpressions.Regex.Replace(sql, @"\s+", " ");
        var at = flat.IndexOf(" WHERE ", StringComparison.Ordinal);
        at.Should().BeGreaterThan(-1, "the query must filter");
        return flat[at..] + " ";
    }
}

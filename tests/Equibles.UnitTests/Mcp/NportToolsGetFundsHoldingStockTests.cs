using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data;
using Equibles.Errors.Repositories;
using Equibles.Media.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Mcp.Tools;
using Equibles.Sec.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Equibles.UnitTests.Mcp;

public class NportToolsGetFundsHoldingStockTests
{
    private const string HeldCusip = "037833100";
    private const string LinCusip = "G54950103";
    private const string LinIsin = "IE000S9YS762";

    private static DateOnly RecentFilingDate =>
        DateOnly.FromDateTime(DateTime.UtcNow).AddMonths(-2);

    private static (EquiblesFinancialDbContext Db, NportQueryInterceptor Interceptor) NewDb()
    {
        var interceptor = new NportQueryInterceptor();
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .EnableServiceProviderCaching(false)
            .AddInterceptors(interceptor)
            .Options;
        var db = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
                new NportModule(),
                new ErrorsModuleConfiguration(),
                new MediaModuleConfiguration(),
            }
        );
        db.Database.EnsureCreated();
        return (db, interceptor);
    }

    // The SEC module maps vector columns the in-memory store cannot hold; N-PORT reads need only the filings.
    private sealed class NportModule : IModuleConfiguration
    {
        public void ConfigureEntities(ModelBuilder builder)
        {
            builder.Entity<NportFiling>();
            builder.Entity<NportHolding>();
        }
    }

    private static NportTools Sut(EquiblesFinancialDbContext db) =>
        new(
            new NportFilingRepository(db),
            new EquityIssuerRepository(db),
            new ErrorManager(new ErrorRepository(db)),
            Substitute.For<ILogger<NportTools>>()
        );

    [Fact]
    public async Task GetFundsHoldingStock_PagingAcrossOffsets_ReturnsExactTotalAndRightSliceInOneQuery()
    {
        var (db, interceptor) = NewDb();
        await using var _ = db;
        SeedStock(db, "AAPL", HeldCusip);
        AddPosition(db, "S000000001", "Alpha Trust", "Alpha Fund", HeldCusip, null, 5_000m);
        AddPosition(db, "S000000002", "Beta Trust", "Beta Fund", HeldCusip, null, 4_000m);
        AddPosition(db, "S000000003", "Gamma Trust", "Gamma Fund", HeldCusip, null, 3_000m);
        AddPosition(db, "S000000004", "Delta Trust", "Delta Fund", HeldCusip, null, 2_000m);
        AddPosition(db, "S000000005", "Epsilon Trust", "Epsilon Fund", HeldCusip, null, 1_000m);
        await db.SaveChangesAsync();

        var sut = Sut(db);

        interceptor.Reset();
        var page1 = await sut.GetFundsHoldingStock("AAPL", maxResults: 2, offset: 0);
        var page2 = await sut.GetFundsHoldingStock("AAPL", maxResults: 2, offset: 2);
        var page3 = await sut.GetFundsHoldingStock("AAPL", maxResults: 2, offset: 4);
        var pastEnd = await sut.GetFundsHoldingStock("AAPL", maxResults: 2, offset: 5);

        // One compiled query shape serves every page: ordering stays in SQL while Skip/Take and
        // counting happen in memory without a separate CountAsync round trip.
        interceptor.HoldingQueryCount.Should().Be(1);
        interceptor.CountQueryCount.Should().Be(0);
        interceptor.SkipOrTakeQueryCount.Should().Be(0);
        interceptor.OrderedQueryCount.Should().Be(1);

        page1.Should().Contain("5 current fund positions, showing rows 1-2 by value");
        page1.Should().Contain("Alpha Fund").And.Contain("Beta Fund");
        page1
            .Should()
            .NotContain("Gamma Fund")
            .And.NotContain("Delta Fund")
            .And.NotContain("Epsilon Fund");
        page1
            .Should()
            .Contain(
                "Showing results 1-2 of 5 - raise maxResults (max 500) or pass offset=2 to continue."
            );

        page2.Should().Contain("5 current fund positions, showing rows 3-4 by value");
        page2.Should().Contain("Gamma Fund").And.Contain("Delta Fund");
        page2
            .Should()
            .NotContain("Alpha Fund")
            .And.NotContain("Beta Fund")
            .And.NotContain("Epsilon Fund");
        page2
            .Should()
            .Contain(
                "Showing results 3-4 of 5 - raise maxResults (max 500) or pass offset=4 to continue."
            );

        page3.Should().Contain("5 current fund positions, showing rows 5-5 by value");
        page3.Should().Contain("Epsilon Fund");
        page3.Should().Contain("Showing results 5-5 of 5 (the last page).");

        pastEnd
            .Should()
            .Be("No results at offset 5 - only 5 current fund positions match; lower offset.");
    }

    [Fact]
    public async Task GetFundsHoldingStock_ClampsNonPositiveMaxResultsAndNegativeOffset()
    {
        var (db, _) = NewDb();
        await using var _ = db;
        SeedStock(db, "AAPL", HeldCusip);
        AddPosition(db, "S000000001", "Alpha Trust", "Alpha Fund", HeldCusip, null, 5_000m);
        AddPosition(db, "S000000002", "Beta Trust", "Beta Fund", HeldCusip, null, 4_000m);
        await db.SaveChangesAsync();

        var result = await Sut(db).GetFundsHoldingStock("AAPL", maxResults: -5, offset: -10);

        result.Should().Contain("2 current fund positions, showing rows 1-1 by value");
        result.Should().Contain("Alpha Fund").And.NotContain("Beta Fund");
        result.Should().Contain("Showing results 1-1 of 2");
    }

    [Fact]
    public async Task GetFundsHoldingStock_RegistrantOrSeriesFilter_NarrowsTotalAndPagesIdentically()
    {
        var (db, interceptor) = NewDb();
        await using var _ = db;
        SeedStock(db, "AAPL", HeldCusip);
        AddPosition(
            db,
            "S000000001",
            "BlackRock Funds",
            "iShares Core S&P",
            HeldCusip,
            null,
            9_000m
        );
        AddPosition(db, "S000000002", "VANGUARD INDEX FUNDS", "500 Index", HeldCusip, null, 7_000m);
        AddPosition(
            db,
            "S000000003",
            "Independent Trust",
            "Vanguard-Tracked Sleeve",
            HeldCusip,
            null,
            5_000m
        );
        AddPosition(db, "S000000004", "Fidelity Trust", "Contrafund", HeldCusip, null, 4_000m);
        AddPosition(
            db,
            "S000000005",
            "Vanguard Horizon Funds",
            "Capital Opportunity",
            HeldCusip,
            null,
            3_000m
        );
        await db.SaveChangesAsync();

        var sut = Sut(db);

        interceptor.Reset();
        var page1 = await sut.GetFundsHoldingStock(
            "AAPL",
            maxResults: 2,
            registrantOrSeries: "vanguard",
            offset: 0
        );
        var page2 = await sut.GetFundsHoldingStock(
            "AAPL",
            maxResults: 2,
            registrantOrSeries: "vanguard",
            offset: 2
        );
        var pastFilteredEnd = await sut.GetFundsHoldingStock(
            "AAPL",
            maxResults: 2,
            registrantOrSeries: "vanguard",
            offset: 3
        );
        var noFilterMatch = await sut.GetFundsHoldingStock(
            "AAPL",
            registrantOrSeries: "nonexistent"
        );

        interceptor.HoldingQueryCount.Should().Be(1);
        interceptor.CountQueryCount.Should().Be(0);
        interceptor.SkipOrTakeQueryCount.Should().Be(0);
        interceptor.ILikeQueryCount.Should().Be(1);

        page1
            .Should()
            .Contain("3 current fund positions matching 'vanguard', showing rows 1-2 by value");
        page1.Should().Contain("500 Index").And.Contain("Vanguard-Tracked Sleeve");
        page1
            .Should()
            .NotContain("iShares Core S&P")
            .And.NotContain("Contrafund")
            .And.NotContain("Capital Opportunity");
        page1.Should().Contain("Showing results 1-2 of 3");

        page2
            .Should()
            .Contain("3 current fund positions matching 'vanguard', showing rows 3-3 by value");
        page2.Should().Contain("Capital Opportunity");
        page2.Should().NotContain("500 Index").And.NotContain("Vanguard-Tracked Sleeve");
        page2.Should().Contain("Showing results 3-3 of 3 (the last page).");

        pastFilteredEnd
            .Should()
            .Be("No results at offset 3 - only 3 current fund positions match; lower offset.");

        noFilterMatch
            .Should()
            .Contain("No current position in AAPL for a fund matching 'nonexistent'");
    }

    [Fact]
    public async Task GetFundsHoldingStock_EqualValueUsd_BreaksTiesDeterministicallyByHoldingId()
    {
        var (db, _) = NewDb();
        await using var _ = db;
        SeedStock(db, "AAPL", HeldCusip);

        var id1 = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var id2 = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var id3 = Guid.Parse("00000000-0000-0000-0000-000000000003");

        // Seed out of Id order to confirm ordering does not depend on insertion order.
        AddPosition(db, "S000000003", "Trust", "Third By Id", HeldCusip, null, 5_000m, id3);
        AddPosition(db, "S000000001", "Trust", "First By Id", HeldCusip, null, 5_000m, id1);
        AddPosition(db, "S000000002", "Trust", "Second By Id", HeldCusip, null, 5_000m, id2);
        await db.SaveChangesAsync();

        var sut = Sut(db);

        var all = await sut.GetFundsHoldingStock("AAPL", maxResults: 10);
        all.IndexOf("First By Id", StringComparison.Ordinal)
            .Should()
            .BeLessThan(all.IndexOf("Second By Id", StringComparison.Ordinal));
        all.IndexOf("Second By Id", StringComparison.Ordinal)
            .Should()
            .BeLessThan(all.IndexOf("Third By Id", StringComparison.Ordinal));

        var first = await sut.GetFundsHoldingStock("AAPL", maxResults: 1, offset: 0);
        var second = await sut.GetFundsHoldingStock("AAPL", maxResults: 1, offset: 1);
        var third = await sut.GetFundsHoldingStock("AAPL", maxResults: 1, offset: 2);

        first.Should().Contain("First By Id").And.NotContain("Second By Id");
        second.Should().Contain("Second By Id").And.NotContain("First By Id");
        third.Should().Contain("Third By Id").And.NotContain("Second By Id");
    }

    [Fact]
    public async Task GetFundsHoldingStock_TwoLegCusipAndIsinIdentity_CountsFiltersAndPagesAcrossLegsInOneQuery()
    {
        var (db, interceptor) = NewDb();
        await using var _ = db;
        SeedStock(db, "LIN", LinCusip, isin: LinIsin);
        AddPosition(db, "S000000001", "Trust", "Cusip Fund", LinCusip, null, 5_000m);
        AddPosition(db, "S000000002", "Trust", "Masked Fund", "000000000", LinIsin, 4_000m);
        AddPosition(db, "S000000003", "Trust", "Empty Fund", null, LinIsin, 3_000m);
        AddPosition(db, "S000000004", "Trust", "Both Fund", LinCusip, LinIsin, 2_000m);
        AddPosition(db, "S000000005", "Trust", "Other Fund", "123456789", LinIsin, 1_000m);
        await db.SaveChangesAsync();

        var sut = Sut(db);

        interceptor.Reset();
        var all = await sut.GetFundsHoldingStock("LIN");
        var middlePage = await sut.GetFundsHoldingStock("LIN", maxResults: 2, offset: 1);

        interceptor.HoldingQueryCount.Should().Be(1);
        interceptor.CountQueryCount.Should().Be(0);
        interceptor.SkipOrTakeQueryCount.Should().Be(0);

        all.Should().Contain("4 current fund positions, showing rows 1-4 by value");
        all.Should()
            .Contain("Cusip Fund")
            .And.Contain("Masked Fund")
            .And.Contain("Empty Fund")
            .And.Contain("Both Fund");
        all.Should().NotContain("Other Fund");

        middlePage.Should().Contain("4 current fund positions, showing rows 2-3 by value");
        middlePage.Should().Contain("Masked Fund").And.Contain("Empty Fund");
        middlePage.Should().NotContain("Cusip Fund").And.NotContain("Both Fund");

        interceptor.Reset();
        var filtered = await sut.GetFundsHoldingStock("LIN", registrantOrSeries: "empty");

        interceptor.HoldingQueryCount.Should().Be(1);
        interceptor.CountQueryCount.Should().Be(0);
        interceptor.SkipOrTakeQueryCount.Should().Be(0);
        interceptor.ILikeQueryCount.Should().Be(1);

        filtered.Should().Contain("1 current fund positions matching 'empty'");
        filtered.Should().Contain("Empty Fund").And.NotContain("Masked Fund");
    }

    private static void SeedStock(
        EquiblesFinancialDbContext db,
        string ticker,
        string cusip,
        string isin = null
    )
    {
        db.Add(
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Id: Guid.NewGuid(),
                Ticker: ticker,
                Name: $"{ticker} Inc.",
                Cik: "0000320193",
                Cusip: cusip,
                Isin: isin
            )
        );
    }

    private static void AddPosition(
        EquiblesFinancialDbContext db,
        string seriesId,
        string registrantName,
        string seriesName,
        string cusip,
        string isin,
        decimal valueUsd,
        Guid? holdingId = null
    )
    {
        var filing = new NportFiling
        {
            RegistrantCik = "0000036405",
            RegistrantName = registrantName,
            AccessionNumber = $"acc-{seriesId}",
            FilingDate = RecentFilingDate,
            SeriesId = seriesId,
            SeriesName = seriesName,
            ReportPeriodDate = RecentFilingDate.AddMonths(-1),
            ReportPeriodEnd = RecentFilingDate,
            TotalAssets = 1_200_000_000m,
            TotalLiabilities = 50_000_000m,
            NetAssets = 1_150_000_000m,
        };
        var holding = new NportHolding
        {
            Name = "Apple Inc.",
            Cusip = cusip,
            Isin = isin,
            Balance = valueUsd / 250m,
            Units = "NS",
            Currency = "USD",
            ValueUsd = valueUsd,
            PercentValue = 0.43m,
            PayoffProfile = "Long",
            AssetCategory = "EC",
            IssuerCategory = "CORP",
            InvestmentCountry = "US",
        };
        if (holdingId.HasValue)
            holding.Id = holdingId.Value;
        filing.Holdings.Add(holding);
        db.Set<NportFiling>().Add(filing);
    }

    // Rewrites PostgreSQL EF.Functions.ILike for EF Core's in-memory provider and records
    // compiled holding-query shapes so tests verify single-query execution without a database.
    private sealed class NportQueryInterceptor : IQueryExpressionInterceptor
    {
        public int HoldingQueryCount { get; private set; }
        public int CountQueryCount { get; private set; }
        public int SkipOrTakeQueryCount { get; private set; }
        public int OrderedQueryCount { get; private set; }
        public int ILikeQueryCount { get; private set; }

        public void Reset()
        {
            HoldingQueryCount = 0;
            CountQueryCount = 0;
            SkipOrTakeQueryCount = 0;
            OrderedQueryCount = 0;
            ILikeQueryCount = 0;
        }

        public Expression QueryCompilationStarting(
            Expression queryExpression,
            QueryExpressionEventData eventData
        )
        {
            var inspector = new QueryShapeInspector();
            inspector.Visit(queryExpression);
            if (inspector.TouchesHoldings)
            {
                HoldingQueryCount++;
                if (inspector.HasCount)
                    CountQueryCount++;
                if (inspector.HasSkipOrTake)
                    SkipOrTakeQueryCount++;
                if (inspector.HasOrderByDescending && inspector.HasThenBy)
                    OrderedQueryCount++;
                if (inspector.HasILike)
                    ILikeQueryCount++;
            }

            return ILikeRewriter.Instance.Visit(queryExpression);
        }
    }

    private sealed class QueryShapeInspector : ExpressionVisitor
    {
        public bool TouchesHoldings { get; private set; }
        public bool HasCount { get; private set; }
        public bool HasSkipOrTake { get; private set; }
        public bool HasOrderByDescending { get; private set; }
        public bool HasThenBy { get; private set; }
        public bool HasILike { get; private set; }

        protected override Expression VisitConstant(ConstantExpression node)
        {
            if (node.Value is IQueryable<NportHolding>)
                TouchesHoldings = true;
            return base.VisitConstant(node);
        }

        protected override Expression VisitExtension(Expression node)
        {
            if (node.Type == typeof(IQueryable<NportHolding>))
                TouchesHoldings = true;
            return base.VisitExtension(node);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.DeclaringType == typeof(Queryable))
            {
                switch (node.Method.Name)
                {
                    case nameof(Queryable.Count):
                    case nameof(Queryable.LongCount):
                        HasCount = true;
                        break;
                    case nameof(Queryable.Skip):
                    case nameof(Queryable.Take):
                        HasSkipOrTake = true;
                        break;
                    case nameof(Queryable.OrderByDescending):
                        HasOrderByDescending = true;
                        break;
                    case nameof(Queryable.ThenBy):
                        HasThenBy = true;
                        break;
                }
            }
            else if (node.Method.Name == "ILike")
            {
                HasILike = true;
            }

            return base.VisitMethodCall(node);
        }
    }

    private sealed class ILikeRewriter : ExpressionVisitor
    {
        public static readonly ILikeRewriter Instance = new();

        private static readonly MethodInfo MatchMethod =
            typeof(NportToolsGetFundsHoldingStockTests).GetMethod(
                nameof(MatchILike),
                BindingFlags.Static | BindingFlags.NonPublic
            )!;

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.Name == "ILike" && node.Arguments.Count >= 3)
            {
                var input = Visit(node.Arguments[1]);
                var pattern = Visit(node.Arguments[2]);
                var escape =
                    node.Arguments.Count >= 4
                        ? Visit(node.Arguments[3])
                        : Expression.Constant(null, typeof(string));
                return Expression.Call(MatchMethod, input, pattern, escape);
            }

            return base.VisitMethodCall(node);
        }
    }

    private static bool MatchILike(string input, string pattern, string escapeChar)
    {
        if (input == null || pattern == null)
            return false;

        char? escape = string.IsNullOrEmpty(escapeChar) ? null : escapeChar[0];
        var regex = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (escape.HasValue && c == escape.Value && i + 1 < pattern.Length)
            {
                regex.Append(Regex.Escape(pattern[++i].ToString()));
            }
            else if (c == '%')
            {
                regex.Append(".*");
            }
            else if (c == '_')
            {
                regex.Append('.');
            }
            else
            {
                regex.Append(Regex.Escape(c.ToString()));
            }
        }
        regex.Append('$');
        return Regex.IsMatch(
            input,
            regex.ToString(),
            RegexOptions.IgnoreCase | RegexOptions.Singleline
        );
    }
}

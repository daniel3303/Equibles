using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.Media.Data;
using Equibles.Sec.Data;
using Equibles.Sec.Repositories;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Pins the SQL shapes that keep the NPORT reverse-holdings path plannable. Both queries were
/// observed at multiple seconds per call at production scale before being restructured
/// (~9.5 s per stock-summary render): the CUSIP lookup OR-ed a constant with an uncorrelated
/// subquery (which defeats the CUSIP index and degrades to a full scan of the 25M-row holdings
/// table), and the latest-per-series dedup OR-ed its registrant-population identity legs into
/// one anti-join condition (no hashable key → an O(N²) nested loop over every filing pair).
/// <c>ToQueryString</c> runs the full Npgsql translation pipeline offline, so an EF upgrade or
/// refactor that regresses either shape fails here instead of on every stock page render.
/// </summary>
public class NportFilingRepositoryQueryTranslationTests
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
                new MediaModuleConfiguration(),
                new SecModuleConfiguration(),
            }
        );
    }

    [Fact]
    public void GetHoldingsByIdentity_CusipOnly_TranslatesToASingleInSemiJoin_NeverAnOr()
    {
        using var ctx = CreateContext();
        var repository = new NportFilingRepository(ctx);

        var flat = Flat(
            repository
                .GetHoldingsByIdentity(new NportListingIdentity(["037833100", "037833101"], null))
                .ToQueryString()
        );

        // "Cusip = $1 OR Cusip IN (...)" is unplannable via the CUSIP index; the identity's
        // CUSIPs ride one membership test, and no ISIN leg is concatenated.
        flat.Should().Contain("\"Cusip\" IS NOT NULL");
        flat.ToUpperInvariant().Should().NotContain(" OR ");
        flat.ToUpperInvariant().Should().NotContain("UNION");
        Filter(flat).Should().NotContain("\"Isin\"");
    }

    [Fact]
    public void GetHoldingsByIdentity_IsinOnly_TranslatesToThePlainIsinEquality()
    {
        using var ctx = CreateContext();
        var repository = new NportFilingRepository(ctx);

        var flat = Flat(
            repository
                .GetHoldingsByIdentity(new NportListingIdentity([], "IE000S9YS762"))
                .ToQueryString()
        );

        // A security with no CUSIP takes every line carrying its ISIN, on the index-only shape.
        flat.Should().Contain("n.\"Isin\" = @");
        flat.ToUpperInvariant().Should().NotContain(" OR ");
        flat.ToUpperInvariant().Should().NotContain("UNION");
        Filter(flat).Should().NotContain("\"Cusip\"");
    }

    [Fact]
    public void GetHoldingsByIdentity_Both_ConcatenatesTheCusipLegAndTheUnfiledCusipIsinLeg()
    {
        using var ctx = CreateContext();
        var repository = new NportFilingRepository(ctx);

        var flat = Flat(
            repository
                .GetHoldingsByIdentity(new NportListingIdentity(["G54950103"], "IE000S9YS762"))
                .ToQueryString()
        );

        // Two disjoint legs: never an OR between the CUSIP and the ISIN across history.
        System.Text.RegularExpressions.Regex.Matches(flat, "UNION ALL").Count.Should().Be(1);
        var legs = flat.Split("UNION ALL");
        Filter(legs[0]).Should().Contain("\"Cusip\" IS NOT NULL").And.NotContain("\"Isin\"");
        var isinLeg = Filter(legs[1]);
        isinLeg.Should().Contain("\"Isin\" = @");
        isinLeg.Should().Contain("\"Cusip\" IS NULL");
        isinLeg.Should().Contain("'000000000'");
        isinLeg.Should().MatchRegex("length\\(\\w+\\.\"Cusip\"\\)(::int)? <> 9");
    }

    [Fact]
    public void GetHoldingsByIdentity_Empty_MatchesNothing()
    {
        using var ctx = CreateContext();
        var repository = new NportFilingRepository(ctx);

        repository
            .GetHoldingsByIdentity(NportListingIdentity.None)
            .ToQueryString()
            .ToUpperInvariant()
            .Should()
            .Contain("WHERE FALSE");
    }

    [Fact]
    public void GetHoldingsByIsinWithoutFiledCusip_KeepsTheIsinEqualityAndAddsTheUnfiledCusipTest()
    {
        using var ctx = CreateContext();
        var repository = new NportFilingRepository(ctx);

        var flat = Flat(
            repository.GetHoldingsByIsinWithoutFiledCusip("IE000S9YS762").ToQueryString()
        );

        flat.Should().Contain("n.\"Isin\" = @isin");
        flat.Should().Contain("n.\"Cusip\" IS NULL OR n.\"Cusip\" = '000000000'");
    }

    [Fact]
    public void GetIsinIdentity_ReadsTheUsListingsSecurityIsin_WithoutAnActiveFilter()
    {
        using var ctx = CreateContext();
        var repository = new NportFilingRepository(ctx);

        var flat = Flat(
            repository
                .GetIsinIdentity(
                    Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "LIN", Id: Guid.NewGuid()),
                    "LIN"
                )
                .ToQueryString()
        );

        flat.Should().Contain("SELECT DISTINCT");
        flat.Should().Contain("\"Isin\" IS NOT NULL");
        flat.Should().Contain("\"MarketCountryCode\" = 'US'");
        flat.Should().NotContain("\"Active\"");
    }

    // The WHERE clause alone: the projection names every column of the holding.
    private static string Filter(string sql) =>
        sql[sql.IndexOf(" WHERE ", StringComparison.Ordinal)..];

    private static string Flat(string sql) =>
        System.Text.RegularExpressions.Regex.Replace(sql, @"\s+", " ");

    [Fact]
    public void GetHoldingsByIsin_TranslatesToAPlainEqualityTheIsinIndexServes()
    {
        using var ctx = CreateContext();
        var repository = new NportFilingRepository(ctx);

        var flat = System.Text.RegularExpressions.Regex.Replace(
            repository.GetHoldingsByIsin("PTCTT0AM0001").ToQueryString(),
            @"\s+",
            " "
        );

        flat.Should().Contain("n.\"Isin\" = @isin");
        flat.ToUpperInvariant().Should().NotContain(" OR ");
    }

    [Fact]
    public void GetHoldingsByIsin_WithNoIsin_MatchesNothing()
    {
        using var ctx = CreateContext();
        var repository = new NportFilingRepository(ctx);

        var flat = repository.GetHoldingsByIsin(null).ToQueryString().ToUpperInvariant();

        flat.Should().Contain("WHERE FALSE");
    }

    [Fact]
    public void GetNarrowedBelowReportedCount_TranslatesTheHoldingCountComparisonToSql()
    {
        using var ctx = CreateContext();
        var repository = new NportFilingRepository(ctx);

        // The whole re-enrollment selector is a correlated count against a nullable column. If a
        // provider change stops translating it the query throws at runtime in the worker — a place
        // no other test reaches — so pin that it reaches SQL at all, and that the null guard rides
        // along rather than being optimised into a comparison that swallows unknown counts.
        var sql = repository
            .GetNarrowedBelowReportedCount(["S000030000", "S000030003"])
            .ToQueryString();
        var flat = System.Text.RegularExpressions.Regex.Replace(sql, @"\s+", " ");

        flat.ToUpperInvariant().Should().Contain("SELECT COUNT(*)");
        flat.Should().Contain("\"ReportedHoldingCount\" IS NOT NULL");
    }

    [Fact]
    public void GetLatestPerSeries_TranslatesToPartitionedBranches_WithHashableIdentityKeys()
    {
        using var ctx = CreateContext();
        var repository = new NportFilingRepository(ctx);

        var sql = repository.GetLatestPerSeries(new DateOnly(2024, 1, 1)).ToQueryString();
        var flat = System.Text.RegularExpressions.Regex.Replace(sql, @"\s+", " ");

        // Series-bearing and id-less paths are separate within each real population, followed by
        // the identity-less fallback — never an OR around a correlated anti-join.
        System.Text.RegularExpressions.Regex.Matches(flat, "UNION ALL").Count.Should().Be(4);

        // The trust branch's anti-join must keep a bare RegistrantCik equality: EF null
        // compensation ("= OR both-null") would strip the anti-join of its hash key and
        // regress it to the O(N²) nested loop. The in-lambda "f.RegistrantCik != null"
        // guard is what keeps the compensation out — pin that it worked.
        flat.Should()
            .NotMatchRegex(
                "\"RegistrantCik\" = \\w+\\.\"RegistrantCik\"\\)? OR",
                "the RegistrantCik anti-join key must stay a plain hashable equality"
            );
    }
}

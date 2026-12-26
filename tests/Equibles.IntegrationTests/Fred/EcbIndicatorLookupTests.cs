using Equibles.Fred.Data;
using Equibles.Fred.Data.Models;
using Equibles.Fred.HostedService.Ecb;
using Equibles.Fred.HostedService.Services;
using Equibles.Fred.Mcp.Tools;
using Equibles.Fred.Repositories;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Equibles.IntegrationTests.Fred;

[Collection(ParadeDbCollection.Name)]
public class EcbIndicatorLookupTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private FredSeriesRepository Repository => new(DbContext);
    private FredTools Tools =>
        new(
            Repository,
            new FredObservationRepository(DbContext),
            new FredReleaseDateRepository(DbContext),
            ErrorManager,
            NullLogger<FredTools>()
        );

    private void AddRates(IEnumerable<EcbRegisteredInterestRate> rates) =>
        DbContext.AddRange(
            rates.Select(rate => new FredSeries
            {
                SeriesId = rate.SeriesId,
                Title = rate.Title,
                CountryCode = rate.CountryCode,
                Category = FredSeriesCategory.InterestRates,
                Source = IndicatorSource.Ecb,
                Frequency = rate.StoredFrequency,
            })
        );

    private void AddOtherRates(bool includeFedFunds = true)
    {
        DbContext.AddRange(
            CuratedSeriesRegistry
                .Series.Where(s =>
                    s.Category == FredSeriesCategory.InterestRates
                    && (includeFedFunds || s.SeriesId != "FEDFUNDS")
                )
                .Select(s => new FredSeries
                {
                    SeriesId = s.SeriesId,
                    Title = s.Title ?? s.SeriesId,
                    Category = s.Category,
                    CountryCode = s.CountryCode,
                    Source = s.Source,
                })
        );
        DbContext.Add(
            new FredSeries
            {
                SeriesId = EuroExchangeRates.SeriesId("AUD"),
                Title = "Australian dollar per euro",
                CountryCode = "EZ",
                Category = FredSeriesCategory.ExchangeRates,
                Source = IndicatorSource.Ecb,
            }
        );
    }

    private async Task Check(string query, params string[] expected)
    {
        var ids = await Repository.Search(query).Select(s => s.SeriesId).ToArrayAsync();
        ids.Should().BeEquivalentTo(expected, "the search was {0}", query);
    }

    private async Task CheckHistory(string query, params string[] expected)
    {
        var ids = await Repository.GetBySeriesId(query).Select(s => s.SeriesId).ToArrayAsync();
        ids.Should().BeEquivalentTo(expected, "the history request was {0}", query);
    }

    [Fact]
    public async Task Lookup_RegisteredTitlesAndIds_KeepTheImporterIdentity()
    {
        AddRates(EcbInterestRateSources.Registered);
        AddOtherRates();
        await DbContext.SaveChangesAsync();

        foreach (var rate in EcbInterestRateSources.Registered)
        {
            await Check(rate.SeriesId, rate.SeriesId);
            await CheckHistory(rate.SeriesId, rate.SeriesId);
            await Check(rate.Title, rate.SeriesId);
            if (rate.Dataflow is "FM" or "EST")
                await CheckHistory(rate.Title, rate.SeriesId);
            else
                await CheckHistory(rate.Title);
        }
        var spot = EcbInterestRateSources.YieldCurveSpotRates.Series.First();
        await Check(spot.SourceKey, spot.SeriesId);
        var page = Repository.Search("ECB AAA spot rates").OrderBy(s => s.SeriesId);
        (await page.CountAsync()).Should().Be(6);
        (await page.Skip(1).Take(2).Select(s => s.SeriesId).ToArrayAsync())
            .Should()
            .Equal(
                EcbInterestRateSources
                    .YieldCurveSpotRates.Series.Select(s => s.SeriesId)
                    .Order(StringComparer.Ordinal)
                    .Skip(1)
                    .Take(2)
            );
    }

    [Fact]
    public async Task Lookup_SingleRates_ResolveBeforeCategoryAndRespectExactIds()
    {
        AddRates(EcbInterestRateSources.Registered);
        AddOtherRates();
        await DbContext.SaveChangesAsync();

        var estr = EcbInterestRateSources.EuroShortTermRate.Series.Single().SeriesId;
        foreach (
            var query in new[]
            {
                "ESTR",
                "€STR",
                "€-STR",
                "€ STR",
                "€STR rate",
                "euro €STR",
                "Euro short-term rate",
                "ECB €STR",
                "daily €STR",
            }
        )
        {
            await Check(query, estr);
            await CheckHistory(query, estr);
        }
        foreach (
            var query in new[]
            {
                "$STR",
                "ECB $STR",
                "euro $STR",
                "$STR rate",
                "£ STR",
                "¥-STR",
                "₹STR",
                "€STR $STR",
            }
        )
        {
            await Check(query);
            await CheckHistory(query);
        }
        var policy = EcbInterestRateSources.PolicyRates.Series;
        foreach (
            var (query, target) in new[]
            {
                ("ECB deposit rate", policy[0]),
                ("deposit facility", policy[0]),
                ("ECB refi rate", policy[1]),
                ("ECB main refinancing operations", policy[1]),
                ("ECB marginal lending rate", policy[2]),
                ("marginal lending facility", policy[2]),
            }
        )
        {
            await Check(query, target.SeriesId);
            await CheckHistory(query, target.SeriesId);
        }

        DbContext.Add(new FredSeries { SeriesId = "ESTR", Title = "Exact stored ID" });
        DbContext.Add(new FredSeries { SeriesId = "$STR", Title = "Exact stored symbol ID" });
        await DbContext.SaveChangesAsync();
        await Check(" estr ", "ESTR");
        await CheckHistory(" estr ", "ESTR");
        await Check("$str", "$STR");
        await CheckHistory("$str", "$STR");
    }

    [Fact]
    public async Task Search_NationalYields_RequireTheMonthlyTenYearInstrument()
    {
        var national = EcbInterestRateSources.ConvergenceBondYields.Series;
        AddRates(EcbInterestRateSources.Registered);
        AddOtherRates();
        await DbContext.SaveChangesAsync();

        foreach (var rate in national)
        {
            var country = rate.Title.Split(" 10-Year")[0];
            await Check($"{country} 10Y", rate.SeriesId);
            await Check($"{country} monthly government bond yield", rate.SeriesId);
            foreach (
                var wrong in new[]
                {
                    "1 year yield",
                    "4 year yield",
                    "2 year yield",
                    "daily 10-year yield",
                }
            )
                await Check($"{country} {wrong}");
        }
        var germany = national.Single(c => c.CountryCode == "DE").SeriesId;
        foreach (
            var query in new[]
            {
                "Bund",
                "10Y Bund",
                "German 10Y Bund yield",
                "Germany 10 yr yield",
                "Germany 10yrs convergence",
                "ECB Germany 10-year bond",
            }
        )
        {
            await Check(query, germany);
            await CheckHistory(query);
        }
        await Check("the Netherlands yield", national.Single(c => c.CountryCode == "NL").SeriesId);
        await Check(
            "monthly national 10-year convergence yields",
            national.Select(c => c.SeriesId).ToArray()
        );
        await CheckHistory("convergence yields");
    }

    [Fact]
    public async Task Search_AreaGroups_UseWholeTenorsAndOnlySupportedQualifiers()
    {
        AddRates(EcbInterestRateSources.Registered);
        AddOtherRates();
        await DbContext.SaveChangesAsync();

        var policy = EcbInterestRateSources.PolicyRates.Series.Select(r => r.SeriesId).ToArray();
        var curve = EcbInterestRateSources.YieldCurveSpotRates.Series;
        foreach (var query in new[] { "ECB policy rates", "ECB key interest rates" })
        {
            await Check(query, policy);
            await CheckHistory(query);
        }
        foreach (
            var query in new[]
            {
                "euro area AAA",
                "ECB yield curve",
                "eurozone spot rates",
                "ECB AAA spot yield curve",
            }
        )
        {
            await Check(query, curve.Select(c => c.SeriesId).ToArray());
            await CheckHistory(query);
        }
        foreach (var rate in curve)
        {
            var tenor = rate.SourceKey.Split('_').Last();
            await Check($"Euro area AAA {tenor.TrimEnd('Y')} year spot rate", rate.SeriesId);
            await Check($"ECB daily {tenor} yield curve", rate.SeriesId);
            await CheckHistory($"ECB {tenor} yield curve");
        }

        foreach (
            var query in new[]
            {
                "€STR futures",
                "€STR 3M",
                "ECB refi rate monthly",
                "ECB deposit rate spread",
                "ECB key rates weekly",
                "Bund future",
                "daily German 10Y Bund yield",
                "Bund 2Y",
                "Germany France bond yields",
                "Germany 10Y spread",
                "Germany 10Y corporate bond",
                "Germany 10 yr 2 yr yield",
                "Germany 3 month yield",
                "ECB AAA 6m",
                "Euro area AAA 1 year spot rate",
                "eurozone yield curve 2 year 3 year",
                "ECB monthly AAA 10 year",
                "ECB AAA 10Y swap",
                "ECB AAA mystery",
                "ECB 10Y yield curve spread",
            }
        )
        {
            await Check(query);
            await CheckHistory(query);
        }
    }

    [Fact]
    public async Task Search_OrdinaryMaturities_ExcludeOnlyIncompatibleCatalogueYieldsInBothTiers()
    {
        AddRates(EcbInterestRateSources.Registered);
        AddOtherRates();
        DbContext.Add(
            new FredSeries
            {
                SeriesId = "T10Y2Y",
                Title = "10-Year Treasury Minus 2-Year Treasury",
                Category = FredSeriesCategory.YieldSpreads,
            }
        );
        await DbContext.SaveChangesAsync();

        var yields = EcbInterestRateSources
            .Registered.Where(s => s.Dataflow is "IRS" or "YC")
            .Select(s => s.SeriesId)
            .ToArray();
        foreach (
            var query in new[]
            {
                "1 year government bond yield",
                "german 1 year yield",
                "euro area 1 year government bond",
                "6m government bond",
                "3 month yield",
                "4 yr yield",
            }
        )
        {
            var ids = await Repository.Search(query).Select(s => s.SeriesId).ToArrayAsync();
            ids.Should().NotIntersectWith(yields, "the search was {0}", query);
            if (query == "1 year government bond yield")
                ids.Should()
                    .Contain("BOC-BD.CDN.10YR.DQ.YLD", "only catalogue yields are excluded");
            if (query == "german 1 year yield")
                ids.Should().Contain("DGS1", "ordinary fallback still includes US matches");
        }
        foreach (
            var query in new[]
            {
                "2 year 10 year missing",
                "10 year 2 year missing",
                "2Y 10yrs missing bond",
            }
        )
        {
            var ids = await Repository
                .Search(query)
                .Where(s => yields.Contains(s.SeriesId))
                .Select(s => s.SeriesId)
                .ToArrayAsync();
            ids.Should()
                .BeEquivalentTo(
                    yields.Where(id =>
                        id.StartsWith("ECB-IRS") || id.EndsWith("SR_2Y") || id.EndsWith("SR_10Y")
                    ),
                    "the search was {0}",
                    query
                );
        }
        await Check("DGS1", "DGS1");
        await Check("T10Y2Y", "T10Y2Y");
        await Check("yield curve", "T10Y2Y");
        await Check("Canada 2 year bond yield", "BOC-BD.CDN.2YR.DQ.YLD");
        await Check("Australian dollar", EuroExchangeRates.SeriesId("AUD"));
        foreach (var query in new[] { "STR", "ECB rate" })
            (
                await Repository
                    .Search(query)
                    .AnyAsync(s => s.Category == FredSeriesCategory.ExchangeRates)
            )
                .Should()
                .BeTrue();
        DbContext.AddRange(
            new FredSeries { SeriesId = "AAA", Title = "US corporate yield" },
            new FredSeries
            {
                SeriesId = "OTHER",
                Title = "Germany inflation DE German Czech yield",
            },
            new FredSeries { SeriesId = "COMPARE", Title = "Germany vs US Canada 10Y yield" }
        );
        await DbContext.SaveChangesAsync();
        await Check("AAA", "AAA");
        foreach (var query in new[] { "Germany vs US 10Y yield", "Canada Germany yield" })
            await Check(query, "COMPARE");
        foreach (
            var query in new[]
            {
                "Germany",
                "Germany inflation",
                "DE yield",
                "German yield",
                "Czech yield",
            }
        )
            (await Repository.Search(query).AnyAsync(s => s.SeriesId == "OTHER"))
                .Should()
                .BeTrue("the search was {0}", query);
        (await Repository.Search("1").AnyAsync(s => s.SeriesId.EndsWith("SR_10Y")))
            .Should()
            .BeTrue();
        (
            await Repository
                .Search("T10Y2Y missing bond")
                .AnyAsync(s => s.SeriesId.EndsWith("SR_30Y"))
        )
            .Should()
            .BeTrue();
    }

    [Fact]
    public async Task Lookup_PartialAndAbsentImports_NeverSubstituteTextMatches()
    {
        AddOtherRates(includeFedFunds: false);
        DbContext.AddRange(
            new FredSeries
            {
                SeriesId = "STATCAN-V41690973",
                CountryCode = "CA",
                Title = "Canadian core CPI",
                Category = FredSeriesCategory.Inflation,
            },
            new FredSeries
            {
                SeriesId = "OTHER",
                Title = "jobless claims payrolls yield curve ECB rate",
            }
        );
        await DbContext.SaveChangesAsync();
        foreach (
            var name in new[]
            {
                "fed funds rate",
                "federal funds rate",
                "jobless claims",
                "initial jobless claims",
                "payrolls",
                "nonfarm payrolls",
                "non farm payrolls",
                "yield curve",
                "treasury yield curve",
                "core CPI",
                "€STR",
                "ECB refi rate",
                "ECB key rates",
                "Bund",
                "Germany yield",
                "euro area AAA",
                "ECB AAA 2Y",
            }
        )
        {
            await Check(name);
            await CheckHistory(name);
        }
        var deposit = EcbInterestRateSources.PolicyRates.Series.First();
        var spot = EcbInterestRateSources.YieldCurveSpotRates.Series.First();
        var french = EcbInterestRateSources.ConvergenceBondYields.Series.Single(s =>
            s.CountryCode == "FR"
        );
        AddRates([deposit, spot, french]);
        await DbContext.SaveChangesAsync();
        await Check("ECB policy rates", deposit.SeriesId);
        await Check("ECB AAA spot rates", spot.SeriesId);
        await Check("convergence yields", french.SeriesId);
        foreach (var query in new[] { "Bund", "ECB AAA 3Y", "ECB marginal lending rate", "ESTR" })
            await Check(query);
        await CheckHistory("ECB policy rates");
        await CheckHistory("ECB AAA spot rates");
    }

    [Fact]
    public async Task Tools_DefaultCapAndCountryScopes_ShowTheRequestedStoredSeries()
    {
        AddRates(EcbInterestRateSources.Registered);
        AddOtherRates();
        DbContext.Add(
            new FredSeries
            {
                SeriesId = "BCRP-PD04704XD",
                Title = "Gold",
                CountryCode = "PE",
                Category = FredSeriesCategory.Commodities,
                Source = IndicatorSource.Bcrp,
            }
        );
        await DbContext.SaveChangesAsync();
        var tools = Tools;
        var estr = EcbInterestRateSources.EuroShortTermRate.Series.Single().SeriesId;
        foreach (var query in new[] { "ESTR", "€STR", "€STR rate" })
            (await tools.SearchEconomicIndicators(query))
                .Should()
                .Contain(estr)
                .And.Contain("| EZ |")
                .And.NotContain("FEDFUNDS");
        (await tools.GetEconomicIndicator("€STR")).Should().Contain(estr);
        foreach (var query in new[] { "$STR", "£ STR", "¥-STR", "€STR futures" })
        {
            (await tools.SearchEconomicIndicators(query)).Should().Contain("No match");
            (await tools.GetEconomicIndicator(query)).Should().Contain("No match");
        }
        (await tools.SearchEconomicIndicators("Bund"))
            .Should()
            .Contain("ECB-IRS.M.DE")
            .And.Contain("| DE |");
        (await tools.GetEconomicIndicator("Bund")).Should().Contain("No match");
        (await tools.SearchEconomicIndicators("convergence yields"))
            .Should()
            .Contain("Showing first 20 of 27");
        (await tools.SearchEconomicIndicators("Bund futures"))
            .Should()
            .Contain("No match")
            .And.Contain("empty query");
        (await tools.GetLatestEconomicIndicators())
            .Should()
            .Contain("FEDFUNDS")
            .And.NotContain("ECB-");
        (await tools.GetLatestEconomicIndicators(country: "EZ"))
            .Should()
            .Contain(estr)
            .And.NotContain("ECB-IRS");
        (await tools.GetLatestEconomicIndicators(country: "de"))
            .Should()
            .Contain("ECB-IRS.M.DE")
            .And.NotContain(estr);
        (await tools.GetLatestEconomicIndicators("Commodities", "PE"))
            .Should()
            .Contain("BCRP-PD04704XD");
        var codes = await DbContext
            .Set<FredSeries>()
            .Select(s => s.CountryCode)
            .Distinct()
            .OrderBy(c => c)
            .ToListAsync();
        (await tools.GetLatestEconomicIndicators(country: "XX"))
            .Should()
            .Contain(string.Join(", ", codes));
    }
}

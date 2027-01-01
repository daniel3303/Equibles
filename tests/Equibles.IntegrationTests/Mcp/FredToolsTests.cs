using Equibles.Core.Contracts;
using Equibles.Fred.Data.Models;
using Equibles.Fred.Mcp.Captures;
using Equibles.Fred.Mcp.Tools;
using Equibles.Fred.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

[Collection(ParadeDbCollection.Name)]
public class FredToolsTests : ParadeDbMcpTestBase
{
    private FredSeries _fedFundsSeries;
    private FredSeries _cpiSeries;
    private FredSeries _gdpSeries;

    public FredToolsTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private FredTools Sut() =>
        new(
            new FredSeriesRepository(DbContext),
            new FredObservationRepository(DbContext),
            new FredReleaseDateRepository(DbContext),
            ErrorManager,
            NullLogger<FredTools>()
        );

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();

        _fedFundsSeries = new FredSeries
        {
            SeriesId = "FEDFUNDS",
            Title = "Federal Funds Effective Rate",
            Category = FredSeriesCategory.InterestRates,
            Frequency = "Monthly",
            Units = "Percent",
            SeasonalAdjustment = "Not Seasonally Adjusted",
        };
        _cpiSeries = new FredSeries
        {
            SeriesId = "CPIAUCSL",
            Title = "Consumer Price Index for All Urban Consumers",
            Category = FredSeriesCategory.Inflation,
            Frequency = "Monthly",
            Units = "Index 1982-1984=100",
            SeasonalAdjustment = "Seasonally Adjusted",
        };
        _gdpSeries = new FredSeries
        {
            SeriesId = "GDP",
            Title = "Gross Domestic Product",
            Category = FredSeriesCategory.GdpAndOutput,
            Frequency = "Quarterly",
            Units = "Billions of Dollars",
            SeasonalAdjustment = "Seasonally Adjusted Annual Rate",
            ObservationEnd = new DateOnly(2025, 4, 1),
            LastUpdated = new DateTime(2025, 5, 2, 14, 30, 45, DateTimeKind.Utc).AddTicks(
                1_234_560
            ),
        };

        DbContext.Set<FredSeries>().AddRange(_fedFundsSeries, _cpiSeries, _gdpSeries);
        DbContext
            .Set<FredObservation>()
            .AddRange(
                new FredObservation
                {
                    FredSeriesId = _fedFundsSeries.Id,
                    Date = new DateOnly(2025, 1, 1),
                    Value = 4.33m,
                },
                new FredObservation
                {
                    FredSeriesId = _fedFundsSeries.Id,
                    Date = new DateOnly(2025, 2, 1),
                    Value = 4.33m,
                },
                new FredObservation
                {
                    FredSeriesId = _fedFundsSeries.Id,
                    Date = new DateOnly(2025, 3, 1),
                    Value = 4.50m,
                },
                new FredObservation
                {
                    FredSeriesId = _fedFundsSeries.Id,
                    Date = new DateOnly(2025, 6, 1),
                    Value = 4.25m,
                },
                new FredObservation
                {
                    FredSeriesId = _fedFundsSeries.Id,
                    Date = new DateOnly(2025, 9, 1),
                    Value = 4.00m,
                },
                new FredObservation
                {
                    FredSeriesId = _cpiSeries.Id,
                    Date = new DateOnly(2025, 1, 1),
                    Value = 315.5m,
                },
                new FredObservation
                {
                    FredSeriesId = _cpiSeries.Id,
                    Date = new DateOnly(2025, 2, 1),
                    Value = 316.2m,
                },
                new FredObservation
                {
                    FredSeriesId = _cpiSeries.Id,
                    Date = new DateOnly(2025, 3, 1),
                    Value = 317.0m,
                },
                new FredObservation
                {
                    FredSeriesId = _gdpSeries.Id,
                    Date = new DateOnly(2025, 1, 1),
                    Value = 28500.0m,
                },
                new FredObservation
                {
                    FredSeriesId = _gdpSeries.Id,
                    Date = new DateOnly(2025, 4, 1),
                    Value = 28800.0m,
                }
            );

        await DbContext.SaveChangesAsync();
    }

    // ── GetEconomicIndicator ───────────────────────────────────────────

    [Fact]
    public async Task GetEconomicIndicator_SeriesFoundWithObservations_ReturnsFormattedTable()
    {
        var result = await Sut().GetEconomicIndicator("FEDFUNDS", "2025-01-01", "2025-12-31");

        result.Should().Contain("Federal Funds Effective Rate (FEDFUNDS)");
        result.Should().Contain("Units: Percent");
        result.Should().Contain("Frequency: Monthly");
        result.Should().Contain("| Date | Value |");
        result.Should().Contain("2025-01-01");
        result.Should().Contain("| 4.33 |");
        // A stored scale never reaches the text: 4.50 reads 4.5, as a revised 3.6300000000 reads 3.63.
        result.Should().Contain("| 4.5 |");
    }

    [Fact]
    public async Task GetEconomicIndicator_SeriesNotFound_ReturnsNotFoundMessage()
    {
        var result = await Sut().GetEconomicIndicator("NONEXISTENT");

        result.Should().Contain("No match");
        result.Should().Contain("NONEXISTENT");
        result.Should().Contain("SearchEconomicIndicators");
    }

    [Fact]
    public async Task GetEconomicIndicator_StandardNameAlias_ResolvesSeries()
    {
        var result = await Sut().GetEconomicIndicator("fed funds rate", "2025-01-01", "2025-12-31");

        result.Should().Contain("Federal Funds Effective Rate (FEDFUNDS)");
    }

    [Fact]
    public async Task GetEconomicIndicator_DateFiltering_ReturnsOnlyObservationsInRange()
    {
        var result = await Sut().GetEconomicIndicator("FEDFUNDS", "2025-02-01", "2025-03-31");

        result.Should().Contain("2025-02-01");
        result.Should().Contain("2025-03-01");
        result.Should().NotContain("2025-01-01");
        result.Should().NotContain("2025-06-01");
        result.Should().NotContain("2025-09-01");
    }

    [Fact]
    public async Task GetEconomicIndicator_RangeStartingBeforeStoredCoverage_SaysWhereCoverageBegins()
    {
        _fedFundsSeries.ObservationStart = new DateOnly(1954, 7, 1);
        await DbContext.SaveChangesAsync();

        var cut = await Sut().GetEconomicIndicator("FEDFUNDS", "2019-07-01", "2025-03-31");
        var inside = await Sut().GetEconomicIndicator("FEDFUNDS", "2025-01-01", "2025-03-31");

        cut.Should()
            .Contain(
                "Stored coverage for FEDFUNDS begins 2025-01-01 (the series itself starts 1954-07-01); the requested range starts earlier"
            );
        inside.Should().NotContain("Stored coverage");
    }

    [Fact]
    public async Task GetEconomicIndicator_RowsDatedAfterToday_AreNamedAsProjections()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        DbContext
            .Set<FredObservation>()
            .Add(
                new FredObservation
                {
                    FredSeriesId = _gdpSeries.Id,
                    Date = today.AddYears(2),
                    Value = 31000.0m,
                }
            );
        await DbContext.SaveChangesAsync();

        var ahead = await Sut()
            .GetEconomicIndicator("GDP", "2025-01-01", $"{today.AddYears(3):yyyy-MM-dd}");
        var measured = await Sut().GetEconomicIndicator("GDP", "2025-01-01", "2025-12-31");

        ahead
            .Should()
            .Contain(
                $"1 of these rows are dated after {today:yyyy-MM-dd}: the publisher's projections"
            );
        measured.Should().NotContain("projections");
    }

    [Fact]
    public async Task GetEconomicIndicator_MaxResultsLimit_ReturnsOnlyRequestedCount()
    {
        var result = await Sut()
            .GetEconomicIndicator("FEDFUNDS", "2025-01-01", "2025-12-31", maxResults: 2);

        result.Should().Contain("2025-06-01");
        result.Should().Contain("2025-09-01");
        result.Should().NotContain("2025-01-01");
        result.Should().NotContain("2025-02-01");
        result.Should().NotContain("2025-03-01");
    }

    [Fact]
    public async Task GetEconomicIndicator_CaseInsensitiveSeriesId_FindsSeries()
    {
        var result = await Sut().GetEconomicIndicator("fedfunds", "2025-01-01", "2025-12-31");

        result.Should().Contain("Federal Funds Effective Rate (FEDFUNDS)");
    }

    [Fact]
    public async Task GetEconomicIndicator_NoObservationsInRange_ReturnsNoObservationsMessage()
    {
        var result = await Sut().GetEconomicIndicator("FEDFUNDS", "2020-01-01", "2020-12-31");

        result.Should().Contain("No observations found");
        result.Should().Contain("FEDFUNDS");
    }

    [Fact]
    public async Task GetEconomicIndicator_DefaultDatesUsedWhenOmitted_ReturnsRecentData()
    {
        DbContext
            .Set<FredObservation>()
            .Add(
                new FredObservation
                {
                    FredSeriesId = _fedFundsSeries.Id,
                    Date = DateOnly.FromDateTime(DateTime.UtcNow.AddMonths(-3)),
                    Value = 5.00m,
                }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetEconomicIndicator("FEDFUNDS");

        result.Should().Contain("Federal Funds Effective Rate (FEDFUNDS)");
        result.Should().Contain("5");
    }

    [Fact]
    public async Task GetEconomicIndicator_MalformedStartDate_ReturnsExplicitError()
    {
        var result = await Sut().GetEconomicIndicator("FEDFUNDS", "01/15/2025");

        result.Should().Contain("Unknown startDate '01/15/2025'");
        result.Should().Contain("yyyy-MM-dd");
        result.Should().NotContain("| 2025-", "a rejected date must not silently return data");
    }

    [Fact]
    public async Task GetEconomicIndicator_MalformedEndDate_ReturnsExplicitError()
    {
        var result = await Sut().GetEconomicIndicator("FEDFUNDS", "2025-01-01", "last year");

        result.Should().Contain("Unknown endDate 'last year'");
        result.Should().Contain("yyyy-MM-dd");
    }

    [Fact]
    public async Task GetEconomicIndicator_InvertedRange_NamesTheUserError()
    {
        var result = await Sut().GetEconomicIndicator("FEDFUNDS", "2025-12-31", "2025-01-01");

        result.Should().Contain("startDate (2025-12-31) is after endDate (2025-01-01)");
        result
            .Should()
            .NotContain("No observations found", "the error is the swap, not a data gap");
    }

    [Fact]
    public async Task GetEconomicIndicator_EndDateOnly_DefaultsStartRelativeToEnd()
    {
        // endDate alone must mean "the year up to then", not an empty range against
        // a start defaulted off today.
        var result = await Sut().GetEconomicIndicator("FEDFUNDS", endDate: "2025-03-31");

        result.Should().Contain("2025-01-01");
        result.Should().Contain("2025-03-01");
        result.Should().NotContain("2025-06-01");
    }

    [Fact]
    public async Task GetEconomicIndicator_TruncatedRange_AppendsNewestKeptNote()
    {
        var result = await Sut()
            .GetEconomicIndicator("FEDFUNDS", "2025-01-01", "2025-12-31", maxResults: 2);

        result.Should().Contain("Showing the newest 2 of 5 observations");
        result.Should().Contain("raise maxResults");
    }

    [Fact]
    public async Task GetEconomicIndicator_CompleteRange_HasNoTruncationNote()
    {
        var result = await Sut().GetEconomicIndicator("FEDFUNDS", "2025-01-01", "2025-12-31");

        result.Should().NotContain("Showing the newest");
    }

    [Fact]
    public async Task GetEconomicIndicator_ObservationsOrderedByDateAscending()
    {
        var result = await Sut().GetEconomicIndicator("FEDFUNDS", "2025-01-01", "2025-12-31");

        var jan = result.IndexOf("2025-01-01", StringComparison.Ordinal);
        var feb = result.IndexOf("2025-02-01", StringComparison.Ordinal);
        var mar = result.IndexOf("2025-03-01", StringComparison.Ordinal);
        var jun = result.IndexOf("2025-06-01", StringComparison.Ordinal);
        var sep = result.IndexOf("2025-09-01", StringComparison.Ordinal);

        jan.Should().BeLessThan(feb);
        feb.Should().BeLessThan(mar);
        mar.Should().BeLessThan(jun);
        jun.Should().BeLessThan(sep);
    }

    // ── GetLatestEconomicIndicators ──────────────────────────────────────────

    [Fact]
    public async Task GetLatestEconomicIndicators_AllCategories_ReturnsAllSeries()
    {
        var result = await Sut().GetLatestEconomicIndicators();

        result.Should().Contain("Latest Economic Indicators");
        result.Should().Contain("FEDFUNDS");
        result.Should().Contain("CPIAUCSL");
        result.Should().Contain("GDP");
        result.Should().Contain("Federal Funds Effective Rate");
        result.Should().Contain("Consumer Price Index");
        result.Should().Contain("Gross Domestic Product");
    }

    [Fact]
    public async Task GetLatestEconomicIndicators_SpecificCategoryFilter_ReturnsOnlyMatchingCategory()
    {
        var result = await Sut().GetLatestEconomicIndicators("InterestRates");

        result.Should().Contain("FEDFUNDS");
        result.Should().Contain("Federal Funds Effective Rate");
        result.Should().NotContain("CPIAUCSL");
        result.Should().NotContain("GDP");
    }

    [Fact]
    public async Task GetLatestEconomicIndicators_CaseInsensitiveCategoryFilter()
    {
        var result = await Sut().GetLatestEconomicIndicators("interestrates");

        result.Should().Contain("FEDFUNDS");
        result.Should().NotContain("CPIAUCSL");
    }

    // A snapshot reads one country: Canada's policy rate never appears among US conditions, and
    // country=CA reads only Canadian series, each naming its publisher.
    [Fact]
    public async Task GetLatestEconomicIndicators_ReadsOneCountryAtATime()
    {
        var policyRate = new FredSeries
        {
            SeriesId = "BOC-V39079",
            Title = "Bank of Canada Target for the Overnight Rate",
            Category = FredSeriesCategory.InterestRates,
            Frequency = "D",
            Units = "Percent",
            CountryCode = "CA",
            Source = IndicatorSource.BankOfCanada,
            SourceKey = "V39079",
        };
        DbContext.Set<FredSeries>().Add(policyRate);
        DbContext
            .Set<FredObservation>()
            .Add(
                new FredObservation
                {
                    FredSeriesId = policyRate.Id,
                    Date = new DateOnly(2026, 10, 30),
                    Value = 2.50m,
                }
            );
        await DbContext.SaveChangesAsync();

        var us = await Sut().GetLatestEconomicIndicators();
        var canada = await Sut().GetLatestEconomicIndicators(country: "ca");
        var history = await Sut().GetEconomicIndicator("BOC-V39079", "2026-10-01", "2026-10-31");

        us.Should().Contain("FEDFUNDS").And.NotContain("BOC-V39079");
        canada
            .Should()
            .Contain("Latest Economic Indicators (CA):")
            .And.Contain("BOC-V39079")
            .And.NotContain("FEDFUNDS");
        history.Should().Contain("Country: CA | Source: Bank of Canada");
        (await Sut().GetLatestEconomicIndicators(country: "XX")).Should().Contain("country");
    }

    // The euro area reads the ECB's rates; one the ECB stopped setting keeps its history but never reads as current.
    [Fact]
    public async Task GetLatestEconomicIndicators_LeavesOutASeriesItsPublisherNoLongerUpdates()
    {
        FredSeries EuroRate(string currency, bool discontinued, DateOnly end, decimal value)
        {
            var series = new FredSeries
            {
                SeriesId = $"ECB-EXR.D.{currency}.EUR.SP00.A",
                Title = $"{currency} per euro (ECB reference exchange rate)",
                Category = FredSeriesCategory.ExchangeRates,
                Frequency = "D",
                Units = $"{currency} per euro",
                CountryCode = "EZ",
                Source = IndicatorSource.Ecb,
                SourceKey = $"EXR.D.{currency}.EUR.SP00.A",
                ObservationEnd = end,
                Discontinued = discontinued,
            };
            DbContext.Set<FredSeries>().Add(series);
            DbContext
                .Set<FredObservation>()
                .Add(
                    new FredObservation
                    {
                        FredSeriesId = series.Id,
                        Date = end,
                        Value = value,
                    }
                );
            return series;
        }
        EuroRate("PLN", false, new DateOnly(2026, 12, 4), 4.449m);
        EuroRate("RUB", true, new DateOnly(2022, 3, 1), 117.201m);
        await DbContext.SaveChangesAsync();

        var euroArea = await Sut().GetLatestEconomicIndicators(country: "ez");
        var history = await Sut()
            .GetEconomicIndicator("ECB-EXR.D.RUB.EUR.SP00.A", "2022-02-01", "2022-03-31");
        var search = await Sut().SearchEconomicIndicators("RUB");

        euroArea
            .Should()
            .Contain("ECB-EXR.D.PLN.EUR.SP00.A")
            .And.NotContain("ECB-EXR.D.RUB.EUR.SP00.A")
            .And.Contain("1 series their publisher no longer updates are left out");
        history
            .Should()
            .Contain("Country: EZ | Source: European Central Bank")
            .And.Contain(
                "European Central Bank no longer updates ECB-EXR.D.RUB.EUR.SP00.A; its last observation is 2022-03-01."
            );
        search.Should().Contain("2022-03-01 (no longer updated)");
    }

    // Every euro-area rate here has stopped, so the empty snapshot says why instead of reading as no data at all.
    [Fact]
    public async Task GetLatestEconomicIndicators_SaysWhenEveryRateInScopeHasStopped()
    {
        DbContext
            .Set<FredSeries>()
            .Add(
                new FredSeries
                {
                    SeriesId = "ECB-EXR.D.RUB.EUR.SP00.A",
                    Title = "Russian rouble per euro (ECB reference exchange rate)",
                    Category = FredSeriesCategory.ExchangeRates,
                    CountryCode = "EZ",
                    Source = IndicatorSource.Ecb,
                    SourceKey = "EXR.D.RUB.EUR.SP00.A",
                    Discontinued = true,
                }
            );
        await DbContext.SaveChangesAsync();

        var euroArea = await Sut().GetLatestEconomicIndicators(country: "ez");

        euroArea
            .Should()
            .Contain("1 series their publisher no longer updates are left out")
            .And.NotContain("No economic indicator series found");
    }

    [Fact]
    public async Task GetLatestEconomicIndicators_EmptyDatabase_ReturnsNoSeriesMessage()
    {
        // Wipe the seeded data from THIS test's instance — Respawn runs before each test, but
        // InitializeAsync re-seeds. To test the empty path we delete in-place.
        DbContext.Set<FredObservation>().RemoveRange(DbContext.Set<FredObservation>().ToList());
        DbContext.Set<FredSeries>().RemoveRange(DbContext.Set<FredSeries>().ToList());
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetLatestEconomicIndicators();

        result.Should().Contain("No economic indicator series found");
    }

    [Fact]
    public async Task GetLatestEconomicIndicators_ShowsLatestObservationValues()
    {
        var result = await Sut().GetLatestEconomicIndicators();

        result.Should().Contain("2025-09-01");
        result.Should().Contain("4");

        result.Should().Contain("2025-03-01");
        result.Should().Contain("317");

        result.Should().Contain("2025-04-01");
        result.Should().Contain("28800");
    }

    [Fact]
    public async Task GetLatestEconomicIndicators_InvalidCategory_ReturnsExplicitErrorNotEverything()
    {
        // A failed filter must surface, not silently return the unfiltered snapshot.
        var result = await Sut().GetLatestEconomicIndicators("InvalidCategory");

        result.Should().Contain("Unknown category 'InvalidCategory'");
        result.Should().Contain("InterestRates");
        result.Should().Contain("Inflation");
        result.Should().NotContain("FEDFUNDS");
    }

    [Fact]
    public async Task GetLatestEconomicIndicators_NumericCategory_IsRejectedNotParsedByOrdinal()
    {
        // Enum.TryParse would accept "5" as an ordinal; the tool must reject it.
        var result = await Sut().GetLatestEconomicIndicators("5");

        result.Should().Contain("Unknown category '5'");
        result.Should().NotContain("FEDFUNDS");
    }

    [Fact]
    public async Task GetLatestEconomicIndicators_RendersMarkdownTableHeaders()
    {
        var result = await Sut().GetLatestEconomicIndicators();

        result
            .Should()
            .Contain(
                "| Series | Title | Latest Date | Value | Previous | Previous Date | Change | Units | Frequency |"
            );
        result
            .Should()
            .Contain(
                "|--------|-------|-------------|-------|----------|---------------|--------|-------|-----------|"
            );
    }

    [Fact]
    public async Task GetLatestEconomicIndicators_ShowsPreviousValueAndChange()
    {
        var result = await Sut().GetLatestEconomicIndicators();

        // FEDFUNDS: latest 4.00 (2025-09-01), previous 4.25 (2025-06-01) → -0.25.
        result.Should().Contain("| 2025-09-01 | 4 | 4.25 | 2025-06-01 | -0.25 |");
        // GDP: latest 28800 (2025-04-01), previous 28500 → positive change carries a sign.
        result.Should().Contain("+300");
    }

    [Fact]
    public async Task GetLatestEconomicIndicators_GroupsByCategory()
    {
        var result = await Sut().GetLatestEconomicIndicators();

        result.Should().Contain($"**{FredSeriesCategory.InterestRates}**");
        result.Should().Contain($"**{FredSeriesCategory.Inflation}**");
        result.Should().Contain($"**{FredSeriesCategory.GdpAndOutput}**");
    }

    // ── SearchEconomicIndicators ───────────────────────────────────────

    // A capped search fills with US series before Canadian ones: BOC-V39079 sorts ahead of
    // FEDFUNDS by id, and would otherwise push a US rate out of a one-row answer.
    [Fact]
    public async Task SearchEconomicIndicators_ListsUsSeriesBeforeCanadianOnes()
    {
        DbContext
            .Set<FredSeries>()
            .Add(
                new FredSeries
                {
                    SeriesId = "BOC-V39079",
                    Title = "Bank of Canada Target for the Overnight Rate",
                    Category = FredSeriesCategory.InterestRates,
                    Units = "Percent",
                    CountryCode = "CA",
                    Source = IndicatorSource.BankOfCanada,
                    SourceKey = "V39079",
                }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().SearchEconomicIndicators("interest rates", maxResults: 1);

        result.Should().Contain("FEDFUNDS").And.NotContain("BOC-V39079");
    }

    [Fact]
    public async Task SearchEconomicIndicators_MatchesBySeriesId_ReturnsResults()
    {
        var result = await Sut().SearchEconomicIndicators("FEDFUNDS");

        result.Should().Contain("FEDFUNDS");
        result.Should().Contain("Federal Funds Effective Rate");
        result.Should().Contain("InterestRates");
    }

    [Fact]
    public async Task SearchEconomicIndicators_MatchesByTitleKeyword_ReturnsResults()
    {
        var result = await Sut().SearchEconomicIndicators("Consumer Price");

        result.Should().Contain("CPIAUCSL");
        result.Should().Contain("Consumer Price Index");
    }

    [Fact]
    public async Task SearchEconomicIndicators_CaseInsensitiveSearch()
    {
        var result = await Sut().SearchEconomicIndicators("gross domestic");

        result.Should().Contain("GDP");
        result.Should().Contain("Gross Domestic Product");
    }

    [Fact]
    public async Task SearchEconomicIndicators_NoMatches_ExplainsCuratedScope()
    {
        var result = await Sut().SearchEconomicIndicators("zzzznonexistent");

        result
            .Should()
            .Contain("No match for 'zzzznonexistent' in the curated set of stored indicators");
        result.Should().Contain("empty query");
    }

    [Fact]
    public async Task SearchEconomicIndicators_CategoryNameQuery_ReturnsWholeCategory()
    {
        // "inflation" appears in neither the CPI series id nor its title — only the
        // category match can surface it. This is the audit's headline recall gap.
        var result = await Sut().SearchEconomicIndicators("inflation");

        result.Should().Contain("CPIAUCSL");
        result.Should().NotContain("FEDFUNDS");
        result.Should().NotContain("| GDP |");
    }

    [Fact]
    public async Task SearchEconomicIndicators_EmptyQuery_ListsAllTrackedSeries()
    {
        var result = await Sut().SearchEconomicIndicators("");

        result.Should().Contain("All tracked economic indicator series:");
        result.Should().Contain("FEDFUNDS");
        result.Should().Contain("CPIAUCSL");
        result.Should().Contain("GDP");
    }

    [Fact]
    public async Task SearchEconomicIndicators_Truncated_AppendsTruncationNote()
    {
        var result = await Sut().SearchEconomicIndicators("", maxResults: 1);

        result.Should().Contain("Showing first 1 of 3 results");
        result.Should().Contain("raise maxResults");
    }

    [Fact]
    public async Task SearchEconomicIndicators_CompleteResult_HasNoTruncationNote()
    {
        var result = await Sut().SearchEconomicIndicators("FEDFUNDS");

        result.Should().NotContain("Showing first");
    }

    [Fact]
    public async Task SearchEconomicIndicators_ResultLimit_RespectsMaxResults()
    {
        var result = await Sut().SearchEconomicIndicators("e", maxResults: 1);

        var dataLines = result
            .Split('\n')
            .Where(l => l.StartsWith("| ") && !l.Contains("Series ID") && !l.Contains("---"))
            .ToList();

        dataLines.Should().HaveCount(1);
    }

    [Fact]
    public async Task SearchEconomicIndicators_PartialSeriesIdMatch_ReturnsResults()
    {
        var result = await Sut().SearchEconomicIndicators("FED");

        result.Should().Contain("FEDFUNDS");
    }

    [Fact]
    public async Task SearchEconomicIndicators_RendersMarkdownTableHeaders()
    {
        var result = await Sut().SearchEconomicIndicators("GDP");

        result.Should().Contain("| Series ID | Title | Category | Frequency | Units |");
        result.Should().Contain("|-----------|-------|----------|-----------|-------|");
    }

    [Fact]
    public async Task SearchEconomicIndicators_RendersObservationAndSyncFreshnessSeparately()
    {
        var result = await Sut().SearchEconomicIndicators("GDP");

        result.Should().Contain("| Latest Observation | Last Synced (UTC) |");
        result.Should().Contain("| 2025-04-01 | 2025-05-02T14:30:45.1234560Z |");
    }

    [Fact]
    public async Task SearchEconomicIndicators_EscapesExternalTableCells()
    {
        _gdpSeries.Title = "Gross\\|Domestic\r\nProduct";
        await DbContext.SaveChangesAsync();

        var result = await Sut().SearchEconomicIndicators("GDP");

        result.Should().Contain(@"Gross\\\|Domestic  Product");
    }

    [Fact]
    public async Task SearchEconomicIndicators_MultipleMatches_ReturnsAll()
    {
        var result = await Sut().SearchEconomicIndicators("a");

        result.Should().Contain("FEDFUNDS");
        result.Should().Contain("CPIAUCSL");
    }

    // ── Card captures ──────────────────────────────────────────────────

    // A card beside the answer gets the observations the answer kept, oldest first, and the cut in a reader's words.
    [Fact]
    public async Task GetEconomicIndicator_RecordsTheObservationsItListed()
    {
        using var scope = McpResultCapture.Begin();
        await Sut().GetEconomicIndicator("FEDFUNDS", "2025-01-01", "2025-12-31", maxResults: 2);

        var capture = scope.Get<EconomicIndicatorCapture>();
        capture.Series.SeriesId.Should().Be("FEDFUNDS");
        capture
            .Observations.Select(o => o.Date)
            .Should()
            .Equal(new DateOnly(2025, 6, 1), new DateOnly(2025, 9, 1));
        capture.TotalInRange.Should().Be(5);
        capture.Notes.Should().Equal("Showing the newest 2 of 5 observations in the range.");
    }

    // ── Change from a year earlier ─────────────────────────────────────

    private async Task AddYearEarlier(FredSeries series, string date, decimal value)
    {
        DbContext
            .Set<FredObservation>()
            .Add(
                new FredObservation
                {
                    FredSeriesId = series.Id,
                    Date = DateOnly.Parse(date),
                    Value = value,
                }
            );
        await DbContext.SaveChangesAsync();
    }

    // "How has inflation moved": CPI is an index, so its change from a year earlier is a percent change.
    [Fact]
    public async Task GetEconomicIndicator_YearOverYearOfAnIndex_PrintsThePercentChange()
    {
        await AddYearEarlier(_cpiSeries, "2024-03-01", 312.230m);
        using var scope = McpResultCapture.Begin();

        var result = await Sut()
            .GetEconomicIndicator("CPIAUCSL", "2025-02-01", "2025-03-31", transform: "yoy");

        result.Should().Contain("Change from a year earlier, in percent");
        result.Should().Contain("| 2025-03-01 | 317 | 312.23 | 1.53 |");
        result.Should().Contain("| 2025-02-01 | 316.2 | N/A | N/A |");
        result.Should().Contain("1 of these observations has no stored observation a year earlier");
        // The year-earlier rows are bases, not part of the range or its cut.
        result.Should().NotContain("Showing the newest");
        var capture = scope.Get<EconomicIndicatorCapture>();
        capture.TotalInRange.Should().Be(2);
        capture.YearAgoChanges.Should().Equal(null, 1.53m);
        capture.ChangeInPoints.Should().BeFalse();
    }

    // A rate is already in percent: its change from a year earlier is in percentage points.
    [Fact]
    public async Task GetEconomicIndicator_YearOverYearOfARate_PrintsPercentagePoints()
    {
        await AddYearEarlier(_fedFundsSeries, "2024-09-01", 5.13m);
        using var scope = McpResultCapture.Begin();

        var result = await Sut()
            .GetEconomicIndicator("FEDFUNDS", "2025-09-01", "2025-09-30", transform: "yoy");

        result.Should().Contain("Change from a year earlier, in percentage points");
        result.Should().Contain("| 2025-09-01 | 4 | 5.13 | -1.13 |");
        scope.Get<EconomicIndicatorCapture>().ChangeInPoints.Should().BeTrue();
    }

    // A weekly series compares the same weekday 52 weeks back (364 days), a day after the same date a year earlier;
    // the newest week must still find its base.
    [Fact]
    public async Task GetEconomicIndicator_YearOverYearOfAWeeklySeries_FindsTheNewestWeeksBase()
    {
        var mortgage = new FredSeries
        {
            SeriesId = "MORTGAGE30US",
            Title = "30-Year Fixed Rate Mortgage Average in the United States",
            Category = FredSeriesCategory.InterestRates,
            Frequency = "W",
            Units = "Percent",
            SeasonalAdjustment = "Not Seasonally Adjusted",
        };
        DbContext.Set<FredSeries>().Add(mortgage);
        await DbContext.SaveChangesAsync();
        await AddYearEarlier(mortgage, "2024-11-14", 6.78m);
        await AddYearEarlier(mortgage, "2024-11-21", 6.84m);
        await AddYearEarlier(mortgage, "2025-11-13", 6.24m);
        await AddYearEarlier(mortgage, "2025-11-20", 6.26m);
        using var scope = McpResultCapture.Begin();

        var result = await Sut()
            .GetEconomicIndicator("MORTGAGE30US", "2025-11-13", "2025-11-20", transform: "yoy");

        result.Should().Contain("| 2025-11-20 | 6.26 | 6.84 | -0.58 |");
        result.Should().Contain("| 2025-11-13 | 6.24 | 6.78 | -0.54 |");
        result.Should().NotContain("no stored observation a year earlier");
        scope.Get<EconomicIndicatorCapture>().YearAgoChanges.Should().Equal(-0.54m, -0.58m);
    }

    [Fact]
    public async Task GetEconomicIndicator_YearOverYearOfASeriesAlreadyAChange_IsRefused()
    {
        _gdpSeries.Units = "Percent Change from Preceding Period";
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetEconomicIndicator("GDP", transform: "yoy");

        result.Should().Contain("is already stated as a change");
    }

    [Fact]
    public async Task GetEconomicIndicator_UnknownTransform_NamesTheArgument()
    {
        var result = await Sut().GetEconomicIndicator("CPIAUCSL", transform: "mom");

        result.Should().Contain("transform");
    }

    // ── Answer outcomes ────────────────────────────────────────────────

    [Theory]
    [InlineData("NOPE", null, null, null, AnswerOutcome.UnknownIdentifier, "NOPE")]
    [InlineData("FEDFUNDS", "2010-01-01", "2010-12-31", null, AnswerOutcome.NoData, "FEDFUNDS")]
    [InlineData("FEDFUNDS", "soon", null, null, AnswerOutcome.InvalidInput, "FEDFUNDS")]
    [InlineData("FEDFUNDS", null, "later", null, AnswerOutcome.InvalidInput, "FEDFUNDS")]
    [InlineData(
        "FEDFUNDS",
        "2025-12-31",
        "2025-01-01",
        null,
        AnswerOutcome.InvalidInput,
        "FEDFUNDS"
    )]
    [InlineData("FEDFUNDS", null, null, "mom", AnswerOutcome.InvalidInput, "FEDFUNDS")]
    [InlineData("FEDFUNDS", "2025-01-01", "2025-12-31", null, null, null)]
    public async Task GetEconomicIndicator_MarksWhyAnAnswerFoundNothing(
        string seriesId,
        string startDate,
        string endDate,
        string transform,
        string expectedOutcome,
        string expectedSubject
    )
    {
        var outcome = AnswerOutcome.Begin();

        await Sut().GetEconomicIndicator(seriesId, startDate, endDate, transform: transform);

        outcome.Read().Should().Be((expectedOutcome, expectedSubject));
    }

    [Theory]
    [InlineData("Rates", "US", AnswerOutcome.InvalidInput, "Rates")]
    [InlineData(null, "Atlantis", AnswerOutcome.InvalidInput, "Atlantis")]
    [InlineData("Housing", "US", AnswerOutcome.NoData, "Housing")]
    [InlineData("Inflation", "US", null, null)]
    public async Task GetLatestEconomicIndicators_MarksWhyAnAnswerFoundNothing(
        string category,
        string country,
        string expectedOutcome,
        string expectedSubject
    )
    {
        var outcome = AnswerOutcome.Begin();

        await Sut().GetLatestEconomicIndicators(category, country);

        outcome.Read().Should().Be((expectedOutcome, expectedSubject));
    }

    [Fact]
    public async Task SearchEconomicIndicators_NoMatches_MarksTheQueryOutsideCoverage()
    {
        var outcome = AnswerOutcome.Begin();

        await Sut().SearchEconomicIndicators("zzzznonexistent");

        outcome.Read().Should().Be((AnswerOutcome.OutsideCoverage, "zzzznonexistent"));
        outcome.Query.Should().Be("zzzznonexistent");
    }
}

using Equibles.Core.Contracts;
using Equibles.Fred.Data.Models;
using Equibles.Fred.HostedService.Extensions;
using Equibles.Fred.HostedService.Models;
using Equibles.Fred.HostedService.Services;
using Equibles.Fred.Mcp.Captures;
using Equibles.Fred.Mcp.Tools;
using Equibles.Fred.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// GetEconomicCalendar renders the stored FRED release calendar. Pin the core
/// contract: dates inside the requested range render chronologically with the
/// release name, its importance tier, and the series the release updates; dates
/// outside the range are excluded; minImportance drops the lower tiers (the
/// daily rate prints that otherwise drown the tier-1 releases); an empty range
/// returns the no-data message instead of an empty table; and a window reaching
/// outside the stored dates says so.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FredToolsGetEconomicCalendarTests : ParadeDbMcpTestBase
{
    private FredRelease _cpiRelease;
    private FredRelease _employmentRelease;
    private FredRelease _sofrRelease;

    public FredToolsGetEconomicCalendarTests(ParadeDbFixture fixture)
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

        _cpiRelease = new FredRelease
        {
            ReleaseId = 10,
            Name = "Consumer Price Index",
            Importance = FredReleaseImportance.High,
        };
        _employmentRelease = new FredRelease
        {
            ReleaseId = 50,
            Name = "Employment Situation",
            Importance = FredReleaseImportance.High,
        };
        _sofrRelease = new FredRelease
        {
            ReleaseId = 445,
            Name = "Secured Overnight Financing Rate Data",
            Importance = FredReleaseImportance.Low,
        };
        DbContext.Set<FredRelease>().AddRange(_cpiRelease, _employmentRelease, _sofrRelease);

        DbContext
            .Set<FredSeries>()
            .AddRange(
                new FredSeries
                {
                    SeriesId = "CPIAUCSL",
                    Title = "Consumer Price Index for All Urban Consumers",
                    Category = FredSeriesCategory.Inflation,
                    FredReleaseId = _cpiRelease.Id,
                },
                new FredSeries
                {
                    SeriesId = "CPILFESL",
                    Title = "CPI Less Food and Energy",
                    Category = FredSeriesCategory.Inflation,
                    FredReleaseId = _cpiRelease.Id,
                },
                new FredSeries
                {
                    SeriesId = "UNRATE",
                    Title = "Unemployment Rate",
                    Category = FredSeriesCategory.Employment,
                    FredReleaseId = _employmentRelease.Id,
                },
                new FredSeries
                {
                    SeriesId = "SOFR",
                    Title = "Secured Overnight Financing Rate",
                    Category = FredSeriesCategory.InterestRates,
                    FredReleaseId = _sofrRelease.Id,
                }
            );

        DbContext
            .Set<FredReleaseDate>()
            .AddRange(
                new FredReleaseDate
                {
                    FredReleaseId = _employmentRelease.Id,
                    Date = new(2026, 6, 5),
                },
                new FredReleaseDate { FredReleaseId = _cpiRelease.Id, Date = new(2026, 6, 11) },
                // A daily low-tier print inside the range — filtered out by minImportance.
                new FredReleaseDate { FredReleaseId = _sofrRelease.Id, Date = new(2026, 6, 11) },
                // Outside the queried range — must not render.
                new FredReleaseDate { FredReleaseId = _cpiRelease.Id, Date = new(2026, 8, 12) }
            );

        await DbContext.SaveChangesAsync();
    }

    [Fact]
    public async Task GetEconomicCalendar_RangeWithReleases_RendersChronologicalRowsWithTierAndSeries()
    {
        var result = await Sut().GetEconomicCalendar("2026-06-01", "2026-06-30");

        result.Should().Contain("| 2026-06-05 | US | Employment Situation |  | High | UNRATE |");
        result
            .Should()
            .Contain("| 2026-06-11 | US | Consumer Price Index |  | High | CPIAUCSL, CPILFESL |");
        result
            .Should()
            .Contain("| 2026-06-11 | US | Secured Overnight Financing Rate Data |  | Low | SOFR |");
        result.Should().NotContain("2026-08-12");

        // Chronological: the employment print comes before the CPI print.
        result
            .IndexOf("Employment Situation", StringComparison.Ordinal)
            .Should()
            .BeLessThan(result.IndexOf("Consumer Price Index", StringComparison.Ordinal));

        // Within a day, higher tiers render first: CPI (High) before SOFR (Low).
        result
            .IndexOf("Consumer Price Index", StringComparison.Ordinal)
            .Should()
            .BeLessThan(
                result.IndexOf("Secured Overnight Financing Rate Data", StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task GetEconomicCalendar_EveryMarketByDefault_CountryNarrows()
    {
        var release = new FredRelease
        {
            CountryCode = "CA",
            Source = IndicatorSource.StatisticsCanada,
            SourceKey = "Labour Force Survey",
            Name = "Labour Force Survey",
            Importance = FredReleaseImportance.High,
        };
        DbContext.Set<FredRelease>().Add(release);
        DbContext
            .Set<FredReleaseDate>()
            .Add(
                new FredReleaseDate
                {
                    FredReleaseId = release.Id,
                    Date = new(2026, 6, 5),
                    ReferencePeriod = "May 2026",
                }
            );
        await DbContext.SaveChangesAsync();

        var everyMarket = await Sut().GetEconomicCalendar("2026-06-01", "2026-06-30");
        var canada = await Sut().GetEconomicCalendar("2026-06-01", "2026-06-30", country: "ca");

        everyMarket
            .Should()
            .Contain("| 2026-06-05 | CA | Labour Force Survey | May 2026 | High |  |");
        everyMarket.Should().Contain("Employment Situation");
        canada.Should().Contain("Labour Force Survey");
        canada.Should().NotContain("Employment Situation");
    }

    [Fact]
    public async Task GetEconomicCalendar_UnknownCountry_IsRefusedNotAnEmptyCalendar()
    {
        var result = await Sut().GetEconomicCalendar("2026-06-01", "2026-06-30", country: "Canada");

        result.Should().Contain("country");
        result.Should().Contain("US");
        result.Should().NotContain("No economic releases");
    }

    [Fact]
    public async Task GetEconomicCalendar_MinImportanceHigh_DropsLowerTiers()
    {
        var result = await Sut()
            .GetEconomicCalendar("2026-06-01", "2026-06-30", minImportance: "high");

        result.Should().Contain("Employment Situation");
        result.Should().Contain("Consumer Price Index");
        result.Should().NotContain("Secured Overnight Financing Rate Data");
    }

    [Fact]
    public async Task GetEconomicCalendar_InvalidMinImportance_ReturnsGuidance()
    {
        var result = await Sut()
            .GetEconomicCalendar("2026-06-01", "2026-06-30", minImportance: "critical");

        result.Should().Contain("Unknown minImportance 'critical'");
        result.Should().Contain("low, medium, high");
        result.Should().NotContain("Consumer Price Index");
    }

    [Fact]
    public async Task GetEconomicCalendar_NumericMinImportance_IsRejectedNotParsedByOrdinal()
    {
        // Enum.TryParse accepts "5", yielding an undefined tier that filters out
        // everything and would read as a factual "no releases" answer.
        var result = await Sut()
            .GetEconomicCalendar("2026-06-01", "2026-06-30", minImportance: "5");

        result.Should().Contain("Unknown minImportance '5'");
        result.Should().NotContain("No economic releases");
    }

    [Fact]
    public async Task GetEconomicCalendar_MalformedStartDate_ReturnsExplicitError()
    {
        // The old behavior silently swapped an unparseable date for the default
        // window and answered as if that was what the caller asked for.
        var result = await Sut().GetEconomicCalendar("next week");

        result.Should().Contain("Unknown startDate 'next week'");
        result.Should().Contain("yyyy-MM-dd");
    }

    [Fact]
    public async Task GetEconomicCalendar_MalformedEndDate_ReturnsExplicitError()
    {
        var result = await Sut().GetEconomicCalendar("2026-06-01", "06/30/2026");

        result.Should().Contain("Unknown endDate '06/30/2026'");
        result.Should().Contain("yyyy-MM-dd");
    }

    [Fact]
    public async Task GetEconomicCalendar_InvertedRange_NamesTheUserError()
    {
        var result = await Sut().GetEconomicCalendar("2026-08-01", "2026-07-01");

        result.Should().Contain("startDate (2026-08-01) is after endDate (2026-07-01)");
        result.Should().NotContain("No economic releases", "the error is the swap, not a data gap");
    }

    [Fact]
    public async Task GetEconomicCalendar_OverTheCap_LeavesTheLowTierOutBeforeAScheduledPrint()
    {
        // Three rows in June, two scheduled prints and one daily SOFR row. A cap of 2 keeps both
        // prints: a chronological cut would have kept SOFR's date and dropped nothing a reader
        // can see, while a real month holds hundreds of daily rows ahead of CPI.
        var result = await Sut().GetEconomicCalendar("2026-06-01", "2026-06-30", maxResults: 2);

        result.Should().Contain("Employment Situation").And.Contain("Consumer Price Index");
        result.Should().NotContain("Secured Overnight Financing Rate Data");
        result.Should().Contain("1 release date(s) below Medium importance are left out");
        result.Should().NotContain("truncated at");
    }

    [Fact]
    public async Task GetEconomicCalendar_TopTierOverTheCap_HeaderNamesCoveredRangeAndFooterNotes()
    {
        // Even the High tier exceeds a cap of 1, so the header must not claim the full range
        // and the footer must say how to see the rest.
        var result = await Sut().GetEconomicCalendar("2026-06-01", "2026-06-30", maxResults: 1);

        result.Should().Contain("truncated at 1 rows, shown only through 2026-06-05");
        result.Should().Contain("Showing first 1 of 2 results");
        result.Should().Contain("1 release date(s) below High importance are left out");
    }

    [Fact]
    public async Task GetEconomicCalendar_OnlyLowRowsOverTheCap_CutsChronologicallyInsteadOfAnsweringEmpty()
    {
        DbContext
            .Set<FredReleaseDate>()
            .AddRange(
                new FredReleaseDate { FredReleaseId = _sofrRelease.Id, Date = new(2026, 9, 1) },
                new FredReleaseDate { FredReleaseId = _sofrRelease.Id, Date = new(2026, 9, 2) }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetEconomicCalendar("2026-09-01", "2026-09-30", maxResults: 1);

        result.Should().Contain("truncated at 1 rows, shown only through 2026-09-01");
        result.Should().Contain("Secured Overnight Financing Rate Data");
        result.Should().NotContain("are left out");
    }

    [Fact]
    public async Task GetEconomicCalendar_NotTruncated_HeaderClaimsFullRangeWithoutNotes()
    {
        var result = await Sut().GetEconomicCalendar("2026-06-01", "2026-06-30");

        result.Should().Contain("Economic release calendar (2026-06-01 to 2026-06-30):");
        result.Should().NotContain("truncated");
        result.Should().NotContain("Showing first");
    }

    // A quiet weekend is ordinary; a week without a single stored release is a gap the host can repair.
    [Theory]
    [InlineData("2026-06-14", null, null)]
    [InlineData("2026-06-18", null, null)]
    [InlineData("2026-06-19", AnswerOutcome.NoData, "calendar")]
    public async Task GetEconomicCalendar_EmptyRangeInsideStoredDates_IsMarkedOnlyFromAFullWeek(
        string endDate,
        string expectedOutcome,
        string expectedSubject
    )
    {
        DbContext
            .Set<FredReleaseDate>()
            .Add(
                new FredReleaseDate
                {
                    FredReleaseId = _employmentRelease.Id,
                    Date = new(2026, 8, 7),
                }
            );
        await DbContext.SaveChangesAsync();
        var outcome = AnswerOutcome.Begin();

        var result = await Sut().GetEconomicCalendar("2026-06-13", endDate);

        result.Should().Contain($"No economic releases between 2026-06-13 and {endDate}.");
        result.Should().NotContain("Stored history begins").And.NotContain("Stored schedule runs");
        outcome.Read().Should().Be((expectedOutcome, expectedSubject));
    }

    // The decision days reach years further back than CPI and jobs, so the window is not empty and
    // would otherwise read as a month without either print.
    [Fact]
    public async Task GetEconomicCalendar_OnlyFomcStoredInTheWindow_NamesWhereTheOtherHistoriesBegin()
    {
        var fomc = new FredRelease
        {
            ReleaseId = 101,
            Name = "FOMC Press Release",
            Importance = FredReleaseImportance.High,
        };
        DbContext.Set<FredRelease>().Add(fomc);
        DbContext
            .Set<FredReleaseDate>()
            .AddRange(
                new FredReleaseDate { FredReleaseId = fomc.Id, Date = new(2025, 1, 29) },
                new FredReleaseDate { FredReleaseId = fomc.Id, Date = new(2025, 3, 19) },
                new FredReleaseDate { FredReleaseId = fomc.Id, Date = new(2026, 12, 9) }
            );
        await DbContext.SaveChangesAsync();
        var outcome = AnswerOutcome.Begin();

        var result = await Sut().GetEconomicCalendar("2025-03-01", "2025-03-31");

        result.Should().Contain("| 2025-03-19 | US | FOMC Press Release |");
        result
            .Should()
            .Contain(
                "Stored history begins: US Consumer Price Index 2026-06-11; US Employment Situation 2026-06-05. Earlier dates of these releases are not stored, so a missing one does not mean nothing was released."
            );
        result.Should().NotContain("Stored schedule runs to");
        outcome.Read().Should().Be(((string)null, (string)null));
    }

    [Fact]
    public async Task GetEconomicCalendar_WindowBeforeAllStoredHistory_IsMarkedOutsideCoverage()
    {
        var outcome = AnswerOutcome.Begin();

        var result = await Sut().GetEconomicCalendar("2025-03-01", "2025-03-31");

        result
            .Should()
            .Contain("No economic releases are stored between 2025-03-01 and 2025-03-31.")
            .And.Contain("Stored history begins: US Consumer Price Index 2026-06-11");
        outcome.Read().Should().Be((AnswerOutcome.OutsideCoverage, "calendar"));
    }

    [Fact]
    public async Task GetEconomicCalendar_HistoryNote_KeepsToTheCountryAndImportanceAsked()
    {
        FredRelease Canadian(string name, FredReleaseImportance importance) =>
            new()
            {
                CountryCode = "CA",
                Source = IndicatorSource.StatisticsCanada,
                SourceKey = name,
                Name = name,
                Importance = importance,
            };
        var labour = Canadian("Labour Force Survey", FredReleaseImportance.High);
        var trade = Canadian("Merchandise trade", FredReleaseImportance.Medium);
        DbContext.Set<FredRelease>().AddRange(labour, trade);
        DbContext
            .Set<FredReleaseDate>()
            .AddRange(
                new FredReleaseDate { FredReleaseId = labour.Id, Date = new(2026, 9, 4) },
                new FredReleaseDate { FredReleaseId = trade.Id, Date = new(2026, 9, 3) }
            );
        await DbContext.SaveChangesAsync();

        var canada = await Sut().GetEconomicCalendar("2025-03-01", "2025-03-31", country: "CA");
        var high = await Sut()
            .GetEconomicCalendar("2025-03-01", "2025-03-31", minImportance: "high", country: "CA");

        canada
            .Should()
            .Contain(
                "Stored history begins: CA Labour Force Survey 2026-09-04; CA Merchandise trade 2026-09-03. Earlier"
            );
        high.Should().Contain("Stored history begins: CA Labour Force Survey 2026-09-04. Earlier");
    }

    [Fact]
    public async Task GetEconomicCalendar_WindowWiderThanTheStoredDates_NamesBothBounds()
    {
        var result = await Sut().GetEconomicCalendar("2025-01-01", "2027-12-31");

        result
            .Should()
            .Contain(
                "Stored history begins: US Consumer Price Index 2026-06-11; US Employment Situation 2026-06-05."
            )
            .And.Contain(
                "Stored schedule runs to: US Employment Situation 2026-06-05; US Consumer Price Index 2026-08-12."
            );
        result
            .IndexOf("Stored history begins", StringComparison.Ordinal)
            .Should()
            .BeLessThan(result.IndexOf("Stored schedule runs to", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("soon", null, null, null, "soon")]
    [InlineData("2026-06-01", "later", null, null, "later")]
    [InlineData("2026-08-01", "2026-07-01", null, null, "2026-08-01 to 2026-07-01")]
    [InlineData("2026-06-01", "2026-06-30", "critical", null, "critical")]
    [InlineData("2026-06-01", "2026-06-30", null, "Canada", "Canada")]
    public async Task GetEconomicCalendar_RefusedArgument_IsMarkedInvalidInput(
        string startDate,
        string endDate,
        string minImportance,
        string country,
        string expectedSubject
    )
    {
        var outcome = AnswerOutcome.Begin();

        await Sut().GetEconomicCalendar(startDate, endDate, minImportance, country: country);

        outcome.Read().Should().Be((AnswerOutcome.InvalidInput, expectedSubject));
    }

    // One release scheduled further ahead must not hide that another's dates end, and a Low one is
    // not worth a line.
    [Fact]
    public async Task GetEconomicCalendar_WindowPastTheStoredSchedule_NamesWhereEachScheduleEnds()
    {
        FredRelease Canadian(string name, IndicatorSource source) =>
            new()
            {
                CountryCode = "CA",
                Source = source,
                SourceKey = name,
                Name = name,
                Importance = FredReleaseImportance.High,
            };
        var labour = Canadian("Labour Force Survey", IndicatorSource.StatisticsCanada);
        var rate = Canadian("Interest rate announcement", IndicatorSource.BankOfCanada);
        DbContext.Set<FredRelease>().AddRange(labour, rate);
        DbContext
            .Set<FredReleaseDate>()
            .AddRange(
                new FredReleaseDate { FredReleaseId = labour.Id, Date = new(2026, 9, 4) },
                new FredReleaseDate { FredReleaseId = rate.Id, Date = new(2026, 12, 9) }
            );
        await DbContext.SaveChangesAsync();

        var empty = await Sut().GetEconomicCalendar("2026-10-01", "2026-10-31");
        var partial = await Sut().GetEconomicCalendar("2026-08-01", "2026-08-31", country: "US");

        empty
            .Should()
            .Contain("No economic releases are stored between 2026-10-01 and 2026-10-31.")
            .And.Contain(
                "Stored schedule runs to: CA Labour Force Survey 2026-09-04; US Employment Situation 2026-06-05; US Consumer Price Index 2026-08-12. Later dates of these releases are not stored"
            );
        partial
            .Should()
            .Contain("| 2026-08-12 | US | Consumer Price Index |")
            .And.Contain("US Consumer Price Index 2026-08-12")
            .And.NotContain("CA ")
            .And.NotContain("US Secured Overnight Financing Rate Data 2026-06-11");
    }

    // Against the real engine: the latest release states its print, the next one the value before it, and only allSeries
    // lists what stands behind the headline.
    [Fact]
    public async Task GetEconomicCalendar_LatestAndNextRelease_StateTheHeadlineValues()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var release = new FredRelease
        {
            CountryCode = "CA",
            Source = IndicatorSource.StatisticsCanada,
            SourceKey = "Consumer Price Index",
            Name = "Canadian prices",
            Importance = FredReleaseImportance.High,
        };
        FredSeries Series(string id, string title) =>
            new()
            {
                SeriesId = id,
                Title = title,
                Units = "Index 2002=100",
                Frequency = "M",
                CountryCode = "CA",
                FredRelease = release,
            };
        var allItems = Series("STATCAN-V41690973", "All items");
        var adjusted = Series("STATCAN-V41690914", "Adjusted");
        FredObservation Value(FredSeries series, int daysAgo, decimal value, int storedDaysAgo) =>
            new()
            {
                FredSeries = series,
                Date = today.AddDays(-daysAgo),
                Value = value,
                CreationTime = DateTime.UtcNow.AddDays(-storedDaysAgo),
            };
        DbContext.AddRange(
            Value(allItems, 70, 168.5m, 40),
            Value(allItems, 40, 170m, 2),
            Value(adjusted, 70, 167m, 40)
        );
        DbContext
            .Set<FredReleaseDate>()
            .AddRange(
                new[] { -33, -3, 27 }.Select(days => new FredReleaseDate
                {
                    FredRelease = release,
                    Date = today.AddDays(days),
                })
            );
        await DbContext.SaveChangesAsync();
        var (start, end) = ($"{today.AddDays(-35):yyyy-MM-dd}", $"{today.AddDays(30):yyyy-MM-dd}");

        var compact = await Sut().GetEconomicCalendar(start, end, country: "CA");
        var detailed = await Sut().GetEconomicCalendar(start, end, country: "CA", allSeries: true);

        var (newest, before) = (today.AddDays(-40), today.AddDays(-70));
        const string Headline = "STATCAN-V41690973 (Index 2002=100)";
        compact.Should().Contain("| Past | - | - | - |");
        compact
            .Should()
            .Contain(
                $"| Released | {Headline} | 170 ({newest:yyyy-MM-dd}) | 168.5 ({before:yyyy-MM-dd}) |"
            );
        compact.Should().Contain($"| Upcoming | {Headline} | - | 170 ({newest:yyyy-MM-dd}) |");
        compact.Should().NotContain("| Adjusted |");
        detailed
            .Should()
            .Contain(
                $"| {today.AddDays(-3):yyyy-MM-dd} | Canadian prices | STATCAN-V41690914 | Adjusted | - | 167 ({before:yyyy-MM-dd}) | — | Index 2002=100 |"
            )
            .And.Contain("| +1.5 |");
    }

    [Fact]
    public async Task GetEconomicCalendar_ForwardFiguresShowTheirMeasureAndPublicationDate()
    {
        var series = await DbContext
            .Set<FredSeries>()
            .Where(s => s.FredReleaseId == _cpiRelease.Id)
            .ToDictionaryAsync(s => s.SeriesId);
        series["CPIAUCSL"].Units = "Index";
        series["CPIAUCSL"].Discontinued = true;
        await DbContext.SaveChangesAsync();
        await using var services = new ServiceCollection()
            .AddScoped(_ => Fixture.CreateDbContext())
            .AddFredForwardFigures()
            .BuildServiceProvider(validateScopes: true);
        await using var scope = services.CreateAsyncScope();
        var writer = scope.ServiceProvider.GetRequiredService<IFredForwardFigureWriter>();
        var headline = new ForwardFigureInput(
            _cpiRelease.Id,
            series["CPIAUCSL"].Id,
            new DateOnly(2026, 5, 1),
            null,
            ForwardFigureKind.AdvanceEstimate,
            "private-source",
            ForwardFigureMeasure.Level,
            326.125m,
            "Index",
            true,
            new DateOnly(2026, 6, 9),
            new DateTimeOffset(2026, 6, 9, 15, 0, 0, TimeSpan.Zero),
            new DateOnly(2026, 6, 11),
            "private-document"
        );
        await writer.Write(headline);
        var differentMeasure = headline with
        {
            Kind = ForwardFigureKind.Nowcast,
            Measure = ForwardFigureMeasure.MonthOverMonthPercent,
            Value = 0.3m,
            Units = "%",
            MatchesSeriesMeasureAndUnits = false,
        };
        await writer.Write(differentMeasure);
        await writer.Write(
            differentMeasure with
            {
                FredSeriesId = series["CPILFESL"].Id,
                Kind = ForwardFigureKind.SurveyMedian,
                Value = 0.2m,
            }
        );

        var compact = await Sut().GetEconomicCalendar("2026-06-11", "2026-06-11");
        var detailed = await Sut().GetEconomicCalendar("2026-06-11", "2026-06-11", allSeries: true);

        compact
            .Should()
            .Contain(
                "| Past | - | - | - | CPIAUCSL Advance estimate 326.125 Index (level, published 2026-06-09); "
                    + "CPIAUCSL Nowcast 0.3 % (month-over-month percent; different measure or units from the series, published 2026-06-09) |"
            );
        detailed
            .Should()
            .Contain(
                "CPILFESL Survey median 0.2 % (month-over-month percent; different measure or units from the series, published 2026-06-09)"
            );
    }

    // A rate takes effect the day after its decision, and a report that updates no series still states where it stands.
    [Fact]
    public async Task GetEconomicCalendar_RateDecisionAndReportWithoutSeries_StateTheirStatus()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var decision = today.AddDays(-4);
        FredRelease Bank(string name) =>
            new()
            {
                CountryCode = "CA",
                Source = IndicatorSource.BankOfCanada,
                SourceKey = name,
                Name = name,
                Importance = FredReleaseImportance.High,
            };
        var announcement = Bank("Rate announcement");
        var report = Bank("Policy report");
        var rate = new FredSeries
        {
            SeriesId = "BOC-V39079",
            Title = "Overnight rate",
            Frequency = "D",
            CountryCode = "CA",
            FredRelease = announcement,
        };
        DbContext.AddRange(
            Enumerable
                .Range(-2, 7)
                .Select(day => new FredObservation
                {
                    FredSeries = rate,
                    Date = decision.AddDays(day),
                    Value = day > 0 ? 2.75m : 2.5m,
                })
        );
        DbContext
            .Set<FredReleaseDate>()
            .AddRange(
                new FredReleaseDate { FredRelease = announcement, Date = decision },
                new FredReleaseDate { FredRelease = report, Date = decision },
                new FredReleaseDate { FredRelease = report, Date = today.AddDays(20) }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetEconomicCalendar(
                $"{decision:yyyy-MM-dd}",
                $"{today.AddDays(30):yyyy-MM-dd}",
                country: "CA"
            );

        result
            .Should()
            .Contain(
                $"| Released | BOC-V39079 | 2.75 ({decision.AddDays(1):yyyy-MM-dd}) | 2.5 ({decision:yyyy-MM-dd}) |"
            );
        result.Should().Contain("| Policy report |  | High |  | Released | - | - | - |");
        result.Should().Contain("| Policy report |  | High |  | Upcoming | - | - | - |");
    }
}

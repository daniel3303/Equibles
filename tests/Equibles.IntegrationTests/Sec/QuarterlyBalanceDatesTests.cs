using System.Data.Common;
using System.Globalization;
using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Equibles.IntegrationTests.Sec;

/// <summary>Which filings prove the close of a quarterly reporter's fourth quarter.</summary>
[Collection(ParadeDbCollection.Name)]
public class QuarterlyBalanceDatesTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string Year2025 = "10-K 2026-01-26 2025-01-01 2025-12-31 2025 FY";
    private const string ThirdQuarter = "10-Q 2025-10-27 2025-07-01 2025-09-30 2025 Q3";

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData("a quarter of the year", Year2025, ThirdQuarter)]
    [InlineData(
        "the first quarter after it",
        Year2025,
        "10-Q 2026-04-27 2026-01-01 2026-03-31 2026 Q1"
    )]
    [InlineData(
        "comparatives restamped with the report's year",
        Year2025,
        ThirdQuarter,
        "10-K 2026-01-26 2024-01-01 2024-12-31 2025 FY",
        "10-K 2026-01-26 2023-01-01 2023-12-31 2025 FY"
    )]
    [InlineData(
        "an amendment that states an older year alone",
        "10-K 2025-01-27 2024-01-01 2024-12-31 2024 FY",
        "10-K/A 2026-03-02 2024-01-01 2024-12-31 2025 FY",
        Year2025,
        ThirdQuarter
    )]
    [InlineData(
        "a 20-F beside quarters of a profit",
        "20-F 2026-03-26 2025-01-01 2025-12-31 2025 FY",
        "6-K 2025-11-20 2025-07-01 2025-09-30 2025 Q3"
    )]
    [InlineData(
        "a national regulator's forms",
        "NativeForm 2026-03-20 2025-01-01 2025-12-31 2025 FY",
        "NativeForm 2025-11-14 2025-07-01 2025-09-30 2025 Q3",
        "NativeForm 2025-11-14 2025-01-01 2025-09-30 2025 Q3"
    )]
    public async Task Load_MeasuredYearOfAQuarterlyReporter_IsItsClose(
        string because,
        params string[] filed
    )
    {
        var issuer = await Seed(filed);

        var dates = await Load(issuer);

        dates.Should().Contain((issuer, 2025), new DateOnly(2025, 12, 31), because);
    }

    [Theory]
    [InlineData("no quarter is reported", Year2025)]
    [InlineData("no annual report measures the year", ThirdQuarter)]
    [InlineData(
        "the year is only a quarterly report's",
        "10-Q 2026-10-26 2025-01-01 2025-12-31 2025 FY",
        ThirdQuarter
    )]
    [InlineData(
        "the company reports half-years",
        "20-F 2026-03-26 2025-01-01 2025-12-31 2025 FY",
        "6-K 2025-08-20 2025-01-01 2025-06-30 2025 Q2"
    )]
    [InlineData(
        "a quarter of sales alone is a trading update",
        "20-F 2026-03-26 2025-01-01 2025-12-31 2025 FY",
        "6-K 2025-11-20 2025-07-01 2025-09-30 2025 Q3 Revenues"
    )]
    [InlineData(
        "the quarter is a later report's comparative",
        Year2025,
        "10-Q 2026-07-27 2025-04-01 2025-06-30 2025 Q2",
        "10-Q 2026-07-27 2026-04-01 2026-06-30 2026 Q2"
    )]
    [InlineData(
        "the quarters belong to other years",
        Year2025,
        "10-Q 2024-10-27 2024-07-01 2024-09-30 2024 Q3",
        "10-Q 2026-07-27 2026-04-01 2026-06-30 2026 Q2"
    )]
    [InlineData(
        "the quarter is the annual report's own",
        Year2025,
        "10-K 2026-01-26 2025-10-01 2025-12-31 2025 FY"
    )]
    [InlineData(
        "one report closes the year twice",
        Year2025,
        "10-K 2026-01-26 2024-12-01 2025-11-30 2025 FY",
        ThirdQuarter
    )]
    [InlineData(
        "two reports close the year on different days",
        Year2025,
        "10-K/A 2026-03-02 2024-12-28 2025-12-27 2025 FY",
        ThirdQuarter
    )]
    [InlineData(
        "a transition period carries the same year",
        "10-K 2025-08-20 2024-07-01 2025-06-30 2025 FY",
        "10-KT 2026-02-20 2025-07-01 2025-12-31 2025 FY",
        "10-Q 2025-04-27 2025-01-01 2025-03-31 2025 Q3"
    )]
    [InlineData(
        "a transition period filed on a 10-K is no full year",
        "10-K 2026-02-20 2025-07-01 2025-12-31 2025 FY",
        "10-K 2026-02-20 2024-07-01 2025-06-30 2024 FY",
        "10-Q 2025-10-27 2025-07-01 2025-09-30 2025 Q1"
    )]
    [InlineData(
        "the year ends after its filing",
        "10-K 2025-12-20 2025-01-01 2025-12-31 2025 FY",
        ThirdQuarter
    )]
    public async Task Load_WithoutThatProof_HasNoDate(string because, params string[] filed)
    {
        var issuer = await Seed(filed);

        var dates = await Load(issuer);

        dates.Should().NotContainKey((issuer, 2025), because);
    }

    [Fact]
    public async Task Load_SeveralIssuersAndYears_ReadsOnlyThemInOneQuery()
    {
        var first = await Seed(
            "10-K 2025-01-27 2024-01-01 2024-12-31 2024 FY",
            "10-Q 2024-10-27 2024-07-01 2024-09-30 2024 Q3",
            Year2025,
            ThirdQuarter
        );
        var second = await Seed(
            "10-K 2025-10-31 2024-09-29 2025-09-27 2025 FY",
            "10-Q 2025-08-01 2025-03-30 2025-06-28 2025 Q3"
        );
        var other = await Seed(Year2025, ThirdQuarter);
        var commands = new CommandCounter();
        await using var db = fixture.CreateDbContext(options => options.AddInterceptors(commands));

        var dates = await QuarterlyBalanceDates.Load(
            new FinancialFactRepository(db).GetConsolidatedByIssuerIds([first, second])
        );

        dates
            .Should()
            .BeEquivalentTo(
                new Dictionary<(Guid Issuer, int Year), DateOnly>
                {
                    [(first, 2024)] = new(2024, 12, 31),
                    [(first, 2025)] = new(2025, 12, 31),
                    [(second, 2025)] = new(2025, 9, 27),
                }
            );
        dates.Keys.Should().NotContain(key => key.Issuer == other);
        commands.Count.Should().Be(1);
    }

    private async Task<IReadOnlyDictionary<(Guid Issuer, int Year), DateOnly>> Load(Guid issuer)
    {
        await using var db = fixture.CreateDbContext();
        return await QuarterlyBalanceDates.Load(
            new StatementFactRepository(db).GetConsolidatedByIssuerIds([issuer])
        );
    }

    // Each line: form, filed, start, end, fiscal year and period, and the line stated where it is not net income.
    private async Task<Guid> Seed(params string[] filed)
    {
        await using var db = fixture.CreateDbContext();
        var issuer = new EquityIssuer { Name = "Filer" };
        db.Add(issuer);
        var concepts = db.Set<FinancialConcept>().ToDictionary(concept => concept.Tag);
        foreach (var line in filed)
        {
            var parts = line.Split(' ');
            var tag = parts.ElementAtOrDefault(6) ?? "NetIncomeLoss";
            if (!concepts.TryGetValue(tag, out var concept))
            {
                concepts[tag] = concept = new FinancialConcept
                {
                    Taxonomy = FactTaxonomy.UsGaap,
                    Tag = tag,
                };
                db.Add(concept);
            }
            db.Add(
                new FinancialFact
                {
                    EquityIssuerId = issuer.Id,
                    FinancialConceptId = concept.Id,
                    Unit = "USD",
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = Day(parts[2]),
                    PeriodEnd = Day(parts[3]),
                    Value = 1_000m,
                    FiscalYear = int.Parse(parts[4], CultureInfo.InvariantCulture),
                    FiscalPeriod =
                        parts[5] == "FY"
                            ? SecFiscalPeriod.FullYear
                            : Enum.Parse<SecFiscalPeriod>(parts[5]),
                    Form = DocumentType.FromDisplayName(parts[0]) ?? new DocumentType(parts[0]),
                    FiledDate = Day(parts[1]),
                    AccessionNumber = $"{parts[0]}-{parts[1]}",
                }
            );
        }
        await db.SaveChangesAsync();
        return issuer.Id;
    }

    private static DateOnly Day(string text) =>
        DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}

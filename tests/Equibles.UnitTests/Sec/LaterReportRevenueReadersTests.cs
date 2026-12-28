using System.Text.Json;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Mcp;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.BusinessLogic.NotedFigures;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Captures;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The two readers of annual revenue over one store: fiscal 2023 filed in the 2023 report, and the 2024
/// report stating the year again under the contract tag, stamped into fiscal 2024.
/// </summary>
public sealed class LaterReportRevenueReadersTests : IDisposable
{
    private const string OwnReport = "0000000001-24-000001";
    private const string LaterReport = "0000000001-25-000001";

    private readonly EquiblesFinancialDbContext _db = NewDb();
    private readonly FinancialConcept _revenues = Concept("Revenues");
    private readonly FinancialConcept _contract = Concept(
        "RevenueFromContractWithCustomerExcludingAssessedTax"
    );

    public void Dispose() => _db.Dispose();

    // The later report repeats 60M beside the 100M it presents. Only the contract tag's nine months, on
    // another date, show the 60M to be a part of the year and no second measure of it.
    [Fact]
    public async Task SeriesAndComparison_TheReportRepeatsTheShownFigureAsAPart_ShowTheSameYear()
    {
        var issuer = Issuer("PART");
        Year(issuer, _revenues, 60m, 2023, OwnReport, stamp: 2023);
        Year(issuer, _revenues, 60m, 2023, LaterReport, stamp: 2024);
        Year(issuer, _contract, 100m, 2023, LaterReport, stamp: 2024);
        Year(issuer, _contract, 110m, 2024, LaterReport, stamp: 2024);
        Fact(issuer, _contract, 74m, "2023-01-01", "2023-09-30", SecFiscalPeriod.Q3, 2023);
        Statement(issuer, 110m, 100m);
        await _db.SaveChangesAsync();

        var series = await Sut().GetFinancialFact("PART", "revenue");
        var comparison = await Sut().CompareFinancialFact(["PART"], "revenue", 2023, "FY");

        series.Should().Contain("| 2023-01-01 | 2023-12-31 | 2023 | FY | $100,000,000 |");
        comparison.Should().Contain("$100,000,000").And.NotContain("$60,000,000");
    }

    // One filing covers two registrants, and only the parent's statement is stored.
    [Fact]
    public async Task Comparison_ACoRegistrantsStatement_ProvesOnlyItsOwnYear()
    {
        var parent = Issuer("PRNT");
        var subsidiary = Issuer("SUBS");
        foreach (var issuer in new[] { parent, subsidiary })
        {
            Year(issuer, _revenues, 100m, 2023, OwnReport, stamp: 2023);
            Year(issuer, _contract, 80m, 2023, LaterReport, stamp: 2024);
        }
        Statement(parent, 90m, 80m);
        await _db.SaveChangesAsync();

        var both = await Sut().CompareFinancialFact(["PRNT", "SUBS"], "revenue", 2023, "FY");

        both.Split('\n')
            .Where(line => line.StartsWith('|'))
            .Should()
            .Contain(line => line.Contains("PRNT") && line.Contains("$80,000,000"))
            .And.Contain(line => line.Contains("SUBS") && line.Contains("$100,000,000"));
    }

    // 120M less 25M, 30M and 35M is the derived fourth quarter; 70M less them is not.
    [Fact]
    public async Task Series_AReplacedYearBesideItsDerivedQuarter_SaysTheYearFiledIsWhatItComesFrom()
    {
        await SeedRestatedYear(withFourthQuarter: false);

        var result = await Sut().GetFinancialFact("SOLD", "revenue");

        result.Should().Contain("| 2023-01-01 | 2023-12-31 | 2023 | FY | $70,000,000 |");
        result.Should().Contain("$30,000,000 (derived)");
        result
            .Should()
            .Contain("a fourth as the filed annual figure less the three filed quarters");
        result.Should().NotContain("a fourth as the year row less the three quarter rows shown");
        result.Should().Contain("may not add up to it");
    }

    // The same quarter under the opt-in: 120M is the 2023 report's own figure, so it is one first filed. It is
    // marked where the release agrees, or states nothing and the host shows unchecked quarters; the figure stays
    // either way, and comes before one the host notes for the quarter.
    [Theory]
    [InlineData(true, 30, false, true)]
    [InlineData(true, 34, false, false)]
    [InlineData(true, 34, true, false)]
    [InlineData(true, null, false, false)]
    [InlineData(true, null, true, true)]
    [InlineData(false, null, true, false)]
    public async Task Series_AReplacedYearsDerivedQuarter_IsMarkedAsFirstFiledOnlyWhereTheReleasePassesIt(
        bool lookedUp,
        int? stated,
        bool showsUnchecked,
        bool marked
    )
    {
        await SeedRestatedYear(withFourthQuarter: false);
        // Figures as round as the seed's allow for too much to be checked, so these show thousands.
        foreach (var fact in await _db.Set<FinancialFact>().ToListAsync())
            if (fact.AccessionNumber == OwnReport)
                fact.Value += 3_000m;
            else if (fact.FiscalPeriod != SecFiscalPeriod.FullYear)
                fact.Value += 1_000m;
        if (lookedUp)
            _db.Add(
                new ReleaseStatedRevenue
                {
                    EquityIssuerId = (await _db.Set<EquityIssuer>().SingleAsync()).Id,
                    PeriodEnd = new(2023, 12, 31),
                    Version = ReleaseStatedRevenue.CurrentVersion,
                    TextsFingerprint = "one",
                    Unit = "USD",
                    Quarter = stated,
                    Year = stated == null ? null : 120.003m,
                }
            );
        await _db.SaveChangesAsync();

        using var captured = McpResultCapture.Begin();
        await Sut(
                asFirstFiled: new AsFirstFiledRevenueQuarterOptIn(showsUnchecked),
                noted: new NotedRevenueHost(_revenues.Tag, 77m)
            )
            .GetFinancialFact("SOLD", "revenue");

        captured
            .Get<FinancialFactHistoryCapture>()
            .Rows.Should()
            .ContainSingle(row => row.Period == SecFiscalPeriod.Q4)
            .Which.Should()
            .Match<FinancialFactCaptureRow>(row =>
                row.FiscalYear == 2023
                && row.Value == 30_000_000m
                && row.Derived
                && row.AsFirstFiled == marked
            );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Series_FourFiledQuartersOfAYear_AreNotedOnlyWhenTheYearWasReplaced(
        bool restated
    )
    {
        await SeedRestatedYear(withFourthQuarter: true, restated);

        var result = await Sut().GetFinancialFact("SOLD", "revenue");

        result.Should().NotContain("(derived)");
        result
            .Contains("The year ended 2023-12-31 is as a later annual report states it")
            .Should()
            .Be(restated);
    }

    // A host with annual figures of its own that states none for the issuer says whether its other surfaces
    // read the year as the later report does, and both tools follow it.
    [Theory]
    [InlineData(true, "$70,000,000", "$120,000,000")]
    [InlineData(false, "$120,000,000", "$70,000,000")]
    public async Task SeriesAndComparison_AHostLeavingRevenueToTheFacts_ReadTheYearAsItsSurfacesDo(
        bool readsLaterReports,
        string shown,
        string other
    )
    {
        await SeedRestatedYear(withFourthQuarter: true);
        var sut = Sut(new HostReader(readsLaterReports));

        var series = await sut.GetFinancialFact("SOLD", "revenue", fiscalPeriod: "FY");
        var comparison = await sut.CompareFinancialFact(["SOLD"], "revenue", 2023, "FY");

        series.Should().Contain(shown).And.NotContain(other);
        comparison.Should().Contain(shown).And.NotContain(other);
    }

    // A host stating the restated year itself gets the same row and the same note.
    [Fact]
    public async Task Series_AHostStatingTheRestatedYear_SaysTheQuartersNeedNotAddUp()
    {
        await SeedRestatedYear(withFourthQuarter: true, restated: false);
        var own = new AnnualFact
        {
            FiscalYear = 2023,
            PeriodStart = new DateOnly(2023, 1, 1),
            PeriodEnd = new DateOnly(2023, 12, 31),
            Unit = "USD",
            FiledValue = 120_000_000m,
            SplitKind = FactSplitKind.None,
        };
        var reading = new AnnualFactsReading(
            new Dictionary<AnnualFactsMetric, IReadOnlyList<AnnualFact>>
            {
                [AnnualFactsMetric.Revenue] =
                [
                    own with
                    {
                        FiledValue = 70_000_000m,
                        InOwnReport = own,
                    },
                    own with
                    {
                        FiscalYear = 2022,
                        PeriodStart = new DateOnly(2022, 1, 1),
                        PeriodEnd = new DateOnly(2022, 12, 31),
                        FiledValue = 110_000_000m,
                    },
                ],
            }
        );

        using var captured = McpResultCapture.Begin();
        var result = await Sut(new HostReader(true, reading)).GetFinancialFact("SOLD", "revenue");

        result.Should().Contain("| 2023-01-01 | 2023-12-31 | 2023 | FY | $70,000,000 |");
        result.Should().Contain("The year ended 2023-12-31 is as a later annual report states it");
        // The host's year names no filing, so none is known to state the year before beside it.
        captured
            .Get<FinancialFactHistoryCapture>()
            .Rows.Single(row => row.Period == SecFiscalPeriod.FullYear && row.FiscalYear == 2023)
            .YearChangeRefusal.Should()
            .Be(ChangeRefusal.YearRestatedByLaterReport);
    }

    // The later report states 2024 beside the 2023 it restates, so that change stands. 2022 is known only
    // with the business sold since, and any change over it compares two companies. The rows cut off by the
    // number asked for still count.
    [Theory]
    [InlineData(20)]
    [InlineData(2)]
    public async Task Series_AYearBeforeTheRestatedOne_NamesTheReasonOnTheRow(int maxResults)
    {
        await SeedRestatedYear(withFourthQuarter: false);
        var issuer = await _db.Set<EquityIssuer>().SingleAsync();
        Year(issuer, _revenues, 110m, 2022, "0000000001-23-000001", stamp: 2022);
        Year(issuer, _revenues, 90m, 2019, "0000000001-20-000001", stamp: 2019);
        Year(issuer, _revenues, 80m, 2018, "0000000001-19-000001", stamp: 2018);
        await _db.SaveChangesAsync();

        using var captured = McpResultCapture.Begin();
        await Sut().GetFinancialFact("SOLD", "revenue", fiscalPeriod: "FY", maxResults: maxResults);

        captured
            .Get<FinancialFactHistoryCapture>()
            .Rows.Select(row => (row.FiscalYear, row.YearChangeRefusal, row.FiveYearChangeRefusal))
            .Should()
            .Equal(
                new (int, ChangeRefusal?, ChangeRefusal?)[]
                {
                    (2024, null, ChangeRefusal.YearRestatedByLaterReport),
                    (
                        2023,
                        ChangeRefusal.YearRestatedByLaterReport,
                        ChangeRefusal.YearRestatedByLaterReport
                    ),
                    (2022, null, null),
                    (2019, null, null),
                    (2018, null, null),
                }.Take(maxResults)
            );
    }

    // The as-originally-reported reading and a form filter show each year as filed, on one basis.
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "10-K")]
    public async Task Series_AReadingOfFiledFigures_RefusesNoChange(bool original, string form)
    {
        await SeedRestatedYear(withFourthQuarter: false);
        Year(
            await _db.Set<EquityIssuer>().SingleAsync(),
            _revenues,
            110m,
            2022,
            "0000000001-23-000001",
            stamp: 2022
        );
        await _db.SaveChangesAsync();

        using var captured = McpResultCapture.Begin();
        await Sut().GetFinancialFact("SOLD", "revenue", form: form, asOriginallyReported: original);

        captured
            .Get<FinancialFactHistoryCapture>()
            .Rows.Should()
            .HaveCountGreaterThan(2)
            .And.OnlyContain(row =>
                row.YearChangeRefusal == null && row.FiveYearChangeRefusal == null
            );
    }

    private async Task SeedRestatedYear(bool withFourthQuarter, bool restated = true)
    {
        var issuer = Issuer("SOLD");
        Fact(issuer, _revenues, 25m, "2023-01-01", "2023-03-31", SecFiscalPeriod.Q1, 2023);
        Fact(issuer, _revenues, 30m, "2023-04-01", "2023-06-30", SecFiscalPeriod.Q2, 2023);
        Fact(issuer, _revenues, 35m, "2023-07-01", "2023-09-30", SecFiscalPeriod.Q3, 2023);
        if (withFourthQuarter)
            Fact(issuer, _revenues, 30m, "2023-10-01", "2023-12-31", SecFiscalPeriod.Q4, 2023);
        Year(issuer, _revenues, 120m, 2023, OwnReport, stamp: 2023);
        Year(issuer, _contract, 80m, 2024, LaterReport, stamp: 2024);
        Year(issuer, _contract, 70m, 2023, LaterReport, stamp: 2024);
        if (restated)
            Statement(issuer, 80m, 70m);
        await _db.SaveChangesAsync();
    }

    private FinancialFactsTools Sut(
        IAnnualFinancialFactsReader host = null,
        AsFirstFiledRevenueQuarterOptIn asFirstFiled = null,
        INotedFigureSource noted = null
    ) =>
        new(
            new StatementFactRepository(_db),
            new FinancialConceptRepository(_db),
            new EquityIssuerRepository(_db),
            new StockSplitRepository(_db),
            null,
            NullLogger<FinancialFactsTools>.Instance,
            reportedStatementRepository: new ReportedFinancialStatementRepository(_db),
            annualFactsReader: host,
            asFirstFiledRevenueOptIn: asFirstFiled,
            statedRevenueRepository: new ReleaseStatedRevenueRepository(_db),
            notedFigureSource: noted
        );

    private sealed class HostReader(bool readsLaterReports, AnnualFactsReading reading = null)
        : IAnnualFinancialFactsReader
    {
        public bool ReadsLaterReports => readsLaterReports;

        public Task<AnnualFactsReading> Read(
            EquityIssuer issuer,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(reading);
    }

    private EquityIssuer Issuer(string ticker)
    {
        var issuer = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: ticker + " Company",
            Cik: ticker
        );
        _db.Add(issuer);
        return issuer;
    }

    private void Year(
        EquityIssuer issuer,
        FinancialConcept concept,
        decimal millions,
        int year,
        string accession,
        int stamp
    ) =>
        Fact(
            issuer,
            concept,
            millions,
            $"{year}-01-01",
            $"{year}-12-31",
            SecFiscalPeriod.FullYear,
            stamp,
            accession
        );

    private void Fact(
        EquityIssuer issuer,
        FinancialConcept concept,
        decimal millions,
        string start,
        string end,
        SecFiscalPeriod period,
        int stamp,
        string accession = null
    ) =>
        _db.Add(
            new FinancialFact
            {
                EquityIssuerId = issuer.Id,
                FinancialConcept = concept,
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = DateOnly.Parse(start),
                PeriodEnd = DateOnly.Parse(end),
                Value = millions * 1_000_000m,
                Decimals = -3,
                FiscalYear = stamp,
                FiscalPeriod = period,
                Form = accession == null ? DocumentType.TenQ : DocumentType.TenK,
                FiledDate =
                    accession == null
                        ? DateOnly.Parse(end).AddDays(40)
                        : new DateOnly(stamp + 1, 2, 14),
                AccessionNumber = accession ?? $"quarterly-{end}",
                DimensionsKey = "",
            }
        );

    private void Statement(EquityIssuer issuer, decimal current, decimal prior) =>
        _db.Add(
            new ReportedFinancialStatement
            {
                EquityIssuerId = issuer.Id,
                DocumentId = Guid.NewGuid(),
                AccessionNumber = LaterReport,
                Kind = ReportedStatementKind.Income,
                RoleUri = "http://example.com/role/Operations",
                FiscalYear = 2024,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                PrimaryPeriodEnd = new DateOnly(2024, 12, 31),
                Form = DocumentType.TenK,
                FiledDate = new DateOnly(2025, 2, 14),
                Scale = 1_000_000,
                Payload = JsonSerializer.Serialize(
                    new ReportedStatementPayload
                    {
                        Columns = [Column(2024), Column(2023)],
                        Rows =
                        [
                            Row(_contract.Tag, current, prior),
                            Row("CostOfRevenue", current / 2, prior / 2),
                        ],
                    }
                ),
            }
        );

    private static ReportedStatementColumn Column(int year) =>
        new()
        {
            PeriodEnd = new DateOnly(year, 12, 31),
            Duration = "12 Months Ended",
            Currency = "USD",
            Scale = 1_000_000,
        };

    private static ReportedStatementRow Row(string concept, params decimal?[] values) =>
        new()
        {
            Taxonomy = "us-gaap",
            Concept = concept,
            Values = [.. values],
        };

    private static FinancialConcept Concept(string tag) =>
        new()
        {
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = tag,
            Label = tag,
        };

    private static EquiblesFinancialDbContext NewDb()
    {
        var db = new EquiblesFinancialDbContext(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
                new FinancialFactsTestModuleConfiguration(),
                new ReportedStatementsTestModuleConfiguration(),
            }
        );
        db.Database.EnsureCreated();
        return db;
    }
}

using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models.Responses;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// A company no source records a fiscal year end for takes it from its own annual reports, so a
/// later report's comparative is stored under the year it measures and not under the filing's.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinancialFactsImportYearEndRecoveryTests : IAsyncLifetime
{
    // American DG Energy's annual reports for 2011 to 2016. SEC labels its 10-Ks for 2014 and 2015
    // with fiscal year 2013, so all six reports do not settle how the company names its years; the
    // four others do.
    private const string AmericanDg = "companyfacts-american-dg-annual-reports.json";

    private static readonly string[] LabelledWrong =
    [
        "0001378706-15-000003",
        "0001378706-16-000176",
    ];

    private static bool LabelledRight(CompanyFactValue value) =>
        !LabelledWrong.Contains(value.Accn);

    private const string Cik = "0001378706";

    private readonly ParadeDbFixture _fixture;
    private readonly List<EquiblesFinancialDbContext> _contexts = [];

    public FinancialFactsImportYearEndRecoveryTests(ParadeDbFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync()
    {
        foreach (var context in _contexts)
            context.Dispose();
        return Task.CompletedTask;
    }

    // A flow the next report repeats unchanged is that report's; every other figure takes its own year.
    [Fact]
    public async Task Import_NoRecordedYearEnd_RecoversItAndStoresEachYearUnderItsOwn()
    {
        var stock = await Seed();

        await Import(stock, Recorded(LabelledRight));

        stock.FiscalYearEndMonth.Should().Be(12);
        var stored = await StoredIssuer(stock);
        (stored.FiscalYearEndMonth, stored.FiscalYearEndDay).Should().Be((12, 31));
        stored.FiscalYearEndMonthChangedAt.Should().NotBeNull();
        stored.FiscalYearEndMonthBeforeChange.Should().BeNull();
        var facts = await Facts(stock);
        facts
            .Should()
            .HaveCount(32)
            .And.OnlyContain(fact => fact.FiscalPeriod == SecFiscalPeriod.FullYear);
        facts
            .Where(fact => fact.FiscalYear != fact.PeriodEnd.Year)
            .Select(fact => (fact.AccessionNumber, fact.PeriodEnd.Year, fact.FiscalYear))
            .Distinct()
            .Should()
            .BeEquivalentTo([
                ("0001378706-13-000006", 2011, 2012),
                ("0001378706-14-000002", 2012, 2013),
            ]);
    }

    // With the two reports SEC labels 2013 the naming is unsettled, so nothing is recovered and each row
    // has its filing's label.
    [Fact]
    public async Task Import_ReportsDisagreeOnTheNaming_RecoversNothing()
    {
        var stock = await Seed();

        await Import(stock, Recorded());

        var stored = await StoredIssuer(stock);
        stored.FiscalYearEndMonth.Should().BeNull();
        stored.FiscalYearEndMonthChangedAt.Should().BeNull();
        stored.FiscalYearLabelOffset.Should().BeNull();
        (await Facts(stock))
            .GroupBy(fact => fact.AccessionNumber)
            .Should()
            .HaveCount(6)
            .And.OnlyContain(report =>
                report.Select(fact => fact.FiscalYear).Distinct().Count() == 1
            );
    }

    // One report gives no year end, so its two years land on the filing's 2016. The next import sees
    // the others: the stored rows move to their own years in place, and a further pass moves nothing.
    [Fact]
    public async Task Import_LaterReportSettlesTheYearEnd_RelabelsTheStoredRowsOnce()
    {
        var stock = await Seed();
        const string last = "0001378706-17-000008";
        await Import(stock, Recorded(value => value.Accn == last));
        var before = await Facts(stock);
        before.Should().OnlyContain(fact => fact.FiscalYear == 2016);

        await Import(stock, Recorded(LabelledRight));
        var after = await Facts(stock);
        await Import(stock, Recorded(LabelledRight));

        after.Should().HaveCount(32);
        after
            .Where(fact => fact.AccessionNumber == last)
            .Select(fact => (fact.Id, fact.FiscalYear))
            .Should()
            .BeEquivalentTo(before.Select(fact => (fact.Id, fact.PeriodEnd.Year)));
        (await Facts(stock))
            .Select(fact => (fact.Id, fact.FiscalYear, fact.FiscalPeriod, fact.Value))
            .Should()
            .BeEquivalentTo(
                after.Select(fact => (fact.Id, fact.FiscalYear, fact.FiscalPeriod, fact.Value))
            );
    }

    [Fact]
    public async Task Import_RecordedYearEnd_IsNeverReplaced()
    {
        var stock = await Seed(month: 6, day: 30);

        await Import(stock, Recorded());

        var stored = await StoredIssuer(stock);
        (stored.FiscalYearEndMonth, stored.FiscalYearEndDay).Should().Be((6, 30));
        stored.FiscalYearEndMonthChangedAt.Should().BeNull();
    }

    // Implant Sciences' 10-Q of December 2016 states two trailing years; neither closes its June year.
    [Fact]
    public async Task Import_TrailingTwelveMonthsInAQuarterlyReport_StayOutOfTheAnnualFigures()
    {
        var stock = await Seed();
        CompanyFactValue Value(
            int startYear,
            int startMonth,
            decimal value,
            string accession,
            int fiscalYear,
            string period,
            string form,
            DateOnly filed
        )
        {
            var start = new DateOnly(startYear, startMonth, 1);
            return new CompanyFactValue
            {
                Start = start,
                End = start.AddYears(1).AddDays(-1),
                Val = value,
                Accn = accession,
                Fy = fiscalYear,
                Fp = period,
                Form = form,
                Filed = filed,
            };
        }

        const string for2015 = "0001068874-15-000060";
        const string for2016 = "0001068874-16-000114";
        const string quarterly = "0001068874-16-000139";
        var october2015 = new DateOnly(2015, 10, 5);
        var october2016 = new DateOnly(2016, 10, 14);
        var december2016 = new DateOnly(2016, 12, 23);
        await Import(
            stock,
            NetIncome([
                Value(2013, 7, -21_010_000m, for2015, 2015, "FY", "10-K", october2015),
                Value(2014, 7, -21_543_000m, for2015, 2015, "FY", "10-K", october2015),
                Value(2014, 7, -21_543_000m, for2016, 2016, "FY", "10-K", october2016),
                Value(2015, 7, -10_655_000m, for2016, 2016, "FY", "10-K", october2016),
                Value(2014, 10, -911_000m, quarterly, 2017, "Q1", "10-Q", december2016),
                Value(2015, 10, -27_184_000m, quarterly, 2017, "Q1", "10-Q", december2016),
            ])
        );

        var facts = await Facts(stock);
        stock.FiscalYearEndMonth.Should().Be(6);
        facts
            .Where(fact => fact.FiscalPeriod == SecFiscalPeriod.FullYear)
            .Select(fact => (fact.FiscalYear, fact.Value))
            .Distinct()
            .Should()
            .BeEquivalentTo([
                (2014, -21_010_000m),
                (2015, -21_543_000m),
                // The next report repeats fiscal 2015 unchanged, under its own year.
                (2016, -21_543_000m),
                (2016, -10_655_000m),
            ]);
        facts
            .Where(fact => fact.AccessionNumber == quarterly)
            .Should()
            .HaveCount(2)
            .And.OnlyContain(fact => fact.FiscalPeriod == SecFiscalPeriod.Q1);
    }

    // BNSF's 10-K for 2023 repeats 2022's $25,888 million of contract revenue beside $104 million
    // tagged Revenues, which outranks it. Fiscal 2022 keeps the figure its own report states, on the
    // import that recovers the year end and on one that replays the history later.
    [Fact]
    public async Task Import_LaterReportAddsABetterRankedTag_StaysOutOfTheEarlierYear()
    {
        var stock = await Seed();
        CompanyFactValue Year(int year, decimal value, int report) =>
            new()
            {
                Start = new DateOnly(year, 1, 1),
                End = new DateOnly(year, 12, 31),
                Val = value,
                Accn = $"0000934612-{report - 1999}-000005",
                Fy = report,
                Fp = "FY",
                Form = "10-K",
                Filed = new DateOnly(report + 1, 2, 27),
            };
        CompanyFactConcept Concept(params CompanyFactValue[] values) =>
            new()
            {
                Label = "Revenue",
                Units = new() { ["USD"] = [.. values] },
            };
        var response = new CompanyFactsResponse
        {
            Facts = new()
            {
                ["us-gaap"] = new()
                {
                    ["RevenueFromContractWithCustomerExcludingAssessedTax"] = Concept(
                        Year(2022, 25_888_000_000m, 2022),
                        Year(2022, 25_888_000_000m, 2023),
                        Year(2023, 23_876_000_000m, 2023)
                    ),
                    ["Revenues"] = Concept(
                        Year(2022, 104_000_000m, 2023),
                        Year(2023, 107_000_000m, 2023)
                    ),
                },
            },
        };

        await Import(stock, response);
        var first = await Facts(stock);
        await using (var context = _fixture.CreateDbContext())
            await context
                .Set<FinancialFactsSyncStatus>()
                .ExecuteUpdateAsync(set => set.SetProperty(status => status.ImporterVersion, 0));
        await Import(stock, response);

        first.Single(fact => fact.FiscalYear == 2022).Value.Should().Be(25_888_000_000m);
        first.Single(fact => fact.Value == 104_000_000m).FiscalYear.Should().Be(2023);
        (await Facts(stock))
            .Select(fact => (fact.Id, fact.FiscalYear, fact.FiscalPeriod))
            .Should()
            .BeEquivalentTo(first.Select(fact => (fact.Id, fact.FiscalYear, fact.FiscalPeriod)));
    }

    // A filing read on its own states too little to show a change of year end; the annual reports
    // already stored place it.
    [Fact]
    public async Task Read_ChangedYearEnd_PlacesAFilingFromTheStoredReports()
    {
        var stock = await Seed();
        CompanyFactValue Year(string start, string end, string accession, int year, string filed) =>
            new()
            {
                Start = DateOnly.Parse(start),
                End = DateOnly.Parse(end),
                Val = 1_000_000m,
                Accn = accession,
                Fy = year,
                Fp = "FY",
                Form = "10-K",
                Filed = DateOnly.Parse(filed),
            };
        // Charles & Colvard's reports around its move from December to June, as filed.
        await Import(
            stock,
            NetIncome([
                Year("2015-01-01", "2015-12-31", "0001140361-17-011269", 2016, "2017-03-10"),
                Year("2016-01-01", "2016-12-31", "0001140361-17-011269", 2016, "2017-03-10"),
                Year("2016-01-01", "2016-12-31", "0001140361-18-012655", 2017, "2018-03-09"),
                Year("2017-01-01", "2017-12-31", "0001140361-18-012655", 2017, "2018-03-09"),
                Year("2017-01-01", "2017-12-31", "0001140361-19-016211", 2019, "2019-09-06"),
                Year("2018-07-01", "2019-06-30", "0001140361-19-016211", 2019, "2019-09-06"),
                Year("2018-07-01", "2019-06-30", "0001140361-20-019768", 2020, "2020-09-04"),
                Year("2019-07-01", "2020-06-30", "0001140361-20-019768", 2020, "2020-09-04"),
            ])
        );

        var calendar = await CalendarReader(ScopeFactory())
            .Read(stock.Id, [], CancellationToken.None);

        stock.FiscalYearEndMonth.Should().BeNull();
        calendar
            .Resolve(new DateOnly(2016, 1, 1), new DateOnly(2016, 12, 31))
            .Should()
            .Be((2016, SecFiscalPeriod.FullYear));
        calendar
            .Resolve(new DateOnly(2019, 7, 1), new DateOnly(2020, 6, 30))
            .Should()
            .Be((2020, SecFiscalPeriod.FullYear));
        calendar
            .Resolve(new DateOnly(2019, 7, 1), new DateOnly(2019, 9, 30))
            .Should()
            .BeNull("a quarter keeps its filing's label");
    }

    // A January year end. The first company calls the year that ended in January 2017 fiscal 2016, as
    // Chico's does, and the second changes its mind between reports. Its quarters keep the SEC's year, so
    // its years keep it too: nothing is recovered and every row has its filing's label. The third names
    // its years for their end, and each year moves to its own.
    [Theory]
    [InlineData(-1, -1, false)]
    [InlineData(0, -1, false)]
    [InlineData(0, 0, true)]
    public async Task Import_YearEnd_IsRecoveredOnlyWhereTheCompanyNamesItsYearsForTheirEnd(
        int earlierNaming,
        int laterNaming,
        bool recovered
    )
    {
        var stock = await Seed();
        CompanyFactValue Year(int ends, int report, int naming, decimal value) =>
            new()
            {
                Start = new DateOnly(ends - 1, 2, 1),
                End = new DateOnly(ends, 1, 31),
                Val = value,
                Accn = $"0000897429-{report - 2000}-000012",
                Fy = report + naming,
                Fp = "FY",
                Form = "10-K",
                Filed = new DateOnly(report, 3, 8),
            };

        await Import(
            stock,
            NetIncome([
                Year(2016, 2016, earlierNaming, 1_945_000m),
                Year(2017, 2017, laterNaming, 91_229_000m),
                Year(2016, 2017, laterNaming, 2_945_000m),
            ])
        );

        var stored = await StoredIssuer(stock);
        stored.FiscalYearEndMonth.Should().Be(recovered ? 1 : null);
        stored.FiscalYearEndMonthChangedAt.HasValue.Should().Be(recovered);
        stored.FiscalYearLabelOffset.Should().Be(recovered ? 0 : null);
        (await Facts(stock))
            .Select(fact => (fact.Value, fact.FiscalYear))
            .Should()
            .BeEquivalentTo([
                (1_945_000m, 2016 + earlierNaming),
                (91_229_000m, 2017 + laterNaming),
                (2_945_000m, recovered ? 2016 : 2017 + laterNaming),
            ]);
    }

    // The company record can state a year end after one was read from the annual reports. It stands, the
    // company is read like any other with a recorded year end, and no import puts the first one back.
    [Fact]
    public async Task Import_CompanyRecordLaterStatesAnotherYearEnd_IsReadByThatOne()
    {
        var recorded = await Seed(month: 6, day: 30);
        await Import(recorded, Recorded(LabelledRight));
        var expected = (await Facts(recorded))
            .Select(fact => (fact.AccessionNumber, fact.PeriodEnd, fact.Value, fact.FiscalYear))
            .ToList();
        await _fixture.ResetAsync();
        var stock = await Seed();
        await Import(stock, Recorded(LabelledRight));
        stock.FiscalYearEndFromReports.Should().BeTrue();

        await using (var context = _fixture.CreateDbContext())
        {
            var repository = new EquityIssuerRepository(context);
            await new EquityIdentityManager(repository, Substitute.For<IBus>()).SetFiscalYearEnd(
                await repository.GetByIds([stock.Id]).SingleAsync(),
                6,
                30
            );
            stock = await repository.GetByIds([stock.Id]).AsNoTracking().SingleAsync();
        }
        await Import(stock, Recorded(LabelledRight));

        var stored = await StoredIssuer(stock);
        (stored.FiscalYearEndMonth, stored.FiscalYearEndDay).Should().Be((6, 30));
        stored.FiscalYearEndFromReports.Should().BeFalse();
        stored.FiscalYearsFromReports.Should().BeFalse();
        (await Facts(stock))
            .Select(fact => (fact.AccessionNumber, fact.PeriodEnd, fact.Value, fact.FiscalYear))
            .Should()
            .BeEquivalentTo(expected);
    }

    // Foundation Building Materials' reports for 2017 to 2019. A quarter a later 10-Q repeats keeps
    // that filing's label, while the years and the balance beside it take their own unless the year is
    // repeated unchanged; a second import,
    // with the year end stored, moves nothing.
    [Fact]
    public async Task Import_InterimComparative_KeepsItsFilingsLabelOnEveryImport()
    {
        var stock = await Seed();
        CompanyFactValue Value(
            string start,
            string end,
            decimal value,
            string accession,
            int year,
            string period,
            string filed
        ) =>
            new()
            {
                Start = start == null ? null : DateOnly.Parse(start),
                End = DateOnly.Parse(end),
                Val = value,
                Accn = accession,
                Fy = year,
                Fp = period,
                Form = period == "FY" ? "10-K" : "10-Q",
                Filed = DateOnly.Parse(filed),
            };
        const string for2017 = "0001628280-18-002294";
        const string for2018 = "0001628280-19-002020";
        const string for2019 = "0001628280-20-002199";
        const string first2018 = "0001628280-18-006377";
        const string first2019 = "0001628280-19-006059";
        var response = NetIncome([
            Value("2016-01-01", "2016-12-31", -28_370_000m, for2017, 2017, "FY", "2018-02-27"),
            Value("2017-01-01", "2017-12-31", 82_480_000m, for2017, 2017, "FY", "2018-02-27"),
            Value("2017-01-01", "2017-12-31", 82_480_000m, for2018, 2018, "FY", "2019-02-27"),
            Value("2018-01-01", "2018-12-31", -12_183_000m, for2018, 2018, "FY", "2019-02-27"),
            Value("2018-01-01", "2018-12-31", -12_183_000m, for2019, 2019, "FY", "2020-02-25"),
            Value("2019-01-01", "2019-12-31", 40_239_000m, for2019, 2019, "FY", "2020-02-25"),
            Value("2017-01-01", "2017-03-31", 3_929_000m, first2018, 2018, "Q1", "2018-05-09"),
            Value("2018-01-01", "2018-03-31", -1_053_000m, first2018, 2018, "Q1", "2018-05-09"),
            Value("2018-01-01", "2018-03-31", -1_053_000m, first2019, 2019, "Q1", "2019-05-07"),
            Value("2019-01-01", "2019-03-31", 3_482_000m, first2019, 2019, "Q1", "2019-05-07"),
        ]);
        response.Facts["us-gaap"]["StockholdersEquity"] = new CompanyFactConcept
        {
            Label = "Equity",
            Units = new()
            {
                ["USD"] =
                [
                    Value(null, "2018-03-31", 376_809_000m, first2019, 2019, "Q1", "2019-05-07"),
                ],
            },
        };

        await Import(stock, response);
        var first = await Facts(stock);
        await using (var context = _fixture.CreateDbContext())
            await context
                .Set<FinancialFactsSyncStatus>()
                .ExecuteUpdateAsync(set => set.SetProperty(status => status.ImporterVersion, 0));
        await Import(stock, response);
        var second = await Facts(stock);

        (await StoredIssuer(stock)).FiscalYearEndMonth.Should().Be(12);
        foreach (var facts in new[] { first, second })
        {
            facts
                .Where(fact => fact.FiscalPeriod == SecFiscalPeriod.FullYear)
                .Should()
                .HaveCount(6)
                .And.OnlyContain(fact =>
                    fact.FiscalYear == fact.PeriodEnd.Year
                    || fact.PeriodEnd.Year == 2017 && fact.AccessionNumber == for2018
                    || fact.PeriodEnd.Year == 2018 && fact.AccessionNumber == for2019
                );
            facts
                .Where(fact =>
                    fact.FiscalPeriod == SecFiscalPeriod.Q1 && fact.Value != 376_809_000m
                )
                .Select(fact => (fact.AccessionNumber, fact.PeriodEnd.Year, fact.FiscalYear))
                .Should()
                .BeEquivalentTo([
                    (first2018, 2017, 2018),
                    (first2018, 2018, 2018),
                    (first2019, 2018, 2019),
                    (first2019, 2019, 2019),
                ]);
            facts.Single(fact => fact.Value == 376_809_000m).FiscalYear.Should().Be(2018);
        }
        second
            .Select(fact => (fact.Id, fact.FiscalYear, fact.FiscalPeriod, fact.Value))
            .Should()
            .BeEquivalentTo(
                first.Select(fact => (fact.Id, fact.FiscalYear, fact.FiscalPeriod, fact.Value))
            );
    }

    private static CompanyFactsResponse Recorded(Func<CompanyFactValue, bool> keep = null)
    {
        var response = JsonConvert.DeserializeObject<CompanyFactsResponse>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Sec", "Fixtures", AmericanDg))
        );
        if (keep != null)
            foreach (var concept in response.Facts.Values.SelectMany(concepts => concepts.Values))
                concept.Units = concept.Units.ToDictionary(
                    unit => unit.Key,
                    unit => unit.Value.Where(keep).ToList()
                );
        return response;
    }

    private static CompanyFactsResponse NetIncome(List<CompanyFactValue> values) =>
        new()
        {
            Facts = new()
            {
                ["us-gaap"] = new()
                {
                    ["NetIncomeLoss"] = new CompanyFactConcept
                    {
                        Label = "Net income",
                        Units = new() { ["USD"] = values },
                    },
                },
            },
        };

    private async Task<EquityIssuer> Seed(int? month = null, int? day = null)
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "ADGE",
            Name: "American DG Energy Inc",
            Cik: Cik,
            FiscalYearEndMonth: month,
            FiscalYearEndDay: day
        );
        await using var seed = _fixture.CreateDbContext();
        seed.Set<EquityIssuer>().Add(stock);
        await seed.SaveChangesAsync(CancellationToken.None);
        return stock;
    }

    private async Task Import(EquityIssuer stock, CompanyFactsResponse response)
    {
        var client = Substitute.For<ISecEdgarClient>();
        client.GetCompanyFacts(Cik).Returns(response);
        var scopeFactory = ScopeFactory();
        await new FinancialFactsImportService(
            scopeFactory,
            client,
            Substitute.For<ILogger<FinancialFactsImportService>>(),
            Substitute.For<ErrorReporter>(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            calendarReader: CalendarReader(scopeFactory)
        ).Import(stock, CancellationToken.None);
    }

    private static FiscalCalendarEvidenceReader CalendarReader(IServiceScopeFactory scopeFactory) =>
        new(scopeFactory, Substitute.For<IFileManager>(), new InlineXbrlParser());

    private async Task<EquityIssuer> StoredIssuer(EquityIssuer stock)
    {
        await using var context = _fixture.CreateDbContext();
        return await context
            .Set<EquityIssuer>()
            .AsNoTracking()
            .SingleAsync(issuer => issuer.Id == stock.Id);
    }

    private async Task<List<FinancialFact>> Facts(EquityIssuer stock)
    {
        await using var context = _fixture.CreateDbContext();
        return await context
            .Set<FinancialFact>()
            .AsNoTracking()
            .Where(fact => fact.EquityIssuerId == stock.Id)
            .ToListAsync();
    }

    private IServiceScopeFactory ScopeFactory()
    {
        var sharesProvider = Substitute.For<ISharesOutstandingProvider>();
        sharesProvider
            .GetCurrentSharesOutstanding(Arg.Any<EquityIssuer>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<long?>(null));
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory
            .CreateScope()
            .Returns(_ =>
            {
                var context = _fixture.CreateDbContext();
                _contexts.Add(context);
                var provider = Substitute.For<IServiceProvider>();
                provider.GetService(typeof(EquiblesFinancialDbContext)).Returns(context);
                provider
                    .GetService(typeof(FinancialConceptRepository))
                    .Returns(new FinancialConceptRepository(context));
                provider
                    .GetService(typeof(FinancialFactsSyncStatusRepository))
                    .Returns(new FinancialFactsSyncStatusRepository(context));
                provider
                    .GetService(typeof(EquityIssuerRepository))
                    .Returns(new EquityIssuerRepository(context));
                provider
                    .GetService(typeof(DocumentRepository))
                    .Returns(new DocumentRepository(context));
                provider.GetService(typeof(ISharesOutstandingProvider)).Returns(sharesProvider);
                var scope = Substitute.For<IServiceScope>();
                scope.ServiceProvider.Returns(provider);
                return scope;
            });
        return scopeFactory;
    }
}

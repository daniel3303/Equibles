using System.Data;
using System.Data.Common;
using System.Text;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.BusinessLogic.Merge;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models.Responses;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Mcp.Captures;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Npgsql;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;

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
    private Action<DbContextOptionsBuilder<EquiblesFinancialDbContext>> _configure;

    public FinancialFactsImportYearEndRecoveryTests(ParadeDbFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync()
    {
        foreach (var context in _contexts)
            context.Dispose();
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, -1)]
    [InlineData(true, 0)]
    [InlineData(true, null)]
    public async Task Import_NoRecordedYearEnd_RecoversItAndStoresEachYearUnderItsOwn(
        bool hasDisclosure,
        int? disclosure
    )
    {
        var stock = await Seed();
        if (hasDisclosure)
        {
            await SetDisclosure(stock, disclosure);
            stock = await StoredIssuer(stock);
        }

        await Import(stock, Recorded(LabelledRight));

        stock.FiscalYearEndMonth.Should().Be(12);
        var stored = await StoredIssuer(stock);
        (stored.FiscalYearEndMonth, stored.FiscalYearEndDay).Should().Be((12, 31));
        stored.FiscalYearEndMonthChangedAt.Should().NotBeNull();
        stored.FiscalYearEndMonthBeforeChange.Should().BeNull();
        stored.FilingFiscalYearLabelOffset.Should().Be(0);
        stored.FilingMajorityFiscalYearLabelOffset.Should().BeNull();
        stored.FiscalYearLabelOffset.Should().Be(hasDisclosure ? disclosure : 0);
        stored
            .FiscalYearLabelOffsetSource.Should()
            .Be(
                hasDisclosure
                    ? FiscalYearNamingSource.CompanyDisclosures
                    : FiscalYearNamingSource.AnnualReports
            );
        var facts = await Facts(stock);
        facts
            .Should()
            .HaveCount(32)
            .And.OnlyContain(fact =>
                fact.FiscalYear == fact.PeriodEnd.Year
                && fact.FiscalPeriod == SecFiscalPeriod.FullYear
            );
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
    public async Task Import_RecoveredYearEndWithInterruptedNamingWrite_RepairsTheAnnualSource()
    {
        var stock = await Seed();
        await Import(stock, Recorded(LabelledRight));
        var recovered = await StoredIssuer(stock);
        await using (var context = _fixture.CreateDbContext())
            await context
                .Set<EquityIssuer>()
                .Where(issuer => issuer.Id == stock.Id)
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(issuer => issuer.FiscalYearLabelOffset, (int?)null)
                        .SetProperty(
                            issuer => issuer.FiscalYearLabelOffsetSource,
                            (FiscalYearNamingSource?)null
                        )
                        .SetProperty(issuer => issuer.FilingFiscalYearLabelOffset, (int?)null)
                );

        stock = await StoredIssuer(stock);
        await Import(stock, Recorded());

        var stored = await StoredIssuer(stock);
        stored.FiscalYearEndFromReports.Should().BeTrue();
        stored.FiscalYearEndMonthChangedAt.Should().Be(recovered.FiscalYearEndMonthChangedAt);
        stored.FiscalYearLabelOffset.Should().Be(0);
        stored.FiscalYearLabelOffsetSource.Should().Be(FiscalYearNamingSource.AnnualReports);
        stored.FilingFiscalYearLabelOffset.Should().BeNull();
        stored.FilingMajorityFiscalYearLabelOffset.Should().BeNull();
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

    // The company record states a June year end after this import has read a blank one. The disclosure stands, and the
    // import goes on with it: another read of the same reports changes nothing.
    [Fact]
    public async Task Import_YearEndRecordedDuringTheImport_IsNotReplacedByTheReports()
    {
        var stock = await Seed();
        var disclosure = new YearEndRecordedBeforeTheImports(_fixture.ConnectionString, 6, 30);
        _configure = options => options.AddInterceptors(disclosure);

        await Import(stock, Recorded(LabelledRight));

        disclosure.Written.Should().Be(1);
        var stored = await StoredIssuer(stock);
        (stored.FiscalYearEndMonth, stored.FiscalYearEndDay).Should().Be((6, 30));
        stored.FiscalYearEndMonthChangedAt.Should().BeNull();
        stored.FiscalYearEndFromReports.Should().BeFalse();
        (stock.FiscalYearEndMonth, stock.FiscalYearEndDay, stock.FiscalYearEndMonthChangedAt)
            .Should()
            .Be((6, 30, null));

        _configure = null;
        var first = await Facts(stock);
        await using (var context = _fixture.CreateDbContext())
            await context
                .Set<FinancialFactsSyncStatus>()
                .ExecuteUpdateAsync(set => set.SetProperty(status => status.ImporterVersion, 0));
        await Import(stored, Recorded(LabelledRight));
        (await Facts(stock)).Select(Labelled).Should().BeEquivalentTo(first.Select(Labelled));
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
            .BeEquivalentTo([(2014, -21_010_000m), (2015, -21_543_000m), (2016, -10_655_000m)]);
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

        first
            .Where(fact => fact.FiscalYear == 2022)
            .Select(fact => fact.Value)
            .Should()
            .Equal(25_888_000_000m, 25_888_000_000m);
        first.Single(fact => fact.Value == 104_000_000m).FiscalYear.Should().Be(2023);
        (await Facts(stock))
            .Select(fact => (fact.Id, fact.FiscalYear, fact.FiscalPeriod))
            .Should()
            .BeEquivalentTo(first.Select(fact => (fact.Id, fact.FiscalYear, fact.FiscalPeriod)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Import_AnnualGrowthUsesTheBasisOfTheExactFilingColumn(
        bool hasRecordedYearEnd,
        bool hasLivePriorReport
    )
    {
        var stock = await Seed(
            month: hasRecordedYearEnd ? 12 : null,
            day: hasRecordedYearEnd ? 31 : null
        );
        string Accession(int report) => $"{Cik}-{(report + 1) % 100:D2}-000005";
        CompanyFactValue Year(int year, decimal thousands, int report) =>
            new()
            {
                Start = new DateOnly(year, 1, 1),
                End = new DateOnly(year, 12, 31),
                Val = thousands * 1_000m,
                Accn = Accession(report),
                Fy = report,
                Fp = "FY",
                Form = "10-K",
                Filed = new DateOnly(report + 1, 2, 27),
            };
        CompanyFactConcept Line(params CompanyFactValue[] values) =>
            new()
            {
                Label = "Bank line",
                Units = new() { ["USD"] = [.. values] },
            };

        if (hasLivePriorReport)
        {
            await using var filings = _fixture.CreateDbContext();
            var own = new Document
            {
                EquityIssuerId = stock.Id,
                Content = new File
                {
                    Name = "filing",
                    Extension = "txt",
                    ContentType = "text/plain",
                },
                DocumentType = DocumentType.TenK,
                AccessionNumber = Accession(2022),
                ReportingDate = new DateOnly(2023, 2, 27),
                ReportingForDate = new DateOnly(2022, 12, 31),
            };
            filings.Add(own);
            await filings.SaveChangesAsync();
        }

        // The recorded mixed-basis amounts, with the older net year used as the five-year comparison.
        // The later report repeats the components and changes only the expense tag.
        var quarterInterest = Year(2022, 31_355, 2022);
        quarterInterest.End = new DateOnly(2022, 3, 31);
        quarterInterest.Filed = new DateOnly(2022, 5, 9);
        quarterInterest.Accn = $"{Cik}-22-000001";
        quarterInterest.Fp = "Q1";
        quarterInterest.Form = "10-Q";
        var quarterFees = Year(2022, 9_218, 2022);
        quarterFees.End = quarterInterest.End;
        quarterFees.Filed = quarterInterest.Filed;
        quarterFees.Accn = quarterInterest.Accn;
        quarterFees.Fp = "Q1";
        quarterFees.Form = "10-Q";
        await Import(
            stock,
            new CompanyFactsResponse
            {
                Facts = new()
                {
                    ["us-gaap"] = new()
                    {
                        ["InterestIncomeExpenseNet"] = Line(
                            Year(2017, 104_749, 2017),
                            Year(2021, 118_205, 2021),
                            Year(2022, 141_407, 2022),
                            Year(2022, 141_407, 2023),
                            Year(2023, 157_307, 2023),
                            quarterInterest
                        ),
                        ["NoninterestIncome"] = Line(
                            Year(2017, 29_795, 2017),
                            Year(2021, 32_850, 2021),
                            Year(2022, 27_281, 2022),
                            Year(2022, 27_281, 2023),
                            Year(2023, 28_954, 2023),
                            quarterFees
                        ),
                        ["InterestExpense"] = Line(Year(2022, 16_133, 2022)),
                        ["InterestExpenseOperating"] = Line(Year(2022, 16_133, 2023)),
                        ["Revenues"] = Line(Year(2022, 184_821, 2023)),
                    },
                },
            }
        );
        stock.FiscalYearEndFromReports.Should().Be(!hasRecordedYearEnd);
        await using var reads = _fixture.CreateDbContext();
        var comparativeAccession = Accession(2023);
        var column = await reads
            .Set<FinancialFact>()
            .Where(fact =>
                fact.EquityIssuerId == stock.Id
                && fact.AccessionNumber == comparativeAccession
                && fact.PeriodEnd == new DateOnly(2022, 12, 31)
            )
            .Select(fact => new { fact.FinancialConcept.Tag, fact.FiscalYear })
            .ToDictionaryAsync(fact => fact.Tag, fact => fact.FiscalYear);
        column.Should().HaveCount(4);
        column["InterestExpenseOperating"]
            .Should()
            .Be(hasRecordedYearEnd || hasLivePriorReport ? 2022 : 2023);
        column
            .Where(row => row.Key != "InterestExpenseOperating")
            .Should()
            .OnlyContain(row => row.Value == 2022);
        var repository = new StatementFactRepository(reads);
        var concepts = new FinancialConceptRepository(reads);
        var tools = new FinancialFactsTools(
            repository,
            concepts,
            new EquityIssuerRepository(reads),
            new StockSplitRepository(reads),
            new ErrorManager(new ErrorRepository(reads)),
            NullLogger<FinancialFactsTools>.Instance,
            new DocumentRepository(reads)
        );

        foreach (var original in new[] { false, true })
        {
            using var capture = McpResultCapture.Begin();
            var output = await tools.GetFinancialFact(
                "ADGE",
                "revenue",
                fiscalPeriod: "FY",
                asOriginallyReported: original
            );
            var annual = capture
                .Get<FinancialFactHistoryCapture>()
                .Rows.Single(row => row.FiscalYear == 2022);
            annual.Value.Should().Be(184_821_000m);
            ChangeRefusal? expected = ChangeRefusal.BankRevenueBasisChanged;
            (annual.YearChangeRefusal, annual.FiveYearChangeRefusal)
                .Should()
                .Be((expected, expected));
            output.Should().Contain("annual revenue before and after interest expense");
        }

        var bank = await BankTopLineFacts.Load(repository, concepts, stock.Id);
        var rows = await BankRevenueSeries.Read(
            repository,
            bank,
            await concepts.Resolve([FactTaxonomy.UsGaap], ["Revenues"]),
            ComparableRevenueTotals.None,
            stock.Id,
            firstFiled: null,
            yearsFromReports: stock.FiscalYearsFromReports
        );
        bank.ReadQuartersOnAnotherBasis(rows)
            .Should()
            .ContainSingle(row => row.Revenue.FiscalYear == 2022)
            .Which.Revenue.Value.Should()
            .Be(40_573_000m);
        (await tools.CompareFinancialFact(["ADGE"], "revenue", 2022, "FY"))
            .Should()
            .Contain("$184,821,000");
    }

    // A filing read on its own states too little to show a change of year end; the annual reports
    // already stored place it.
    [Theory]
    [InlineData(0, -1, true)]
    [InlineData(0, null, true)]
    [InlineData(null, 0, false)]
    [InlineData(-1, 0, false)]
    public async Task Read_ChangedYearEnd_PlacesAFilingFromTheStoredReports(
        int? filing,
        int? disclosure,
        bool hasEras
    )
    {
        var stock = await ImportChangedYearEnd();

        stock.FilingFiscalYearLabelOffset.Should().Be(0);
        await SetDisclosure(stock, disclosure);
        await using (var context = _fixture.CreateDbContext())
            await context
                .Set<EquityIssuer>()
                .Where(issuer => issuer.Id == stock.Id)
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(issuer => issuer.FilingFiscalYearLabelOffset, filing)
                );

        var stored = await StoredIssuer(stock);
        stored.FiscalYearEndMonth.Should().BeNull();
        stored.FiscalYearsFromReports.Should().Be(hasEras);
        var reader = CalendarReader(ScopeFactory());
        var calendar = await reader.Read(stock.Id, [], CancellationToken.None);
        calendar.HasEras.Should().Be(hasEras);
        var explicitEvidence = await reader.Read(
            stock.Id,
            [],
            CancellationToken.None,
            namesYearsForTheirEnd: !hasEras
        );
        explicitEvidence.HasEras.Should().Be(!hasEras);
        if (!hasEras)
            return;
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

    [Fact]
    public async Task ReadForArchived_PeriodWithoutEvidence_DoesNotUseLiveEras()
    {
        var stock = await ImportChangedYearEnd();
        var archived = await RecordArchive(stock, DocumentType.TenQ, new DateOnly(2019, 9, 30));
        var reader = CalendarReader(ScopeFactory());
        var live = await reader.Read(stock.Id, [], CancellationToken.None);
        var balanceEnd = new DateOnly(2019, 6, 30);
        live.HasEras.Should().BeTrue();
        live.Resolve(balanceEnd, balanceEnd).Should().Be((2019, SecFiscalPeriod.FullYear));

        var archive = await reader.ReadForArchived(archived, Cik, [], CancellationToken.None);

        archive.HasEras.Should().BeFalse();
        archive.RequiresHistoricalEvidence.Should().BeTrue();
        archive.RefusesCalendar(balanceEnd, balanceEnd).Should().BeTrue();
        archive.Resolve(balanceEnd, balanceEnd).Should().BeNull();
    }

    [Fact]
    public async Task Read_ArchivedAnnualFact_LeavesTheLiveErasAndFingerprintUnchanged()
    {
        var stock = await ImportChangedYearEnd();
        var reader = CalendarReader(ScopeFactory());
        var before = await reader.Read(stock.Id, [], CancellationToken.None);
        var liveEnd = new DateOnly(2020, 6, 30);
        before.HasEras.Should().BeTrue();
        before.Resolve(liveEnd, liveEnd).Should().Be((2020, SecFiscalPeriod.FullYear));

        // The archived December span and the live June calendar would both claim FY2020.
        var archived = await RecordArchive(stock, DocumentType.TenK, new DateOnly(2020, 12, 31));
        await using (var context = _fixture.CreateDbContext())
        {
            var concept = await context
                .Set<FinancialConcept>()
                .SingleAsync(concept => concept.Tag == "NetIncomeLoss");
            context.Add(
                new FinancialFact
                {
                    EquityIssuerId = stock.Id,
                    FinancialConceptId = concept.Id,
                    DocumentId = archived.Id,
                    Unit = "USD",
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = new DateOnly(2020, 1, 1),
                    PeriodEnd = archived.ReportingForDate,
                    Value = 1_000_000m,
                    Form = archived.DocumentType,
                    FiledDate = archived.ReportingDate,
                    AccessionNumber = archived.AccessionNumber,
                    DimensionsKey = "",
                    FiscalYear = 2020,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    Source = FinancialFactSource.FilingXbrl,
                }
            );
            await context.SaveChangesAsync();
        }

        var after = await reader.Read(stock.Id, [], CancellationToken.None);

        after.HasEras.Should().BeTrue();
        after.Fingerprint.Should().Be(before.Fingerprint);
        after.Resolve(liveEnd, liveEnd).Should().Be((2020, SecFiscalPeriod.FullYear));
    }

    [Fact]
    public async Task Read_SharedCompanyFactsAnnualSpan_LeavesTheEligibleEraIntact()
    {
        var stock = await ImportChangedYearEnd();
        var reader = CalendarReader(ScopeFactory());
        var ownEnd = new DateOnly(2020, 6, 30);
        var sharedEnd = new DateOnly(2020, 12, 31);
        var before = await reader.Read(stock.Id, [], CancellationToken.None);
        before.Resolve(ownEnd, ownEnd).Should().Be((2020, SecFiscalPeriod.FullYear));

        await using var context = _fixture.CreateDbContext();
        var parent = new EquityIssuer { Name = "Parent", Cik = "811156" };
        var shared = new Document
        {
            Issuer = parent,
            Content = new File
            {
                Name = "annual",
                Extension = "txt",
                ContentType = "text/plain",
            },
            DocumentType = DocumentType.TenK,
            ReportingDate = sharedEnd.AddDays(40),
            ReportingForDate = sharedEnd,
            AccessionNumber = "0000811156-21-000001",
        };
        var concept = await context
            .Set<FinancialConcept>()
            .SingleAsync(concept => concept.Tag == "NetIncomeLoss");
        // Both year ends would claim FY2020 if the stored row were used.
        context.Add(
            new FinancialFact
            {
                EquityIssuerId = stock.Id,
                FinancialConceptId = concept.Id,
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new DateOnly(2020, 1, 1),
                PeriodEnd = sharedEnd,
                Value = 1_000_000m,
                Form = shared.DocumentType,
                FiledDate = shared.ReportingDate,
                AccessionNumber = shared.AccessionNumber,
                FiscalYear = 2020,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                Source = FinancialFactSource.CompanyFacts,
            }
        );
        context.Add(shared);
        await context.SaveChangesAsync();

        var waiting = await reader.Read(stock.Id, [], CancellationToken.None);
        waiting.Fingerprint.Should().Be(before.Fingerprint);

        context.Add(
            new IssuerCoverStatement
            {
                Document = shared,
                Issuer = parent,
                Form = shared.DocumentType,
                FiledDate = shared.ReportingDate,
                AccessionNumber = shared.AccessionNumber,
                RegistrantRole = FilingRegistrantRole.Filer,
            }
        );
        await context.SaveChangesAsync();

        var refused = await reader.Read(stock.Id, [], CancellationToken.None);
        refused.Fingerprint.Should().Be(before.Fingerprint);
        refused.Resolve(ownEnd, ownEnd).Should().Be((2020, SecFiscalPeriod.FullYear));
    }

    // A January year end. The first company calls the year that ended in January 2017 fiscal 2016, as
    // Chico's does, and the second changes its mind between reports. Its quarters keep the SEC's year, so
    // its years keep it too: nothing is recovered and every row has its filing's label. The third names
    // its years for their end, and each year moves to its own.
    [Theory]
    [InlineData(-1, -1, false, false)]
    [InlineData(0, -1, false, false)]
    [InlineData(-1, -1, false, true)]
    [InlineData(0, -1, false, true)]
    [InlineData(0, 0, true, false)]
    public async Task Import_YearEnd_IsRecoveredOnlyWhereTheCompanyNamesItsYearsForTheirEnd(
        int earlierNaming,
        int laterNaming,
        bool recovered,
        bool hasDisclosure
    )
    {
        var stock = await Seed();
        if (hasDisclosure)
        {
            await SetDisclosure(stock, 0);
            stock = await StoredIssuer(stock);
        }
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
        stored.FiscalYearLabelOffset.Should().Be(recovered || hasDisclosure ? 0 : null);
        stored
            .FiscalYearLabelOffsetSource.Should()
            .Be(
                hasDisclosure ? FiscalYearNamingSource.CompanyDisclosures
                : recovered ? FiscalYearNamingSource.AnnualReports
                : null
            );
        (await Facts(stock))
            .Select(fact => (fact.Value, fact.FiscalYear))
            .Should()
            .BeEquivalentTo([
                (1_945_000m, 2016 + earlierNaming),
                (91_229_000m, 2017 + laterNaming),
                (2_945_000m, recovered ? 2016 : 2017 + laterNaming),
            ]);
    }

    // A source can state a year end after one was read from the annual reports: another one, the very same, or
    // another day of the month. It stands, the company is read like any other with a recorded year end, quarters
    // included, and no import puts the first one back. As-reported statements still wait for their new labels.
    [Theory]
    [InlineData(6, 30)]
    [InlineData(12, 31)]
    [InlineData(12, 28)]
    public async Task Import_CompanyRecordLaterStatesAYearEnd_IsReadByThatOne(int month, int day)
    {
        var response = FoundationBuildingMaterials();
        var recorded = await Seed(month: month, day: day);
        await Import(recorded, response);
        var expected = (await Facts(recorded)).Select(Labelled).ToList();
        await _fixture.ResetAsync();
        var stock = await Seed();
        await Import(stock, response);
        stock.FiscalYearEndFromReports.Should().BeTrue();
        var filled = await StoredIssuer(stock);

        await using (var context = _fixture.CreateDbContext())
        {
            var repository = new EquityIssuerRepository(context);
            await new EquityIdentityManager(repository, Substitute.For<IBus>()).SetFiscalYearEnd(
                await repository.GetByIds([stock.Id]).SingleAsync(),
                month,
                day
            );
            stock = await repository.GetByIds([stock.Id]).AsNoTracking().SingleAsync();
        }
        await Import(stock, response);

        var stored = await StoredIssuer(stock);
        (stored.FiscalYearEndMonth, stored.FiscalYearEndDay).Should().Be((month, day));
        stored.FiscalYearEndFromReports.Should().BeFalse();
        stored.FiscalYearsFromReports.Should().BeFalse();
        stored.FiscalYearEndMonthChangedAt.Should().NotBeNull();
        stored.FiscalYearEndMonthBeforeChange.Should().Be(12);
        if (month == 12)
        {
            stored
                .FiscalYearEndMonthChangedAt.Should()
                .Be(filled.FiscalYearEndMonthChangedAt, "no month changed");
            expected
                .Where(fact => fact.FiscalPeriod == SecFiscalPeriod.Q1)
                .Should()
                .OnlyContain(fact => fact.FiscalYear == fact.PeriodEnd.Year);
        }
        (await Facts(stock)).Select(Labelled).Should().BeEquivalentTo(expected);
    }

    // A scraper reads a company with no year end, the import fills December in from the reports, and only then does the
    // scraper record what its source states. The company is read by that source, whichever month it names and with no
    // day left over from the reports, and the scraper's other changes are saved with it.
    [Theory]
    [InlineData(6, 30, false)]
    [InlineData(6, null, false)]
    [InlineData(6, null, true)]
    [InlineData(12, 31, false)]
    [InlineData(12, null, false)]
    [InlineData(12, null, true)]
    public async Task SetFiscalYearEnd_CompanyReadBeforeTheRecovery_RecordsWhatTheSourceStates(
        int month,
        int? day,
        bool inTheCallersTransaction
    )
    {
        var stock = await Seed();
        await using var context = _fixture.CreateDbContext();
        var repository = new EquityIssuerRepository(context);
        var stale = await repository.GetByIds([stock.Id]).SingleAsync();
        await Import(stock, Recorded(LabelledRight));
        var filled = await StoredIssuer(stock);
        (filled.FiscalYearEndMonth, filled.FiscalYearEndDay).Should().Be((12, 31));
        filled.FiscalYearEndFromReports.Should().BeTrue();
        stale.FiscalYearEndMonth.Should().BeNull();
        stale.Sic = "4911";

        await using (
            var transaction = inTheCallersTransaction
                ? await repository.CreateTransaction(IsolationLevel.ReadCommitted)
                : null
        )
        {
            await new EquityIdentityManager(repository, Substitute.For<IBus>()).SetFiscalYearEnd(
                stale,
                month,
                day
            );
            repository.GetCurrentTransaction().Should().BeSameAs(transaction);
            if (transaction != null)
                await transaction.CommitAsync();
        }

        var stored = await StoredIssuer(stock);
        foreach (var issuer in new[] { stored, stale })
        {
            (issuer.FiscalYearEndMonth, issuer.FiscalYearEndDay).Should().Be((month, day));
            issuer.FiscalYearEndFromReports.Should().BeFalse();
            issuer.FiscalYearEndMonthBeforeChange.Should().Be(12);
        }
        if (month == 12)
            stored.FiscalYearEndMonthChangedAt.Should().Be(filled.FiscalYearEndMonthChangedAt);
        else
            stored
                .FiscalYearEndMonthChangedAt.Should()
                .BeAfter(filled.FiscalYearEndMonthChangedAt.Value);
        stored.Sic.Should().Be("4911");
        stored.FilingFiscalYearLabelOffset.Should().Be(0, "the import settled it since the read");
    }

    // The caller's own transaction decides: undone, the year end read from the reports is back.
    [Fact]
    public async Task SetFiscalYearEnd_TheCallerRollsBack_LeavesTheRecoveredYearEnd()
    {
        var stock = await Seed();
        await using var context = _fixture.CreateDbContext();
        var repository = new EquityIssuerRepository(context);
        var stale = await repository.GetByIds([stock.Id]).SingleAsync();
        await Import(stock, Recorded(LabelledRight));
        var filled = await StoredIssuer(stock);

        await using (
            var transaction = await repository.CreateTransaction(IsolationLevel.ReadCommitted)
        )
        {
            await new EquityIdentityManager(repository, Substitute.For<IBus>()).SetFiscalYearEnd(
                stale,
                6,
                30
            );
            await transaction.RollbackAsync();
        }

        var stored = await StoredIssuer(stock);
        (stored.FiscalYearEndMonth, stored.FiscalYearEndDay).Should().Be((12, 31));
        stored.FiscalYearEndMonthChangedAt.Should().Be(filled.FiscalYearEndMonthChangedAt);
        stored.FiscalYearEndFromReports.Should().BeTrue();
    }

    // Another source recorded the same year end since the read: there is no change to stamp.
    [Fact]
    public async Task SetFiscalYearEnd_RecordedAlikeSinceTheRead_StampsNothing()
    {
        var stock = await Seed();
        await using var context = _fixture.CreateDbContext();
        var repository = new EquityIssuerRepository(context);
        var stale = await repository.GetByIds([stock.Id]).SingleAsync();
        await using (var other = _fixture.CreateDbContext())
            await other
                .Set<EquityIssuer>()
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(issuer => issuer.FiscalYearEndMonth, 6)
                        .SetProperty(issuer => issuer.FiscalYearEndDay, 30)
                );

        await new EquityIdentityManager(repository, Substitute.For<IBus>()).SetFiscalYearEnd(
            stale,
            6,
            30
        );

        repository.HasActiveTransaction().Should().BeFalse();
        foreach (var issuer in new[] { await StoredIssuer(stock), stale })
        {
            (issuer.FiscalYearEndMonth, issuer.FiscalYearEndDay).Should().Be((6, 30));
            issuer.FiscalYearEndMonthChangedAt.Should().BeNull();
            issuer.FiscalYearEndMonthBeforeChange.Should().BeNull();
        }
    }

    [Fact]
    public async Task FillFiscalYearEnd_AnotherSourceRecordedAYearEndSinceTheRead_KeepsIt()
    {
        var stock = await Seed();
        await using var context = _fixture.CreateDbContext();
        var repository = new EquityIssuerRepository(context);
        var stale = await repository.GetByIds([stock.Id]).SingleAsync();
        await using (var other = _fixture.CreateDbContext())
        {
            var otherRepository = new EquityIssuerRepository(other);
            await new EquityIdentityManager(
                otherRepository,
                Substitute.For<IBus>()
            ).SetFiscalYearEnd(await otherRepository.GetByIds([stock.Id]).SingleAsync(), 6, 30);
        }
        stale.FiscalYearEndMonth.Should().BeNull();

        await new EquityIdentityManager(repository, Substitute.For<IBus>()).FillFiscalYearEnd(
            stale,
            12,
            31
        );

        repository.HasActiveTransaction().Should().BeFalse();
        foreach (var issuer in new[] { await StoredIssuer(stock), stale })
        {
            (issuer.FiscalYearEndMonth, issuer.FiscalYearEndDay).Should().Be((6, 30));
            issuer.FiscalYearEndMonthChangedAt.Should().BeNull();
            issuer.FiscalYearEndMonthBeforeChange.Should().BeNull();
        }
    }

    [Fact]
    public async Task FillFiscalYearEnd_RecoveredSinceTheRead_RecordsTheEarlyJanuaryDate()
    {
        var stock = await Seed();
        await using var context = _fixture.CreateDbContext();
        var repository = new EquityIssuerRepository(context);
        var stale = await repository.GetByIds([stock.Id]).SingleAsync();
        await Import(stock, Recorded(LabelledRight));
        var filled = await StoredIssuer(stock);
        (filled.FiscalYearEndMonth, filled.FiscalYearEndDay).Should().Be((12, 31));
        filled.FiscalYearEndFromReports.Should().BeTrue();
        stale.FiscalYearEndMonth.Should().BeNull();

        await new EquityIdentityManager(repository, Substitute.For<IBus>()).FillFiscalYearEnd(
            stale,
            1,
            3
        );

        repository.HasActiveTransaction().Should().BeFalse();
        foreach (var issuer in new[] { await StoredIssuer(stock), stale })
        {
            (issuer.FiscalYearEndMonth, issuer.FiscalYearEndDay).Should().Be((1, 3));
            issuer.FiscalYearEndFromReports.Should().BeFalse();
            issuer.FiscalYearEndMonthChangedAt.Should().Be(filled.FiscalYearEndMonthChangedAt);
            issuer.FiscalYearEndMonthBeforeChange.Should().Be(12);
        }
    }

    // The filing-XBRL lane reads the captured report again after the import that holds a comparative of it back,
    // and must leave that label: Optibase's 20-F/A for 2011 states 2010's net income a thousand times above the
    // next one, and a company that moved its year end (Charles & Colvard's reports, as 20-Fs) repeats a year
    // a hundred times off. A row only the lane stores takes the label of its dates each time.
    [Theory]
    [InlineData(false, false, null)]
    [InlineData(true, false, null)]
    [InlineData(true, true, -1)]
    [InlineData(true, true, null)]
    public async Task Extract_FilingWithAHeldComparative_LeavesTheLabelsOfCompanyFacts(
        bool yearEndChanged,
        bool hasDisclosure,
        int? disclosure
    )
    {
        var stock = await Seed();
        CompanyFactValue Year(
            string start,
            string end,
            decimal value,
            string accession,
            int year
        ) =>
            new()
            {
                Start = DateOnly.Parse(start),
                End = DateOnly.Parse(end),
                Val = value,
                Accn = accession,
                Fy = year,
                Fp = "FY",
                Form = accession is "0001178913-12-001655" or "0001178913-13-001075"
                    ? "20-F/A"
                    : "20-F",
                Filed = accession switch
                {
                    "0001178913-12-001655" => new DateOnly(2012, 5, 31),
                    "0001178913-13-001075" => new DateOnly(2013, 4, 11),
                    "0001178913-14-001463" => new DateOnly(2014, 4, 30),
                    "0001178913-15-001118" => new DateOnly(2015, 3, 31),
                    "0001140361-17-011269" => new DateOnly(2017, 3, 10),
                    "0001140361-18-012655" => new DateOnly(2018, 3, 9),
                    "0001140361-19-016211" => new DateOnly(2019, 9, 6),
                    _ => new DateOnly(2020, 9, 4),
                },
            };
        var response = NetIncome(
            yearEndChanged
                ?
                [
                    Year("2015-01-01", "2015-12-31", 1_000_000m, "0001140361-17-011269", 2016),
                    Year("2016-01-01", "2016-12-31", 1_000_000m, "0001140361-17-011269", 2016),
                    Year("2016-01-01", "2016-12-31", 100_000_000m, "0001140361-18-012655", 2017),
                    Year("2017-01-01", "2017-12-31", 1_000_000m, "0001140361-18-012655", 2017),
                    Year("2017-01-01", "2017-12-31", 1_000_000m, "0001140361-19-016211", 2019),
                    Year("2018-07-01", "2019-06-30", 1_000_000m, "0001140361-19-016211", 2019),
                    Year("2018-07-01", "2019-06-30", 1_000_000m, "0001140361-20-019768", 2020),
                    Year("2019-07-01", "2020-06-30", 1_000_000m, "0001140361-20-019768", 2020),
                ]
                :
                [
                    Year("2009-01-01", "2009-12-31", 60_000m, "0001178913-12-001655", 2011),
                    Year("2010-01-01", "2010-12-31", 4_454_000m, "0001178913-12-001655", 2011),
                    Year("2011-01-01", "2011-12-31", -239_000m, "0001178913-12-001655", 2011),
                    Year("2010-01-01", "2010-12-31", 4_454m, "0001178913-13-001075", 2012),
                    Year("2011-01-01", "2011-12-31", -239m, "0001178913-13-001075", 2012),
                    Year("2012-01-01", "2012-12-31", 1_577m, "0001178913-13-001075", 2012),
                    Year("2012-01-01", "2012-12-31", 1_577_000m, "0001178913-14-001463", 2013),
                    Year("2013-01-01", "2013-12-31", 1_465_000m, "0001178913-14-001463", 2013),
                    Year("2013-01-01", "2013-12-31", 1_465_000m, "0001178913-15-001118", 2014),
                    Year("2014-01-01", "2014-12-31", 3_339_000m, "0001178913-15-001118", 2014),
                ]
        );
        var (accession, held, heldAs) = yearEndChanged
            ? ("0001140361-18-012655", 100_000_000m, 2017)
            : ("0001178913-12-001655", 4_454_000m, 2011);
        await Capture(
            stock,
            accession,
            yearEndChanged ? DocumentType.TwentyF : DocumentType.TwentyFa,
            response
                .Facts["us-gaap"]["NetIncomeLoss"]
                .Units["USD"]
                .Where(value => value.Accn == accession)
                .ToList()
        );

        await Import(stock, response);
        var imported = await Facts(stock);
        if (hasDisclosure)
            await SetDisclosure(stock, disclosure);
        await Extract(accession);
        var extracted = await Facts(stock);
        await using (var context = _fixture.CreateDbContext())
            await context
                .Set<FinancialFact>()
                .Where(fact => fact.Source == FinancialFactSource.FilingXbrl)
                .ExecuteUpdateAsync(set => set.SetProperty(fact => fact.FiscalYear, 1999));
        await Extract(accession);
        await Import(stock, response);
        var last = await Facts(stock);

        var stored = await StoredIssuer(stock);
        stored.FiscalYearsFromReports.Should().BeTrue();
        if (hasDisclosure)
        {
            stored.FilingFiscalYearLabelOffset.Should().Be(0);
            stored.FiscalYearLabelOffset.Should().Be(disclosure);
            stored
                .FiscalYearLabelOffsetSource.Should()
                .Be(FiscalYearNamingSource.CompanyDisclosures);
        }
        imported.Single(fact => fact.Value == held).FiscalYear.Should().Be(heldAs);
        foreach (var facts in new[] { extracted, last })
        {
            facts
                .Where(fact => fact.Source == FinancialFactSource.CompanyFacts)
                .Select(Labelled)
                .Should()
                .BeEquivalentTo(imported.Select(Labelled));
            facts
                .Where(fact => fact.Source == FinancialFactSource.FilingXbrl)
                .Should()
                .NotBeEmpty()
                .And.OnlyContain(fact =>
                    fact.FiscalYear == fact.PeriodEnd.Year
                    && fact.FiscalPeriod == SecFiscalPeriod.FullYear
                );
        }
    }

    // A US registration without figures takes the ones of the company it merges with, and with them where the
    // year end came from: a held comparative and the quarters keep their labels on its next import.
    [Fact]
    public async Task Import_AfterAnIssuerMerge_KeepsTheLabelsTheFiguresCameWith()
    {
        var retired = await Seed();
        var response = FoundationBuildingMaterials();
        // Its report for 2019 states 2018 tenfold here, which holds that comparative back.
        var years = response.Facts["us-gaap"]["NetIncomeLoss"].Units["USD"];
        years.Single(value => value.Accn == "0001628280-20-002199" && value.End.Year == 2018).Val =
            -121_830_000m;
        await Import(retired, response);
        var before = await Facts(retired);
        before.Single(fact => fact.Value == -121_830_000m).FiscalYear.Should().Be(2019);
        EquityIssuer survivor = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "ADGEF",
            Name: "American DG Energy Inc"
        );
        await using (var context = _fixture.CreateDbContext())
        {
            await context
                .Set<EquityIssuer>()
                .Where(issuer => issuer.Id == retired.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(issuer => issuer.Cik, (string)null));
            survivor.Cik = Cik;
            context.Add(survivor);
            var evidence = new EquityDirectorySourceRecord
            {
                Source = "gleif-isin",
                SourceRecordKey = "US0253981080",
                PayloadHash = Guid.NewGuid().ToString("N"),
                PayloadJson = "{}",
            };
            context.Add(evidence);
            await context.SaveChangesAsync();
            context.ChangeTracker.Clear();
            var report = await new EquityIssuerMergeManager(
                context,
                new EquityIssuerRepository(context),
                []
            ).Merge(
                new EquityIssuerMergeRequest
                {
                    RetiredIssuerId = retired.Id,
                    SurvivingIssuerId = survivor.Id,
                    EvidenceKind = "gleif-related-isin",
                    EvidenceSourceRecordIds = [evidence.Id],
                    MergedBy = "operator@example.org",
                    Execute = true,
                }
            );
            report.Refusals.Should().BeEmpty();
            await context
                .Set<FinancialFactsSyncStatus>()
                .ExecuteUpdateAsync(set => set.SetProperty(status => status.ImporterVersion, 0));
        }

        survivor = await StoredIssuer(survivor);
        survivor.FiscalYearEndFromReports.Should().BeTrue();
        survivor.FiscalYearLabelOffset.Should().Be(0);
        survivor.FiscalYearLabelOffsetSource.Should().Be(FiscalYearNamingSource.AnnualReports);
        survivor.FilingFiscalYearLabelOffset.Should().Be(0);
        await Import(survivor, response);

        (await Facts(survivor)).Select(Labelled).Should().BeEquivalentTo(before.Select(Labelled));
        await using var stored = _fixture.CreateDbContext();
        (await stored.Set<FinancialFactsSyncStatus>().ToListAsync())
            .Should()
            .ContainSingle()
            .Which.ImporterVersion.Should()
            .BePositive();
    }

    // Foundation Building Materials' reports for 2017 to 2019. A quarter a later 10-Q repeats keeps
    // that filing's label, while the years and the balance beside it take their own; a second import,
    // with the year end stored, moves nothing.
    [Fact]
    public async Task Import_InterimComparative_KeepsItsFilingsLabelOnEveryImport()
    {
        var stock = await Seed();
        var response = FoundationBuildingMaterials();

        await Import(stock, response);
        var first = await Facts(stock);
        await using (var context = _fixture.CreateDbContext())
            await context
                .Set<FinancialFactsSyncStatus>()
                .ExecuteUpdateAsync(set => set.SetProperty(status => status.ImporterVersion, 0));
        await Import(stock, response);
        var second = await Facts(stock);
        var recovered = await StoredIssuer(stock);
        recovered.FilingFiscalYearLabelOffset.Should().Be(0);

        // A corrected payload can change an old filing's label without advancing the filed date.
        foreach (
            var annual in response
                .Facts["us-gaap"]["NetIncomeLoss"]
                .Units["USD"]
                .Where(value => value.Accn == "0001628280-20-002199")
        )
            annual.Fy = 2018;
        await Import(stock, response);
        var refreshed = await StoredIssuer(stock);
        refreshed.FilingFiscalYearLabelOffset.Should().BeNull();
        refreshed.FiscalYearLabelOffset.Should().Be(0);
        refreshed.FiscalYearLabelOffsetSource.Should().Be(FiscalYearNamingSource.AnnualReports);
        refreshed.FiscalYearEndMonth.Should().Be(12);
        refreshed.FiscalYearEndMonthChangedAt.Should().Be(recovered.FiscalYearEndMonthChangedAt);
        var afterNamingRefresh = await Facts(stock);

        foreach (var facts in new[] { first, second, afterNamingRefresh })
        {
            facts
                .Where(fact => fact.FiscalPeriod == SecFiscalPeriod.FullYear)
                .Should()
                .HaveCount(6)
                .And.OnlyContain(fact => fact.FiscalYear == fact.PeriodEnd.Year);
            facts
                .Where(fact =>
                    fact.FiscalPeriod == SecFiscalPeriod.Q1 && fact.Value != 376_809_000m
                )
                .Select(fact => (fact.AccessionNumber, fact.PeriodEnd.Year, fact.FiscalYear))
                .Should()
                .BeEquivalentTo([
                    (First2018, 2017, 2018),
                    (First2018, 2018, 2018),
                    (First2019, 2018, 2019),
                    (First2019, 2019, 2019),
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

    private const string First2018 = "0001628280-18-006377";
    private const string First2019 = "0001628280-19-006059";

    // Foundation Building Materials' reports for 2017 to 2019, with the first quarters of two 10-Qs.
    private static CompanyFactsResponse FoundationBuildingMaterials()
    {
        static CompanyFactValue Value(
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
        var response = NetIncome([
            Value("2016-01-01", "2016-12-31", -28_370_000m, for2017, 2017, "FY", "2018-02-27"),
            Value("2017-01-01", "2017-12-31", 82_480_000m, for2017, 2017, "FY", "2018-02-27"),
            Value("2017-01-01", "2017-12-31", 82_480_000m, for2018, 2018, "FY", "2019-02-27"),
            Value("2018-01-01", "2018-12-31", -12_183_000m, for2018, 2018, "FY", "2019-02-27"),
            Value("2018-01-01", "2018-12-31", -12_183_000m, for2019, 2019, "FY", "2020-02-25"),
            Value("2019-01-01", "2019-12-31", 40_239_000m, for2019, 2019, "FY", "2020-02-25"),
            Value("2017-01-01", "2017-03-31", 3_929_000m, First2018, 2018, "Q1", "2018-05-09"),
            Value("2018-01-01", "2018-03-31", -1_053_000m, First2018, 2018, "Q1", "2018-05-09"),
            Value("2018-01-01", "2018-03-31", -1_053_000m, First2019, 2019, "Q1", "2019-05-07"),
            Value("2019-01-01", "2019-03-31", 3_482_000m, First2019, 2019, "Q1", "2019-05-07"),
        ]);
        response.Facts["us-gaap"]["StockholdersEquity"] = new CompanyFactConcept
        {
            Label = "Equity",
            Units = new()
            {
                ["USD"] =
                [
                    Value(null, "2018-03-31", 376_809_000m, First2019, 2019, "Q1", "2019-05-07"),
                ],
            },
        };
        return response;
    }

    private static CompanyFactsResponse Recorded(Func<CompanyFactValue, bool> keep = null)
    {
        var response = JsonConvert.DeserializeObject<CompanyFactsResponse>(
            System.IO.File.ReadAllText(
                Path.Combine(AppContext.BaseDirectory, "Sec", "Fixtures", AmericanDg)
            )
        );
        if (keep != null)
            foreach (var concept in response.Facts.Values.SelectMany(concepts => concepts.Values))
                concept.Units = concept.Units.ToDictionary(
                    unit => unit.Key,
                    unit => unit.Value.Where(keep).ToList()
                );
        return response;
    }

    private static (
        string AccessionNumber,
        DateOnly PeriodStart,
        DateOnly PeriodEnd,
        decimal Value,
        int FiscalYear,
        SecFiscalPeriod FiscalPeriod
    ) Labelled(FinancialFact fact) =>
        (
            fact.AccessionNumber,
            fact.PeriodStart,
            fact.PeriodEnd,
            fact.Value,
            fact.FiscalYear,
            fact.FiscalPeriod
        );

    // The filing as its XBRL envelope: its net income, and the same figures as operating income, which Company
    // Facts does not state.
    private async Task Capture(
        EquityIssuer stock,
        string accession,
        DocumentType form,
        List<CompanyFactValue> years
    )
    {
        var envelope = new StringBuilder(
            """
            <html xmlns="http://www.w3.org/1999/xhtml" xmlns:ix="http://www.xbrl.org/2013/inlineXBRL" xmlns:xbrli="http://www.xbrl.org/2003/instance" xmlns:us-gaap="http://fasb.org/us-gaap/2024"><body>
            <xbrli:unit id="usd"><xbrli:measure>iso4217:USD</xbrli:measure></xbrli:unit>
            """
        );
        foreach (var year in years)
        {
            var id = $"Y{year.End.Year}";
            envelope.Append(
                $"""
                <xbrli:context id="{id}"><xbrli:entity><xbrli:identifier scheme="http://www.sec.gov/CIK">{Cik}</xbrli:identifier></xbrli:entity>
                <xbrli:period><xbrli:startDate>{year.Start:yyyy-MM-dd}</xbrli:startDate><xbrli:endDate>{year.End:yyyy-MM-dd}</xbrli:endDate></xbrli:period></xbrli:context>
                """
            );
            foreach (var tag in new[] { "NetIncomeLoss", "OperatingIncomeLoss" })
                envelope.Append(
                    $"""
                    <ix:nonFraction name="us-gaap:{tag}" contextRef="{id}" unitRef="usd" decimals="0"{(
                        year.Val < 0 ? " sign=\"-\"" : ""
                    )}>{Math.Abs(year.Val):0}</ix:nonFraction>
                    """
                );
        }
        var text = envelope.Append("</body></html>").ToString();
        var compressed = GzipCompressor.Compress(Encoding.UTF8.GetBytes(text));
        await using var context = _fixture.CreateDbContext();
        context.Add(
            new Document
            {
                EquityIssuerId = stock.Id,
                Content = Stored("primary-doc", "txt", [0x20]),
                DocumentType = form,
                ReportingDate = years[0].Filed,
                ReportingForDate = years.Max(year => year.End),
                AccessionNumber = accession,
                XbrlStatus = XbrlCaptureStatus.Captured,
                XbrlType = XbrlType.InlineIxbrl,
                XbrlContent = Stored("xbrl-envelope", "gz", compressed),
                XbrlUncompressedSize = text.Length,
            }
        );
        await context.SaveChangesAsync();

        static File Stored(string name, string extension, byte[] bytes) =>
            new()
            {
                Name = name,
                Extension = extension,
                ContentType = "application/octet-stream",
                Size = bytes.Length,
                FileContent = new FileContent { Bytes = bytes },
            };
    }

    private async Task Extract(string accession)
    {
        await using var context = _fixture.CreateDbContext();
        var document = await context
            .Set<Document>()
            .Include(row => row.Issuer)
            .Include(row => row.XbrlContent)
                .ThenInclude(file => file.FileContent)
            .SingleAsync(row => row.AccessionNumber == accession);
        var files = Substitute.For<IFileManager>();
        files
            .OpenRead(Arg.Any<File>())
            .Returns(call => new MemoryStream(call.Arg<File>().FileContent.Bytes, writable: false));
        var scopeFactory = ScopeFactory();
        await new XbrlFactExtractionService(
            scopeFactory,
            new InlineXbrlParser(),
            new StandaloneXbrlParser(),
            files,
            Substitute.For<ILogger<XbrlFactExtractionService>>(),
            CalendarReader(scopeFactory)
        ).Extract(document, CancellationToken.None);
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

    private async Task<EquityIssuer> ImportChangedYearEnd()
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

        return stock;
    }

    private async Task<Document> RecordArchive(EquityIssuer stock, DocumentType form, DateOnly end)
    {
        await using var context = _fixture.CreateDbContext();
        var document = new Document
        {
            EquityIssuerId = stock.Id,
            Content = new File
            {
                Name = "archived filing",
                Extension = "txt",
                ContentType = "text/plain",
            },
            DocumentType = form,
            ReportingDate = end.AddDays(40),
            ReportingForDate = end,
            AccessionNumber = $"{Cik}-{end.Year % 100:D2}-999999",
        };
        context.Add(
            new SecArchiveDocument
            {
                Document = document,
                AccessionNumber = document.AccessionNumber,
                FilingDate = document.ReportingDate,
                Form = form.DisplayName,
                FilerCik = Cik.TrimStart('0'),
            }
        );
        await context.SaveChangesAsync();
        return document;
    }

    private async Task SetDisclosure(EquityIssuer stock, int? label)
    {
        await using var context = _fixture.CreateDbContext();
        await context
            .Set<EquityIssuer>()
            .Where(issuer => issuer.Id == stock.Id)
            .ExecuteUpdateAsync(set =>
                set.SetProperty(issuer => issuer.FiscalYearLabelOffset, label)
                    .SetProperty(
                        issuer => issuer.FiscalYearLabelOffsetSource,
                        FiscalYearNamingSource.CompanyDisclosures
                    )
            );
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
            .Include(issuer => issuer.Presentation.Listing.Security)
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
                var context = _fixture.CreateDbContext(_configure);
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
                    .GetService(typeof(EquityListingRepository))
                    .Returns(new EquityListingRepository(context));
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

    // Records a year end from another connection just before the import writes the one it read from the reports.
    private sealed class YearEndRecordedBeforeTheImports(
        string connectionString,
        int month,
        int day
    ) : DbCommandInterceptor
    {
        public int Written { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            await Record(command, cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            await Record(command, cancellationToken);
            return result;
        }

        private async Task Record(DbCommand command, CancellationToken cancellationToken)
        {
            if (
                Written > 0
                || !command.CommandText.Contains("UPDATE \"EquityIssuer\"")
                || !command.CommandText.Contains("\"FiscalYearEndMonth\" =")
            )
                return;
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var write = new NpgsqlCommand(
                $"UPDATE \"EquityIssuer\" SET \"FiscalYearEndMonth\" = {month}, \"FiscalYearEndDay\" = {day}",
                connection
            );
            Written = await write.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}

using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;
using FluentAssertions.Execution;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The fact history and the company comparison over one store of filed cash flows. The comparison
/// loads the second quarter alone, where nothing contradicts a repeated half-year.
/// </summary>
public sealed class OperatingCashFlowQuarterReadersTests : IDisposable
{
    private readonly EquiblesFinancialDbContext _db = NewDb();
    private readonly FinancialConcept _continuing = new()
    {
        Taxonomy = FactTaxonomy.UsGaap,
        Tag = "NetCashProvidedByUsedInOperatingActivitiesContinuingOperations",
        Label = "Operating cash flow",
    };

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task HistoryAndComparison_AQuarterRepeatingTheHalfYear_IsWithheldAndADistinctOneIsShown()
    {
        Report("ECHO", 2018, -35_506_000m, 29_036_000m, 29_036_000m, "2018-04-30", "2018-08-01");
        Report("OWNQ", 2018, 66_100_000m, 75_400_000m, 9_300_000m, "2018-04-26", "2018-07-26");
        await _db.SaveChangesAsync();

        var history = await Sut().GetFinancialFact("ECHO", "operating-cash-flow");
        var comparison = await Sut()
            .CompareFinancialFact(["ECHO", "OWNQ"], "operating-cash-flow", 2018, "Q2");
        var firstQuarter = await Sut()
            .CompareFinancialFact(["ECHO", "OWNQ"], "operating-cash-flow", 2018, "Q1");

        history.Should().Contain("$35,506,000").And.NotContain("$29,036,000");
        comparison.Should().Contain("$9,300,000").And.NotContain("$29,036,000");
        firstQuarter.Should().Contain("$35,506,000").And.Contain("$66,100,000");
    }

    // An as-filed reading keeps the filed figure and says what it covers.
    [Fact]
    public async Task AsFiledHistory_AQuarterRepeatingTheHalfYear_KeepsTheFigureAndSaysWhatItCovers()
    {
        Report("ECHO", 2018, -35_506_000m, 29_036_000m, 29_036_000m, "2018-04-30", "2018-08-01");
        Report("OWNQ", 2018, 66_100_000m, 75_400_000m, 9_300_000m, "2018-04-26", "2018-07-26");
        await _db.SaveChangesAsync();
        const string note =
            "reports the half-year amount under the second quarter ended 2018-06-30";

        var byForm = await Sut().GetFinancialFact("ECHO", "operating-cash-flow", form: "10-Q");
        var original = await Sut()
            .GetFinancialFact("ECHO", "operating-cash-flow", asOriginallyReported: true);
        var firstQuarter = await Sut()
            .GetFinancialFact("ECHO", "operating-cash-flow", form: "10-Q", fiscalPeriod: "Q1");
        var distinct = await Sut().GetFinancialFact("OWNQ", "operating-cash-flow", form: "10-Q");

        byForm.Should().Contain("$29,036,000").And.Contain(note);
        original.Should().Contain("$29,036,000").And.Contain(note);
        firstQuarter.Should().NotContain("half-year amount");
        distinct.Should().Contain("$9,300,000").And.NotContain("half-year amount");
    }

    // The next year's report states the half-year alone, under its own fiscal year.
    [Fact]
    public async Task Statement_AQuarterProvedByTheNextYearsReport_IsShown()
    {
        ReportNextYear();
        Report("NONE", 2018, -35_506_000m, 29_036_000m, 29_036_000m, "2018-04-30", "2018-08-01");
        await _db.SaveChangesAsync();

        var proved = await Statement("NEXT", 2017);
        var held = await Statement("NONE", 2018);

        proved.Should().Contain("222,300,000").And.NotContain("334,000,000");
        held.Should().NotContain("29,036,000").And.NotContain("64,542,000");
    }

    // The report that proves the quarter was filed on 2018-08-01. A statement as it stood the day before cannot use it,
    // though that year's first report was already out; its investing line shows the answer is not merely empty.
    [Theory]
    [InlineData("2018-07-31", false)]
    [InlineData("2018-08-01", true)]
    [InlineData("2018-08-02", true)]
    public async Task Statement_AsOfADay_UsesOnlyTheProofFiledByThen(string asOf, bool proved)
    {
        ReportNextYear();
        await _db.SaveChangesAsync();

        var statement = await Statement("NEXT", 2017, asOf: asOf);

        statement.Should().Contain("Investing Cash Flow").And.NotContain("334,000,000");
        statement.Contains("| Operating Cash Flow |").Should().Be(proved);
        statement.Contains("222,300,000").Should().Be(proved);
    }

    // Years as filed, each under one tag so that only the held quarter can bar the subtraction. The first filer repeats
    // the half-year and then the nine months, which would leave -260,100,000 for the fourth quarter; the second states
    // its third quarter only inside the nine months, which may not stand in for the held quarter either.
    [Fact]
    public async Task HistoryAndFourthQuarterStatement_AnUnansweredQuarter_LeavesTheFourthOutToo()
    {
        const decimal half = 308_800_000m;
        var echo = Report("ECHO", 2016, 93_800_000m, half, half, "2016-04-29", "2016-08-05");
        Add(echo, 2016, "01-01", "09-29", SecFiscalPeriod.Q3, 574_400_000m, "2016-11-03");
        Add(echo, 2016, "07-01", "09-29", SecFiscalPeriod.Q3, 574_400_000m, "2016-11-03");
        Add(echo, 2016, "01-01", "12-31", SecFiscalPeriod.FullYear, 716_900_000m, "2017-02-10");
        const decimal nineHalf = 29_036_000m;
        var nine = Report(
            "NINE",
            2018,
            -35_506_000m,
            nineHalf,
            nineHalf,
            "2018-04-30",
            "2018-08-01"
        );
        Add(nine, 2018, "01-01", "09-30", SecFiscalPeriod.Q3, 295_986_000m, "2018-10-31");
        Add(nine, 2018, "01-01", "12-31", SecFiscalPeriod.FullYear, 324_536_000m, "2019-03-07");
        var own = Report(
            "OWNQ",
            2018,
            66_100_000m,
            75_400_000m,
            9_300_000m,
            "2018-04-26",
            "2018-07-26"
        );
        Add(own, 2018, "01-01", "09-30", SecFiscalPeriod.Q3, 148_000_000m, "2018-10-25");
        Add(own, 2018, "07-01", "09-30", SecFiscalPeriod.Q3, 72_600_000m, "2018-10-25");
        Add(own, 2018, "01-01", "12-31", SecFiscalPeriod.FullYear, 162_800_000m, "2019-02-15");
        await _db.SaveChangesAsync();

        var echoHistory = await Sut().GetFinancialFact("ECHO", "operating-cash-flow");
        var nineHistory = await Sut().GetFinancialFact("NINE", "operating-cash-flow");
        var ownHistory = await Sut().GetFinancialFact("OWNQ", "operating-cash-flow");
        var echoFourth = await Statement("ECHO", 2016, "Q4");
        var nineFourth = await Statement("NINE", 2018, "Q4");
        var ownFourth = await Statement("OWNQ", 2018, "Q4");

        using var _ = new AssertionScope();
        echoHistory.Should().Contain("$93,800,000").And.Contain("$716,900,000");
        nineHistory.Should().Contain("$266,950,000 (derived)").And.Contain("$324,536,000");
        foreach (var history in new[] { echoHistory, nineHistory })
            history.Should().NotContain("| Q2 |").And.NotContain("| Q4 |");
        foreach (var fourth in new[] { echoFourth, nineFourth })
            fourth.Should().NotContain("| Operating Cash Flow |");
        ownHistory.Should().Contain("$9,300,000").And.Contain("$14,800,000 (derived)");
        ownFourth.Should().Contain("| Operating Cash Flow |").And.Contain("14,800,000");
    }

    // A company whose own annual reports place its years, its third quarter of 2018 known only under the label of the
    // next year's filing. Its fourth quarter needs the year's own report, and a second quarter that repeats the half-year
    // stays out beside it either way.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task History_YearsPlacedByTheReports_KeepsBothTheHeldQuarterAndTheLateYearOut(
        bool ownReport
    )
    {
        var issuer = Report(
            "BOTH",
            2018,
            66_100_000m,
            75_400_000m,
            9_300_000m,
            "2018-04-26",
            "2018-07-26"
        );
        _db
            .ChangeTracker.Entries<EquityIssuer>()
            .Single(entry => entry.Entity.Id == issuer)
            .Entity.FilingFiscalYearLabelOffset = 0;
        void Later(int year, string start, string end, decimal value, string filed, int stamped) =>
            _db.Add(
                Filed(
                    issuer,
                    "BOTH",
                    year,
                    start,
                    end,
                    end == "12-31" ? SecFiscalPeriod.FullYear : SecFiscalPeriod.Q3,
                    value,
                    filed,
                    stamped
                )
            );
        Later(2018, "07-01", "09-30", 72_600_000m, "2019-10-25", 2019);
        Later(2018, "01-01", "12-31", 162_800_000m, "2020-02-14", 2018);
        Later(2019, "01-01", "12-31", 171_300_000m, "2020-02-14", 2019);
        if (ownReport)
            Later(2018, "01-01", "12-31", 162_800_000m, "2019-02-15", 2018);
        const decimal half = 29_036_000m;
        Add(issuer, 2020, "01-01", "03-31", SecFiscalPeriod.Q1, -35_506_000m, "2020-04-30");
        Add(issuer, 2020, "01-01", "06-30", SecFiscalPeriod.Q2, half, "2020-08-01");
        Add(issuer, 2020, "04-01", "06-30", SecFiscalPeriod.Q2, half, "2020-08-01");
        await _db.SaveChangesAsync();

        var history = await Sut().GetFinancialFact("BOTH", "operating-cash-flow");

        history
            .Should()
            .Contain("$9,300,000")
            .And.Contain("$162,800,000")
            .And.Contain("$35,506,000")
            .And.NotContain("$29,036,000");
        history.Contains("$14,800,000 (derived)").Should().Be(ownReport);
    }

    private Task<string> Statement(
        string ticker,
        int year,
        string period = "Q2",
        string asOf = null
    ) =>
        new FinancialStatementTools(
            new StatementFactRepository(_db),
            new FinancialConceptRepository(_db),
            new EquityIssuerRepository(_db),
            new StockSplitRepository(_db),
            null,
            NullLogger<FinancialStatementTools>.Instance
        ).GetFinancialStatement(
            ticker,
            statement: "cash-flow",
            year: year,
            period: period,
            asOf: asOf
        );

    // The 2017 report repeats the half-year; the 2018 ones restate the first quarter, then the half-year alone.
    private void ReportNextYear()
    {
        var issuer = Report(
            "NEXT",
            2017,
            111_700_000m,
            334_000_000m,
            334_000_000m,
            "2017-05-05",
            "2017-08-04"
        );
        void Add(string end, SecFiscalPeriod period, decimal value, string filed) =>
            _db.Add(Filed(issuer, "NEXT", 2017, "01-01", end, period, value, filed, 2018));
        Add("03-31", SecFiscalPeriod.Q1, 111_700_000m, "2018-05-03");
        Add("06-30", SecFiscalPeriod.Q2, 334_000_000m, "2018-08-01");
        var investing = Filed(
            issuer,
            "NEXT",
            2017,
            "04-01",
            "06-30",
            SecFiscalPeriod.Q2,
            -87_900_000m,
            "2017-08-04",
            2017
        );
        investing.FinancialConcept = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "NetCashProvidedByUsedInInvestingActivities",
            Label = "Investing cash flow",
        };
        _db.Add(investing);
    }

    private Guid Report(
        string ticker,
        int year,
        decimal firstQuarter,
        decimal halfYear,
        decimal secondQuarter,
        string firstFiled,
        string secondFiled
    )
    {
        var issuer = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: ticker + " Company",
            Cik: ticker
        );
        _db.Add(issuer);
        void Add(string start, string end, SecFiscalPeriod period, decimal value, string filed) =>
            _db.Add(Filed(issuer.Id, ticker, year, start, end, period, value, filed, year));
        Add("01-01", "03-31", SecFiscalPeriod.Q1, firstQuarter, firstFiled);
        Add("01-01", "06-30", SecFiscalPeriod.Q2, halfYear, secondFiled);
        Add("04-01", "06-30", SecFiscalPeriod.Q2, secondQuarter, secondFiled);
        return issuer.Id;
    }

    private void Add(
        Guid issuer,
        int year,
        string start,
        string end,
        SecFiscalPeriod period,
        decimal value,
        string filed
    ) => _db.Add(Filed(issuer, issuer.ToString(), year, start, end, period, value, filed, year));

    private FinancialFact Filed(
        Guid issuerId,
        string ticker,
        int year,
        string start,
        string end,
        SecFiscalPeriod period,
        decimal value,
        string filed,
        int stampedYear
    ) =>
        new()
        {
            EquityIssuerId = issuerId,
            FinancialConcept = _continuing,
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = DateOnly.Parse($"{year}-{start}"),
            PeriodEnd = DateOnly.Parse($"{year}-{end}"),
            Value = value,
            FiscalYear = stampedYear,
            FiscalPeriod = period,
            Form = period == SecFiscalPeriod.FullYear ? DocumentType.TenK : DocumentType.TenQ,
            FiledDate = DateOnly.Parse(filed),
            AccessionNumber = $"{ticker}-{filed}",
            DimensionsKey = "",
        };

    private FinancialFactsTools Sut() =>
        new(
            new StatementFactRepository(_db),
            new FinancialConceptRepository(_db),
            new EquityIssuerRepository(_db),
            new StockSplitRepository(_db),
            null,
            NullLogger<FinancialFactsTools>.Instance
        );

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
            }
        );
        db.Database.EnsureCreated();
        return db;
    }
}

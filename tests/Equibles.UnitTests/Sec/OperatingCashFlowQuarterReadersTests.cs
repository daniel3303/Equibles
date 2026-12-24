using Equibles.CommonStocks.Data;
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
        Report("NEXT", 2017, 111_700_000m, 334_000_000m, 334_000_000m, "2017-05-05", "2017-08-04");
        Report("NONE", 2018, -35_506_000m, 29_036_000m, 29_036_000m, "2018-04-30", "2018-08-01");
        await _db.SaveChangesAsync();
        var issuer = _db.Set<FinancialFact>().First(f => f.Value == 111_700_000m).EquityIssuerId;
        _db.Add(
            Filed(
                issuer,
                "NEXT",
                2017,
                "01-01",
                "03-31",
                SecFiscalPeriod.Q1,
                111_700_000m,
                "2018-05-03",
                2018
            )
        );
        _db.Add(
            Filed(
                issuer,
                "NEXT",
                2017,
                "01-01",
                "06-30",
                SecFiscalPeriod.Q2,
                334_000_000m,
                "2018-08-01",
                2018
            )
        );
        await _db.SaveChangesAsync();

        var proved = await Statement("NEXT", 2017);
        var held = await Statement("NONE", 2018);

        proved.Should().Contain("222,300,000").And.NotContain("334,000,000");
        held.Should().NotContain("29,036,000").And.NotContain("64,542,000");
    }

    private Task<string> Statement(string ticker, int year) =>
        new FinancialStatementTools(
            new StatementFactRepository(_db),
            new FinancialConceptRepository(_db),
            new EquityIssuerRepository(_db),
            new StockSplitRepository(_db),
            null,
            NullLogger<FinancialStatementTools>.Instance
        ).GetFinancialStatement(ticker, statement: "cash-flow", year: year, period: "Q2");

    private void Report(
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
    }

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
            Form = DocumentType.TenQ,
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

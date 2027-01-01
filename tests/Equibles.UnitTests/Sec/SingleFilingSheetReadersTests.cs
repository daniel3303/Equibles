using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;
using Equibles.Web.Services;
using FluentAssertions.Execution;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Microsoft's balance sheet of 30 June 2016 as its reports of July 2016, August 2017 and August 2018 filed it: the
/// last restates the equity alone. Every reader shows the August 2017 report's figures, which balance.
/// </summary>
public sealed class SingleFilingSheetReadersTests : IDisposable
{
    private const string Restated = "83,090,000,000";
    private static readonly (string Alias, decimal Value)[] Sheet =
    [
        ("total-assets", 193_468_000_000m),
        ("total-liabilities", 121_471_000_000m),
        ("stockholders-equity", 71_997_000_000m),
    ];

    private readonly EquiblesFinancialDbContext _db = NewDb();
    private readonly EquityIssuer _issuer;

    public SingleFilingSheetReadersTests()
    {
        _issuer = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "MSFT",
            Name: "Microsoft Corporation",
            Cik: "789019"
        );
        _db.Add(_issuer);
        var concepts = new[]
        {
            "Assets",
            "Liabilities",
            "StockholdersEquity",
            "Revenues",
        }.ToDictionary(
            tag => tag,
            tag => new FinancialConcept
            {
                Taxonomy = FactTaxonomy.UsGaap,
                Tag = tag,
                Label = tag,
            }
        );
        void File(
            string accession,
            string filed,
            int stamped,
            params (string Tag, decimal Millions)[] lines
        )
        {
            foreach (var (tag, millions) in lines)
                _db.Add(
                    new FinancialFact
                    {
                        EquityIssuerId = _issuer.Id,
                        FinancialConcept = concepts[tag],
                        Unit = "USD",
                        PeriodType =
                            tag == "Revenues" ? FactPeriodType.Duration : FactPeriodType.Instant,
                        PeriodStart =
                            tag == "Revenues"
                                ? new DateOnly(2015, 7, 1)
                                : new DateOnly(2016, 6, 30),
                        PeriodEnd = new DateOnly(2016, 6, 30),
                        FiscalYear = stamped,
                        FiscalPeriod = SecFiscalPeriod.FullYear,
                        Value = millions * 1_000_000m,
                        Form = DocumentType.TenK,
                        FiledDate = DateOnly.Parse(filed),
                        AccessionNumber = accession,
                    }
                );
        }
        File(
            "0001193125-16-662209",
            "2016-07-28",
            2016,
            ("Assets", 193_694),
            ("Liabilities", 121_697),
            ("StockholdersEquity", 71_997),
            ("Revenues", 85_320)
        );
        File(
            "0001564590-17-014900",
            "2017-08-02",
            2016,
            ("Assets", 193_468),
            ("Liabilities", 121_471),
            ("StockholdersEquity", 71_997)
        );
        File("0001564590-18-019062", "2018-08-03", 2016, ("StockholdersEquity", 83_090));
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Statement_ReadsTheSheetThatBalances()
    {
        var statement = await Statements().GetFinancialStatement("MSFT", "balance", 2016, "FY");

        statement
            .Should()
            .Contain("193,468,000,000")
            .And.Contain("121,471,000,000")
            .And.Contain("71,997,000,000")
            .And.NotContain(Restated);
    }

    // The day after the 2018 report an as-of statement meets the same restatement; before it, nothing had to be chosen.
    [Theory]
    [InlineData("2016-12-31", "193,694,000,000")]
    [InlineData("2018-08-04", "193,468,000,000")]
    public async Task Statement_AsOfADay_ChoosesAmongTheFilingsKnownThen(string asOf, string assets)
    {
        var statement = await Statements()
            .GetFinancialStatement("MSFT", "balance", 2016, "FY", asOf);

        statement.Should().Contain(assets).And.Contain("71,997,000,000").And.NotContain(Restated);
    }

    [Fact]
    public async Task History_ReadsTheSheetThatBalancesAndKeepsTheFiledFiguresWhereAskedForThem()
    {
        var history = await Facts().GetFinancialFact("MSFT", "stockholders-equity");
        var byForm = await Facts().GetFinancialFact("MSFT", "stockholders-equity", form: "10-K");

        history
            .Should()
            .Contain("71,997,000,000")
            .And.Contain("2017-08-02")
            .And.NotContain(Restated);
        byForm.Should().Contain(Restated);
    }

    [Fact]
    public async Task Comparison_ReadsTheSameFilingForEveryLine()
    {
        using var _ = new AssertionScope();
        foreach (var (alias, value) in Sheet)
        {
            FinancialConceptAliases.TryResolveReported(alias, out var concepts);
            var compared = await new FinancialFactComparisonReader(
                new StatementFactRepository(_db),
                new FinancialConceptRepository(_db)
            ).Compare(concepts, [_issuer], 2016, SecFiscalPeriod.FullYear, calendar: false);

            var fact = compared.BestByIssuer.Should().ContainKey(_issuer.Id).WhoseValue;
            fact.Value.Should().Be(value);
            fact.AccessionNumber.Should().Be("0001564590-17-014900");
        }
        (await Facts().CompareFinancialFact(["MSFT"], "stockholders-equity", 2016, "FY"))
            .Should()
            .Contain("71,997,000,000")
            .And.NotContain(Restated);
    }

    [Fact]
    public async Task FinancialsPage_ReadsTheSheetThatBalances()
    {
        var page = new StockTabService(
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            new FinancialFactRepository(_db),
            new FinancialConceptRepository(_db),
            new EquityIssuerRepository(_db)
        );

        var tab = await page.LoadFinancialsTab(
            _issuer,
            FinancialStatementType.BalanceSheet,
            2016,
            SecFiscalPeriod.FullYear
        );

        tab.Lines.Where(line => line.HasValue)
            .Select(line => line.Value)
            .Should()
            .Equal(Sheet.Select(line => line.Value));
    }

    private FinancialStatementTools Statements() =>
        new(
            new StatementFactRepository(_db),
            new FinancialConceptRepository(_db),
            new EquityIssuerRepository(_db),
            new StockSplitRepository(_db),
            null,
            NullLogger<FinancialStatementTools>.Instance
        );

    private FinancialFactsTools Facts() =>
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

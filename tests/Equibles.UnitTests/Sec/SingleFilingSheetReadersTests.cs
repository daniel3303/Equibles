using System.Text.Json;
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
    private static readonly DateOnly YearEnd = new(2016, 6, 30);
    private static readonly (string Alias, decimal Value)[] Sheet =
    [
        ("total-assets", 193_468_000_000m),
        ("total-liabilities", 121_471_000_000m),
        ("stockholders-equity", 71_997_000_000m),
    ];

    private readonly EquiblesFinancialDbContext _db = NewDb();
    private readonly EquityIssuer _issuer;
    private readonly Dictionary<string, FinancialConcept> _concepts = [];

    public SingleFilingSheetReadersTests()
    {
        _issuer = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "MSFT",
            Name: "Microsoft Corporation",
            Cik: "789019"
        );
        _db.Add(_issuer);
        void File(
            string accession,
            string filed,
            int stamped,
            params (string Tag, decimal Millions)[] lines
        )
        {
            foreach (var (tag, millions) in lines)
            {
                if (!_concepts.TryGetValue(tag, out var concept))
                    _concepts[tag] = concept = Concept(tag);
                var fact = Fact(_issuer.Id, concept, millions, accession, filed);
                fact.FiscalYear = stamped;
                if (tag == "Revenues")
                    (fact.PeriodType, fact.PeriodStart) = (
                        FactPeriodType.Duration,
                        new DateOnly(2015, 7, 1)
                    );
                _db.Add(fact);
            }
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

    // A statement as it stood on a day shows each line as its newest filing of that day stated it, restatement included.
    [Theory]
    [InlineData("2016-12-31", "193,694,000,000", "71,997,000,000")]
    [InlineData("2018-08-02", "193,468,000,000", "71,997,000,000")]
    [InlineData("2018-08-03", "193,468,000,000", Restated)]
    public async Task Statement_AsOfADay_KeepsWhatEachFilingStatedByThen(
        string asOf,
        string assets,
        string equity
    )
    {
        var statement = await Statements()
            .GetFinancialStatement("MSFT", "balance", 2016, "FY", asOf);

        statement.Should().Contain(assets).And.Contain(equity);
    }

    // A line only the filer's own sheet has follows the sheet, and the dated statement keeps the later figure.
    [Fact]
    public async Task FilersOwnLine_FollowsTheSheetAndStaysAsFiledOnADay()
    {
        var other = Concept("OtherAssetsNoncurrent");
        Balance(other, 3_416, "0001564590-17-014900", "2017-08-02");
        Balance(other, 3_900, "0001564590-18-019062", "2018-08-03");
        _db.Add(
            new ReportedFinancialStatement
            {
                EquityIssuerId = _issuer.Id,
                DocumentId = Guid.NewGuid(),
                AccessionNumber = "0001564590-17-014900",
                Kind = ReportedStatementKind.BalanceSheet,
                RoleUri = "http://example.com/role/BalanceSheets",
                FiscalYear = 2016,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                PrimaryPeriodEnd = YearEnd,
                Form = DocumentType.TenK,
                FiledDate = new DateOnly(2017, 8, 2),
                Scale = 1_000_000,
                Payload = JsonSerializer.Serialize(
                    new ReportedStatementPayload
                    {
                        Columns =
                        [
                            new ReportedStatementColumn { PeriodEnd = YearEnd, Currency = "USD" },
                        ],
                        Rows =
                        [
                            Row("OtherAssetsNoncurrent", 3_416),
                            Row("Assets", 193_468),
                            Row("Liabilities", 121_471),
                            Row("StockholdersEquity", 71_997),
                        ],
                    }
                ),
            }
        );
        await _db.SaveChangesAsync();

        var current = await Statements().GetFinancialStatement("MSFT", "balance", 2016, "FY");
        var dated = await Statements()
            .GetFinancialStatement("MSFT", "balance", 2016, "FY", "2018-08-03");

        current.Should().Contain("3,416,000,000").And.NotContain("3,900,000,000");
        dated.Should().Contain("3,900,000,000").And.Contain(Restated);
    }

    // No flow dates the period, so the sheet is loaded by its stamp, and the filing that balances stamps the same date
    // with the year after.
    [Fact]
    public async Task Statement_NoFlowAndTheSheetUnderAnotherYear_ReadsItForTheSameDate()
    {
        _db.RemoveRange(_db.Set<FinancialFact>().Where(f => f.PeriodStart != f.PeriodEnd));
        foreach (
            var fact in _db.Set<FinancialFact>()
                .Where(f => f.AccessionNumber != "0001564590-18-019062")
        )
            fact.FiscalYear = 2017;
        await _db.SaveChangesAsync();

        var statement = await Statements().GetFinancialStatement("MSFT", "balance", 2016, "FY");

        statement
            .Should()
            .Contain("2016-06-30")
            .And.Contain("193,468,000,000")
            .And.Contain("121,471,000,000")
            .And.Contain("71,997,000,000")
            .And.NotContain(Restated);
    }

    // A note's figure as of the sheet's date keeps the later report's.
    [Fact]
    public async Task HistoryAndComparison_ANotesFigureOfTheSameDate_KeepTheNewestFiling()
    {
        var obligations = Concept("RevenueRemainingPerformanceObligation");
        Balance(obligations, 10_000, "0001564590-17-014900", "2017-08-02");
        Balance(obligations, 12_000, "0001564590-18-019062", "2018-08-03");
        await _db.SaveChangesAsync();

        var history = await Facts().GetFinancialFact("MSFT", "remaining-performance-obligation");
        var comparison = await Facts()
            .CompareFinancialFact(["MSFT"], "remaining-performance-obligation", 2016, "FY");

        history.Should().Contain("12,000,000,000").And.NotContain("10,000,000,000");
        comparison.Should().Contain("12,000,000,000").And.NotContain("10,000,000,000");
    }

    // The report that restates the equity states it in euros too, and its other figures in dollars: the company compares
    // in dollars, from the sheet that balances, whoever it is compared with.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Comparison_ASheetInTwoCurrencies_IsTheSameBesideAnyCompany(bool withPeer)
    {
        Balance(
            _concepts["StockholdersEquity"],
            73_000,
            "0001564590-18-019062",
            "2018-08-03",
            "EUR"
        );
        Balance(
            Concept("RetainedEarningsAccumulatedDeficit"),
            13_682,
            "0001564590-18-019062",
            "2018-08-03"
        );
        var peer = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "EURO",
            Name: "Euro Company",
            Cik: "1"
        );
        _db.Add(peer);
        foreach (var year in Enumerable.Range(2001, 16))
            _db.Add(
                Fact(
                    peer.Id,
                    _concepts["StockholdersEquity"],
                    year,
                    $"euro-{year}",
                    $"{year + 1}-03-01",
                    "EUR",
                    new DateOnly(year, 12, 31)
                )
            );
        await _db.SaveChangesAsync();
        FinancialConceptAliases.TryResolveReported("stockholders-equity", out var concepts);

        var compared = await new FinancialFactComparisonReader(
            new StatementFactRepository(_db),
            new FinancialConceptRepository(_db)
        ).Compare(
            concepts,
            withPeer ? [_issuer, peer] : [_issuer],
            2016,
            SecFiscalPeriod.FullYear,
            calendar: false
        );

        var fact = compared.BestByIssuer[_issuer.Id];
        (fact.Unit, fact.Value, fact.AccessionNumber)
            .Should()
            .Be(("USD", 71_997_000_000m, "0001564590-17-014900"));
        if (withPeer)
            compared.BestByIssuer[peer.Id].Unit.Should().Be("EUR");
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
    public async Task CurrentReaders_NewerWholeSheetBalances_UseItsInclusiveEquityForTheAlias()
    {
        const string ticker = "BSFIXTURE";
        const string earlier = "0000000001-17-000001";
        const string complete = "0000000001-17-000002";
        const string later = "0000000001-17-000003";
        const string totalTag =
            "StockholdersEquityIncludingPortionAttributableToNoncontrollingInterest";
        var issuer = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: "Balance Sheet Fixture",
            Cik: "1"
        );
        var total = Concept(totalTag);
        _db.Add(issuer);
        _db.AddRange(
            Fact(issuer.Id, _concepts["Assets"], 90, earlier, "2017-02-01"),
            Fact(issuer.Id, _concepts["Liabilities"], 70, earlier, "2017-02-01"),
            Fact(issuer.Id, _concepts["StockholdersEquity"], 20, earlier, "2017-02-01"),
            Fact(issuer.Id, total, 20, earlier, "2017-02-01"),
            Fact(issuer.Id, _concepts["Assets"], 100, complete, "2017-05-01"),
            Fact(issuer.Id, _concepts["Liabilities"], 50, complete, "2017-05-01"),
            Fact(issuer.Id, total, 50, complete, "2017-05-01"),
            Fact(issuer.Id, Concept("MinorityInterest"), 10, complete, "2017-05-01"),
            Fact(issuer.Id, total, 50, later, "2017-08-01")
        );
        await _db.SaveChangesAsync();

        using var _ = new AssertionScope();
        var comparison = new FinancialFactComparisonReader(
            new StatementFactRepository(_db),
            new FinancialConceptRepository(_db)
        );
        (string Alias, decimal Value)[] lines =
        [
            ("total-assets", 100_000_000m),
            ("total-liabilities", 50_000_000m),
            ("stockholders-equity", 50_000_000m),
        ];
        foreach (var (alias, value) in lines)
        {
            FinancialConceptAliases.TryResolveReported(alias, out var concepts);
            var result = await comparison.Compare(
                concepts,
                [issuer],
                2016,
                SecFiscalPeriod.FullYear,
                calendar: false
            );
            var fact = result.BestByIssuer.Should().ContainKey(issuer.Id).WhoseValue;
            (fact.Value, fact.AccessionNumber).Should().Be((value, complete));
            if (alias == "stockholders-equity")
                fact.FinancialConceptId.Should().Be(total.Id);
        }

        var owners = await comparison.Compare(
            [new(FactTaxonomy.UsGaap, "StockholdersEquity")],
            [issuer],
            2016,
            SecFiscalPeriod.FullYear,
            calendar: false
        );
        var ownerFact = owners.BestByIssuer.Should().ContainKey(issuer.Id).WhoseValue;
        (ownerFact.Value, ownerFact.AccessionNumber).Should().Be((20_000_000m, earlier));

        var current = await Statements().GetFinancialStatement(ticker, "balance", 2016, "FY");
        var dated = await Statements()
            .GetFinancialStatement(ticker, "balance", 2016, "FY", "2017-08-01");
        var history = await Facts().GetFinancialFact(ticker, "stockholders-equity");
        var byForm = await Facts().GetFinancialFact(ticker, "stockholders-equity", form: "10-K");

        current
            .Should()
            .Contain("100,000,000")
            .And.Contain("50,000,000")
            .And.NotContain("20,000,000");
        history.Should().Contain("50,000,000").And.Contain(complete);
        dated.Should().Contain("20,000,000");
        byForm.Should().Contain("20,000,000").And.Contain(earlier);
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

    private void Balance(
        FinancialConcept concept,
        decimal millions,
        string accession,
        string filed,
        string unit = "USD"
    ) => _db.Add(Fact(_issuer.Id, concept, millions, accession, filed, unit));

    private static FinancialFact Fact(
        Guid issuer,
        FinancialConcept concept,
        decimal millions,
        string accession,
        string filed,
        string unit = "USD",
        DateOnly? date = null
    ) =>
        new()
        {
            EquityIssuerId = issuer,
            FinancialConcept = concept,
            Unit = unit,
            PeriodType = FactPeriodType.Instant,
            PeriodStart = date ?? YearEnd,
            PeriodEnd = date ?? YearEnd,
            FiscalYear = (date ?? YearEnd).Year,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Value = millions * 1_000_000m,
            Form = DocumentType.TenK,
            FiledDate = DateOnly.Parse(filed),
            AccessionNumber = accession,
        };

    private static FinancialConcept Concept(string tag) =>
        new()
        {
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = tag,
            Label = tag,
        };

    private static ReportedStatementRow Row(string concept, decimal value) =>
        new()
        {
            Taxonomy = "us-gaap",
            Concept = concept,
            Label = concept,
            Values = [value],
        };

    private FinancialStatementTools Statements() =>
        new(
            new StatementFactRepository(_db),
            new FinancialConceptRepository(_db),
            new EquityIssuerRepository(_db),
            new StockSplitRepository(_db),
            null,
            NullLogger<FinancialStatementTools>.Instance,
            reportedStatementRepository: new ReportedFinancialStatementRepository(_db)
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
                new ReportedStatementsTestModuleConfiguration(),
            }
        );
        db.Database.EnsureCreated();
        return db;
    }
}

using System.Data.Common;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Congress.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Finra.Repositories;
using Equibles.Holdings.Repositories;
using Equibles.InsiderTrading.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Repositories;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using Equibles.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// Every reader's answer, over stored facts, for a bank's revenue tag that may not be its total. The refused sum's lines
/// are Washington Federal's. It tagged no revenue, so the revenue figures are made up.
/// </summary>
[Collection(ParadeDbCollection.Name)]
[Trait("Category", "Postgres")]
public class BankRevenueTagReadersPostgresTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string Refused =
        "0001200836-11-000020 10-K 2011-11-18 2009-10-01 2010-09-30 2010 FY "
        + "NII=663560 NONII=120430 IE=269101 AFTER=214550 PROV2=179909";

    private readonly CommandLog _commands = new();
    private EquiblesFinancialDbContext _reads;

    private EquiblesFinancialDbContext Reads =>
        _reads ??= Fixture.CreateDbContext(options => options.AddInterceptors(_commands));

    public override async Task DisposeAsync()
    {
        if (_reads != null)
            await _reads.DisposeAsync();
        await base.DisposeAsync();
    }

    [Theory]
    [InlineData(50000, null)]
    [InlineData(334980, null)]
    [InlineData(600000, null)]
    [InlineData(514889, "$514,889,000")]
    [InlineData(783990, "$783,990,000")]
    public async Task Readers_ATagBesideARefusedSum_ShowOnlyAProvenWhole(int tagged, string shown)
    {
        var bank = Seed("BANK", $"{Refused} REV={tagged}");
        await Save();

        var history = await Facts().GetFinancialFact("BANK", "revenue");
        var compared = await Facts().CompareFinancialFact(["BANK"], "revenue", 2010, "FY");
        var statement = await Statements().GetFinancialStatement("BANK", "income", 2010, "FY");
        var tab = await Tab()
            .LoadFinancialsTab(
                bank,
                FinancialStatementType.IncomeStatement,
                2010,
                SecFiscalPeriod.FullYear
            );
        var line = tab.Lines.SingleOrDefault(row => row.Label == "Revenue");

        if (shown == null)
        {
            history.Should().NotContain("| 2010 | FY |");
            compared.Should().NotContain("| BANK |");
            statement.Should().NotContain("| Revenue |");
            (line?.HasValue ?? false).Should().BeFalse();
        }
        else
        {
            history.Should().Contain($"| 2010 | FY | {shown} |");
            compared.Should().Contain(shown);
            statement.Should().Contain($"| Revenue | {shown} |");
            line.Value.Should().Be(tagged * 1_000m);
        }
        // Nothing is rewritten: the stored tag stays what the filing says.
        (
            await Reads
                .Set<FinancialFact>()
                .Where(f => f.FinancialConcept.Tag == "Revenues")
                .Select(f => f.Value)
                .SingleAsync()
        )
            .Should()
            .Be(tagged * 1_000m);
    }

    // The quarter's own report refuses its sum, and only the next 10-K states a whole figure for it, under its own
    // year. A company whose reports place its years does not take that figure, as no filing but a quarterly report is on
    // 2012. The comparison reads the refused quarter off the history, so it has to read the years as the history does.
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "$136,000")]
    public async Task Readers_ARefusedQuarterFiledWholeUnderTheNextYear_FollowTheCompanysYears(
        bool yearsFromReports,
        string shown
    )
    {
        var bank = Seed(
            "BANK",
            """
            0000000001-13-000002 10-Q 2013-05-08 2012-10-01 2012-12-31 2012 Q4 NII=130 NONII=26 IE=20 AFTER=105 PROV2=5 REV=140
            0000000001-14-000001 10-K 2014-02-25 2012-10-01 2012-12-31 2013 FY NII=110 NONII=26 GROSS=130 IE=20 AFTER=105 PROV2=5 REV=136
            0000000001-14-000001 10-K 2014-02-25 2012-01-01 2012-12-31 2012 FY NII=380 NONII=90 GROSS=460 IE=80 REV=470
            0000000001-14-000001 10-K 2014-02-25 2013-01-01 2013-12-31 2013 FY NII=400 NONII=95 GROSS=480 IE=80 REV=495
            """
        );
        bank.FilingFiscalYearLabelOffset = yearsFromReports ? 0 : null;
        bank.FiscalYearsFromReports.Should().Be(yearsFromReports);
        await Save();

        var history = await Facts().GetFinancialFact("BANK", "revenue");
        var compared = await Facts().CompareFinancialFact(["BANK"], "revenue", 2012, "Q4");

        history.Should().Contain("| 2012 | FY | $470,000 |");
        if (shown == null)
        {
            history.Should().NotContain("| 2012 | Q4 |");
            compared
                .Should()
                .Contain("BANK (the filing does not confirm its tagged figure is total revenue)")
                .And.NotContain("| BANK |");
        }
        else
        {
            history.Should().Contain($"| 2012 | Q4 | {shown} |");
            compared.Should().Contain($"| BANK | BANK Bancorp | {shown} |");
        }
    }

    // A fee inside noninterest income gives way to the sum its own report proves.
    [Theory]
    [InlineData("FEE=40")]
    [InlineData("ESTATE=400")]
    public async Task Readers_AFeeInsideNoninterestIncome_ShowTheSumOfItsOwnReport(string tagged)
    {
        var bank = Seed(
            "BANK",
            "0000000001-22-000001 10-K 2022-02-25 2021-01-01 2021-12-31 2021 FY "
                + $"NII=1200 NONII=400 GROSS=1300 IE=100 AFTER=1150 PROV=50 COST=1000 PRETAX=550 {tagged}"
        );
        await Save();

        await ShouldAllShow(bank, 2021, 1_600_000m, "$1,600,000");
    }

    // The year's own report states two lines and no total. Its quarter tags one, which says nothing of the year.
    [Fact]
    public async Task Readers_AYearStatedOnlyAsTwoLines_ShowTheirSum()
    {
        var bank = Seed(
            "BANK",
            """
            0000000001-21-000001 10-Q 2021-05-05 2021-01-01 2021-03-31 2021 Q1 NII=300 NONII=100 IE=25 REV=425
            0000000001-22-000001 10-K 2022-02-25 2021-01-01 2021-12-31 2021 FY NII=1200 NONII=400 IE=100
            """
        );
        await Save();

        await ShouldAllShow(bank, 2021, 1_600_000m, "$1,600,000");
        (await Facts().GetFinancialFact("BANK", "revenue"))
            .Should()
            .Contain("| 2021 | Q1 | $425,000 |")
            .And.NotContain("| 2021 | Q4 |");
    }

    private async Task ShouldAllShow(EquityIssuer bank, int year, decimal amount, string shown)
    {
        (await Facts().GetFinancialFact("BANK", "revenue"))
            .Should()
            .Contain($"| {year} | FY | {shown} |");
        (await Facts().CompareFinancialFact(["BANK"], "revenue", year, "FY"))
            .Should()
            .Contain(shown);
        (await Statements().GetFinancialStatement("BANK", "income", year, "FY"))
            .Should()
            .Contain($"| Revenue | {shown} |");
        (
            await Tab()
                .LoadFinancialsTab(
                    bank,
                    FinancialStatementType.IncomeStatement,
                    year,
                    SecFiscalPeriod.FullYear
                )
        )
            .Lines.Single(row => row.Label == "Revenue")
            .Value.Should()
            .Be(amount);
    }

    // The check loads evidence for a figure the bank's own two lines do not explain, never for one they do.
    [Fact]
    public async Task Compare_ABankWhoseTagIsItsOwnSum_CostsWhatAnyCompanyDoes()
    {
        Seed("PLAIN", "0000000001-11-000001 10-K 2011-02-18 2010-01-01 2010-12-31 2010 FY REV=500");
        Seed(
            "SOUND",
            "0000000002-11-000001 10-K 2011-02-18 2010-01-01 2010-12-31 2010 FY NII=400 NONII=100 IE=50 AFTER=390 PROV2=10 REV=500"
        );
        // The next report repeats the year, and the year's own lines already show its interest to be net.
        Seed(
            "REPEATED",
            """
            0000000004-11-000001 10-K 2011-02-18 2010-01-01 2010-12-31 2010 FY NII=400 NONII=100 IE=50 AFTER=390 PROV2=10 REV=500
            0000000004-12-000001 10-K 2012-02-18 2010-01-01 2010-12-31 2011 FY NII=400 NONII=100 IE=50 AFTER=390 PROV2=10 REV=500
            """
        );
        // The tag names net revenue, and the line after the provision shows the interest to be net.
        Seed(
            "NAMED",
            "0000000003-11-000001 10-K 2011-02-18 2010-01-01 2010-12-31 2010 FY NII=400 NONII=100 IE=50 AFTER=390 PROV2=10 NETREV=500"
        );
        Seed("BANK", $"{Refused} REV=600000");
        await Save();
        // The first read also loads what the reader keeps.
        await Compare("PLAIN");

        var company = await Compare("PLAIN");
        (await Compare("SOUND")).Should().Be(company);
        (await Compare("REPEATED")).Should().Be(company);
        (await Compare("NAMED")).Should().Be(company);
        (await Compare("BANK")).Should().BeGreaterThan(company);

        async Task<int> Compare(string ticker)
        {
            _commands.Count = 0;
            await Facts().CompareFinancialFact([ticker], "revenue", 2010, "FY");
            return _commands.Count;
        }
    }

    private EquityIssuer Seed(string ticker, string rows)
    {
        var issuer = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: $"{ticker} Bancorp"
        );
        DbContext.Add(issuer);
        foreach (var (tag, fact) in RecordedBankQuarters.Read(rows))
        {
            fact.EquityIssuerId = issuer.Id;
            fact.FinancialConcept = Concept(tag);
            DbContext.Add(fact);
        }
        return issuer;
    }

    private FinancialConcept Concept(string tag)
    {
        var concept = DbContext.Set<FinancialConcept>().Local.SingleOrDefault(c => c.Tag == tag);
        if (concept == null)
            DbContext.Add(
                concept = new()
                {
                    Taxonomy = FactTaxonomy.UsGaap,
                    Tag = tag,
                    Label = tag,
                }
            );
        return concept;
    }

    private async Task Save()
    {
        await DbContext.SaveChangesAsync();
        // Without statistics on a freshly filled table the readers' plans can run past the command timeout.
        await DbContext.Database.ExecuteSqlRawAsync("ANALYZE");
    }

    private FinancialFactsTools Facts() =>
        new(
            new StatementFactRepository(Reads),
            new FinancialConceptRepository(Reads),
            new EquityIssuerRepository(Reads),
            new StockSplitRepository(Reads),
            ErrorManager,
            NullLogger<FinancialFactsTools>()
        );

    private FinancialStatementTools Statements() =>
        new(
            new StatementFactRepository(Reads),
            new FinancialConceptRepository(Reads),
            new EquityIssuerRepository(Reads),
            new StockSplitRepository(Reads),
            ErrorManager,
            NullLogger<FinancialStatementTools>()
        );

    private StockTabService Tab() =>
        new(
            new InstitutionalHoldingRepository(Reads),
            new InstitutionalHolderRepository(Reads),
            new DailyShortVolumeRepository(Reads),
            new ShortInterestRepository(Reads),
            new FailToDeliverRepository(Reads),
            new DocumentRepository(Reads),
            new InsiderTransactionRepository(Reads),
            new Form144FilingRepository(Reads),
            new FormDFilingRepository(Reads),
            new NCenFilingRepository(Reads),
            new NportFilingRepository(Reads),
            new CongressionalTradeRepository(Reads),
            new EquityDailyStockPriceRepository(Reads),
            new StatementFactRepository(Reads),
            new FinancialConceptRepository(Reads),
            new EquityIssuerRepository(Reads)
        );

    private sealed class CommandLog : DbCommandInterceptor
    {
        public int Count { get; set; }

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

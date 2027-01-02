using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// A bank's revenue tag that holds its two lines after the loan loss provision. Every reader leaves it out before a basis
/// is chosen, and the period reads the standard total its filings prove, or none. The recorded columns are
/// <see cref="RecordedProvisionBanks"/>.
/// </summary>
public sealed class BankRevenueAfterProvisionTests : IDisposable
{
    // One quarter: 300 net and 100 noninterest, 280 after a provision of 20.
    private const string Bank =
        "0000000001-21-000001 10-Q 2021-05-05 2021-01-01 2021-03-31 2021 Q1 "
        + "NII=300 NONII=100 GROSS=350 IE=50 AFTER=280 PROV=20 REV=380";

    private const string Again =
        "\n0000000001-22-000001 10-Q 2022-05-05 2021-01-01 2021-03-31 2021 Q1 ";

    // The newest report totals on a basis nothing explains, so no other year of the bank tells the measure of this one.
    private const string Unexplained =
        "\n0000000001-26-000001 10-K 2026-03-05 2025-01-01 2025-12-31 2025 FY NII=1300 NONII=500 REV=2500";

    private readonly EquiblesFinancialDbContext _db = NewDb();

    public void Dispose() => _db.Dispose();

    // Provisions of both signs, a contract fee in the same reports, and a year its newest report restates. The fourth
    // quarter is the year's sum less three sums.
    [Fact]
    public async Task Cass_ReadsItsTwoLines()
    {
        await Seed(RecordedProvisionBanks.Cass);

        (await Series())
            .Should()
            .BeEquivalentTo([
                "2021 Q1 36520 2022-05-06",
                "2021 Q2 37798 2022-08-05",
                "2021 Q3 39009 2022-11-07",
                "2021 Q4 40690 2024-02-28 derived",
                "2021 FullYear 154017 2024-02-28",
                "2023 FullYear 176419 2026-03-06",
                "2025 FullYear 191098 2026-03-06",
            ]);
        (await Series(original: true))
            .Should()
            .BeEquivalentTo([
                "2021 Q1 36520 2021-05-06",
                "2021 Q2 37798 2021-08-05",
                "2021 Q3 39009 2021-11-05",
                "2021 FullYear 154017 2022-02-28",
                "2023 FullYear 196961 2024-02-28",
                "2025 FullYear 191098 2026-03-06",
            ]);
        await OnePeriodShouldShow(2023, "FY", "$176,419,000");
    }

    // The newest reports tag the net total, so the bank's own tags are its history. 2023 was first tagged after the
    // provision and is now tagged net.
    [Fact]
    public async Task UnitedCommunity_ItsNetTags_StandBesideTheSums()
    {
        await Seed(RecordedProvisionBanks.UnitedCommunity);

        (await Series())
            .Should()
            .BeEquivalentTo([
                "2009 FullYear 305449 2012-03-14",
                "2021 Q1 176769 2022-05-06",
                "2021 Q2 174217 2022-08-05",
                "2021 Q3 181134 2022-11-04",
                "2021 Q4 174732 2024-02-23 derived",
                "2021 FullYear 706852 2024-02-23",
                "2023 FullYear 893248 2026-02-17",
                "2025 FullYear 1063152 2026-02-17",
            ]);
        (await Series(original: true))
            .Should()
            .BeEquivalentTo([
                "2009 FullYear 305449 2012-03-14",
                "2021 Q1 176769 2021-05-07",
                "2021 Q2 174217 2021-08-06",
                "2021 Q3 181134 2021-11-05",
                "2021 FullYear 706852 2022-02-25",
                "2023 FullYear 893248 2024-02-23",
                "2025 FullYear 1063152 2026-02-17",
            ]);
        await OnePeriodShouldShow(2021, "FY", "$706,852,000");
        await OnePeriodShouldShow(2021, "Q2", "$174,217,000");
    }

    // The tag names net revenue. Asked for by that name it stays as filed.
    [Fact]
    public async Task Investar_TheLinesKeepTheDayTheyWereReported()
    {
        await Seed(RecordedProvisionBanks.Investar);

        (await Series())
            .Should()
            .BeEquivalentTo([
                "2019 FullYear 71034 2022-03-09",
                "2023 FullYear 81058 2026-03-16",
                "2024 FullYear 83958 2026-03-16",
                "2025 FullYear 90236 2026-03-16",
            ]);
        (await Series(original: true))
            .Should()
            .BeEquivalentTo([
                "2019 FullYear 71034 2020-03-13",
                "2023 FullYear 81058 2024-03-07",
                "2024 FullYear 83958 2025-03-12",
                "2025 FullYear 90236 2026-03-16",
            ]);
        (await Series(knownOn: new DateOnly(2025, 3, 11)))
            .Should()
            .BeEquivalentTo(["2019 FullYear 71034 2022-03-09", "2023 FullYear 81058 2024-03-07"]);
        await OnePeriodShouldShow(2023, "FY", "$81,058,000");
        (await Facts().GetFinancialFact("BANK", "total-net-revenue"))
            .Should()
            .Contain("$83,058,000")
            .And.Contain("$93,627,000");
    }

    // 2012 and 2013 have a total before interest expense in a later report, which goes before any sum. 2011 has the sum
    // its two newest reports state, never the one they replaced. No net quarter stands beside a year before interest. 2014
    // keeps the total its own report tags, where only a second tag holds the line after the provision.
    [Fact]
    public async Task Cit_ALaterTotalBeforeInterest_GoesBeforeTheSums()
    {
        await Seed(RecordedProvisionBanks.Cit);

        var current = await Series();
        current
            .Where(row => row.Contains("FullYear"))
            .Should()
            .BeEquivalentTo([
                "2011 FullYear 2054600 2014-02-28",
                "2012 FullYear 3909500 2015-02-20",
                "2013 FullYear 3533900 2016-03-07",
                "2014 FullYear 3624900 2015-02-20",
            ]);
        current.Should().NotContain(row => row.StartsWith("2012 Q1") || row.StartsWith("2012 Q2"));
        (await Series(original: true))
            .Should()
            .Contain([
                "2011 FullYear 2060700 2012-02-29",
                "2012 Q1 20600 2012-05-10",
                "2012 Q2 359600 2012-08-09",
                "2012 FullYear 1109400 2013-03-01",
                "2013 FullYear 2397200 2014-02-28",
                "2014 FullYear 3624900 2015-02-20",
            ]);
        await OnePeriodShouldShow(2011, "FY", "$2,054,600,000");
        await OnePeriodShouldShow(2012, "FY", "$3,909,500,000");
        // One period alone holds no year on another basis.
        await OnePeriodShouldShow(2012, "Q2", "$361,700,000");
    }

    // Its report for 2012 states a provision that misses the difference by a thousand and proves nothing; the next one
    // states none and proves the line. The report of 2018 states another net interest figure for 2015, so its tag stays,
    // and only the original reading has the sum. A quarter repeated without its net interest is the same line.
    [Fact]
    public async Task LendingClub_KeepsWhatItsReportsContradict()
    {
        await Seed(RecordedProvisionBanks.LendingClub);

        (await Series())
            .Should()
            .BeEquivalentTo([
                "2012 FullYear 16166 2013-04-01",
                "2013 FullYear 98035 2016-02-22",
                "2015 Q1 81237 2016-05-16",
                "2015 Q2 96918 2016-08-09",
                "2015 Q3 116236 2016-11-09",
                "2015 Q4 135518 2017-02-28",
                "2015 FullYear 429943 2018-02-22",
            ]);
        (await Series(original: true))
            .Should()
            .BeEquivalentTo([
                "2012 FullYear 15797 2012-06-29",
                "2013 FullYear 98035 2014-03-31",
                "2015 Q1 81237 2015-05-05",
                "2015 Q2 96918 2015-08-05",
                "2015 Q3 116236 2015-11-03",
                "2015 Q4 135518 2017-02-28",
                "2015 FullYear 429929 2016-02-22",
            ]);
        // Nothing settles which line the report of 2018 tags, so a comparison shows neither.
        (await Facts().CompareFinancialFact(["BANK"], "revenue", 2015, "FY"))
            .Should()
            .NotContain("$429,943,000");
    }

    // The year is a loss after the provision. The year less nine months gave 28.0 million for the fourth quarter.
    [Fact]
    public async Task WilmingtonTrust_ALossAfterTheProvision_IsNoRevenue()
    {
        await Seed(RecordedProvisionBanks.WilmingtonTrust);

        foreach (var original in new[] { false, true })
        {
            var rows = await Series(original);
            rows.Should()
                .Contain([
                    "2010 Q2 175700 2010-08-09",
                    "2010 Q3 170300 2010-11-08",
                    "2010 FullYear 673800 2011-03-01",
                ]);
            rows.Should().NotContain(row => row.Contains(" 28000 "));
        }
        await OnePeriodShouldShow(2010, "FY", "$673,800,000");
    }

    [Fact]
    public async Task FirstWestern_ReadsItsRevisedLines()
    {
        await Seed(RecordedProvisionBanks.FirstWestern);

        (await Series())
            .Should()
            .Contain([
                "2017 FullYear 55289 2019-03-21",
                "2018 FullYear 57797 2020-03-12",
                "2019 FullYear 64638 2021-03-12",
                "2020 FullYear 97282 2022-03-15",
                "2021 FullYear 96638 2023-03-15",
                "2022 FullYear 111616 2024-03-15",
            ]);
        (await Series(original: true)).Should().Contain("2021 FullYear 96659 2022-03-15");
    }

    // The tag leaves only where its own column proves the line exactly. What a column does not prove stays as filed.
    [Theory]
    [InlineData("as filed", "", "400")]
    [InlineData("a benefit", "AFTER=280 PROV=20 REV=380|AFTER=320 PROV=-20 REV=420", "400")]
    [InlineData("no provision stated", " PROV=20|", "400")]
    [InlineData("one of two provisions", "PROV=20|PROV=20 PROV2=25", "400")]
    [InlineData("another provision", "PROV=20|PROV=21", "380")]
    [InlineData("a provision of zero", "AFTER=280 PROV=20 REV=380|AFTER=300 PROV=0 REV=400", "400")]
    [InlineData("no line after it", " AFTER=280|", "380")]
    [InlineData("no net interest", "NII=300 |", "380")]
    [InlineData("no noninterest income", "NONII=100 |", "380")]
    [InlineData("two amounts of a line", "NONII=100|NONII=100 NONII=90", "380")]
    [InlineData("a thousand off", "REV=380|REV=381", "381")]
    // The benefit equals the interest expense, so the tag can be the total before it.
    [InlineData("before interest", "AFTER=280 PROV=20 REV=380|AFTER=350 PROV=-50 REV=450", "450")]
    [InlineData("a fee above noninterest income", "REV=380|REV=380 FEE=150", "400")]
    [InlineData("the standard total under another tag", "REV=380|REV=380 NETREV=400", "400")]
    public async Task ATagAfterTheProvision_LeavesOnlyByExactProof(
        string lines,
        string change,
        string shown
    )
    {
        await Seed(Changed(Bank, change) + Unexplained);

        foreach (var original in new[] { false, true })
            (await Series(original))
                .Should()
                .BeEquivalentTo(
                    [$"2021 Q1 {shown} 2021-05-05", "2025 FullYear 2500 2026-03-05"],
                    lines
                );
    }

    [Fact]
    public async Task LinesOfAnotherDocument_ProveNothing()
    {
        await Seed(
            Bank + Unexplained,
            facts => facts.ForEach(f => f.Fact.DocumentId = Guid.NewGuid())
        );

        (await Series()).Should().Contain("2021 Q1 380 2021-05-05");
    }

    // A later report changes the reading of today and never that of the first day.
    [Theory]
    // The same tag and amount again, with nothing against it.
    [InlineData("REV=380", "400 2021-05-05")]
    [InlineData("REV=380 NONII=100 AFTER=280", "400 2021-05-05")]
    // A net interest figure the proof does not have.
    [InlineData("REV=380 NII=280", "380 2022-05-05")]
    // Another tag, or another amount.
    [InlineData("NETREV=380", "380 2022-05-05")]
    [InlineData("REV=390", "390 2022-05-05")]
    // The lines restated: the sum follows them, and one restated alone leaves none.
    [InlineData("REV=370 NII=290 NONII=100 AFTER=270", "390 2022-05-05")]
    [InlineData("REV=380 NII=300 NONII=100 AFTER=280", "400 2022-05-05")]
    [InlineData("NONII=43", null)]
    // A total before interest expense.
    [InlineData("REV=450 NII=300 NONII=100 IE=50", "450 2022-05-05")]
    public async Task ALaterReport_ChangesOnlyWhatItStates(string later, string shown)
    {
        await Seed(Bank + Again + later + Unexplained);

        (await Series())
            .Should()
            .BeEquivalentTo([
                .. shown == null ? Array.Empty<string>() : [$"2021 Q1 {shown}"],
                "2025 FullYear 2500 2026-03-05",
            ]);
        (await Series(original: true)).Should().Contain("2021 Q1 400 2021-05-05");
    }

    [Fact]
    public async Task Comparison_KeepsTheSameAmountUnderADifferentTag()
    {
        await Seed(Bank + Again + "NETREV=380" + Unexplained);

        (await Series()).Should().Contain("2021 Q1 380 2022-05-05");
        (await Facts().CompareFinancialFact(["BANK"], "revenue", 2021, "Q1"))
            .Should()
            .Contain("$380,000");
    }

    [Fact]
    public async Task Comparison_WithholdsASumAcrossDifferentDocuments()
    {
        await Seed(
            Bank + Again + "NII=310 NONII=100" + Unexplained,
            facts =>
            {
                foreach (var (_, fact) in facts.Where(f => f.Fact.FiledDate.Year == 2022))
                    fact.DocumentId = Guid.NewGuid();
            }
        );

        (await Series()).Should().Equal("2025 FullYear 2500 2026-03-05");
        (await Facts().CompareFinancialFact(["BANK"], "revenue", 2021, "Q1"))
            .Should()
            .Contain("the filing does not confirm its tagged figure is total revenue");
    }

    [Fact]
    public async Task OriginalReading_KeepsTheOriginalBasisBeforeASameDayAmendment()
    {
        const string amendment =
            "\n0000000001-21-000002 10-Q/A 2021-05-05 2021-01-01 2021-03-31 2021 Q1 "
            + "NII=300 NONII=100 IE=50 REV=450";
        await Seed(Bank + amendment + Unexplained);

        (await Series()).Should().Contain("2021 Q1 450 2021-05-05");
        (await Series(original: true)).Should().Contain("2021 Q1 400 2021-05-05");
    }

    // Only the later report proves what the first one tagged, so a reading of the first day keeps the tag.
    [Fact]
    public async Task AProof_IsNotKnownBeforeItsReport()
    {
        await Seed(
            "0000000001-21-000001 10-Q 2021-05-05 2021-01-01 2021-03-31 2021 Q1 REV=380"
                + Again
                + "NII=300 NONII=100 AFTER=280 PROV=20 REV=380"
                + Unexplained
        );

        (await Series()).Should().Contain("2021 Q1 400 2022-05-05");
        (await Series(original: true)).Should().Contain("2021 Q1 380 2021-05-05");
        (await Series(knownOn: new DateOnly(2022, 5, 4))).Should().Equal("2021 Q1 380 2021-05-05");
    }

    // The report for 2022 stamps its 2021 column with its own year, which takes the place of no year left out.
    [Fact]
    public async Task AnEarlierYear_DoesNotTakeTheEmptyPlace()
    {
        await Seed(
            """
            0000000001-23-000001 10-K 2023-03-05 2022-01-01 2022-12-31 2022 FY NII=1331 NONII=512 AFTER=1231 REV=1743
            0000000001-23-000001 10-K 2023-03-05 2021-01-01 2021-12-31 2022 FY NII=1217 NONII=423 REV=1640
            0000000001-24-000001 10-K 2024-03-05 2022-01-01 2022-12-31 2023 FY NII=1294
            """ + Unexplained
        );

        (await Series()).Should().Equal("2025 FullYear 2500 2026-03-05");
        (await Facts().GetFinancialFact("BANK", "revenue"))
            .Should()
            .Contain("No revenue is shown for FY2022");
    }

    private static string Changed(string rows, string change) =>
        change.Split('|') is [var from, var to] ? rows.Replace(from, to) : rows;

    // The comparison and the statement read the period alone.
    private async Task OnePeriodShouldShow(int year, string period, string amount)
    {
        (await Facts().CompareFinancialFact(["BANK"], "revenue", year, period))
            .Should()
            .Contain(amount);
        (await Statements().GetFinancialStatement("BANK", "income", year, period))
            .Should()
            .Contain($"| Revenue | {amount} |");
    }

    // Every row of the series: its label, amount in thousands and filing day.
    private async Task<List<string>> Series(bool original = false, DateOnly? knownOn = null)
    {
        FinancialFactRepository facts = new(_db);
        if (knownOn is { } day)
            facts = facts.KnownOn(day);
        var concepts = new FinancialConceptRepository(_db);
        var issuer = await _db.Set<EquityIssuer>().SingleAsync();
        FinancialConceptAliases.TryResolve(BankTopLine.RevenueAlias, out var refs);
        var rows = await BankRevenueSeries.Read(
            facts,
            await BankTopLineFacts.Load(facts, concepts, issuer.Id),
            await concepts.Resolve(
                refs.Select(r => r.Taxonomy).Distinct().ToList(),
                refs.Select(r => r.Tag).Distinct().ToList()
            ),
            ComparableRevenueTotals.None,
            issuer.Id,
            firstFiled: null,
            yearsFromReports: issuer.FiscalYearsFromReports,
            asOriginallyReported: original
        );
        return rows.ConvertAll(row =>
            $"{row.FiscalYear} {row.FiscalPeriod} {row.Value / 1_000m:0} {row.FiledDate:yyyy-MM-dd}"
            + (StatementQuarterDerivation.IsDerived(row) ? " derived" : "")
        );
    }

    private async Task Seed(
        string rows,
        Action<List<(string Tag, FinancialFact Fact)>> change = null
    )
    {
        var issuer = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "BANK",
            Name: "Bank Bancorp",
            Cik: "0000936528"
        );
        _db.Add(issuer);
        var recorded = RecordedBankQuarters.Read(rows);
        change?.Invoke(recorded);
        foreach (var line in recorded.GroupBy(f => f.Tag))
        {
            var concept = new FinancialConcept
            {
                Id = Guid.NewGuid(),
                Taxonomy = FactTaxonomy.UsGaap,
                Tag = line.Key,
                Label = line.Key,
            };
            _db.Add(concept);
            foreach (var (_, fact) in line)
            {
                fact.EquityIssuerId = issuer.Id;
                fact.FinancialConceptId = concept.Id;
                _db.Add(fact);
            }
        }
        await _db.SaveChangesAsync();
    }

    private FinancialFactsTools Facts() =>
        new(
            new StatementFactRepository(_db),
            new FinancialConceptRepository(_db),
            new EquityIssuerRepository(_db),
            new StockSplitRepository(_db),
            null,
            NullLogger<FinancialFactsTools>.Instance
        );

    private FinancialStatementTools Statements() =>
        new(
            new StatementFactRepository(_db),
            new FinancialConceptRepository(_db),
            new EquityIssuerRepository(_db),
            new StockSplitRepository(_db),
            null,
            NullLogger<FinancialStatementTools>.Instance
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

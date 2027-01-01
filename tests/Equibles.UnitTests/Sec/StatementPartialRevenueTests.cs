using System.Globalization;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Mcp;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.NotedFigures;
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
/// The revenue line of a fourth quarter where the preferred measure's year was restated without its quarters and
/// another tag of the line still gives one. The figures are as companies filed them, in thousands.
/// </summary>
public sealed class StatementPartialRevenueTests : IDisposable
{
    private const string Contract = "RevenueFromContractWithCustomerExcludingAssessedTax";
    private const string NetRevenue = "RevenuesNetOfInterestExpense";

    // A total beside the fees within it. The total's year is restated two reports later.
    private const string TotalAndItsFees = """
        Revenues 2021-01-01 2021-03-31 15562000 2021-05-06
        Revenues 2021-04-01 2021-06-30 18524000 2021-08-06
        Revenues 2021-07-01 2021-09-30 16905000 2021-11-09
        Revenues 2021-01-01 2021-12-31 71080000 2022-02-18
        Revenues 2021-01-01 2021-12-31 71080000 2023-02-23
        Revenues 2021-01-01 2021-12-31 68696000 2024-02-16
        RevenueFromContractWithCustomerExcludingAssessedTax 2021-01-01 2021-03-31 515000 2021-05-06
        RevenueFromContractWithCustomerExcludingAssessedTax 2021-04-01 2021-06-30 514000 2021-08-06
        RevenueFromContractWithCustomerExcludingAssessedTax 2021-07-01 2021-09-30 516000 2021-11-09
        RevenueFromContractWithCustomerExcludingAssessedTax 2021-01-01 2021-12-31 2074000 2022-02-18
        """;

    // A bank that tags no total: its revenue is the sum of two parts, one of them restated.
    // The second tag is a non-fee tag so plain main shows its remainder unless the partial-revenue rule blocks it.
    private const string BankAndItsOtherTag = """
        InterestIncomeExpenseNet 2022-01-01 2022-03-31 24298 2022-05-05
        InterestIncomeExpenseNet 2022-04-01 2022-06-30 26519 2022-08-03
        InterestIncomeExpenseNet 2022-07-01 2022-09-30 29910 2022-11-04
        InterestIncomeExpenseNet 2022-01-01 2022-12-31 113681 2023-03-14
        InterestIncomeExpenseNet 2022-01-01 2022-12-31 113681 2025-03-11
        NoninterestIncome 2022-01-01 2022-03-31 9309 2022-05-05
        NoninterestIncome 2022-04-01 2022-06-30 8961 2022-08-03
        NoninterestIncome 2022-07-01 2022-09-30 8823 2022-11-04
        NoninterestIncome 2022-01-01 2022-12-31 35321 2023-03-14
        NoninterestIncome 2022-01-01 2022-12-31 34647 2025-03-11
        RevenuesNetOfInterestExpense 2022-01-01 2022-03-31 7370 2022-05-05
        RevenuesNetOfInterestExpense 2022-04-01 2022-06-30 7485 2022-08-03
        RevenuesNetOfInterestExpense 2022-07-01 2022-09-30 7384 2022-11-04
        RevenuesNetOfInterestExpense 2022-01-01 2022-12-31 29364 2023-03-14
        """;

    // A report of the next year moves the net interest income of one quarter and states nothing else of it.
    private const string MovedSecondQuarter =
        "\nInterestIncomeExpenseNet 2022-04-01 2022-06-30 27519 2023-05-05";

    // The other tag's year is near the total's first version and far from the shown one, and equals neither.
    private const string TotalOfTwoVersions = """
        Revenues 2023-01-01 2023-03-31 986000 2023-05-04
        Revenues 2023-04-01 2023-06-30 957000 2023-08-04
        Revenues 2023-07-01 2023-09-30 963000 2023-11-03
        Revenues 2023-01-01 2023-12-31 3906000 2024-02-16
        Revenues 2023-01-01 2023-12-31 100469 2026-02-20
        RevenueFromContractWithCustomerExcludingAssessedTax 2023-01-01 2023-03-31 961000 2023-05-04
        RevenueFromContractWithCustomerExcludingAssessedTax 2023-04-01 2023-06-30 932000 2023-08-04
        RevenueFromContractWithCustomerExcludingAssessedTax 2023-07-01 2023-09-30 938000 2023-11-03
        RevenueFromContractWithCustomerExcludingAssessedTax 2023-01-01 2023-12-31 3805000 2024-02-16
        """;

    // Recorded FY2025 filings (0001784535-26-000008 and its 10-Qs): later 10-Qs restate Q2 and Q3 of Revenues,
    // withholding Revenues Q4 while contract revenue's 418.891M less 306.638M leaves a 112.253M remainder.
    private const string RecordedContractBesideRevenues = """
        Revenues 2025-01-01 2025-03-31 104745 2025-05-08
        Revenues 2025-01-01 2025-03-31 104745 2026-04-28
        Revenues 2025-01-01 2025-06-30 224040 2025-08-05
        Revenues 2025-01-01 2025-06-30 230822 2026-07-29
        Revenues 2025-04-01 2025-06-30 119295 2025-08-05
        Revenues 2025-04-01 2025-06-30 126077 2026-07-29
        Revenues 2025-01-01 2025-09-30 342122 2025-11-06
        Revenues 2025-01-01 2025-09-30 358110 2026-10-28
        Revenues 2025-07-01 2025-09-30 118082 2025-11-06
        Revenues 2025-07-01 2025-09-30 127288 2026-10-28
        Revenues 2025-01-01 2025-12-31 482414 2026-02-20
        RevenueFromContractWithCustomerExcludingAssessedTax 2025-01-01 2025-03-31 84546 2025-05-08
        RevenueFromContractWithCustomerExcludingAssessedTax 2025-01-01 2025-03-31 84546 2026-04-28
        RevenueFromContractWithCustomerExcludingAssessedTax 2025-01-01 2025-06-30 191564 2025-08-05
        RevenueFromContractWithCustomerExcludingAssessedTax 2025-01-01 2025-06-30 191564 2026-07-29
        RevenueFromContractWithCustomerExcludingAssessedTax 2025-04-01 2025-06-30 107018 2025-08-05
        RevenueFromContractWithCustomerExcludingAssessedTax 2025-04-01 2025-06-30 107018 2026-07-29
        RevenueFromContractWithCustomerExcludingAssessedTax 2025-01-01 2025-09-30 306638 2025-11-06
        RevenueFromContractWithCustomerExcludingAssessedTax 2025-01-01 2025-09-30 306638 2026-10-28
        RevenueFromContractWithCustomerExcludingAssessedTax 2025-07-01 2025-09-30 115074 2025-11-06
        RevenueFromContractWithCustomerExcludingAssessedTax 2025-07-01 2025-09-30 115074 2026-10-28
        RevenueFromContractWithCustomerExcludingAssessedTax 2025-01-01 2025-12-31 418891 2026-02-20
        """;

    // Two tags restate the year alike, and one of them its quarters too.
    private const string RestatedAlike = """
        RevenueFromContractWithCustomerExcludingAssessedTax 2020-07-01 2020-09-30 175877 2020-11-09
        RevenueFromContractWithCustomerExcludingAssessedTax 2020-10-01 2020-12-31 218805 2021-02-09
        RevenueFromContractWithCustomerExcludingAssessedTax 2021-01-01 2021-03-31 236532 2021-05-10
        RevenueFromContractWithCustomerExcludingAssessedTax 2020-07-01 2021-06-30 889124 2021-09-20
        RevenueFromContractWithCustomerExcludingAssessedTax 2020-07-01 2021-06-30 899812 2023-02-27
        RevenueFromContractWithCustomerIncludingAssessedTax 2020-07-01 2020-09-30 175877 2020-11-09
        RevenueFromContractWithCustomerIncludingAssessedTax 2020-10-01 2020-12-31 218805 2021-02-09
        RevenueFromContractWithCustomerIncludingAssessedTax 2021-01-01 2021-03-31 236532 2021-05-10
        RevenueFromContractWithCustomerIncludingAssessedTax 2020-07-01 2021-06-30 889124 2021-09-20
        RevenueFromContractWithCustomerIncludingAssessedTax 2020-07-01 2020-09-30 174454 2023-02-27
        RevenueFromContractWithCustomerIncludingAssessedTax 2020-10-01 2020-12-31 219660 2023-02-27
        RevenueFromContractWithCustomerIncludingAssessedTax 2021-01-01 2021-03-31 244090 2023-02-27
        RevenueFromContractWithCustomerIncludingAssessedTax 2020-07-01 2021-06-30 899812 2023-02-27
        """;

    // The other tag states the total's year at a version between the first and the shown one.
    private const string AgreesWithAnEarlierVersion = """
        Revenues 2020-01-01 2020-03-31 6240 2020-04-28
        Revenues 2020-04-01 2020-06-30 5748 2020-08-04
        Revenues 2020-07-01 2020-09-30 7597 2020-11-05
        Revenues 2020-01-01 2020-12-31 21802 2021-03-01
        Revenues 2020-01-01 2020-12-31 21800 2022-02-28
        Revenues 2020-01-01 2020-12-31 25900 2023-02-23
        RevenueFromContractWithCustomerExcludingAssessedTax 2020-01-01 2020-03-31 6200 2020-04-28
        RevenueFromContractWithCustomerExcludingAssessedTax 2020-01-01 2020-06-30 12000 2020-08-04
        RevenueFromContractWithCustomerExcludingAssessedTax 2020-01-01 2020-09-30 19500 2020-11-05
        RevenueFromContractWithCustomerExcludingAssessedTax 2020-01-01 2020-12-31 21800 2021-03-01
        """;

    private readonly EquiblesFinancialDbContext _db = NewDb();
    private DateOnly _yearEnd;
    private readonly EquityIssuer _issuer = EquityIssuerSeed.Create(
        Id: Guid.NewGuid(),
        Ticker: "PART",
        Name: "Part Company",
        Cik: "PART"
    );

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData(TotalAndItsFees)]
    [InlineData(BankAndItsOtherTag)]
    [InlineData(TotalOfTwoVersions)]
    public async Task RevenueLine_TheSameFilingStatesAHigherTotalAndNoVersionAgrees_IsEmpty(
        string filed
    )
    {
        await Seed(filed);

        (await RevenueLine()).Should().BeNull();
    }

    // Recorded tag-only case: 418.891M contract revenue less 306.638M nine months leaves 112.253M on main,
    // while the same 10-K states Revenues of 482.414M.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevenueLine_RecordedContractTagBesideHigherRevenues_IsEmpty(
        bool yearsFromReports
    )
    {
        await Seed(RecordedContractBesideRevenues);
        await PlaceYears(yearsFromReports);

        (await RevenueLine()).Should().BeNull();
    }

    // The answer names the missing line: its absence is not the company's silence. Without the higher total the contract
    // tag's remainder is the quarter's revenue, and nothing is left out.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Statement_ThePartLeavesTheLine_SaysThatRevenueIsLeftOut(bool higherTotal)
    {
        var filed = higherTotal
            ? RecordedContractBesideRevenues
            : string.Join(
                '\n',
                RecordedContractBesideRevenues.Split('\n').Where(row => row.StartsWith(Contract))
            );
        await Seed(filed + "\nNetIncomeLoss 2025-10-01 2025-12-31 5000 2026-02-20");

        var answer = await Tools(null).GetFinancialStatement("PART", "income", 2025, "Q4");

        answer.Should().Contain("| Net Income | $5,000,000 |");
        if (higherTotal)
            answer
                .Should()
                .Contain("Revenue is left out although the filing tags some")
                .And.NotContain("| Revenue |");
        else
            answer
                .Should()
                .Contain("| Revenue | $112,253,000 |")
                .And.NotContain("Revenue is left out");
    }

    // The total's smaller second version cannot turn a larger fallback into a part of revenue.
    [Fact]
    public async Task RevenueLine_TheOtherTagIsLargerThanEveryTotal_KeepsIt()
    {
        await Seed(TotalOfTwoVersions.Replace("3805000", "4005000"));

        (await RevenueLine()).Value.Should().Be(1_174_000_000m);
    }

    [Theory]
    [InlineData("different")]
    [InlineData("")]
    public async Task RevenueLine_TheHigherTotalIsNotInTheSameFiling_KeepsTheQuarter(
        string accession
    )
    {
        await Seed(TotalOfTwoVersions);
        foreach (var fact in _db.Set<FinancialFact>().Local.Where(f => f.Value == 3_805_000_000m))
            fact.AccessionNumber = accession;
        await _db.SaveChangesAsync();

        (await RevenueLine()).Value.Should().Be(974_000_000m);
    }

    // Same annual span, wrong comparison basis. A preferred year on its own cannot disqualify this quarter.
    [Theory]
    [InlineData("currency")]
    [InlineData("dimensions")]
    [InlineData("period")]
    [InlineData("label")]
    public async Task RevenueLine_NoComparableHigherTotal_KeepsTheQuarter(string difference)
    {
        await Seed(TotalOfTwoVersions);
        var preferred = _db.Set<FinancialFact>().Local.Single(f => f.Value == 3_906_000_000m);
        switch (difference)
        {
            case "currency":
                preferred.Unit = "CAD";
                break;
            case "dimensions":
                preferred.DimensionsKey = "segment";
                break;
            case "period":
                preferred.PeriodStart = preferred.PeriodStart.AddDays(-1);
                break;
            case "label":
                preferred.FiscalYear--;
                break;
        }
        await _db.SaveChangesAsync();

        (await RevenueLine()).Value.Should().Be(974_000_000m);
    }

    // Only the earlier report states a larger total. It must state the very year the quarter used.
    [Theory]
    [InlineData(3805000, true)]
    [InlineData(3804999, false)]
    public async Task RevenueLine_AnEarlierFilingAlsoStatesTheFallback_ChecksItsValue(
        int earlier,
        bool hidden
    )
    {
        await Seed(
            TotalOfTwoVersions.Replace("3805000", earlier.ToString(CultureInfo.InvariantCulture))
                + $"\n{Contract} 2023-01-01 2023-12-31 3805000 2026-02-20"
        );

        var line = await RevenueLine();
        (line?.Value).Should().Be(hidden ? null : 974_000_000m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevenueLine_RestampedSumOnlyBlocksWhileThePartsStillAddUp(bool changed)
    {
        await Seed(BankAndItsOtherTag);
        var facts = _db.Set<FinancialFact>().Local.ToList();
        var year = facts
            .Where(f => f.FiscalPeriod == SecFiscalPeriod.FullYear && f.FiledDate.Year == 2023)
            .ToDictionary(f => f.FinancialConcept.Tag);
        var sum = BankTopLine
            .PickForPeriod(null, year["InterestIncomeExpenseNet"], year["NoninterestIncome"])
            .Restamped(2022, SecFiscalPeriod.FullYear);
        if (changed)
            sum.Value += 1_000m;
        var other = facts.FindAll(f => f.FinancialConcept.Tag == NetRevenue);
        var partial = new Dictionary<Guid, (string Annual, string Interim)?>();
        var id = year[NetRevenue].FinancialConceptId;
        StatementFourthQuarter.Append(
            other,
            other,
            [],
            FinancialStatementConcepts.For(FinancialStatementType.IncomeStatement),
            new Dictionary<(FactTaxonomy, string), Guid>
            {
                [(FactTaxonomy.UsGaap, NetRevenue)] = id,
            },
            null,
            2022,
            withheldBankYears: [sum],
            partialRevenue: partial
        );

        partial.ContainsKey(id).Should().Be(!changed);
    }

    // Keep-side control for LargerBankPart on a non-fee tag that plain main shows.
    [Theory]
    [InlineData(113681, false)]
    [InlineData(120000, false)]
    [InlineData(113680, true)]
    public async Task RevenueLine_BankSumExceedsNonFeeTag_RequiresALargerFiledPart(
        int fallback,
        bool hidden
    )
    {
        await Seed(
            BankAndItsOtherTag.Replace("29364", fallback.ToString(CultureInfo.InvariantCulture))
        );

        var line = await RevenueLine();
        (line?.Value).Should().Be(hidden ? null : (fallback - 22_239) * 1_000m);
    }

    [Theory]
    [InlineData(RestatedAlike, 261_608)]
    [InlineData(AgreesWithAnEarlierVersion, 2_300)]
    public async Task RevenueLine_AnotherTagStatesTheWithheldYearAtOneOfItsVersions_KeepsItsQuarter(
        string filed,
        int thousands
    )
    {
        await Seed(filed);

        (await RevenueLine()).Value.Should().Be(thousands * 1_000m);
    }

    // A second tag that is withheld too is no measure of the line, so the tag after it is still judged against the total.
    [Fact]
    public async Task RevenueLine_ASecondWithheldTagIsAPartToo_IsStillEmpty()
    {
        await Seed(
            TotalAndItsFees
                + $"\n{Contract} 2021-01-01 2021-12-31 1900000 2024-02-16\n"
                + SalesOf(TotalAndItsFees)
        );

        (await RevenueLine()).Should().BeNull();
    }

    // Keep-side control for WithheldYears on a non-fee tag that plain main shows:
    // nothing is withheld where the bank's sum lacks a quarter of the year.
    [Fact]
    public async Task RevenueLine_TheBankSumLacksAQuarter_KeepsNonFeeTagsQuarter()
    {
        await Seed(
            string.Join(
                '\n',
                BankAndItsOtherTag
                    .Split('\n')
                    .Where(row => !row.StartsWith("NoninterestIncome 2022-07-01"))
            )
        );

        (await RevenueLine()).Value.Should().Be(7_125_000m);
    }

    // Every report states the year's zero beside two parts that add up to billions. A later one moves one part of two
    // quarters, so their sums are contradicted: that says nothing for the zero.
    [Fact]
    public async Task RevenueLine_AZeroTagBesideABankSumWithContradictedQuarters_IsEmpty()
    {
        await SeedRecorded(RecordedBankQuarters.SantanderHoldings);

        (await RevenueLine()).Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevenueLine_AZeroTagBesideContradictedQuartersOptedIn_IsEmpty(
        bool withoutRelease
    )
    {
        await SeedRecorded(RecordedBankQuarters.SantanderHoldings);

        (await RevenueLine(new AsFirstFiledRevenueQuarterOptIn(withoutRelease))).Should().BeNull();
    }

    // The bank's own fourth quarter shows until a later report moves one part of the second, and a smaller non-fee tag
    // does not take its place.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevenueLine_OnlyAContradictedQuarterTakesTheBanksFourth_IsEmpty(
        bool contradicted
    )
    {
        var filed = Without(BankAndItsOtherTag, "2025-03-11");
        await Seed(contradicted ? filed + MovedSecondQuarter : filed);

        var line = await RevenueLine();
        (line?.Value).Should().Be(contradicted ? null : 41_182_000m);
    }

    // Keep-side control for WithheldYears on a split quarter with a non-fee tag: before the later report proves the
    // second quarter, the year lacks that quarter so the non-fee tag's fourth stays; after it, the bank's fourth shows.
    [Theory]
    [InlineData("2013-03-12", 1_200)]
    [InlineData("2013-03-13", 17_217)]
    public async Task RevenueLine_AQuarterTwoReportsProve_CountsAsShownFromTheLaterOne(
        string asOf,
        int thousands
    )
    {
        await SeedRecorded(
            """
            0000000001-11-000010 10-Q 2011-05-09 2011-01-01 2011-03-31 2011 Q1 NII=13500 NONII=3500 REV=1000
            0000000001-11-000001 10-Q 2011-08-08 2011-04-01 2011-06-30 2011 Q2 REV=1000
            0000000001-11-000012 10-Q 2011-11-08 2011-07-01 2011-09-30 2011 Q3 NII=13900 NONII=3600 REV=1000
            0000000001-12-000001 10-K 2012-03-12 2011-01-01 2011-12-31 2011 FY NII=55000 NONII=14000 REV=4200

            """ + RecordedBankQuarters.SplitQuarter
        );

        (await CapturedLine("revenue", asOf: asOf)).Fact.Value.Should().Be(thousands * 1_000m);
    }

    // Keep-side controls for WithheldYears on a non-fee tag that plain main shows: a quarter's sum, shown or
    // contradicted, has to be the year's own quarter, by its dates, unit and length, not by its stamp alone.
    [Theory]
    [InlineData("own", true, true)]
    [InlineData("dates", true, false)]
    [InlineData("currency", true, false)]
    [InlineData("stub", true, false)]
    [InlineData("own", false, true)]
    [InlineData("dates", false, false)]
    [InlineData("currency", false, false)]
    [InlineData("stub", false, false)]
    public async Task RevenueLine_ABankSumCountsOnlyAsAQuarterOfItsYearForNonFeeTag(
        string difference,
        bool contradicted,
        bool hidden
    )
    {
        await Seed(contradicted ? BankAndItsOtherTag + MovedSecondQuarter : BankAndItsOtherTag);
        foreach (
            var part in _db.Set<FinancialFact>()
                .Local.Where(f =>
                    f.FiscalPeriod == SecFiscalPeriod.Q2 && f.FinancialConcept.Tag != NetRevenue
                )
        )
            switch (difference)
            {
                case "dates":
                    part.PeriodStart = part.PeriodStart.AddYears(-1);
                    part.PeriodEnd = part.PeriodEnd.AddYears(-1);
                    break;
                case "currency":
                    part.Unit = "CAD";
                    break;
                case "stub":
                    part.PeriodEnd = part.PeriodStart.AddDays(45);
                    break;
            }
        await _db.SaveChangesAsync();

        var line = await RevenueLine();
        (line?.Value).Should().Be(hidden ? null : 7_125_000m);
    }

    // Keep-side control for HasContradictedQuarter's BankParts check on a non-fee tag:
    // a refused gross-interest quarter has no parts and does not count as a contradicted sum.
    [Fact]
    public async Task RevenueLine_AQuartersNetInterestIsRefusedAsGross_KeepsNonFeeTagsQuarter()
    {
        await Seed(
            Without(BankAndItsOtherTag, "NoninterestIncome 2022-04-01")
                + """

                InterestExpense 2022-04-01 2022-06-30 2519 2022-08-03
                ProvisionForLoanAndLeaseLosses 2022-04-01 2022-06-30 1000 2022-08-03
                InterestIncomeExpenseAfterProvisionForLoanLoss 2022-04-01 2022-06-30 23000 2022-08-03
                """
        );

        (await RevenueLine()).Value.Should().Be(7_125_000m);
    }

    // The report that moves income between the two parts proves each quarter's sum, and the fourth with them.
    [Fact]
    public async Task RevenueLine_ALaterReportProvesTheSumsItMoves_ShowsTheBanksQuarter()
    {
        await SeedRecorded(RecordedBankQuarters.Zions);

        (await RevenueLine()).Value.Should().Be(560_212_000m);
    }

    // The tag is a part of revenue and the whole of the line that is named after it.
    [Fact]
    public async Task AnotherLine_NamesThePartAsItsOwn_KeepsItsQuarter()
    {
        await Seed(TotalAndItsFees.Replace(Contract, NetRevenue));

        (await RevenueLine()).Should().BeNull();
        (await Line("total-net-revenue")).Value.Should().Be(529_000_000m);
    }

    // A quarter a report states is no remainder of a year, so it stays whatever it measures.
    [Fact]
    public async Task RevenueLine_TheOtherTagsQuarterIsFiled_KeepsIt()
    {
        await Seed(TotalAndItsFees + $"\n{Contract} 2021-10-01 2021-12-31 529000 2022-02-18");

        var line = await CapturedLine("revenue");
        (line.Fact.Value, line.Basis).Should().Be((529_000_000m, "Reported"));
    }

    // The line is empty without the option, so with it the total's own quarter as first filed fills it once the
    // release states the same, and the partial tag never does.
    [Theory]
    [InlineData(TotalAndItsFees, 20_089.0, 71_080.0, 20_089_000)]
    [InlineData(BankAndItsOtherTag, 41.182, 149.002, 41_182)]
    [InlineData(TotalOfTwoVersions, 1_000.0, 3_906.0, 1_000_000)]
    [InlineData(TotalAndItsFees, null, null, null)]
    [InlineData(TotalAndItsFees, 529.0, 2_074.0, null)]
    public async Task RevenueLine_OptedIn_ShowsOnlyTheTotalTheReleaseConfirms(
        string filed,
        double? quarter,
        double? year,
        int? thousands
    )
    {
        await Seed(filed);
        _db.Add(
            new ReleaseStatedRevenue
            {
                EquityIssuerId = _issuer.Id,
                PeriodEnd = _yearEnd,
                Version = ReleaseStatedRevenue.CurrentVersion,
                TextsFingerprint = "one",
                Unit = "USD",
                Quarter = (decimal?)quarter,
                Year = (decimal?)year,
            }
        );
        await _db.SaveChangesAsync();

        var line = await RevenueLine(new AsFirstFiledRevenueQuarterOptIn());

        (line?.Value, line?.AsFirstFiled)
            .Should()
            .Be((thousands * 1_000m, thousands == null ? null : true));
    }

    // A filing can stamp its last quarter as the following year's first. The exact dates and
    // value corroborate a remainder, but a conflicting filing must still leave the line empty.
    [Theory]
    [InlineData("same", true)]
    [InlineData("changed", false)]
    [InlineData("start", false)]
    [InlineData("end", false)]
    [InlineData("currency", false)]
    [InlineData("dimensions", false)]
    [InlineData("form", false)]
    [InlineData("conflict", false)]
    [InlineData("higher", false)]
    public async Task RevenueLine_QuarterFiledUnderAnotherStamp_RequiresExactSupport(
        string evidence,
        bool keep
    )
    {
        var extra = evidence switch
        {
            "higher" => "\nRevenues 2021-10-01 2021-12-31 20089000 2023-02-23",
            "conflict" => $"\n{Contract} 2021-10-01 2021-12-31 529001 2023-02-23",
            _ => "",
        };
        await Seed(
            TotalAndItsFees + $"\n{Contract} 2021-10-01 2021-12-31 529000 2022-02-18" + extra
        );
        foreach (
            var fact in _db.Set<FinancialFact>()
                .Local.Where(f => f.FiscalPeriod == SecFiscalPeriod.Q4)
        )
        {
            fact.FiscalYear++;
            fact.FiscalPeriod = SecFiscalPeriod.Q1;
            switch (evidence)
            {
                case "changed":
                    fact.Value++;
                    break;
                case "start":
                    fact.PeriodStart = fact.PeriodStart.AddDays(1);
                    break;
                case "end":
                    fact.PeriodEnd = fact.PeriodEnd.AddDays(-1);
                    break;
                case "currency":
                    fact.Unit = "CAD";
                    break;
                case "dimensions":
                    fact.DimensionsKey = "segment";
                    break;
                case "form":
                    fact.Form = DocumentType.EightK;
                    break;
            }
        }
        await _db.SaveChangesAsync();

        var line = await CapturedLine("revenue");
        (line?.Fact.Value).Should().Be(keep ? 529_000_000m : null);
        if (keep)
            line.Basis.Should().Be("Derived quarter");
    }

    // Paired original reports with matching remainders (711 - 657 = 533 - 479 = 54) and no later
    // annual report dropping Revenues, so the tests isolate OriginalRemainders from redefinition.
    private const string MatchingRemainders = """
        Revenues 2021-01-01 2021-03-31 93 2021-05-14
        Revenues 2021-04-01 2021-06-30 422 2021-08-13
        Revenues 2021-07-01 2021-09-30 142 2021-11-10
        Revenues 2021-01-01 2021-09-30 657 2021-11-10
        Revenues 2021-01-01 2021-12-31 711 2022-02-24
        Revenues 2021-01-01 2021-03-31 93 2022-05-09
        Revenues 2021-04-01 2021-06-30 346 2022-08-08
        Revenues 2021-07-01 2021-09-30 120 2022-11-08
        Revenues 2021-01-01 2021-09-30 479 2022-11-08
        RevenueFromContractWithCustomerIncludingAssessedTax 2021-01-01 2021-03-31 13 2021-05-14
        RevenueFromContractWithCustomerIncludingAssessedTax 2021-04-01 2021-06-30 346 2021-08-13
        RevenueFromContractWithCustomerIncludingAssessedTax 2021-07-01 2021-09-30 120 2021-11-10
        RevenueFromContractWithCustomerIncludingAssessedTax 2021-01-01 2021-09-30 479 2021-11-10
        RevenueFromContractWithCustomerIncludingAssessedTax 2021-01-01 2021-12-31 533 2022-02-24
        """;

    [Theory]
    [InlineData("original", true)]
    [InlineData("changed", false)]
    [InlineData("interim filing", false)]
    [InlineData("annual filing", false)]
    [InlineData("amended", false)]
    [InlineData("start", false)]
    [InlineData("end", false)]
    [InlineData("currency", false)]
    [InlineData("label", false)]
    [InlineData("later", false)]
    public async Task RevenueLine_BothRemaindersMatch_RequiresOriginalPairedReports(
        string evidence,
        bool keep
    )
    {
        // Keep the later co-filing as evidence for suppression when the first reports differ.
        var earlier =
            evidence == "annual filing"
                ? "\nRevenueFromContractWithCustomerIncludingAssessedTax 2021-01-01 2021-12-31 533 2022-02-23"
                : "";
        await Seed(MatchingRemainders + earlier);
        var facts = _db.Set<FinancialFact>().Local;
        var nine = facts.Single(f => f.Value == 657_000m);
        switch (evidence)
        {
            case "changed":
                nine.Value++;
                break;
            case "interim filing":
                nine.AccessionNumber = "another";
                break;
            case "amended":
                nine.Form = DocumentType.TenQa;
                break;
            case "start":
                nine.PeriodStart = nine.PeriodStart.AddDays(1);
                break;
            case "end":
                nine.PeriodEnd = nine.PeriodEnd.AddDays(-1);
                break;
            case "currency":
                nine.Unit = "CAD";
                break;
            case "label":
                nine.FiscalYear++;
                break;
            case "later":
                nine.FiledDate = nine.FiledDate.AddYears(1);
                break;
        }
        await _db.SaveChangesAsync();

        var line = await RevenueLine();
        (line?.Value).Should().Be(keep ? 54_000m : null);
    }

    [Theory]
    [InlineData(2000, 71080, true)]
    [InlineData(5000, 71080, true)]
    [InlineData(71080, 5000, true)]
    [InlineData(2000, 5000, false)]
    public async Task RevenueLine_AgreementOrASmallerYearClearsOnlyThatMeasure(
        int first,
        int second,
        bool hidden
    )
    {
        await Seed(
            $"""
            Revenues 2021-01-01 2021-03-31 500 2021-05-06
            Revenues 2021-04-01 2021-06-30 500 2021-08-06
            Revenues 2021-07-01 2021-09-30 500 2021-11-09
            Revenues 2021-01-01 2021-12-31 {first} 2022-02-18
            Revenues 2021-01-01 2021-12-31 1900 2024-02-16
            RevenuesNetOfInterestExpense 2021-01-01 2021-03-31 1000 2021-05-06
            RevenuesNetOfInterestExpense 2021-04-01 2021-06-30 1000 2021-08-06
            RevenuesNetOfInterestExpense 2021-07-01 2021-09-30 1000 2021-11-09
            RevenuesNetOfInterestExpense 2021-01-01 2021-12-31 {second} 2022-02-18
            RevenuesNetOfInterestExpense 2021-01-01 2021-12-31 68696 2024-02-16
            {Contract} 2021-01-01 2021-03-31 500 2021-05-06
            {Contract} 2021-04-01 2021-06-30 500 2021-08-06
            {Contract} 2021-07-01 2021-09-30 500 2021-11-09
            {Contract} 2021-01-01 2021-12-31 5000 2022-02-18
            """
        );

        var line = await RevenueLine();
        (line?.Value).Should().Be(hidden ? null : 3_500_000m);
    }

    [Fact]
    public async Task RevenueLine_BankHasNoLargerPart_AWithheldTagCanStillBlock()
    {
        await Seed(
            BankAndItsOtherTag.Replace("29364", "120000")
                + "\nRevenues 2022-01-01 2022-03-31 30000 2022-05-05"
                + "\nRevenues 2022-04-01 2022-06-30 30000 2022-08-03"
                + "\nRevenues 2022-07-01 2022-09-30 30000 2022-11-04"
                + "\nRevenues 2022-01-01 2022-12-31 130000 2023-03-14"
                + "\nRevenues 2022-01-01 2022-12-31 129000 2025-03-11"
        );

        (await RevenueLine()).Should().BeNull();
    }

    [Theory]
    [InlineData(711, true)]
    [InlineData(712, false)]
    public async Task RevenueLine_OriginalRemaindersMustMatchEachBlockingTag(int second, bool keep)
    {
        var additional = string.Join(
            '\n',
            MatchingRemainders.Split('\n').Where(row => row.StartsWith("Revenues "))
        );
        await Seed(
            MatchingRemainders
                + "\n"
                + additional
                    .Replace("Revenues ", "RevenuesNetOfInterestExpense ")
                    .Replace("711", second.ToString(CultureInfo.InvariantCulture))
        );

        var line = await RevenueLine();
        (line?.Value).Should().Be(keep ? 54_000m : null);
    }

    // Later filings restate the fees' quarters to the nine months first filed and repeat them, which confirms the
    // fees' fourth quarter. It is still a part of revenue where the filing of its year states the higher total too.
    [Theory]
    [InlineData("2022-02-18", null)]
    [InlineData("2022-02-17", 474_000_000)]
    public async Task RevenueLine_LaterFilingsConfirmTheOtherTagsQuarter_KeepsItOnlyWithoutAHigherTotal(
        string totalFiled,
        int? expected
    )
    {
        await Seed(
            TotalAndItsFees.Replace("71080000 2022-02-18", "71080000 " + totalFiled)
                + $"""

                {Contract} 2021-01-01 2021-09-30 1600000 2021-11-09
                {Contract} 2021-01-01 2021-03-31 520000 2022-05-06
                {Contract} 2021-04-01 2021-06-30 530000 2022-08-05
                {Contract} 2021-07-01 2021-09-30 550000 2022-11-08
                {Contract} 2021-01-01 2021-09-30 1600000 2022-11-08
                """
        );

        foreach (var optIn in new[] { null, new AsFirstFiledRevenueQuarterOptIn(true) })
        {
            var line = await RevenueLine(optIn);
            (line?.Value).Should().Be(expected);
            if (expected != null)
                line.Filed.Should().Be(new DateOnly(2022, 11, 8));
        }
    }

    // The fees leave the line empty, so what else holds its place shows: a figure the host notes, or else, where no
    // year was asked for, the newest year with a figure. The total as first filed takes neither place.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Statement_ThePartLeavesTheLine_ShowsTheNotedFigureOrTheNewestYearWithOne(
        bool optedIn
    )
    {
        await Seed(TotalAndItsFees);
        _db.Add(
            new FinancialFact
            {
                EquityIssuerId = _issuer.Id,
                FinancialConcept = new FinancialConcept
                {
                    Taxonomy = FactTaxonomy.UsGaap,
                    Tag = "NetIncomeLoss",
                    Label = "NetIncomeLoss",
                },
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new DateOnly(2020, 10, 1),
                PeriodEnd = new DateOnly(2020, 12, 31),
                Value = 5_000_000m,
                FiscalYear = 2020,
                FiscalPeriod = SecFiscalPeriod.Q4,
                Form = DocumentType.TenK,
                FiledDate = new DateOnly(2021, 2, 18),
                AccessionNumber = "0-2021-02-18",
                DimensionsKey = "",
            }
        );
        _db.Add(
            new ReleaseStatedRevenue
            {
                EquityIssuerId = _issuer.Id,
                PeriodEnd = _yearEnd,
                Version = ReleaseStatedRevenue.CurrentVersion,
                TextsFingerprint = "none",
            }
        );
        await _db.SaveChangesAsync();
        var optIn = optedIn ? new AsFirstFiledRevenueQuarterOptIn(ShowsUnchecked: true) : null;
        var host = new NotedRevenueHost("Revenues", 77m, _yearEnd.Year);

        (await Statement(null, optIn))
            .Should()
            .Contain("FY2020 Q4")
            .And.Contain("_FY2021 Q4 is newer but has no")
            .And.NotContain("as first filed");
        foreach (var year in new int?[] { 2021, null })
            (await Statement(year, optIn, host))
                .Should()
                .Contain("FY2021 Q4")
                .And.Contain("$77,000,000")
                .And.NotContain("is newer but has no")
                .And.NotContain("as first filed");
        var pinned = await Statement(2021, optIn);
        pinned.Contains("$20,089,000,000").Should().Be(optedIn);
        pinned.Should().NotContain("$529,000,000");
    }

    // Only sign 1: the next annual report repeats only the smaller tag, with no restated nine months.
    private const string OnlyLaterAnnualRepeatsFallback = """
        0001437749-22-012455 10-Q 2022-05-16 2022-01-01 2022-03-31 2022 Q1 REV=3945.758 FEE2=3433.824
        0001437749-22-020473 10-Q 2022-08-15 2022-01-01 2022-06-30 2022 Q2 REV=8158.666 FEE2=7472.177
        0001437749-22-020473 10-Q 2022-08-15 2022-04-01 2022-06-30 2022 Q2 REV=4411.654 FEE2=4038.353
        0001437749-22-027002 10-Q 2022-11-14 2022-01-01 2022-09-30 2022 Q3 REV=11777.085 FEE2=10795.151
        0001437749-22-027002 10-Q 2022-11-14 2022-07-01 2022-09-30 2022 Q3 REV=3618.419 FEE2=3322.974
        0001437749-23-008767 10-K 2023-03-31 2022-01-01 2022-12-31 2022 FY REV=16170.884 FEE2=14869.219
        0001437749-23-014423 10-Q 2023-05-15 2022-01-01 2022-03-31 2022 Q1 REV=3747.012 FEE2=3433.824
        0000083350-23-000011 10-Q 2023-08-14 2022-01-01 2022-06-30 2022 Q2 FEE2=7472.177
        0000083350-23-000011 10-Q 2023-08-14 2022-04-01 2022-06-30 2022 Q2 FEE2=4038.353
        0000083350-23-000026 10-Q 2023-11-14 2022-01-01 2022-09-30 2022 Q3 FEE2=10795.151
        0000083350-23-000026 10-Q 2023-11-14 2022-07-01 2022-09-30 2022 Q3 FEE2=3322.974
        0000083350-24-000005 10-K 2024-03-28 2022-01-01 2022-12-31 2022 FY FEE2=14869.219
        """;

    // Only sign 2: later interim reports restate nine months down to the smaller tag, with no later annual report.
    private const string OnlyNineMonthsRestatedDown = """
        0001666071-25-000069 10-Q 2025-05-07 2025-01-01 2025-03-31 2025 Q1 REV=61898 FEE=56435
        0001666071-25-000126 10-Q 2025-08-06 2025-01-01 2025-06-30 2025 Q2 REV=125147 FEE=114476
        0001666071-25-000126 10-Q 2025-08-06 2025-04-01 2025-06-30 2025 Q2 REV=63249 FEE=58041
        0001666071-25-000159 10-Q 2025-11-05 2025-01-01 2025-09-30 2025 Q3 REV=177178 FEE=161438
        0001666071-25-000159 10-Q 2025-11-05 2025-07-01 2025-09-30 2025 Q3 REV=52031 FEE=46962
        0001666071-26-000010 10-K 2026-03-04 2025-01-01 2025-12-31 2025 FY REV=233273 FEE=212328
        0001628280-26-032158 10-Q 2026-05-07 2025-01-01 2025-03-31 2025 Q1 REV=56435 FEE=56435
        0001628280-26-053340 10-Q 2026-08-05 2025-01-01 2025-06-30 2025 Q2 REV=114476 FEE=114476
        0001628280-26-053340 10-Q 2026-08-05 2025-04-01 2025-06-30 2025 Q2 REV=58041 FEE=58041
        0001628280-26-071002 10-Q 2026-11-05 2025-01-01 2025-09-30 2025 Q3 REV=161438 FEE=161438
        0001628280-26-071002 10-Q 2026-11-05 2025-07-01 2025-09-30 2025 Q3 REV=46962 FEE=46962
        """;

    [Theory]
    [InlineData(null, 573_565)]
    [InlineData("2026-02-17", 573_565)]
    [InlineData("2026-02-16", null)]
    public async Task RevenueLine_LaterFilingsRedefineTotalToFallback_KeepsRecordedQuarter(
        string asOf,
        int? thousands
    )
    {
        await SeedRecorded(RecordedBankQuarters.CoreNaturalResources);

        var line = await CapturedLine("revenue", asOf: asOf);
        (line?.Fact.Value).Should().Be(thousands * 1_000m);
        if (thousands != null)
            line.Basis.Should().Be("Derived quarter");
    }

    // Later redefinition filings can carry the filing's own fiscal year stamp and arrive via laterVersions.
    [Theory]
    [InlineData(null, 573_565, false)]
    [InlineData("2026-02-16", null, false)]
    [InlineData(null, 573_565, true)]
    [InlineData("2026-02-16", null, true)]
    public async Task RevenueLine_RedefinedFilingsStampedUnderLaterYear_KeepsQuarter(
        string asOf,
        int? thousands,
        bool yearsFromReports
    )
    {
        await SeedRecorded(
            RecordedBankQuarters
                .CoreNaturalResources.Replace(
                    "2025-11-06 2024-01-01 2024-09-30 2024 Q3",
                    "2025-11-06 2024-01-01 2024-09-30 2025 Q3"
                )
                .Replace(
                    "2026-02-17 2024-01-01 2024-12-31 2024 FY",
                    "2026-02-17 2024-01-01 2024-12-31 2025 FY"
                )
        );

        await PlaceYears(yearsFromReports);
        var line = await CapturedLine("revenue", asOf: asOf);
        (line?.Fact.Value).Should().Be(thousands * 1_000m);
    }

    [Theory]
    [InlineData("only annual")]
    [InlineData("only nine months")]
    [InlineData("no nine-month figure")]
    public async Task RevenueLine_OnlyOneRedefinitionSignOrNoFiledNineMonths_IsEmpty(
        string scenario
    )
    {
        var rows = scenario switch
        {
            "only annual" => OnlyLaterAnnualRepeatsFallback,
            "only nine months" => OnlyNineMonthsRestatedDown,
            "no nine-month figure" => RecordedBankQuarters.CoreNaturalResources.Replace(
                " FEE=1590841",
                ""
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };
        await SeedRecorded(rows);

        (await RevenueLine()).Should().BeNull();
    }

    [Theory]
    [InlineData(
        "preferred nine months",
        "0001710366-26-000015 10-Q 2026-03-01 2024-01-01 2024-09-30 2024 Q3 REV=1600000"
    )]
    [InlineData(
        "fallback nine months",
        "0001710366-26-000015 10-Q 2026-03-01 2024-01-01 2024-09-30 2024 Q3 FEE=1600000"
    )]
    [InlineData(
        "preferred year",
        "0001710366-26-000015 10-Q 2026-03-01 2024-01-01 2024-12-31 2024 FY REV=2200000"
    )]
    [InlineData(
        "fallback year",
        "0001710366-26-000015 10-Q 2026-03-01 2024-01-01 2024-12-31 2024 FY FEE=2165000"
    )]
    public async Task RevenueLine_RedefinedSignsWithLaterConflict_IsEmpty(
        string conflict,
        string extra
    )
    {
        _ = conflict;
        await SeedRecorded(RecordedBankQuarters.CoreNaturalResources + "\n" + extra);

        (await RevenueLine()).Should().BeNull();
    }

    [Fact]
    public async Task RevenueLine_SecondUnredefinedMeasureStillBlocks_IsEmpty()
    {
        await SeedRecorded(
            RecordedBankQuarters.CoreNaturalResources
                + """

                0001710366-24-000012 10-Q 2024-05-07 2024-01-01 2024-03-31 2024 Q1 NETREV=565042
                0001710366-24-000018 10-Q 2024-08-08 2024-04-01 2024-06-30 2024 Q2 NETREV=501123
                0001710366-24-000031 10-Q 2024-11-05 2024-07-01 2024-09-30 2024 Q3 NETREV=574855
                0001710366-25-000010 10-K 2025-02-20 2024-01-01 2024-12-31 2024 FY NETREV=2236311
                0001710366-26-000007 10-K 2026-02-17 2024-01-01 2024-12-31 2024 FY NETREV=2200000
                """
        );

        (await RevenueLine()).Should().BeNull();
    }

    private Task<string> Statement(
        int? year,
        AsFirstFiledRevenueQuarterOptIn optIn,
        INotedFigureSource noted = null
    ) => Tools(optIn, noted).GetFinancialStatement("PART", "income", year, "Q4");

    private static string Without(string filed, string text) =>
        string.Join('\n', filed.Split('\n').Where(row => !row.Contains(text)));

    // The contract tag's rows under a later tag of the line.
    private static string SalesOf(string filed) =>
        string.Join('\n', filed.Split('\n').Where(row => row.StartsWith(Contract)))
            .Replace(Contract, "SalesRevenueNet");

    private async Task PlaceYears(bool yearsFromReports)
    {
        if (!yearsFromReports)
            return;
        _issuer.FiscalYearEndMonth = _yearEnd.Month;
        _issuer.FiscalYearEndDay = _yearEnd.Day;
        _issuer.FiscalYearEndMonthChangedAt = DateTime.UtcNow;
        _issuer.FiscalYearsFromReports.Should().BeTrue();
        await _db.SaveChangesAsync();
    }

    private async Task Seed(string filed)
    {
        _db.Add(_issuer);
        var rows = filed.Split('\n').Select(row => row.Split(' ')).ToList();
        _yearEnd = rows.Max(row => Date(row[2]));
        var concepts = rows.Select(row => row[0])
            .Distinct()
            .ToDictionary(
                tag => tag,
                tag => new FinancialConcept
                {
                    Taxonomy = FactTaxonomy.UsGaap,
                    Tag = tag,
                    Label = tag,
                }
            );
        foreach (var row in rows)
        {
            var (start, end) = (Date(row[1]), Date(row[2]));
            var annual = end.DayNumber - start.DayNumber > 300;
            var months = (_yearEnd.Year - end.Year) * 12 + _yearEnd.Month - end.Month;
            _db.Add(
                new FinancialFact
                {
                    EquityIssuerId = _issuer.Id,
                    FinancialConcept = concepts[row[0]],
                    Unit = "USD",
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = start,
                    PeriodEnd = end,
                    Value = decimal.Parse(row[3], CultureInfo.InvariantCulture) * 1_000m,
                    FiscalYear = _yearEnd.Year,
                    FiscalPeriod = annual
                        ? SecFiscalPeriod.FullYear
                        : (SecFiscalPeriod)(4 - months / 3),
                    Form = annual || months == 0 ? DocumentType.TenK : DocumentType.TenQ,
                    FiledDate = Date(row[4]),
                    AccessionNumber = $"0-{row[4]}",
                    DimensionsKey = "",
                }
            );
        }
        await _db.SaveChangesAsync();

        static DateOnly Date(string text) => DateOnly.Parse(text, CultureInfo.InvariantCulture);
    }

    private async Task SeedRecorded(string rows)
    {
        _db.Add(_issuer);
        var facts = RecordedBankQuarters.Read(rows);
        _yearEnd = facts.Max(row => row.Fact.PeriodEnd);
        var concepts = facts
            .Select(row => row.Tag)
            .Distinct()
            .ToDictionary(
                tag => tag,
                tag => new FinancialConcept
                {
                    Taxonomy = FactTaxonomy.UsGaap,
                    Tag = tag,
                    Label = tag,
                }
            );
        foreach (var (tag, fact) in facts)
        {
            fact.EquityIssuerId = _issuer.Id;
            fact.FinancialConcept = concepts[tag];
            _db.Add(fact);
        }
        await _db.SaveChangesAsync();
    }

    private Task<FinancialFactCaptureRow> RevenueLine(
        AsFirstFiledRevenueQuarterOptIn optIn = null
    ) => Line("revenue", optIn);

    private async Task<FinancialFactCaptureRow> Line(
        string concept,
        AsFirstFiledRevenueQuarterOptIn optIn = null
    ) => (await CapturedLine(concept, optIn))?.Fact;

    private async Task<FinancialStatementCaptureLine> CapturedLine(
        string concept,
        AsFirstFiledRevenueQuarterOptIn optIn = null,
        string asOf = null
    )
    {
        using var captured = McpResultCapture.Begin();
        await Tools(optIn).GetFinancialStatement("PART", "income", _yearEnd.Year, "Q4", asOf: asOf);
        return captured
            .Get<FinancialStatementCapture>()
            ?.Lines.SingleOrDefault(line => line.Concept == concept);
    }

    private FinancialStatementTools Tools(
        AsFirstFiledRevenueQuarterOptIn optIn,
        INotedFigureSource noted = null
    ) =>
        new(
            new StatementFactRepository(_db),
            new FinancialConceptRepository(_db),
            new EquityIssuerRepository(_db),
            new StockSplitRepository(_db),
            null,
            NullLogger<FinancialStatementTools>.Instance,
            asFirstFiledRevenueOptIn: optIn,
            statedRevenueRepository: new ReleaseStatedRevenueRepository(_db),
            notedFigureSource: noted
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

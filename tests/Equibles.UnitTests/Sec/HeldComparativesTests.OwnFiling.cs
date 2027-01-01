using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.UnitTests.Sec;

// 2010 is known only from the report on 2011, so nothing but that filing's other figures can judge it. The figures are
// made up: each case is one way a filing contradicts its own comparative.
public partial class HeldComparativesTests
{
    private const string On2011 = "0000000010-12-000001";
    private const string On2012 = "0000000010-13-000001";

    private static FiledFigure Stated(string tag, int year, decimal value, string unit = "USD") =>
        Year(On2011, "2012-03-15", tag, year, value, 2011, unit);

    private static FiledFigure StatedLater(string tag, int year, decimal value) =>
        Year(On2012, "2013-03-15", tag, year, value, 2012);

    // Revenue less its cost is gross profit, and less all costs it is operating income. A dash tagged as zero, an
    // amount in thousands tagged in units and a segment's sales all fall short of what those lines add up to. Within a
    // quarter of it the difference can be other operating income.
    [Theory]
    [InlineData(0, "GrossProfit", 18_000_000, "CostOfRevenue", 27_000_000, true)]
    [InlineData(45_000, "GrossProfit", 18_000_000, "CostOfRevenue", 27_000_000, true)]
    [InlineData(12_000_000, "GrossProfit", 18_000_000, "CostOfRevenue", 27_000_000, true)]
    [InlineData(33_750_000, "GrossProfit", 18_000_000, "CostOfRevenue", 27_000_000, false)]
    [InlineData(45_000_000, "GrossProfit", 18_000_000, "CostOfRevenue", 27_000_000, false)]
    [InlineData(0, "GrossProfit", 18_000_000, null, 0, true)]
    [InlineData(45_000, "OperatingIncomeLoss", 3_000_000, "CostsAndExpenses", 42_000_000, true)]
    [InlineData(0, "OperatingIncomeLoss", -9_000_000, "OperatingExpenses", 30_000_000, true)]
    // A company without sales loses what it spends.
    [InlineData(0, "OperatingIncomeLoss", -5_000_000, "OperatingExpenses", 5_000_000, false)]
    [InlineData(0, "OperatingIncomeLoss", -5_000_000, null, 0, false)]
    public void Find_RevenueBelowWhatItsFilingAddsUpTo_StaysWithItsFiling(
        int revenue,
        string tag,
        int amount,
        string secondTag,
        int secondAmount,
        bool held
    )
    {
        List<FiledFigure> figures =
        [
            Stated("SalesRevenueNet", 2010, revenue),
            Stated("SalesRevenueNet", 2011, 47_000_000m),
            Stated(tag, 2010, amount),
        ];
        if (secondTag != null)
            figures.Add(Stated(secondTag, 2010, secondAmount));

        HeldComparatives.Find(figures, YearEnd(12, 31)).Should().Equal(held ? Held(0, 2011) : []);
    }

    // The report on 2010 states the line itself, so the rules for a restated year decide.
    [Fact]
    public void Find_RevenueTheYearsOwnReportStates_IsNotJudgedByTheLaterFiling()
    {
        FiledFigure[] figures =
        [
            Year("0000000010-11-000001", "2011-03-15", "SalesRevenueNet", 2010, 30_000_000m, 2010),
            Stated("SalesRevenueNet", 2010, 30_000_000m),
            Stated("GrossProfit", 2010, 45_000_000m),
            Stated("SalesRevenueNet", 2011, 47_000_000m),
        ];

        HeldComparatives.Find(figures, YearEnd(12, 31)).Should().BeEmpty();
    }

    // A bank's lines follow rules of their own: its readers add up net interest and noninterest income.
    [Fact]
    public void Find_RevenueOfABank_IsLeftToItsReaders()
    {
        FiledFigure[] figures =
        [
            Stated("Revenues", 2010, 0m),
            Stated("InterestIncomeExpenseNet", 2010, 188_000_000m),
            Stated("NoninterestIncome", 2010, 83_000_000m),
            Stated("OperatingIncomeLoss", 2010, 83_000_000m),
            Stated("OperatingExpenses", 2010, 167_000_000m),
            Stated("InterestIncomeExpenseNet", 2011, 190_000_000m),
        ];

        HeldComparatives.Find(figures, YearEnd(12, 31)).Should().BeEmpty();
    }

    // As BNSF's reports, without 2010's own: Revenues outranks the sales it is a sliver of. The nine months of 2010
    // tell which of the two is the top line; without them neither is shown.
    [Theory]
    [InlineData(null, new[] { 0, 1 })]
    [InlineData("SalesRevenueNet", new[] { 0 })]
    [InlineData("Revenues", new int[0])]
    public void Find_TwoRevenuesInOneFiling_ShowsOnlyTheOneTheNineMonthsProve(
        string nineMonthsTag,
        int[] held
    )
    {
        List<FiledFigure> figures =
        [
            Stated("Revenues", 2010, 104_000_000m),
            Stated("SalesRevenueNet", 2010, 25_888_000_000m),
            Stated("Revenues", 2011, 107_000_000m),
            Stated("SalesRevenueNet", 2011, 23_876_000_000m),
        ];
        if (nineMonthsTag != null)
            figures.Add(
                Figure(
                    "0000000010-11-000009",
                    "2011-11-04",
                    nineMonthsTag,
                    "2010-01-01",
                    "2010-09-30",
                    2011,
                    SecFiscalPeriod.Q3,
                    80_000_000m
                )
            );

        HeldComparatives
            .Find(figures, YearEnd(12, 31))
            .Keys.Order()
            .Should()
            .Equal(held, "the figures are listed by their place");
    }

    // The better-ranked tag is the larger one, so the year shows it whatever the other measures.
    [Fact]
    public void Find_ASmallerRevenueUnderAWorseTag_IsNotHeldBack()
    {
        FiledFigure[] figures =
        [
            Stated("Revenues", 2010, 25_888_000_000m),
            Stated("SalesRevenueNet", 2010, 104_000_000m),
            Stated("Revenues", 2011, 23_876_000_000m),
        ];

        HeldComparatives.Find(figures, YearEnd(12, 31)).Should().BeEmpty();
    }

    // Without 2010's own report a zero beside an amount another filing states for the same year says less than it.
    [Theory]
    [InlineData(4_454_000, 0, 1)]
    [InlineData(0, 4_454_000, 0)]
    [InlineData(0, 0, -1)]
    public void Find_AZeroAnotherFilingStatesAsAnAmount_StaysWithItsFiling(
        int first,
        int second,
        int heldIndex
    )
    {
        FiledFigure[] figures =
        [
            Stated("ProfitLoss", 2010, first),
            StatedLater("ProfitLoss", 2010, second),
            Stated("ProfitLoss", 2011, -3_000_000m),
            StatedLater("ProfitLoss", 2012, -2_000_000m),
        ];

        HeldComparatives
            .Find(figures, YearEnd(12, 31))
            .Should()
            .Equal(
                heldIndex switch
                {
                    0 => Held(0, 2011),
                    1 => Held(1, 2012),
                    _ => [],
                }
            );
    }

    // The column of 2010 is tagged in thousands as if in units: most of its amounts are a hundred times or more off the
    // filing's own year. The share count is no amount. One line that grows that much is a company's own history, and so
    // is a column too short to tell.
    [Theory]
    [InlineData(6, 6, true)]
    [InlineData(6, 4, true)]
    [InlineData(6, 3, false)]
    [InlineData(6, 1, false)]
    [InlineData(4, 4, false)]
    public void Find_AColumnAtAnotherScale_StaysWithItsFiling(int amounts, int misscaled, bool held)
    {
        string[] tags =
        [
            "NetIncomeLoss",
            "InterestExpense",
            "IncomeTaxExpenseBenefit",
            "ShareBasedCompensation",
            "DepreciationDepletionAndAmortization",
            "NetCashProvidedByUsedInOperatingActivities",
        ];
        List<FiledFigure> figures = [Stated(BasicShares, 2010, 21_000_000m, "shares")];
        for (var index = 0; index < amounts; index++)
        {
            figures.Add(
                Stated(tags[index], 2010, (index + 2) * (index < misscaled ? 1_000m : 1_000_000m))
            );
            figures.Add(Stated(tags[index], 2011, (index + 3) * 1_000_000m));
        }

        var found = HeldComparatives.Find(figures, YearEnd(12, 31));

        found
            .Keys.Should()
            .BeEquivalentTo(held ? Enumerable.Range(0, amounts).Select(i => 2 * i + 1) : []);
        found.Values.Should().AllBeEquivalentTo((2011, SecFiscalPeriod.FullYear));
    }

    [Fact]
    public void Find_BalancesAtAnotherScale_StayWithTheirFiling()
    {
        string[] tags =
        [
            "Assets",
            "Liabilities",
            "StockholdersEquity",
            "AssetsCurrent",
            "LiabilitiesCurrent",
        ];
        FiledFigure[] figures =
        [
            Stated("NetIncomeLoss", 2011, 3_000_000m),
            .. tags.Select(
                (tag, index) => Balance(On2011, "2012-03-15", tag, 2010, (index + 2) * 1_000m, 2011)
            ),
            .. tags.Select(
                (tag, index) =>
                    Balance(On2011, "2012-03-15", tag, 2011, (index + 3) * 1_000_000m, 2011)
            ),
        ];

        HeldComparatives
            .Find(figures, YearEnd(12, 31))
            .Keys.Should()
            .BeEquivalentTo(Enumerable.Range(1, tags.Length));
    }
}

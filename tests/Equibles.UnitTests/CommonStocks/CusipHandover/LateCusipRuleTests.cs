using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Models;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.TestSupport;

namespace Equibles.UnitTests.CommonStocks.CusipHandover;

public class LateCusipRuleTests
{
    private const string Old = "000001100";
    private const string Next = "000009100";
    private static readonly DateOnly Before = new(2023, 12, 31);
    private static readonly DateOnly[] Quarters =
    [
        new(2024, 3, 31),
        new(2024, 6, 30),
        new(2024, 9, 30),
        new(2024, 12, 31),
        new(2025, 3, 31),
    ];

    // The first quarter-end needs three rows; the later ones need two.
    private static readonly DateOnly First = Quarters[0];
    private static readonly DateOnly Second = Quarters[1];

    private readonly List<LateCusipFiling> _filings = [];
    private readonly List<LateCusipSplitEvent> _splits = [];
    private LateCusipCandidate _candidate = new(
        Old,
        new(2024, 2, 15),
        Before,
        First,
        [new(Next, new(2024, 2, 16))]
    );

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Judge_ArchiveRows_GivesTheExpectedFigures(bool reversed)
    {
        var filings = LateCusipFixture
            .Filings()
            .Where(row => row is { IsAmendment: false, PositionsRead: true, Shares: > 0 })
            .Select(Read)
            .ToList();
        if (reversed)
            filings.Reverse();
        var book = new LateCusipBook(filings);
        var splits = LateCusipFixture.SplitEvents();

        var lines = LateCusipFixture
            .Candidates()
            .SelectMany(candidate =>
                new LateCusipRule(candidate.Number, book, splits[candidate.Key])
                    .Judge()
                    .Select(row =>
                        LateCusipFixture.Line(
                            candidate.Key,
                            candidate.Number.Cusip,
                            column => Column(row, column)
                        )
                    )
            )
            .ToList();

        lines.Should().HaveCount(39);
        lines.Should().Equal(LateCusipFixture.Expected());
    }

    // B breaches, C is clean, N is tested and neither, U has too few rows.
    [Theory]
    [InlineData("BCC", "100")]
    [InlineData("BCUC", "1000")]
    [InlineData("BUC", "111")]
    [InlineData("BCNC", "1111")]
    [InlineData("BCNCC", "11100")]
    [InlineData("BCBCC", "11100")]
    [InlineData("CCB", "001")]
    public void Judge_AfterABreach_TwoCleanTestsInARowLiftTheHoldFromTheFirst(
        string sequence,
        string held
    )
    {
        foreach (var (state, quarter) in sequence.Zip(Quarters))
        {
            Live(quarter);
            if (state == 'B')
                Late(quarter, 50m, 50.5m, 51m);
            else if (state == 'C')
                Late(quarter, 100m, 101m, 102m);
            else if (state == 'N')
                Late(quarter, 100m, 60m);
            else
                Late(quarter, 100m);
        }

        var rows = Judge();

        string.Concat(
                rows.Select(row =>
                    row.Main.IsBreached ? 'B'
                    : row.Main.IsClean ? 'C'
                    : row.Main.IsTested ? 'N'
                    : 'U'
                )
            )
            .Should()
            .Be(sequence);
        string.Concat(rows.Select(row => row.Main.IsHeld ? '1' : '0')).Should().Be(held);
        string.Concat(rows.Select(row => row.Nearest.IsHeld ? '1' : '0')).Should().Be(held);
    }

    [Fact]
    public void Judge_StopsBeforeAQuarterEnd_LeavesItAndTheLaterOnesOut()
    {
        foreach (var quarter in Quarters[..4])
        {
            Live(quarter);
            Late(quarter, 100m, 101m, 102m);
        }

        Judge(stopBefore: Quarters[2])
            .Select(row => row.ReportDate)
            .Should()
            .Equal(Quarters[0], Quarters[1]);
    }

    [Fact]
    public void Judge_NextNumberStartsAfterTheFollowingQuarterEnd_TakesTheOneAfterAsTheFirst()
    {
        _candidate = new(
            Old,
            new(2024, 12, 19),
            new(2024, 12, 31),
            new(2025, 3, 31),
            [new(Next, new(2025, 1, 17))]
        );
        Late(new(2024, 12, 31), 100m, 100m, 100m);
        Live(new(2025, 3, 31));
        Late(new(2025, 3, 31), 100m, 101m);

        var rows = Judge();

        rows.Select(row => (row.ReportDate, row.LiveCusip, row.IsFirstQuarter, row.UntestedReason))
            .Should()
            .Equal(
                (new(2024, 12, 31), null, false, LateCusipUntestedReason.NoLiveNumber),
                (new(2025, 3, 31), Next, true, LateCusipUntestedReason.TooFewRows)
            );
        rows[1].Main.PricedRows.Should().Be(2);
    }

    // At 30 the row fits neither side of a split of 1 for 10 against a live price of 100.
    [Theory]
    [InlineData(1000, 30, true, 1, 0, 300)]
    [InlineData(1000, 30, false, 0, 1, 30)]
    [InlineData(100, 30, true, 1, 0, 300)]
    [InlineData(99, 30, true, 0, 1, 30)]
    [InlineData(1000, 0, true, 1, 0, null)]
    [InlineData(1000, 0, false, 0, 0, null)]
    public void Judge_CountRepeatsTheLastBeforeTheSplit_ConvertsUnderAConfirmedOneOnly(
        int shares,
        int price,
        bool confirmed,
        int converted,
        int unclear,
        int? groupPrice
    )
    {
        _splits.Add(new(new(2024, 2, 16), 0.1m, confirmed));
        Live(First);
        Add(Old, Before, "0", shares, shares * 12);
        Add(Old, First, "0", shares, shares * price);

        var row = Judge().Single();

        (row.UnitsConverted, row.UnitsUnclear).Should().Be((converted, unclear));
        row.Main.GroupPrice.Should().Be(groupPrice);
        row.SplitFactor.Should().Be(0.1m);
    }

    [Fact]
    public void Judge_SplitWithoutARatio_KeepsTheRowsThatFitAndTestsTheOthersAsFiled()
    {
        _splits.Add(new(new(2024, 2, 16), null, true));
        Live(First);
        Late(First, 100m, 10m, 101m);

        var row = Judge().Single();

        row.SplitFactor.Should().BeNull();
        (row.UnitsConverted, row.UnitsUnclear).Should().Be((0, 1));
        (row.Main.PricedRows, row.Main.FitRows, row.Main.IsTested).Should().Be((3, 2, true));
        row.Main.GroupPrice.Should().Be(10m);
    }

    [Theory]
    [InlineData("110", true)]
    [InlineData("110.01", false)]
    [InlineData("90", true)]
    [InlineData("89.99", false)]
    public void Judge_RowWithinATenthOfTheLivePrice_Fits(string price, bool fits)
    {
        Live(Second);
        Late(Second, Number(price));

        var row = Judge().Single();

        (row.Main.FitRows, row.Nearest.FitRows).Should().Be(fits ? (1, 1) : (0, 0));
    }

    [Theory]
    [InlineData("51", 2)]
    [InlineData("51.01", 1)]
    public void Judge_RowsWithinTwoPercentOfEachOther_AreOneGroup(string price, int size)
    {
        Live(Second);
        Late(Second, 50m, Number(price));

        var row = Judge().Single();

        row.Main.GroupSize.Should().Be(size);
        row.Main.IsBreached.Should().Be(size == 2);
        row.Main.GroupPrice.Should().Be(size == 2 ? 50.5m : 50m, "the lowest group among equals");
    }

    [Theory]
    [InlineData("51", 1)]
    [InlineData("51.01", 0)]
    public void Judge_RowWithinTwoPercentOfItsPriorPrice_IsStale(string price, int stale)
    {
        Late(First, 50m);
        Live(Second);
        Late(Second, Number(price));

        var row = Judge().Single(judged => judged.ReportDate == Second);

        (row.Main.StaleRows, row.Nearest.StaleRows).Should().Be((stale, stale));
    }

    [Theory]
    [InlineData("1.25", 0)]
    [InlineData("1.2501", 1)]
    [InlineData("0.8", 0)]
    [InlineData("0.7999", 1)]
    public void Judge_SplitWithinTheBand_IsNotChecked(string ratio, int unclear)
    {
        _splits.Add(new(new(2024, 2, 16), Number(ratio), false));
        Live(First);
        Late(First, 30m);

        Judge().Single().UnitsUnclear.Should().Be(unclear);
    }

    [Theory]
    [InlineData("125", 0)]
    [InlineData("125.01", 1)]
    [InlineData("80", 0)]
    [InlineData("79.99", 1)]
    public void Judge_RowWithinTheBandOfTheLivePrice_IsOnTheNewBasis(string price, int unclear)
    {
        _splits.Add(new(new(2024, 2, 16), 0.1m, false));
        Live(First);
        Late(First, Number(price));

        Judge().Single().UnitsUnclear.Should().Be(unclear);
    }

    [Theory]
    [InlineData(1000, true, 1)]
    [InlineData(999, true, 0)]
    [InlineData(50, false, 1)]
    [InlineData(49, false, 0)]
    public void Judge_ValueBelowTheFloorOfItsUnit_HasNoPrice(long filed, bool inDollars, int priced)
    {
        Live(Second);
        Add(Old, Second, "0", inDollars ? 10 : 500, filed, inDollars);

        var row = Judge().Single();

        (row.Main.PricedRows, row.Nearest.PricedRows).Should().Be((priced, priced));
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(2, false)]
    public void Judge_FewerThanThreePricedLiveFilers_GivesNoLivePrice(int filers, bool hasPrice)
    {
        Live(Second, filers);
        // It reports the old number too, so it does not count.
        Add(Next, Second, "0", 1000, 100_000);
        Late(Second, 100m, 101m);

        var row = Judge().Single();

        row.LivePrice.Should().Be(hasPrice ? 100m : null);
        row.UntestedReason.Should().Be(hasPrice ? null : LateCusipUntestedReason.NoLivePrice);
        (row.LiveFilers, row.LivePriceFilers, row.FilersWithBoth)
            .Should()
            .Be((filers + 1, filers, 1));
    }

    [Theory]
    [InlineData(4, true)]
    [InlineData(5, false)]
    public void Judge_GroupOfLessThanAThirdOfTheRows_IsNoBreach(int others, bool breached)
    {
        Live(Second);
        Late(Second, [50m, 50.5m, .. Enumerable.Repeat(100m, others)]);

        Judge().Single().Main.IsBreached.Should().Be(breached);
    }

    // Thousands stated where the date asks for dollars: only the second reading prices them.
    [Fact]
    public void Judge_ValuesInTheOtherUnit_AreReadByTheNearestReadingAlone()
    {
        Live(Second);
        foreach (var filer in new[] { "0", "1" })
            Add(Old, Second, filer, 20_000, 2_000);

        var row = Judge().Single();

        (row.Main.IsBreached, row.Main.GroupPrice).Should().Be((true, 0.1m));
        (row.Nearest.IsClean, row.Nearest.FitRows).Should().Be((true, 2));
        row.ReadingsDiffer.Should().BeTrue();
    }

    [Fact]
    public void Judge_FilerWithTwoFilings_HoldsTheSumsAndHasNoPriceAcrossBothUnits()
    {
        Live(Second);
        Add(Old, Second, "0", 10, 600);
        Add(Old, Second, "0", 10, 1400);
        Add(Old, Second, "1", 10, 1000);
        Add(Old, Second, "1", 500, 50, inDollars: false);

        var row = Judge().Single();

        (row.LateFilers, row.Main.PricedRows, row.Main.FitRows).Should().Be((2, 1, 1));
    }

    private IReadOnlyList<LateCusipFigures> Judge(DateOnly? stopBefore = null)
    {
        var rows = new LateCusipRule(_candidate, new LateCusipBook(_filings), _splits).Judge(
            stopBefore
        );
        new LateCusipRule(
            _candidate,
            new LateCusipBook(_filings.AsEnumerable().Reverse()),
            _splits.AsEnumerable().Reverse()
        )
            .Judge(stopBefore)
            .Should()
            .Equal(rows, "the order of the rows decides nothing");
        return rows;
    }

    // Filers without a late row, all at 100.
    private void Live(DateOnly quarter, int filers = 3)
    {
        for (var filer = 0; filer < filers; filer++)
            Add(Next, quarter, $"live-{filer}", 1000, 100_000);
    }

    private void Late(DateOnly quarter, params decimal[] prices)
    {
        for (var filer = 0; filer < prices.Length; filer++)
            Add(Old, quarter, $"{filer}", 10_000, (long)(prices[filer] * 10_000));
    }

    private void Add(
        string cusip,
        DateOnly quarter,
        string filer,
        long shares,
        long filed,
        bool inDollars = true
    ) => _filings.Add(new(cusip, quarter, filer, shares, filed, inDollars));

    private static LateCusipFiling Read(CusipArchiveFiling row) =>
        new(
            row.Cusip,
            row.ReportDate,
            row.FilerCik,
            row.Shares.Value,
            row.FiledValue,
            row.FilingDate >= FiledValueScale.WholeDollarEffectiveDate
        );

    private static object Column(LateCusipFigures row, string column)
    {
        if (typeof(LateCusipFigures).GetProperty(column) is { } property)
            return property.GetValue(row);
        var isNearest = column.StartsWith("Nearest");
        return typeof(LateCusipReading)
            .GetProperty(isNearest ? column["Nearest".Length..] : column)
            .GetValue(isNearest ? row.Nearest : row.Main);
    }

    private static decimal Number(string text) =>
        decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
}

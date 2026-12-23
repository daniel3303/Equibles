using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.UnitTests.CommonStocks.CusipHandover;

public class HolderContinuityTests
{
    private static readonly DateOnly Before = new(2024, 6, 30);
    private static readonly DateOnly After = new(2024, 9, 30);

    private readonly Dictionary<DateOnly, IReadOnlyDictionary<string, long>> _old = [];
    private readonly Dictionary<DateOnly, IReadOnlyDictionary<string, long>> _new = [];

    [Fact]
    public void Compare_EveryFilerKeepsItsCount_IsShownByEveryBar()
    {
        _old[Before] = Filers(30, Odd);
        _new[After] = Filers(30, Odd);

        var continuity = Compare();

        continuity.Nominal.Should().Be(new HolderContinuityFigures(30, 30, 30, 30, 0, null));
        continuity.Nominal.Shown.Should().BeTrue();
        continuity.Nominal.ShownForSuccession.Should().BeTrue();
        continuity.Nominal.CancelledShare.Should().Be(CancelledShareBar.Passed);
        continuity.MovedOn.Should().Be(After);
        continuity.Moved.Should().Be(continuity.Nominal);
        continuity.OldQuarters.Should().Be(1);
    }

    [Fact]
    public void Compare_OneShareForTen_IsShownByTheRatioAlone()
    {
        _old[Before] = Filers(12, filer => 10 * Odd(filer) + 10);
        _new[After] = Filers(12, filer => Odd(filer) + 1);

        var figures = Compare().Nominal;

        (figures.SameCount, figures.AtRatio, figures.Ratio).Should().Be((0, 12, "1/10"));
        figures.Shown.Should().BeTrue();
        figures.ShownForSuccession.Should().BeFalse();
        figures.CancelledShare.Should().Be(CancelledShareBar.PassedByRatio);
    }

    [Fact]
    public void Compare_ManyCommonFilersAtOtherCounts_IsContradicted()
    {
        var random = new Random(7);
        _old[Before] = Filers(150, Odd);
        _new[After] = Filers(150, _ => random.Next(10, 5000) * 100 + random.Next(1, 100));

        var figures = Compare().Nominal;

        figures.Contradicted.Should().BeTrue();
        figures.Shown.Should().BeFalse();
        figures.CancelledShare.Should().Be(CancelledShareBar.NotPassed);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(99)]
    public void Compare_CountsThatStrangersShare_ProveNothing(long count)
    {
        _old[Before] = Filers(3, _ => count);
        _new[After] = Filers(3, _ => count);

        Compare().Nominal.Should().Be(new HolderContinuityFigures(3, 3, 3, 0, 0, null));
        Compare().Nominal.Shown.Should().BeFalse();
    }

    [Fact]
    public void Compare_FilersSwitchAQuarterLate_IsShownAtTheQuarterTheyMoved()
    {
        _old[Before] = Filers(30, Odd);
        _old[After] = Filers(28, filer => Odd(filer) + 5);
        _new[After] = Filers(2, filer => Odd(28 + filer), 28);
        _new[new(2024, 12, 31)] = Filers(28, filer => Odd(filer) + 5);

        var continuity = Compare();

        continuity.Nominal.Shown.Should().BeFalse();
        continuity.MovedOn.Should().Be(new DateOnly(2024, 12, 31));
        continuity.Moved.Shown.Should().BeTrue();
        continuity.Moved.SameCount.Should().Be(28);
        continuity.ReadsMoved.Should().BeTrue();
        continuity.Read.Should().Be(continuity.Moved);
    }

    // Filers of the old and the next number at each quarter-end of real changes, as the archives have them.
    [Theory]
    [InlineData("1945/5 1943/7 1632/181 134/1940 56/2142 41/2181 40/2250", 0, 0, false)]
    [InlineData("564/3 671/5 606/44 36/699 18/748 19/947 33/883", 0, 0, false)]
    [InlineData("53/0 51/0 53/1 4/24 1/5 0/0 5/21", 0, 0, false)]
    [InlineData("0/0 11/0 20/0 3/15 5/32 3/37 4/55", 0, 0, false)]
    // The next number existed before the change.
    [InlineData("178/24 182/24 184/24 2/20 1/19 0/22 0/20", 0, 2, false)]
    [InlineData("98/36 101/42 106/41 1/118 1/128 0/141 0/146", 0, 2, false)]
    // The old number did not end.
    [InlineData("29/0 18/0 17/0 6/0 5/0 7/0 7/0", 0, 0, true)]
    [InlineData("0/0 0/0 20/0 7/188 11/182 10/180 7/187", 0, 0, true)]
    // The holders moved one quarter-end beside the nominal pair.
    [InlineData("986/3 997/5 67/846 14/1011 10/1010 9/1063 10/1171", 997, 0, false)]
    [InlineData("141/0 154/0 5/126 2/174 2/158 3/175 2/187", 154, 0, false)]
    [InlineData("20/0 21/0 21/0 22/1 1/22 1/20 1/21", 22, 0, false)]
    // The next number is ahead only once the old one is empty.
    [InlineData("141/0 141/0 116/0 2/2 0/1 0/1 0/0", 0, 0, false)]
    [InlineData("25/0 25/0 27/0 0/0 0/13 0/13 0/12", 0, 0, false)]
    public void Compare_RealWindow_ReadsOnePairAndSeesWhichNumbersWereInUse(
        string window,
        int movedBefore,
        int quartersInUseBefore,
        bool isUsedLate
    )
    {
        Report(window);

        var continuity = Compare();

        continuity.ReadsMoved.Should().Be(movedBefore > 0);
        continuity.Read.Before.Should().Be(movedBefore > 0 ? movedBefore : _old[Before].Count);
        continuity.QuartersInUseBefore.Should().Be(quartersInUseBefore);
        continuity.AreHeldTogether.Should().Be(quartersInUseBefore > 0);
        continuity.IsUsedLate.Should().Be(isUsedLate);
    }

    [Theory]
    // One in twenty of the old number's filers, and five of them.
    [InlineData("100/0 100/5 100/0 0/100 0/100 0/100 0/100", true, false)]
    [InlineData("101/0 101/5 101/0 0/101 0/101 0/101 0/101", false, false)]
    [InlineData("10/0 10/4 10/0 0/10 0/10 0/10 0/10", false, false)]
    // One in five of the most the old number had, at either of the last two quarter-ends.
    [InlineData("25/0 10/0 10/0 0/10 0/10 5/10 0/10", false, true)]
    [InlineData("26/0 10/0 10/0 0/10 0/10 5/10 5/10", false, false)]
    [InlineData("10/0 10/0 10/0 0/10 9/10 4/10 4/10", false, false)]
    public void Compare_NumberInUse_NeedsFiveFilersAndAShareOfTheOldNumbers(
        string window,
        bool areHeldTogether,
        bool isUsedLate
    )
    {
        Report(window);

        var continuity = Compare();

        (continuity.AreHeldTogether, continuity.IsUsedLate)
            .Should()
            .Be((areHeldTogether, isUsedLate));
    }

    // Moved at the last quarter-end before the change: the pair is read from the one before it, so the
    // other number's filers there do not count as earlier use.
    [Theory]
    [InlineData("100/0 50/6 10/40 0/90 0/90 0/90 0/90", true, false)]
    [InlineData("101/0 50/6 10/40 0/90 0/90 0/90 0/90", false, true)]
    [InlineData("100/6 90/6 10/40 0/90 0/90 0/90 0/90", true, true)]
    public void Compare_HoldersMovedEarly_ReadsThatPairWhileHalfTheFilersWereLeft(
        string window,
        bool readsMoved,
        bool areHeldTogether
    )
    {
        Report(window);

        var continuity = Compare();

        (continuity.ReadsMoved, continuity.AreHeldTogether)
            .Should()
            .Be((readsMoved, areHeldTogether));
    }

    [Fact]
    public void Compare_FilersReportTheOldNumberAYearLater_AreCountedAndDecideNothing()
    {
        _old[Before] = Filers(30, Odd);
        _new[After] = Filers(30, Odd);
        _old[new(2025, 9, 30)] = Filers(8, Odd);

        var continuity = Compare();

        (continuity.LateFilers, continuity.LateQuarters).Should().Be((8, 1));
        continuity.IsUsedLate.Should().BeFalse();
        continuity.AreHeldTogether.Should().BeFalse();
    }

    [Fact]
    public void Compare_BothNumbersReportedSideBySide_AreHeldTogetherAndMovedBeforeTheWindow()
    {
        foreach (var quarter in Quarters)
        {
            _old[quarter] = Filers(20, Odd);
            _new[quarter] = Filers(40, Odd, 100);
        }

        var continuity = Compare();

        continuity.QuartersInUseBefore.Should().Be(2);
        continuity.IsUsedLate.Should().BeTrue();
        continuity.MovedOn.Should().Be(Quarters[0]);
        continuity.Moved.Should().BeNull("nothing earlier is known of the other number");
        continuity.ReadsMoved.Should().BeFalse();
    }

    [Fact]
    public void Compare_NobodyMoves_NamesNoQuarter()
    {
        _old[Before] = Filers(5, Odd);

        var continuity = Compare();

        continuity.MovedOn.Should().BeNull();
        continuity.Moved.Should().BeNull();
        continuity.Nominal.Shown.Should().BeFalse();
    }

    // The holders of a cancelled share are mostly gone, though a few keep their count by chance.
    [Theory]
    [InlineData(10, CancelledShareBar.Passed)]
    [InlineData(11, CancelledShareBar.NotPassed)]
    public void Compare_FewerThanHalfStay_DoesNotRuleOutACancelledShare(
        int before,
        CancelledShareBar expected
    )
    {
        _old[Before] = Filers(before, Odd);
        _new[After] = Filers(5, Odd);

        var figures = Compare().Nominal;

        figures.ShownForSuccession.Should().BeTrue();
        figures.CancelledShare.Should().Be(expected);
    }

    [Fact]
    public void Compare_EveryFilerAtAnotherRatio_TakesTheLargestPositionsInAnyOrder()
    {
        long[] old = [1001, 2003, 3007, 4009];
        long[] now = [2003, 6011, 12029, 20047];
        HolderContinuityFigures Figures(IEnumerable<int> order) =>
            HolderContinuityFigures.Compare(
                order.ToDictionary(filer => $"{filer}", filer => old[filer]),
                order.ToDictionary(filer => $"{filer}", filer => now[filer])
            );

        var figures = Figures([0, 1, 2, 3]);

        (figures.AtRatio, figures.Ratio).Should().Be((1, "20047/4009"));
        Figures([3, 2, 1, 0]).Should().Be(figures);
    }

    [Theory]
    [InlineData(44, false)]
    [InlineData(45, true)]
    public void IsReported_LastQuarterEndOfTheWindow_NeedsAnArchiveThatHoldsItsReports(
        int days,
        bool expected
    )
    {
        HolderContinuity
            .IsReported(Quarters, new DateOnly(2025, 6, 30).AddDays(days))
            .Should()
            .Be(expected);
        HolderContinuity.IsReported(Quarters, null).Should().BeFalse();
    }

    private static IReadOnlyList<DateOnly> Quarters =>
        UnrecordedCusipRule.ComparedQuarters(Before, new(2024, 9, 12), After);

    private HolderContinuity Compare() =>
        HolderContinuity.Compare(_old, _new, Before, After, Quarters);

    // "old/next" filers at each quarter-end of the window.
    private void Report(string window)
    {
        foreach (var (quarter, counts) in Quarters.Zip(window.Split(' ')))
        {
            var filers = counts.Split('/').Select(int.Parse).ToArray();
            _old[quarter] = Filers(filers[0], Odd);
            _new[quarter] = Filers(filers[1], Odd, 5000);
        }
    }

    private static long Odd(int filer) => 1003 + 200L * filer;

    private static Dictionary<string, long> Filers(
        int count,
        Func<int, long> shares,
        int first = 0
    ) => Enumerable.Range(0, count).ToDictionary(filer => $"{first + filer}", shares);
}

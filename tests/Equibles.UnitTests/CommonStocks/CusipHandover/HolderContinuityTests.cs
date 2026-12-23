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
    }

    [Theory]
    [InlineData(8, true)]
    [InlineData(4, false)]
    public void Compare_FilersReportTheOldNumberAYearLater_IsUsedLate(int filers, bool usedLate)
    {
        _old[Before] = Filers(30, Odd);
        _new[After] = Filers(30, Odd);
        _old[new(2025, 9, 30)] = Filers(filers, Odd);

        var continuity = Compare();

        continuity.LateFilers.Should().Be(filers);
        continuity.IsUsedLate.Should().Be(usedLate);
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

        continuity.QuartersTogether.Should().Be(Quarters.Count);
        continuity.AreHeldTogether.Should().BeTrue();
        continuity.MovedOn.Should().Be(Quarters[0]);
        continuity.Moved.Should().BeNull("nothing earlier is known of the other number");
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

    private static long Odd(int filer) => 1003 + 200L * filer;

    private static Dictionary<string, long> Filers(
        int count,
        Func<int, long> shares,
        int first = 0
    ) => Enumerable.Range(0, count).ToDictionary(filer => $"{first + filer}", shares);
}

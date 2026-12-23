using Equibles.Finra.BusinessLogic;
using Equibles.Sec.Data.Models;

namespace Equibles.UnitTests.Finra;

public class OverTheCounterLineStartRuleTests
{
    private const string Own = "641069406";
    private static readonly DateOnly First = new(2024, 5, 28);
    private static readonly DateOnly Last = new(2026, 11, 28);

    [Fact]
    public void Start_OneSpan_IsItsFirstDay() => Start().Should().Be(First);

    [Fact]
    public void Start_AnEarlierIdentifierThatEndedBefore_LeavesTheFirstDay() =>
        Start(Other(First.AddYears(-3), First.AddDays(-1))).Should().Be(First);

    [Theory]
    [InlineData(0)]
    [InlineData(40)]
    public void Start_AnIdentifierStillSettlingOnOrAfterTheFirstDay_MovesPastItsLastDay(int days) =>
        Start(Other(First.AddYears(-3), First.AddDays(days)))
            .Should()
            .Be(First.AddDays(days + 1));

    [Theory]
    [InlineData(0)]
    [InlineData(14)]
    public void Start_AnIdentifierSettlingAsLateAsTheLine_IsNone(int days) =>
        Start(Other(First.AddYears(1), Last.AddDays(days))).Should().BeNull();

    [Fact]
    public void Start_SeveralOtherIdentifiers_TheLastOneDecides() =>
        Start(
                Other(First.AddYears(-3), First.AddDays(9)),
                Other(First.AddYears(-2), First.AddDays(3))
            )
            .Should()
            .Be(First.AddDays(10));

    [Fact]
    public void Start_NoSpanOfItsOwn_IsNone() =>
        OverTheCounterLineStarts.Start(Own, [Other(First, Last)]).Should().BeNull();

    private static DateOnly? Start(params FailToDeliverCusipSpan[] others) =>
        OverTheCounterLineStarts.Start(Own, [Span(Own, First, Last), .. others]);

    private static FailToDeliverCusipSpan Other(DateOnly first, DateOnly last) =>
        Span($"{first.DayNumber:D9}", first, last);

    private static FailToDeliverCusipSpan Span(string cusip, DateOnly first, DateOnly last) =>
        new()
        {
            Cusip = cusip,
            Symbol = "SYMBL",
            FirstSettledOn = first,
            LastSettledOn = last,
        };
}

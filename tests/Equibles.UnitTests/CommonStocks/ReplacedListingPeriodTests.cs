using Equibles.CommonStocks.Data.Helpers;
using Xunit;

namespace Equibles.UnitTests.CommonStocks;

// Contract: the line that took over on 24 November 2026 answers for a request only when nothing in it asks for a date or
// a period from before that day; what cannot be placed is refused.
public class ReplacedListingPeriodTests
{
    private static readonly DateOnly ReplacedOn = new(2026, 11, 24);

    [Theory]
    [InlineData("", "", false)]
    [InlineData("startDate", "2020-01-01", false)]
    [InlineData("updatedSince", "2026-01-01T00:00:00Z", false)]
    [InlineData("endDate", "2026-11-24", false)]
    [InlineData("endDate", "2026-11-23", true)]
    [InlineData("ENDDATE", "2026-11-23", true)]
    [InlineData("endDate", "last week", true)]
    [InlineData("endDate", " ", false)]
    [InlineData("endDate", null, false)]
    [InlineData("asOf", "2026-11-23T23:00:00Z", true)]
    [InlineData("asOf", "2026-11-25T08:00:00Z", false)]
    [InlineData("periodEnd", "2026-06-30", true)]
    [InlineData("reportDate", "2026-12-31", false)]
    [InlineData("fiscalYear", "2026", true)]
    [InlineData("period", "Q4", true)]
    [InlineData("years", "5", false)]
    [InlineData("maxResults", "20", false)]
    [InlineData("query", "2026-06-30", true)]
    [InlineData("query", "dividend 2026-06-30", false)]
    public void IsBefore_OneArgument_IsHeldToTheDayTheLineTookOver(
        string name,
        string value,
        bool before
    ) =>
        ReplacedListingPeriod
            .IsBefore(ReplacedOn, [new("ticker", "XSTO:SVEAF"), new(name, value)])
            .Should()
            .Be(before);
}

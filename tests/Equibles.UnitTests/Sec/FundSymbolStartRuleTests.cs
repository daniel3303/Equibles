using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;

namespace Equibles.UnitTests.Sec;

public class FundSymbolStartRuleTests
{
    private static readonly DateOnly StartsOn = new(2024, 5, 4);
    private static readonly Guid Fund = Guid.NewGuid();
    private static readonly Guid Earlier = Guid.NewGuid();

    private static FailToDeliverCusipSpan Span(string cusip, DateOnly first, DateOnly last) =>
        new()
        {
            Cusip = cusip,
            Symbol = "FNDX",
            FirstSettledOn = first,
            LastSettledOn = last,
        };

    private static readonly FailToDeliverCusipSpan First = Span(
        "111111118",
        new(2018, 1, 10),
        new(2018, 6, 20)
    );
    private static readonly FailToDeliverCusipSpan Second = Span(
        "222222226",
        new(2019, 3, 1),
        new(2020, 6, 30)
    );

    private static ILookup<string, Guid> Issuers(params (string Cusip, Guid Issuer)[] claims) =>
        claims.ToLookup(claim => claim.Cusip, claim => claim.Issuer);

    [Fact]
    public void StartsOn_FirstTradingDay_LeavesTheGrace() =>
        FundSymbolStartRule.StartsOn(new DateOnly(2024, 6, 3)).Should().Be(StartsOn);

    [Theory]
    [InlineData(1, "2024-05-03", true)]
    [InlineData(1, "2024-05-04", false)]
    // A week starting six days before the start ends on it, so the weekly import admits it.
    [InlineData(7, "2024-04-27", true)]
    [InlineData(7, "2024-04-28", false)]
    public void FirstOwnDate_RowAtTheEdge_IsEarlyOnlyBeforeTheStart(
        int daysCovered,
        string date,
        bool early
    ) =>
        (DateOnly.Parse(date) < FundSymbolStartRule.FirstOwnDate(StartsOn, daysCovered))
            .Should()
            .Be(early);

    [Theory]
    [InlineData("2024-05-03", "2024-05-04", true)]
    [InlineData("2024-05-03", "2024-05-03", false)]
    [InlineData("2024-05-04", "2024-09-01", false)]
    public void IsContradicted_OnlyByANumberOnBothSidesOfTheStart(
        string first,
        string last,
        bool contradicted
    ) =>
        FundSymbolStartRule
            .IsContradicted(
                StartsOn,
                [First, Span("333333334", DateOnly.Parse(first), DateOnly.Parse(last))]
            )
            .Should()
            .Be(contradicted);

    [Fact]
    public void ContradictedFrom_TakesTheEarliestCrossingSpanLessTheGrace()
    {
        FundSymbolStartRule
            .ContradictedFrom(
                StartsOn,
                [
                    First,
                    Span("333333334", new(2024, 3, 31), new(2024, 9, 1)),
                    Span("444444442", new(2024, 4, 20), StartsOn),
                ]
            )
            .Should()
            .Be(new DateOnly(2024, 3, 1));
        FundSymbolStartRule.ContradictedFrom(StartsOn, [First]).Should().BeNull();
    }

    [Fact]
    public void EarlierSpans_KeepsOnlyThoseThatEndedBeforeTheStart() =>
        FundSymbolStartRule
            .EarlierSpans(
                StartsOn,
                [
                    First,
                    Span("333333334", new(2024, 1, 2), StartsOn.AddDays(-1)),
                    Span("444444442", StartsOn, new(2024, 9, 1)),
                ]
            )
            .Select(span => span.Cusip)
            .Should()
            .Equal("111111118", "333333334");

    [Fact]
    public void EarlierIssuer_EveryNumberIsOneIssuers_NamesIt() =>
        FundSymbolStartRule
            .EarlierIssuer(
                Fund,
                [First, Second],
                Issuers((First.Cusip, Earlier), (Second.Cusip, Earlier), (Second.Cusip, Earlier))
            )
            .Should()
            .Be(Earlier);

    [Fact]
    public void EarlierIssuer_SecondIssuer_NamesNone()
    {
        FundSymbolStartRule
            .EarlierIssuer(
                Fund,
                [First, Second],
                Issuers((First.Cusip, Earlier), (Second.Cusip, Guid.NewGuid()))
            )
            .Should()
            .BeNull();
        FundSymbolStartRule
            .EarlierIssuer(
                Fund,
                [First],
                Issuers((First.Cusip, Earlier), (First.Cusip, Guid.NewGuid()))
            )
            .Should()
            .BeNull("two issuers claim the one number");
    }

    [Fact]
    public void EarlierIssuer_UnresolvedNumber_NamesNone() =>
        FundSymbolStartRule
            .EarlierIssuer(Fund, [First, Second], Issuers((First.Cusip, Earlier)))
            .Should()
            .BeNull();

    [Fact]
    public void EarlierIssuer_TheFundItselfOrNoSpan_NamesNone()
    {
        FundSymbolStartRule
            .EarlierIssuer(Fund, [First], Issuers((First.Cusip, Fund)))
            .Should()
            .BeNull();
        FundSymbolStartRule.EarlierIssuer(Fund, [], Issuers()).Should().BeNull();
    }

    [Fact]
    public void TargetListing_OneExactSpelling_NamesIt()
    {
        var listing = Guid.NewGuid();
        FundSymbolStartRule
            .TargetListing("FND-X", [(listing, "FND-X"), (Guid.NewGuid(), "FNDX")])
            .Should()
            .Be(listing);
    }

    [Fact]
    public void TargetListing_NoneTwoOrOnlyWithoutSeparators_NamesNone()
    {
        FundSymbolStartRule.TargetListing("FNDX", []).Should().BeNull();
        FundSymbolStartRule
            .TargetListing("FNDX", [(Guid.NewGuid(), "FNDX"), (Guid.NewGuid(), "FNDX")])
            .Should()
            .BeNull();
        FundSymbolStartRule.TargetListing("FNDX", [(Guid.NewGuid(), "FND-X")]).Should().BeNull();
    }

    [Theory]
    [InlineData("2019-08-01", true, true)] // inside a span
    [InlineData("2020-07-30", true, true)] // thirty days after it
    [InlineData("2020-07-31", false, false)]
    [InlineData("2017-12-11", true, true)] // thirty days before the first
    [InlineData("2017-12-10", false, false)]
    [InlineData("2018-10-01", false, true)] // between the two
    public void IsCovered_FollowsEachSpanAndNeverTheGap(string date, bool covered, bool inHull)
    {
        var day = DateOnly.Parse(date);
        FundSymbolStartRule.IsCovered(day, [First, Second]).Should().Be(covered);
        FundSymbolStartRule.IsWithinHull(day, [First, Second]).Should().Be(inHull);
    }
}

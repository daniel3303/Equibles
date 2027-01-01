using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CorporateActions.Data.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.TestSupport;

namespace Equibles.UnitTests.Holdings;

public class LateCusipQuarterServiceSplitEventsTests
{
    private static readonly Guid Main = Guid.NewGuid();
    private static readonly Guid Another = Guid.NewGuid();
    private static readonly DateOnly Day = new(2024, 6, 13);

    [Fact]
    public void ReadSplitEvents_StoredRows_GivesTheExpectedEvents()
    {
        var expected = LateCusipFixture.SplitEvents();
        var rows = LateCusipFixture.SplitRows().ToLookup(row => row.Key);

        foreach (var candidate in rows)
        {
            foreach (var row in candidate)
                row.Split.EquityListingId = Main;
            LateCusipQuarterService
                .ReadSplitEvents(candidate.Select(row => row.Split).ToList(), Main)
                .Should()
                .Equal(expected[candidate.Key], candidate.Key);
        }
        expected.Should().OnlyContain(candidate => rows.Contains(candidate.Key));
    }

    [Fact]
    public void ReadSplitEvents_RowsOfOneEventAgree_GivesItOnceOnItsFirstDay()
    {
        Read(
                Split(Day.AddDays(3), 1, 35),
                Split(Day, 2, 70, StockSplitShareCountEvidence.Confirmed),
                Split(Day.AddDays(60), 1, 15)
            )
            .Should()
            .Equal(
                new(Day, 1m / 35, true),
                new LateCusipSplitEvent(Day.AddDays(60), 1m / 15, false)
            );
    }

    [Theory]
    [InlineData(30, 1)]
    [InlineData(0, 35)]
    public void ReadSplitEvents_RowsDisagreeOrOneHasNoRatio_GivesNoRatio(
        int numerator,
        int denominator
    )
    {
        Read(Split(Day, 1, 35), Split(Day.AddDays(3), numerator, denominator))
            .Should()
            .Equal(new LateCusipSplitEvent(Day, null, false));
    }

    // The outer two are sixteen days apart, and one split only through the row between them. Read as two,
    // one for ten would become one for a hundred.
    [Theory]
    [InlineData(true, null)]
    [InlineData(true, StockSplitShareCountEvidence.Confirmed)]
    [InlineData(true, StockSplitShareCountEvidence.Contradicted)]
    [InlineData(false, StockSplitShareCountEvidence.Contradicted)]
    public void ReadSplitEvents_RowThatLinksTheEventIsLeftOut_StillGivesItOnce(
        bool isAnotherListing,
        StockSplitShareCountEvidence? evidence
    )
    {
        var first = new DateOnly(2024, 6, 1);

        Read(
                Split(first, 1, 10),
                Split(first.AddDays(8), 1, 10, evidence, isAnotherListing ? Another : Main),
                Split(first.AddDays(16), 1, 10)
            )
            .Should()
            .Equal(new LateCusipSplitEvent(first, 1m / 10, false));
    }

    // Without a row between them the same two are two splits.
    [Fact]
    public void ReadSplitEvents_RowsFartherApartThanOneEvent_GivesBoth()
    {
        var first = new DateOnly(2024, 6, 1);

        Read(Split(first, 1, 10), Split(first.AddDays(16), 1, 10))
            .Should()
            .Equal(
                new LateCusipSplitEvent(first, 1m / 10, false),
                new LateCusipSplitEvent(first.AddDays(16), 1m / 10, false)
            );
    }

    [Fact]
    public void ReadSplitEvents_RowsOfAnotherListing_CountWhenConfirmedOnly()
    {
        var later = Day.AddDays(60);
        Read(
                Split(Day, 1, 35, listing: Another),
                Split(later, 1, 15, StockSplitShareCountEvidence.Confirmed, Another)
            )
            .Should()
            .Equal(new LateCusipSplitEvent(later, 1m / 15, true));
    }

    [Fact]
    public void ReadSplitEvents_UnjudgedRowWithoutAListing_IsAnEventOfItsOwnWithoutARatio()
    {
        var unlisted = Split(Day, 1, 35);
        unlisted.EquityListingId = null;
        var refuted = Split(Day, 1, 35, StockSplitShareCountEvidence.Contradicted);
        refuted.EquityListingId = null;

        Read(Split(Day, 1, 35), unlisted, refuted)
            .Should()
            .BeEquivalentTo(
                new LateCusipSplitEvent[] { new(Day, 1m / 35, false), new(Day, null, false) }
            );
    }

    private static List<LateCusipSplitEvent> Read(params StockSplit[] rows) =>
        LateCusipQuarterService.ReadSplitEvents(rows, Main);

    private static StockSplit Split(
        DateOnly day,
        decimal numerator,
        decimal denominator,
        StockSplitShareCountEvidence? evidence = null,
        Guid? listing = null
    ) =>
        new()
        {
            EquityListingId = listing ?? Main,
            EffectiveDate = day,
            Numerator = numerator,
            Denominator = denominator,
            ShareCountEvidence = evidence,
        };
}

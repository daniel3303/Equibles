using Equibles.Prices.Data.Prices;

namespace Equibles.UnitTests.Prices;

public class CopiedBarEvidenceTests
{
    [Theory]
    [InlineData(true, true, 25)]
    [InlineData(true, false, 0)]
    [InlineData(false, true, 0)]
    public void CopiedDates_WithheldOpens_MatchOnlyWhenBothSeriesWithholdThem(
        bool ownWithheld,
        bool holderWithheld,
        int copied
    )
    {
        CopiedBarEvidence
            .CopiedDates(Series(ownWithheld), Series(holderWithheld), [1m])
            .Should()
            .HaveCount(copied);
    }

    private static List<CopiedBarEvidence.Bar> Series(bool withheld) =>
        Enumerable
            .Range(0, 25)
            .Select(day => new CopiedBarEvidence.Bar(
                new DateOnly(2026, 1, 1).AddDays(day),
                withheld ? null : 10m + day,
                11m + day,
                9m + day,
                10.5m + day
            ))
            .ToList();
}

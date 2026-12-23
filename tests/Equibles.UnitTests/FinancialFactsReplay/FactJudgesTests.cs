using Equibles.FinancialFactsReplay;
using Equibles.Integrations.Sec.Models.Responses;

namespace Equibles.UnitTests.FinancialFactsReplay;

// The replay gate's scale judges: an annual flow is placed by the quarters inside it, a figure
// judges disagree on stays unjudged.
public class FactJudgesTests
{
    private static readonly int QuarterSum = FactJudges.Names.ToList().IndexOf("quarter-sum");

    [Theory]
    [InlineData(-16_000_000, Verdict.Plausible)]
    [InlineData(-16_000_000_000, Verdict.Implausible)]
    [InlineData(-16_000, Verdict.Implausible)]
    [InlineData(-160_000_000, Verdict.Unknown)]
    public void Judge_AnnualLossAgainstThreeQuarterlyLosses_PlacesItsScale(
        long annual,
        Verdict expected
    )
    {
        var filer = Filer(annual);
        var judges = new FactJudges(filer);

        var verdicts = judges.Judge(filer.Facts.Single(f => f.Value == annual));

        verdicts[QuarterSum].Should().Be(expected);
    }

    [Fact]
    public void Combine_JudgesDisagree_LeavesTheFigureUnknownAsAConflict()
    {
        var combined = FactJudges.Combine(
            [Verdict.Plausible, Verdict.Unknown, Verdict.Implausible],
            out var conflict
        );

        combined.Should().Be(Verdict.Unknown);
        conflict.Should().BeTrue();
    }

    // Quarterly losses of 3M, 4M and 5M, each stated by its 10-Q, and the year in the 10-K.
    private static Filer Filer(long annual)
    {
        var values = new List<CompanyFactValue>
        {
            Value(2025, 1, 1, 2025, 3, 31, -3_000_000m, "0000000001-25-000001"),
            Value(2025, 4, 1, 2025, 6, 30, -4_000_000m, "0000000001-25-000002"),
            Value(2025, 7, 1, 2025, 9, 30, -5_000_000m, "0000000001-25-000003"),
            Value(2025, 1, 1, 2025, 12, 31, annual, "0000000001-26-000001"),
        };
        var response = new CompanyFactsResponse
        {
            Cik = 1,
            EntityName = "Test filer",
            Facts = new()
            {
                ["us-gaap"] = new()
                {
                    ["NetIncomeLoss"] = new() { Units = new() { ["USD"] = values } },
                },
            },
        };
        return CompanyFactsCorpus.Build("CIK0000000001.json", response);
    }

    private static CompanyFactValue Value(
        int startYear,
        int startMonth,
        int startDay,
        int endYear,
        int endMonth,
        int endDay,
        decimal value,
        string accession
    ) =>
        new()
        {
            Start = new DateOnly(startYear, startMonth, startDay),
            End = new DateOnly(endYear, endMonth, endDay),
            Val = value,
            Accn = accession,
            Form = "10-Q",
            Filed = new DateOnly(2026, 2, 15),
        };
}

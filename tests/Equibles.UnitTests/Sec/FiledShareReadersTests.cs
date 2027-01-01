using Equibles.Sec.FinancialFacts.BusinessLogic;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The readers that judge another figure by a stored weighted share count, and so decide differently where
/// <see cref="FiledShareFigures"/> stores an IFRS count at its proven size.
/// </summary>
public class FiledShareReadersTests
{
    // A cover page a thousand times too large used to be kept because the filings' averages were off by as much.
    [Theory]
    [InlineData(1_000_000_000_000, 1_000_000_000_000)]
    [InlineData(1_000_000_000, 1_000_000_000)]
    public void CoverPageShareScale_ReadsTheCoverAtTheSizeOfTheStoredAverage(
        long average,
        long expected
    )
    {
        var cover = new FiledShareStatement(
            "0000000001-25-000001",
            new DateOnly(2025, 4, 30),
            new DateOnly(2025, 5, 5),
            1_000_000_000_000m
        );
        var earlier = new FiledShareStatement(
            "0000000001-24-000001",
            new DateOnly(2024, 4, 30),
            new DateOnly(2024, 5, 5),
            1_000_000_000m
        );
        FiledShareStatement[] averages =
        [
            cover with
            {
                AsOf = new DateOnly(2025, 3, 31),
                Shares = average,
            },
            earlier with
            {
                AsOf = new DateOnly(2024, 3, 31),
            },
        ];

        new CoverPageShareScale([cover, earlier], averages, []).Read(cover).Should().Be(expected);
    }

    // A company that also files with the SEC: the European report's 2,290 is its annual report's 2.29 a thousand times
    // over. Counts a thousand times apart read as a consolidation and leave the figure open.
    [Theory]
    [InlineData(50_000, PerShareScaleProof.None, 2_290)]
    [InlineData(50_000_000, PerShareScaleProof.OtherFiling, 2.29)]
    public void PerShareScale_IsProvenByTheSecFilingWithTheStoredCount(
        long shares,
        PerShareScaleProof proof,
        double expected
    )
    {
        var end = new DateOnly(2025, 12, 31);
        var verdict = PerShareScale
            .Judge(
                [
                    new PerShareScaleCandidate(
                        PerShareScaleFault.FiledScale,
                        "BasicEarningsLossPerShare",
                        "EUR/shares",
                        new DateOnly(2025, 1, 1),
                        end,
                        2_290m,
                        3,
                        new DateOnly(2026, 3, 31),
                        50_000_000m,
                        PerShareScaleProduct.Silent,
                        [
                            new PerShareScaleWitness(
                                "0000000001-26-000001",
                                new DateOnly(2026, 3, 31),
                                end,
                                2.29m,
                                shares,
                                IsTaggedReport: false
                            ),
                        ]
                    ),
                ],
                []
            )
            .Should()
            .ContainSingle()
            .Subject;

        verdict.Proof.Should().Be(proof);
        (verdict.IsCorrected ? verdict.Corrected : verdict.Candidate.Value)
            .Should()
            .Be((decimal)expected);
    }
}

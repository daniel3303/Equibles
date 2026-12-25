using Equibles.CorporateActions.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using static Equibles.UnitTests.Sec.RecordedShareReport;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// What a cover page is worth after an earlier one was proven wrong, when its own report proves nothing: the reports
/// in the order they were filed, the one in question last. The company has 80 million shares in outside hands.
/// </summary>
public class CoverPageTrailTests
{
    private const string ClassA = "us-gaap:CommonClassAMember";
    private const string ClassB = "us-gaap:CommonClassBMember";

    // The cover page repeats the issued shares, a fifth of which the company holds itself.
    private static RecordedShareReport[] OwnSharesProven =>
        [
            TenQ("2025-05-08", "2025-03-31")
                .Cover(100_000_000)
                .Issued(100_000_000)
                .Own(20_000_000)
                .Average(80_000_000),
            TenQ("2025-08-07", "2025-06-30")
                .Cover(100_000_000)
                .Issued(100_000_000)
                .Own(20_000_000)
                .Average(80_000_000),
        ];

    // The cover page counts class A alone.
    private static RecordedShareReport[] ClassLeftOutProven =>
        [
            TenQ("2025-08-07", "2025-06-30")
                .Cover(60_000_000)
                .Outstanding(60_000_000, ClassA)
                .Outstanding(20_000_000, ClassB)
                .Average(80_000_000),
        ];

    // The 10-Q after the proof, without a figure that a proof could use.
    private static RecordedShareReport NextQuarter => TenQ("2025-11-06", "2025-09-30");

    private static RecordedShareReport NextAnnual => TenK("2026-02-26", "2025-12-31");

    // ---- Into the unproven state ------------------------------------------------------------------------------------

    [Fact]
    public void Finding_ReportNoLongerStatesTheOwnShares_IsUnproven() =>
        Unproven([.. OwnSharesProven, NextQuarter.Cover(101_000_000).Issued(101_000_000)])
            .Should()
            .Be(
                new UnprovenShareCount(
                    ShareCountCorrectionReason.OwnShares,
                    CoverShares: 101_000_000,
                    MovedShares: 20_000_000,
                    ProvenAsOf: new DateOnly(2025, 8, 2)
                )
            );

    [Fact]
    public void Finding_ReportNoLongerStatesTheAverageBesideTheGroupsBlock_IsUnproven() =>
        Reason(
                TenQ("2025-05-08", "2025-03-31").Cover(100_000_000).Outstanding(80_000_000),
                TenK("2025-08-07", "2025-06-30")
                    .Cover(100_000_000)
                    .Outstanding(80_000_000)
                    .HeldBy("test:SubsidiaryMember", 20_000_000)
                    .Average(80_000_000),
                NextQuarter.Cover(101_000_000).Outstanding(81_000_000)
            )
            .Should()
            .Be(ShareCountCorrectionReason.GroupHeldShares);

    [Fact]
    public void Finding_ReportNoLongerStatesTheTrust_IsUnproven() =>
        Reason(
                TenQ("2025-05-08", "2025-03-31")
                    .Cover(100_000_000)
                    .Issued(100_000_000)
                    .Average(80_000_000),
                TenK("2025-08-07", "2025-06-30")
                    .Cover(100_000_000)
                    .Issued(100_000_000)
                    .Trust(20_000_000)
                    .TrustAmount(500_000)
                    .Average(80_000_000),
                NextQuarter.Cover(100_000_000).Issued(100_000_000).Average(80_000_000)
            )
            .Should()
            .Be(ShareCountCorrectionReason.EmployeeTrust);

    [Fact]
    public void Finding_SheetNoLongerStatesTheClassesApart_IsUnproven() =>
        Unproven([.. ClassLeftOutProven, NextQuarter.Cover(61_000_000).Outstanding(81_000_000)])
            .Should()
            .Be(
                new UnprovenShareCount(
                    ShareCountCorrectionReason.ClassLeftOut,
                    CoverShares: 61_000_000,
                    MovedShares: 20_000_000,
                    ProvenAsOf: new DateOnly(2025, 8, 2)
                )
            );

    // An amendment is a report of its own day: a quarter's cover page comes back with it, without the balance sheet.
    [Fact]
    public void Finding_AmendmentRepeatsTheCoverPageAlone_IsUnproven() =>
        Unproven([.. OwnSharesProven, TenKa("2025-10-28", "2025-06-30").Cover(100_000_000)])
            .Should()
            .NotBeNull();

    [Fact]
    public void Finding_CoverCountsOneOfTwoClassesOfAboutTheSameSize_IsUnprovenByItself() =>
        Unproven(
                NextQuarter
                    .Cover(40_000_000)
                    .Outstanding(40_000_000, ClassA)
                    .Outstanding(45_000_000, ClassB)
                    .Average(85_000_000)
            )
            .Should()
            .Be(
                new UnprovenShareCount(
                    ShareCountCorrectionReason.ClassLeftOut,
                    CoverShares: 40_000_000,
                    MovedShares: 45_000_000,
                    ProvenAsOf: null
                )
            );

    [Fact]
    public void Finding_NoProofBefore_KeepsTheCount() =>
        Finding(OwnSharesProven[0], NextQuarter.Cover(101_000_000).Issued(101_000_000))
            .Should()
            .BeNull();

    // ---- While it lasts ---------------------------------------------------------------------------------------------

    [Fact]
    public void Finding_CoverWithinThreePercentOfTheLastRightCount_CountsWithoutEndingTheState()
    {
        var atTheRightCount = NextQuarter.Cover(97_500_000);

        Finding([.. SmallBlockProven, atTheRightCount]).Should().BeNull();
        Finding([.. SmallBlockProven, atTheRightCount, NextAnnual.Cover(100_000_000)])
            .Unproven.Should()
            .NotBeNull();
    }

    // Five million own shares: half of them is within 3% of the right count.
    private static RecordedShareReport[] SmallBlockProven =>
        [
            TenQ("2025-05-08", "2025-03-31")
                .Cover(100_000_000)
                .Issued(100_000_000)
                .Own(5_000_000)
                .Average(95_000_000),
            TenQ("2025-08-07", "2025-06-30")
                .Cover(100_000_000)
                .Issued(100_000_000)
                .Own(5_000_000)
                .Average(95_000_000),
        ];

    [Fact]
    public void Finding_CoverFarAboveTheWrongCount_CountsWithoutEndingTheState()
    {
        // The company sold more than half as many shares as were wrong.
        var afterTheSale = NextQuarter.Cover(111_000_000);

        Finding([.. OwnSharesProven, afterTheSale]).Should().BeNull();
        Finding([.. OwnSharesProven, afterTheSale, NextAnnual.Cover(100_000_000)])
            .Unproven.Should()
            .NotBeNull();
    }

    [Fact]
    public void Finding_CoverNamesEveryClassOnce_CountsAndRefreshesTheLastProof()
    {
        var named = NextQuarter.Cover(62_000_000, ClassA).Cover(30_000_000, ClassB);

        Finding([.. ClassLeftOutProven, named]).Should().BeNull();
        Unproven([.. ClassLeftOutProven, named, NextAnnual.Cover(63_000_000)])
            .Should()
            .Be(
                new UnprovenShareCount(
                    ShareCountCorrectionReason.ClassLeftOut,
                    CoverShares: 63_000_000,
                    MovedShares: 30_000_000,
                    ProvenAsOf: new DateOnly(2025, 11, 1)
                )
            );
    }

    [Fact]
    public void Finding_SheetStillCountsTheClassAndTheYearsAverageEqualsTheCover_IsUnproven() =>
        // The average of the whole year can lie at the cover page's count while a class is missing from it.
        Unproven([
                .. ClassLeftOutProven,
                NextAnnual
                    .Cover(61_000_000)
                    .Outstanding(61_000_000, ClassA)
                    .Outstanding(20_000_000, ClassB)
                    .Average(61_000_000),
            ])
            .Should()
            .NotBeNull();

    // ---- Out of it --------------------------------------------------------------------------------------------------

    [Fact]
    public void Finding_ReportProvesTheCountAgain_IsCorrected() =>
        Finding([
            .. OwnSharesProven,
            NextQuarter.Cover(100_000_000).Issued(100_000_000),
            NextAnnual
                .Cover(100_000_000)
                .Issued(100_000_000)
                .Outstanding(79_000_000)
                .Own(21_000_000)
                .Average(79_000_000),
            TenQ("2026-05-07", "2026-03-31")
                .Cover(100_000_000)
                .Issued(100_000_000)
                .Outstanding(79_000_000)
                .Own(21_000_000)
                .Average(79_000_000),
        ])
            .Correction.Shares.Should()
            .Be(79_000_000);

    [Fact]
    public void Finding_CoverNearerToTheLastRightCount_EndsTheState()
    {
        var withoutTheOwnShares = NextQuarter.Cover(89_000_000);

        Finding([.. OwnSharesProven, withoutTheOwnShares]).Should().BeNull();
        Finding([.. OwnSharesProven, withoutTheOwnShares, NextAnnual.Cover(100_000_000)])
            .Should()
            .BeNull();
    }

    [Fact]
    public void Finding_AverageComesToTheCoversCount_EndsTheState()
    {
        var sold = NextQuarter.Cover(100_000_000).Average(97_000_000);

        Finding([.. OwnSharesProven, sold]).Should().BeNull();
        Finding([.. OwnSharesProven, sold, NextAnnual.Cover(100_000_000)]).Should().BeNull();
    }

    [Fact]
    public void Finding_SheetStatesNoOwnShares_EndsTheState()
    {
        var sold = NextQuarter.Cover(100_000_000).Issued(100_000_000).Own(0).Average(82_000_000);

        Finding([.. OwnSharesProven, sold]).Should().BeNull();
        Finding([.. OwnSharesProven, sold, NextAnnual.Cover(100_000_000)]).Should().BeNull();
    }

    [Fact]
    public void Finding_SheetStatesNoShareOfTheClass_EndsTheState()
    {
        var converted = NextQuarter
            .Cover(62_000_000)
            .Outstanding(62_000_000, ClassA)
            .Outstanding(0, ClassB)
            .Average(80_000_000);

        Finding([.. ClassLeftOutProven, converted]).Should().BeNull();
        Finding([.. ClassLeftOutProven, converted, NextAnnual.Cover(62_000_000)]).Should().BeNull();
    }

    // The class was converted, or bought back, between the day of the sheet and the day of the cover page: the sheet
    // still counts it and the cover page is right.
    [Theory]
    [InlineData(80_000_000, false)] // one share of class A for each of class B
    [InlineData(80_000_000, true)]
    [InlineData(62_000_000, true)] // the company bought class B back
    public void Finding_ClassWasConvertedAfterTheSheet_KeepsTheCoversCount(
        long cover,
        bool statesNoneOfTheClass
    )
    {
        var report = NextQuarter
            .Cover(cover, ClassA)
            .Outstanding(60_000_000, ClassA)
            .Outstanding(20_000_000, ClassB)
            .Average(80_000_000);
        if (statesNoneOfTheClass)
            report.Cover(0, ClassB);

        Finding([.. ClassLeftOutProven, report]).Should().BeNull();
    }

    // ---- The same shares ---------------------------------------------------------------------------------------------

    // Class A is a fifth of the company here, so a right count after the consolidation looks like the old cover page.
    [Theory]
    [InlineData(40_000_000, null)]
    [InlineData(8_000_000, 32_000_000)]
    public void Finding_SharesWereConsolidatedSinceTheProof_ComparesBothOnTheNewBasis(
        long cover,
        int? moved
    )
    {
        StockSplit[] oneForTwo =
        [
            new()
            {
                EffectiveDate = new DateOnly(2025, 9, 15),
                Numerator = 1,
                Denominator = 2,
            },
        ];
        RecordedShareReport[] reports =
        [
            TenQ("2025-08-07", "2025-06-30")
                .Cover(16_000_000)
                .Outstanding(16_000_000, ClassA)
                .Outstanding(64_000_000, ClassB)
                .Average(80_000_000),
            NextQuarter.Cover(cover),
        ];

        (Trail(reports).Finding(oneForTwo)?.Unproven?.MovedShares).Should().Be(moved);
    }

    [Theory]
    [InlineData("2028-03-30", true)]
    [InlineData("2028-03-31", false)]
    public void Finding_ProofLeavesTheWindow_NoLongerBearsOnTheCount(
        string filed,
        bool isUnproven
    ) =>
        (Finding([.. OwnSharesProven, TenQ(filed, filed).Cover(100_000_000)]) != null)
            .Should()
            .Be(isUnproven);

    private static UnprovenShareCount Unproven(params RecordedShareReport[] reports) =>
        Finding(reports)?.Unproven;

    private static ShareCountCorrectionReason? Reason(params RecordedShareReport[] reports) =>
        Unproven(reports)?.Reason;

    private static ShareCountFinding Finding(params RecordedShareReport[] reports) =>
        Trail(reports).Finding([]);

    private static CoverPageTrail Trail(RecordedShareReport[] reports)
    {
        var filed = reports
            .Select(report => new ReportShareFigures(report.Report, report.Figures))
            .ToList();
        var notCommon = new HashSet<string>();
        return CoverPageTrail.Of(
            new(filed[^1].Report, reports[^1].CoverDate, filed[^1].Cover(notCommon).Values.Sum()),
            filed,
            notCommon
        );
    }
}

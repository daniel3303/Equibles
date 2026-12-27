using Equibles.Sec.FinancialFacts.BusinessLogic;
using static Equibles.UnitTests.Sec.RecordedShareReport;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Cover pages whose count is not the common stock of outside owners, and cover pages that only look like one: the
/// report that states the count, then the one before. Where a company is named, the figures are the ones it filed.
/// </summary>
public class OutsideOwnersShareCountTests
{
    private const string ClassA = "us-gaap:CommonClassAMember";
    private const string ClassB = "us-gaap:CommonClassBMember";
    private const string ClassC = "us-gaap:CommonClassCMember";

    [Fact]
    public void Of_CoverTurnsFromTheNetCountToTheIssuedShares_TakesTheOwnSharesOff() =>
        // ESCO Technologies. Its sheet has no line for the outstanding shares.
        Correct(
                TenK("2026-11-30", "2026-09-30")
                    .Cover(31_012_335)
                    .Issued(30_968_909)
                    .Own(5_056_771)
                    .Average(25_892_000),
                TenQ("2026-08-10", "2026-06-30")
                    .Cover(25_907_567)
                    .Issued(30_964_140)
                    .Own(5_056_771)
                    .Average(25_907_000)
            )
            .Should()
            .Be(
                new ShareCountCorrection(
                    ShareCountCorrectionReason.OwnShares,
                    CoverShares: 31_012_335,
                    MovedShares: 5_056_771,
                    Shares: 25_955_564,
                    IssuedShares: 30_968_909,
                    BasicAverage: 25_892_000
                )
            );

    [Fact]
    public void Of_TwoCoversRepeatTheIssuedSharesOfEachClass_TakesTheOwnSharesOfEachOff() =>
        // Security National Financial. Its sheet calls the issued shares outstanding.
        Corrected(
                TenQ("2026-11-09", "2026-09-30")
                    .Cover(23_611_549, ClassA)
                    .Cover(3_787_680, ClassC)
                    .Issued(23_589_478, ClassA)
                    .Issued(3_787_811, ClassC)
                    .Outstanding(23_589_478, ClassA)
                    .Outstanding(3_787_811, ClassC)
                    .Own(1_199_042, ClassA)
                    .Own(117_184, ClassC)
                    .Average(26_058_994),
                TenQ("2026-08-10", "2026-06-30")
                    .Cover(23_588_157, ClassA)
                    .Cover(3_789_132, ClassC)
                    .Issued(23_583_948, ClassA)
                    .Issued(3_789_130, ClassC)
                    .Outstanding(23_583_948, ClassA)
                    .Outstanding(3_789_130, ClassC)
                    .Own(1_221_516, ClassA)
                    .Own(117_184, ClassC)
                    .Average(26_040_005)
            )
            .Should()
            .Be(26_083_003);

    [Fact]
    public void Of_NewSharesPullTheAverageBelowAFiledNetCount_StillTakesTheOwnSharesOff() =>
        // NetSol Technologies: the average stands 1.36 times the own shares below the cover page.
        Corrected(
                TenQ("2018-02-13", "2017-12-31")
                    .Cover(11_395_401)
                    .Issued(11_395_401)
                    .Outstanding(11_221_347)
                    .Own(174_054)
                    .Average(11_159_075),
                TenQ("2017-11-09", "2017-09-30")
                    .Cover(11_333_129)
                    .Issued(11_333_129)
                    .Outstanding(11_186_570)
                    .Own(146_559)
                    .Average(11_099_113)
            )
            .Should()
            .Be(11_221_347);

    [Fact]
    public void Of_AsManySharesSoldAsTheCompanyOwns_KeepsTheCount() =>
        // Civista Bancshares sold 3.8M shares after the quarter, about as many as it had bought back before.
        Corrected(
                TenQ("2025-08-06", "2025-06-30")
                    .Cover(19_312_879)
                    .Issued(19_389_878)
                    .Own(3_860_536)
                    .Average(15_427_798),
                TenQ("2025-05-07", "2025-03-31")
                    .Cover(15_519_072)
                    .Issued(19_379_608)
                    .Own(3_860_536)
                    .Average(15_422_102)
            )
            .Should()
            .BeNull();

    [Fact]
    public void Of_SheetStatesAnotherOutstandingCount_KeepsTheCount() =>
        // HF Foods moved its own shares to the sellers of a company it bought, and its cover page counts them since.
        Corrected(
                TenQ("2026-11-09", "2026-09-30")
                    .Cover(55_602_816)
                    .Issued(55_602_816)
                    .Outstanding(53_900_945)
                    .Own(1_571_895)
                    .Average(53_900_945),
                TenQ("2026-08-10", "2026-06-30")
                    .Cover(53_900_945)
                    .Issued(55_472_840)
                    .Outstanding(53_900_945)
                    .Own(1_571_895)
                    .Average(53_429_826)
            )
            .Should()
            .BeNull();

    [Fact]
    public void Of_OnlyAnOutstandingCount_IsNoIssuedCount() =>
        // The own shares are out of an outstanding count already, wherever the average stands.
        Corrected(
                TenQ("2026-11-03", "2026-09-30")
                    .Cover(90_000_000)
                    .Outstanding(90_000_000)
                    .Own(20_000_000)
                    .Average(70_000_000),
                TenQ("2026-08-04", "2026-06-30")
                    .Cover(90_000_000)
                    .Outstanding(90_000_000)
                    .Own(20_000_000)
                    .Average(70_000_000)
            )
            .Should()
            .BeNull();

    [Fact]
    public void Of_AverageLowForAnotherReason_KeepsTheCount() =>
        // Monroe Federal Bancorp: 34,087 plan shares not yet given out are missing from the average, while the 21,000 own
        // shares stand in the trust of a deferred compensation plan and are counted in it.
        Corrected(
                TenQ("2025-08-13", "2025-06-30")
                    .Cover(526_438)
                    .Issued(526_438)
                    .Own(21_000)
                    .Trust(21_000)
                    .Average(492_126),
                TenK("2025-07-03", "2025-03-31")
                    .Cover(526_438)
                    .Issued(526_438)
                    .Own(21_000)
                    .Trust(21_000)
                    .Average(491_163)
            )
            .Should()
            .BeNull();

    [Fact]
    public void Of_SheetCallsTheIssuedSharesOutstandingAndOneAverageDisagrees_KeepsTheCount() =>
        // CarParts.com: the average of the quarter before stood 1.29 times the own shares below its cover page.
        Corrected(
                TenQ("2026-10-30", "2026-10-03")
                    .Cover(8_088_082)
                    .Issued(8_070_000)
                    .Outstanding(8_070_000)
                    .Own(378_000)
                    .Average(7_697_000),
                TenQ("2026-08-07", "2026-07-04")
                    .Cover(8_065_432)
                    .Issued(8_058_000)
                    .Outstanding(8_058_000)
                    .Own(378_000)
                    .Average(7_579_000)
            )
            .Should()
            .BeNull();

    [Fact]
    public void Of_NoReportAboutAQuarterBefore_KeepsTheCount() =>
        // A cover page nine months older says nothing about how the company counts today.
        Corrected(
                TenK("2026-11-30", "2026-09-30")
                    .Cover(31_012_335)
                    .Issued(30_968_909)
                    .Own(5_056_771)
                    .Average(25_892_000),
                TenQ("2026-02-09", "2025-12-31")
                    .Cover(25_880_000)
                    .Issued(30_936_771)
                    .Own(5_056_771)
                    .Average(25_880_000)
            )
            .Should()
            .BeNull();

    [Fact]
    public void Of_CountIsNotTheOneOnTheCoverPage_IsNotJudged() =>
        OutsideOwnersShareCount
            .Of(
                History(
                    TenK("2026-11-30", "2026-09-30")
                        .Cover(31_012_335)
                        .Issued(30_968_909)
                        .Own(5_056_771)
                        .Average(25_892_000),
                    TenQ("2026-08-10", "2026-06-30")
                        .Cover(25_907_567)
                        .Issued(30_964_140)
                        .Own(5_056_771)
                        .Average(25_907_000)
                ),
                31_012
            )
            .Should()
            .BeNull();

    [Fact]
    public void Of_ReportStatesTheBlockASubsidiaryHolds_TakesItOff() =>
        // Astrana Health: a medical group it consolidates holds the block. The other member adds own shares to it.
        Correct(
                TenQ("2026-11-06", "2026-09-30")
                    .Cover(55_800_063)
                    .Issued(49_320_378)
                    .Own(10_724_258)
                    .HeldBy("asth:AlliedPacificOfCaliforniaIPAMember", 6_132_802)
                    .HeldBy("asth:CompanyAndAPCMember", 10_724_258)
                    .Average(49_230_686),
                TenQ("2026-08-10", "2026-06-30")
                    .Cover(55_737_168)
                    .Issued(49_226_943)
                    .Own(10_695_758)
                    .HeldBy("asth:AlliedPacificOfCaliforniaIPAMember", 6_132_802)
                    .HeldBy("asth:CompanyAndAPCMember", 10_695_758)
                    .Average(49_115_835)
            )
            .Should()
            .Be(
                new ShareCountCorrection(
                    ShareCountCorrectionReason.GroupHeldShares,
                    CoverShares: 55_800_063,
                    MovedShares: 6_132_802,
                    Shares: 49_667_261,
                    BasicAverage: 49_230_686
                )
            );

    [Fact]
    public void Of_LastAnnualReportStatesTheBlockAndEveryGapRepeatsIt_TakesItOff() =>
        // PG&E: its utility company holds the block, which only the annual report states.
        Corrected(
                TenQ("2026-07-23", "2026-06-30")
                    .Cover(2_680_110_496)
                    .Outstanding(2_202_366_726)
                    .Average(2_202_000_000),
                TenQ("2026-04-23", "2026-03-31")
                    .Cover(2_679_968_318)
                    .Outstanding(2_202_224_728)
                    .Average(2_199_000_000),
                TenK("2026-02-12", "2025-12-31")
                    .Cover(2_675_711_544)
                    .Outstanding(2_197_942_874)
                    .OwnedBy("pcg:PacificGasElectricCoMember", 477_743_590)
                    .Average(2_197_000_000)
            )
            .Should()
            .Be(2_202_366_906);

    [Fact]
    public void Of_ANewerAnnualReportNoLongerStatesTheBlock_KeepsTheCount() =>
        // PG&E a year before: the block is known only from the annual report before the last.
        Corrected(
                TenQ("2025-04-24", "2025-03-31")
                    .Cover(2_675_428_603)
                    .Outstanding(2_197_685_013)
                    .Average(2_195_000_000),
                TenK("2025-02-13", "2024-12-31")
                    .Cover(2_671_320_389)
                    .Outstanding(2_193_573_536)
                    .Average(2_141_000_000),
                TenK("2024-02-22", "2023-12-31")
                    .Cover(2_611_366_666)
                    .Outstanding(2_133_597_758)
                    .OwnedBy("pcg:PacificGasElectricCoMember", 477_743_590)
                    .Average(2_064_000_000)
            )
            .Should()
            .BeNull();

    [Fact]
    public void Of_CoverLeavesTheSubsidiarysBlockOutAlready_KeepsTheCount() =>
        // Maiden Holdings: its reinsurance company holds 44M shares, and the cover page counts none of them.
        Corrected(
                TenQ("2024-11-12", "2024-09-30")
                    .Cover(99_320_805)
                    .Issued(150_298_798)
                    .Outstanding(99_422_608)
                    .Own(50_876_190)
                    .HeldBy("mhld:MaidenReinsuranceMember", 44_367_323)
                    .Average(99_724_474),
                TenQ("2024-08-08", "2024-06-30")
                    .Cover(99_774_352)
                    .Issued(150_298_798)
                    .Outstanding(99_811_336)
                    .Own(50_487_462)
                    .HeldBy("mhld:MaidenReinsuranceMember", 43_978_595)
                    .Average(100_159_973)
            )
            .Should()
            .BeNull();

    [Fact]
    public void Of_AverageLeavesTheTrustsSharesOut_TakesThemOff() =>
        // Peoples Bancorp of North Carolina and the trust of its deferred compensation plan.
        Correct(
                TenQ("2026-11-03", "2026-09-30")
                    .Cover(5_461_490)
                    .Issued(5_461_490)
                    .Outstanding(5_461_490)
                    .Trust(140_655)
                    .Average(5_320_728),
                TenQ("2026-08-04", "2026-06-30")
                    .Cover(5_461_490)
                    .Issued(5_461_490)
                    .Outstanding(5_461_490)
                    .Trust(140_163)
                    .Average(5_320_519)
            )
            .Should()
            .Be(
                new ShareCountCorrection(
                    ShareCountCorrectionReason.EmployeeTrust,
                    CoverShares: 5_461_490,
                    MovedShares: 140_655,
                    Shares: 5_320_835,
                    IssuedShares: 5_461_490,
                    BasicAverage: 5_320_728
                )
            );

    [Fact]
    public void Of_AverageCountsTheTrustsShares_KeepsTheCount() =>
        // Diversified Energy: the average stands at the cover page, with the trust's shares in it.
        Corrected(
                TenQ("2026-11-04", "2026-09-30")
                    .Cover(70_719_000)
                    .Issued(70_719_000)
                    .Outstanding(70_719_000)
                    .Trust(1_640_482)
                    .Average(70_774_403),
                TenQ("2026-08-05", "2026-06-30")
                    .Cover(70_769_563)
                    .Issued(71_388_065)
                    .Outstanding(71_388_065)
                    .Trust(1_662_012)
                    .Average(72_296_949)
            )
            .Should()
            .BeNull();

    [Fact]
    public void Of_TrustOfTheLastAnnualReportIsCarriedAtTheSameAmount_TakesItsSharesOff() =>
        Corrected(EliLillySince2025(trustAmount: 3_013_000_000)).Should().Be(890_745_031);

    [Fact]
    public void Of_TrustIsCarriedAtAnotherAmountSince_KeepsTheCount() =>
        // How many shares the trust holds now would be a guess.
        Corrected(EliLillySince2025(trustAmount: 2_950_000_000)).Should().BeNull();

    // Eli Lilly states the shares of its trust once a year, and what they are carried at in every report.
    private static RecordedShareReport[] EliLillySince2025(decimal trustAmount) =>
        [
            TenQ("2026-10-29", "2026-09-30")
                .Cover(940_745_031)
                .IssuedInTheEquityStatement(941_200_000)
                .TrustAmount(trustAmount)
                .Average(891_900_000),
            TenQ("2026-08-05", "2026-06-30")
                .Cover(941_357_065)
                .IssuedInTheEquityStatement(941_500_000)
                .TrustAmount(3_013_000_000)
                .Average(892_400_000),
            TenQ("2026-04-30", "2026-03-31")
                .Cover(941_741_406)
                .IssuedInTheEquityStatement(943_500_000)
                .TrustAmount(3_013_000_000)
                .Average(894_500_000),
            TenK("2026-02-12", "2025-12-31")
                .Cover(943_357_420)
                .Issued(944_800_000)
                .Trust(50_000_000)
                .TrustAmount(3_013_000_000)
                .Average(897_300_000),
        ];

    [Fact]
    public void Of_CoverStatesOneClassAsTheWholeCount_AddsTheOthers() =>
        // Hamilton Insurance: the cover page counts the listed class B.
        Correct(
                TenQ("2026-11-04", "2026-09-30")
                    .Cover(66_221_080)
                    .Outstanding(17_320_078, ClassA)
                    .Outstanding(66_278_404, ClassB)
                    .Outstanding(14_923_649, ClassC)
                    .Outstanding(98_522_131)
                    .Average(98_826_000)
            )
            .Should()
            .Be(
                new ShareCountCorrection(
                    ShareCountCorrectionReason.ClassLeftOut,
                    CoverShares: 66_221_080,
                    MovedShares: 32_243_727,
                    Shares: 98_464_807,
                    BasicAverage: 98_826_000
                )
            );

    [Fact]
    public void Of_CoverNamesOnlyOneOfTwoClasses_AddsTheOther() =>
        // Longeveron: three months before, the cover page still named both.
        Corrected(
                TenQ("2026-11-12", "2026-09-30")
                    .Cover(138_405, ClassB)
                    .Outstanding(3_113_450, ClassA)
                    .Outstanding(138_405, ClassB)
                    .Average(3_211_122)
            )
            .Should()
            .Be(3_251_855);

    [Fact]
    public void Of_EveryClassHasItsOwnAverage_AddsTheClassTheCoverLeavesOut() =>
        // Exodus Movement states no average for both classes together.
        Corrected(
                TenQ("2024-05-16", "2024-03-31")
                    .Cover(4_878_884)
                    .Outstanding(4_793_590, ClassA)
                    .Outstanding(21_520_469, ClassB)
                    .Average(4_589_000, ClassA)
                    .Average(21_620_000, ClassB)
            )
            .Should()
            .Be(26_399_353);

    [Fact]
    public void Of_ClassUnderTheFilersOwnName_IsAddedOnceItsReportStatesAnAuthorizedCount()
    {
        // Sono Group: only the authorized counts tell its two members from warrants or preferred stock.
        RecordedShareReport Quarter() =>
            TenQ("2026-08-14", "2026-06-30")
                .Cover(1_424_834)
                .Outstanding(1_424_834, "sev:OrdinarySharesMember")
                .Outstanding(40_000, "sev:HighVotingSharesMember")
                .Average(1_464_834);

        Corrected(
                Quarter()
                    .Authorized(120_000_000, "sev:OrdinarySharesMember")
                    .Authorized(40_000, "sev:HighVotingSharesMember")
            )
            .Should()
            .Be(1_464_834);
        Corrected(Quarter()).Should().BeNull();
    }

    [Fact]
    public void Of_WarrantsStandAmongTheClasses_AreNotAdded() =>
        // iHeartMedia: 81M special warrants, which the average counts as shares.
        Corrected(
                TenK("2020-02-27", "2019-12-31")
                    .Cover(58_538_442, ClassA)
                    .Cover(6_901_987, ClassB)
                    .Outstanding(57_776_204, ClassA)
                    .Outstanding(6_904_910, ClassB)
                    .Outstanding(81_046_593, "ihrt:SpecialWarrantsMember")
                    .Average(145_608_000)
            )
            .Should()
            .BeNull();

    [Fact]
    public void Of_TwoClassesOfAboutTheSameSize_KeepsTheCount() =>
        // MDB Capital: either class could be the one the cover page counts.
        Corrected(
                TenQ("2024-11-12", "2024-09-30")
                    .Cover(4_950_632)
                    .Outstanding(4_295_632, ClassA)
                    .Outstanding(5_000_000, ClassB)
                    .Average(4_295_632, ClassA)
                    .Average(5_000_000, ClassB)
            )
            .Should()
            .BeNull();

    [Fact]
    public void Of_CoverStatesNoShareOfTheOtherClass_KeepsTheCount() =>
        // The founders' class of a blank check company is gone by the day of the cover page.
        Corrected(
                TenQ("2025-05-15", "2025-03-31")
                    .Cover(50_000_000, ClassA)
                    .Cover(0, ClassB)
                    .Outstanding(50_000_000, ClassA)
                    .Outstanding(12_500_000, ClassB)
                    .Average(50_000_000, ClassA)
                    .Average(12_500_000, ClassB)
            )
            .Should()
            .BeNull();

    private static decimal? Corrected(params RecordedShareReport[] reports) =>
        Correct(reports)?.Shares;

    private static ShareCountCorrection Correct(params RecordedShareReport[] reports)
    {
        var history = History(reports);
        return OutsideOwnersShareCount.Of(history, history.CoverOf(history.Current).Values.Sum());
    }

    private static ShareReportHistory History(params RecordedShareReport[] reports) =>
        ShareReportHistory.Of(
            reports[0].Report,
            reports.Select(report => new ReportShareFigures(report.Report, report.Figures)),
            new HashSet<string>()
        );
}

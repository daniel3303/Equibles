using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

// The balance sheets of Sec/Fixtures/README.md that state a figure that cannot be true, and one that only looks so.
public class BalanceSheetEvaluatorRecordedCasesTests
{
    // Hill-Rom's FY2021 10-K tags its cash as 271.8 beside cash including restricted cash of 271,800,000, after a June
    // sheet of 272,500,000 that the filings before it bear out.
    [Fact]
    public void Evaluate_CashAMillionFoldBelowItsEquivalentAndThePreviousSheet_RefusesTheCash()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            BalanceSheetFixtures.CompanyFacts("hill-rom-balance-sheet")
        );

        Refusal(
                judgement,
                "CashAndCashEquivalentsAtCarryingValue",
                "0000047518-21-000084",
                new DateOnly(2021, 9, 30)
            )
            .Should()
            .Match<BalanceSheetVerdict>(verdict =>
                verdict.Figure.Value == 271.8m
                && verdict.Rule == BalanceSheetRule.JumpAgainstEquivalentBalance
            );
    }

    [Fact]
    public void Evaluate_LeaseLiabilitiesFarAboveTheFilingsOwnTotals_RefusesTheLine()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            BalanceSheetFixtures.CompanyFacts("plx-pharma-balance-sheet")
        );

        Refusal(
                judgement,
                "OperatingLeaseLiability",
                "0001437749-22-026958",
                new DateOnly(2022, 9, 30)
            )
            .Should()
            .Match<BalanceSheetVerdict>(verdict =>
                verdict.Figure.Value == 171_769_000m
                && verdict.Rule == BalanceSheetRule.LineAboveOwnTotal
            );
    }

    [Fact]
    public void Evaluate_DebtAThousandFoldAboveTheFilingsOwnTotals_RefusesItAndKeepsTheAnnualReport()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            BalanceSheetFixtures.CompanyFacts("solitron-balance-sheet")
        );

        Refusal(judgement, "LongTermDebt", "0001437749-26-032559", new DateOnly(2026, 8, 31))
            .Figure.Value.Should()
            .Be(3_684_000_000m);
        judgement
            .Refused.Should()
            .NotContain(verdict => verdict.Figure.Accession == "0001437749-26-018779");
    }

    [Fact]
    public void Evaluate_CashAboveTotalAssets_RefusesTheCash()
    {
        var origin = BalanceSheetEvaluator.Evaluate(
            BalanceSheetFixtures.CompanyFacts("origin-investment-balance-sheet")
        );
        var suic = BalanceSheetEvaluator.Evaluate(
            BalanceSheetFixtures.CompanyFacts("suic-worldwide-balance-sheet")
        );

        Refusal(
            origin,
            "CashCashEquivalentsRestrictedCashAndRestrictedCashEquivalents",
            "0001493152-26-051791",
            new DateOnly(2026, 9, 30)
        )
            .Figure.Value.Should()
            .Be(346_123_000m);
        Refusal(
            suic,
            "CashAndCashEquivalentsAtCarryingValue",
            "0001477932-26-007378",
            new DateOnly(2026, 9, 30)
        )
            .Figure.Value.Should()
            .Be(250_000m);
    }

    // SBIG Holdings tagged its accrued liabilities as cash beside total assets of 76,000.
    [Fact]
    public void Evaluate_DebtAndCashAboveTheirTotals_RefusesBoth()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            BalanceSheetFixtures.CompanyFacts("sbig-balance-sheet")
        );

        var date = new DateOnly(2026, 9, 30);
        Refusal(judgement, "LongTermDebt", "0001213900-26-120584", date)
            .Figure.Value.Should()
            .Be(11_072_000m);
        Refusal(judgement, "CashAndCashEquivalentsAtCarryingValue", "0001213900-26-120584", date)
            .Figure.Value.Should()
            .Be(701_000m);
    }

    [Fact]
    public void Evaluate_InventoryAboveTotalAssets_RefusesTheInventory()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            BalanceSheetFixtures.CompanyFacts("tactical-resources-balance-sheet")
        );

        Refusal(judgement, "InventoryNet", "0001213900-26-114402", new DateOnly(2026, 7, 31))
            .Figure.Value.Should()
            .Be(5_400_000m);
    }

    // A note's "$5.3 million" tagged as the consolidated debt of a filer whose liabilities total 330,678. Its annual
    // report states the same opening totals, which puts the 6-K's totals on scale.
    [Fact]
    public void Evaluate_FilledDebtAboveTheFilingsOwnTotals_RefusesIt()
    {
        var judgement = BalanceSheetEvaluator.Evaluate([
            .. BalanceSheetFixtures.CompanyFacts("aios-tech-balance-sheet"),
            .. BalanceSheetFixtures.FilingXbrl("aios-tech-6k-0001213900-26-101658"),
        ]);

        var refusal = Refusal(
            judgement,
            "LongTermDebt",
            "0001213900-26-101658",
            new DateOnly(2026, 6, 30)
        );
        refusal.Figure.Source.Should().Be(FinancialFactSource.FilingXbrl);
        refusal.Rule.Should().Be(BalanceSheetRule.LineAboveOwnTotal);
    }

    // Pointer Telocation's 2018 20-F tags both lease figures above its assets. It states no total liabilities, so
    // nothing proves what bounds the liability: only the asset is refused.
    [Fact]
    public void Evaluate_LeaseFiguresAboveTotalAssetsWithoutALiabilitiesTotal_RefusesTheAssetAlone()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            BalanceSheetFixtures.CompanyFacts("pointer-telocation-balance-sheet")
        );

        Refusal(
            judgement,
            "OperatingLeaseRightOfUseAsset",
            "0001213900-19-005500",
            new DateOnly(2018, 12, 31)
        )
            .Figure.Value.Should()
            .Be(2_500_000_000m);
        judgement
            .Suspected.Should()
            .ContainSingle(verdict => verdict.Figure.Value == 5_000_000_000m)
            .Which.Rule.Should()
            .Be(BalanceSheetRule.UnresolvedIdentity);
    }

    // Both sheets tag no total liabilities and a wrong equity: Microelectronics Technology's 110,400 is printed as a
    // deficit of 181,606 and repeated by later filings, America Great Health's -15,241 as a deficit of 155,241.
    [Theory]
    [InlineData("microelectronics-technology", "0001255294-12-000693", 308_106)]
    [InlineData("america-great-health", "0001002334-12-000145", 170_820)]
    public void Evaluate_CorrectLiabilityBesideAMistaggedEquity_OnlySuspectsTheLiability(
        string company,
        string accession,
        int value
    )
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            BalanceSheetFixtures.CompanyFacts($"{company}-balance-sheet")
        );

        judgement.Refused.Should().NotContain(verdict => verdict.Figure.Value == value);
        judgement
            .Suspected.Should()
            .Contain(verdict =>
                verdict.Figure.Value == value
                && verdict.Figure.Accession == accession
                && verdict.Rule == BalanceSheetRule.UnresolvedIdentity
            );
    }

    // Icon Vapor's 10-K tags goodwill of 5,553,514 it had impaired, beside assets of 248,093. Two later filings
    // contradict its equity and liabilities, but no filing's assets for the date pass 328,579.
    [Fact]
    public void Evaluate_LineAboveEveryContradictingFilingsTotals_RefusesTheLine()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            BalanceSheetFixtures.CompanyFacts("icon-vapor-balance-sheet")
        );

        Refusal(judgement, "Goodwill", "0001213900-15-002688", new DateOnly(2014, 12, 31))
            .Evidence.Should()
            .Contain(figure => figure.Tag == "Assets" && figure.Value == 328_579m);
    }

    // Protalex's 10-K tags a credit facility repaid before the date, 4.8 times its total liabilities of 2,731,098,
    // which are exactly its assets less its equity.
    [Fact]
    public void Evaluate_LineUnderFiveTimesTheLiabilitiesTheIdentityProves_RefusesTheLine()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            BalanceSheetFixtures.CompanyFacts("protalex-balance-sheet")
        );

        Refusal(
            judgement,
            "LinesOfCreditCurrent",
            "0001144204-18-049024",
            new DateOnly(2018, 5, 31)
        )
            .Figure.Value.Should()
            .Be(13_050_000m);
    }

    [Fact]
    public void Evaluate_TotalsTaggedInMillionsBesideALineInDollars_RefusesTheTotalsAndKeepsTheLine()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            BalanceSheetFixtures.CompanyFacts("hill-rom-balance-sheet")
        );

        var date = new DateOnly(2021, 9, 30);
        judgement
            .Refused.Where(verdict => verdict.Figure.Date == date)
            .Select(verdict => (verdict.Figure.Tag, verdict.Figure.Value, verdict.Rule))
            .Should()
            .Contain([
                ("Assets", 4_999.1m, BalanceSheetRule.TotalBelowOwnLine),
                ("Liabilities", 3_119.4m, BalanceSheetRule.TotalBelowOwnLine),
                ("StockholdersEquity", 1_879.7m, BalanceSheetRule.TotalBelowOwnLine),
                ("LiabilitiesAndStockholdersEquity", 4_999.1m, BalanceSheetRule.TotalBelowOwnLine),
            ]);
        judgement
            .Refused.Should()
            .NotContain(verdict => verdict.Figure.Tag == "OperatingLeaseLiability");
    }

    // The same 10-Q tags cash including restricted cash at 4,437,000, the previous sheet's figure, for the date it tags
    // cash at 4,198: not the same balance at another scale, so nothing proves the cash off.
    [Fact]
    public void Evaluate_CashDroppingAThousandFoldBesideTheLastSheetsFigure_OnlySuspectsTheCash()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            BalanceSheetFixtures.CompanyFacts("artelo-balance-sheet")
        );

        judgement.Refused.Should().BeEmpty();
        Suspicion(judgement, "CashAndCashEquivalentsAtCarryingValue", 4_198m);
    }

    // TRX Gold's 40-F tags the current portion of its borrowings as 416, to the unit, in a statement every other line
    // of which is rounded to thousands: rounding is no proof.
    [Fact]
    public void Evaluate_FilledFigureDroppingAThousandFoldOffItsStatementsRounding_OnlySuspectsIt()
    {
        var judgement = BalanceSheetEvaluator.Evaluate([
            .. BalanceSheetFixtures.FilingXbrl("trx-gold-6k-0001171843-26-004688"),
            .. BalanceSheetFixtures.FilingXbrl("trx-gold-40f-0001171843-26-007750"),
        ]);

        judgement.Refused.Should().BeEmpty();
        Suspicion(judgement, "CurrentPortionOfLongtermBorrowings", 416m);
    }

    // U-Haul's 10-Q tags long-term debt of 8,000 against 8,146,884,000 the sheet before; the same filing's debt
    // instrument carrying amount is not the same balance, and the figure keeps the statement's rounding.
    [Fact]
    public void Evaluate_MillionFoldDropWithNoSecondContradiction_OnlySuspectsIt()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            BalanceSheetFixtures.CompanyFacts("u-haul-balance-sheet")
        );

        judgement.Refused.Should().NotContain(verdict => verdict.Figure.Tag == "LongTermDebt");
        judgement
            .Suspected.Should()
            .Contain(verdict =>
                verdict.Figure.Tag == "LongTermDebt"
                && verdict.Figure.Value == 8_000m
                && verdict.Rule == BalanceSheetRule.UnprovenJump
            );
    }

    // Universe Pharmaceuticals' FY2025 20-F states both its sheets a thousand-fold high between its 2024 20-F and a
    // later 6-K, but every balance in it agrees with the others, so nothing inside names it as the side that is off.
    [Fact]
    public void Evaluate_AnnualReportAThousandFoldHighThroughout_OnlySuspectsIt()
    {
        var judgement = BalanceSheetEvaluator.Evaluate([
            .. BalanceSheetFixtures.CompanyFacts("universe-pharmaceuticals-balance-sheet"),
            .. BalanceSheetFixtures.FilingXbrl("universe-pharmaceuticals-6k-0001213900-26-082789"),
        ]);

        judgement.Refused.Should().BeEmpty();
        judgement
            .Suspected.Where(verdict => verdict.Figure.Accession == "0001213900-26-009000")
            .Should()
            .Contain(verdict =>
                verdict.Figure.Tag == "Assets"
                && verdict.Rule == BalanceSheetRule.UnresolvedDisagreement
            );
    }

    // Westmoreland Resource Partners moved its debt into liabilities subject to compromise: the current portion fell
    // from 327,622,000 to 324,000 while current liabilities fell from 376,679,000 to 47,301,000.
    [Fact]
    public void Evaluate_GenuineThousandFoldFall_KeepsTheFigure()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            BalanceSheetFixtures.CompanyFacts("oxford-resource-partners-balance-sheet")
        );

        judgement.Refused.Should().BeEmpty();
        judgement
            .Suspected.Should()
            .Contain(verdict =>
                verdict.Figure.Tag == "LongTermDebtCurrent" && verdict.Figure.Value == 324_000m
            );
    }

    private static void Suspicion(BalanceSheetJudgement judgement, string tag, decimal value) =>
        judgement
            .Suspected.Should()
            .ContainSingle(verdict =>
                verdict.Figure.Tag == tag
                && verdict.Figure.Value == value
                && verdict.Rule == BalanceSheetRule.UnprovenJump
            );

    private static BalanceSheetVerdict Refusal(
        BalanceSheetJudgement judgement,
        string tag,
        string accession,
        DateOnly date
    ) =>
        judgement
            .Refused.Should()
            .ContainSingle(verdict =>
                verdict.Figure.Tag == tag
                && verdict.Figure.Accession == accession
                && verdict.Figure.Date == date
            )
            .Subject;
}

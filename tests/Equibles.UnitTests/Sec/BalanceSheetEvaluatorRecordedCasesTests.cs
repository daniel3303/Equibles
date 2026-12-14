using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

// The balance sheets of Sec/Fixtures/README.md that state a figure that cannot be true, and one that only looks so.
public class BalanceSheetEvaluatorRecordedCasesTests
{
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

    // A note's "$5.3 million" tagged as the consolidated debt of a filer whose liabilities total 330,678.
    [Fact]
    public void Evaluate_FilledDebtAboveTheFilingsOwnTotals_RefusesIt()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            BalanceSheetFixtures.FilingXbrl("aios-tech-6k-0001213900-26-101658")
        );

        var refusal = Refusal(
            judgement,
            "LongTermDebt",
            "0001213900-26-101658",
            new DateOnly(2026, 6, 30)
        );
        refusal.Figure.Source.Should().Be(FinancialFactSource.FilingXbrl);
        refusal.Rule.Should().Be(BalanceSheetRule.LineAboveOwnTotal);
    }

    // Pointer Telocation's 2018 20-F states no total liabilities, so the lease liability is judged against assets
    // less equity.
    [Fact]
    public void Evaluate_LeaseFiguresAboveTotalAssetsWithoutALiabilitiesTotal_RefusesBoth()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            BalanceSheetFixtures.CompanyFacts("pointer-telocation-balance-sheet")
        );

        var date = new DateOnly(2018, 12, 31);
        Refusal(judgement, "OperatingLeaseLiability", "0001213900-19-005500", date)
            .Figure.Value.Should()
            .Be(5_000_000_000m);
        Refusal(judgement, "OperatingLeaseRightOfUseAsset", "0001213900-19-005500", date)
            .Figure.Value.Should()
            .Be(2_500_000_000m);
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

    // The same 10-Q tags cash including restricted cash at 4,437,000 for the date it tags cash at 4,198.
    [Fact]
    public void Evaluate_CashDroppingAThousandFoldBesideAnEquivalentBalance_RefusesTheCash()
    {
        var judgement = BalanceSheetEvaluator.Evaluate(
            BalanceSheetFixtures.CompanyFacts("artelo-balance-sheet")
        );

        var refusal = Refusal(
            judgement,
            "CashAndCashEquivalentsAtCarryingValue",
            "0001640334-26-001776",
            new DateOnly(2026, 9, 30)
        );
        refusal.Figure.Value.Should().Be(4_198m);
        refusal.Rule.Should().Be(BalanceSheetRule.JumpAgainstEquivalentBalance);
        refusal.Evidence.Should().Contain(figure => figure.Value == 4_437_000m);
    }

    // TRX Gold's 40-F tags the current portion of its borrowings as 416, to the unit, in a statement every other line
    // of which is rounded to thousands; total borrowings of 416,000 beside it prove nothing by themselves.
    [Fact]
    public void Evaluate_FilledFigureDroppingAThousandFoldOffItsStatementsRounding_RefusesIt()
    {
        var judgement = BalanceSheetEvaluator.Evaluate([
            .. BalanceSheetFixtures.FilingXbrl("trx-gold-6k-0001171843-26-004688"),
            .. BalanceSheetFixtures.FilingXbrl("trx-gold-40f-0001171843-26-007750"),
        ]);

        var refusal = Refusal(
            judgement,
            "CurrentPortionOfLongtermBorrowings",
            "0001171843-26-007750",
            new DateOnly(2026, 8, 31)
        );
        refusal.Figure.Value.Should().Be(416m);
        refusal.Rule.Should().Be(BalanceSheetRule.JumpOffStatementPrecision);
        refusal.Evidence.Should().Contain(figure => figure.Value == 408_000m);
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

    // Universe Pharmaceuticals' FY2025 20-F states both its sheets a thousand-fold high: its 2024 20-F contradicts the
    // earlier date and the later 6-K the later one.
    [Fact]
    public void Evaluate_AnnualReportAThousandFoldHighAgainstTwoOtherFilings_RefusesItsBalances()
    {
        var judgement = BalanceSheetEvaluator.Evaluate([
            .. BalanceSheetFixtures.CompanyFacts("universe-pharmaceuticals-balance-sheet"),
            .. BalanceSheetFixtures.FilingXbrl("universe-pharmaceuticals-6k-0001213900-26-082789"),
        ]);

        var refusedTags = judgement
            .Refused.Where(verdict => verdict.Figure.Accession == "0001213900-26-009000")
            .Select(verdict => (verdict.Figure.Tag, verdict.Figure.Date))
            .ToList();
        refusedTags
            .Should()
            .Contain([
                ("Assets", new DateOnly(2024, 9, 30)),
                ("Assets", new DateOnly(2025, 9, 30)),
                ("Liabilities", new DateOnly(2025, 9, 30)),
                ("AccountsReceivableNetCurrent", new DateOnly(2024, 9, 30)),
                ("InventoryNet", new DateOnly(2025, 9, 30)),
            ]);
        judgement
            .Refused.Should()
            .OnlyContain(verdict => verdict.Figure.Accession == "0001213900-26-009000");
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

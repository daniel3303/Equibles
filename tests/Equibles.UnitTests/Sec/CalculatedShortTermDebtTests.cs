using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Short-term debt the calculation arcs of ESEF reports prove, from the recorded current-liabilities blocks of FY2025.
/// Elior states one line of short-term financial debt, 478M of 2,063M current liabilities beside 53M of leases (30
/// September 2025), its overdrafts among them though it also states them inside cash and cash equivalents (43M); Emp
/// two lines under the current borrowings, 195.253M and 15.517M of dollars in thousands (210.77M); BIC's line of
/// current borrowings and financial debts of 163.627M is also over the current lease liabilities; Teleperformance's
/// debt sits in one line of "other current financial liabilities including debts" of 1,003M, under no borrowing line.
/// Kier's FY2026 current liabilities hold only bank overdrafts it classifies inside cash and cash equivalents (1,402M
/// at 30 June 2026), and Johnson Matthey's FY2024 ones a borrowings line beside such overdrafts (110M and 12M at 31
/// March 2024). A report under the <see cref="Constructed"/> accession is made up for its test.
/// </summary>
public class CalculatedShortTermDebtTests
{
    private const string Constructed = "0000000000-00-000000";
    private const decimal Million = 1_000_000m;
    private static readonly AnchoredStandIn Debt = AnchoredStandIns.ShortTermDebt;

    private static CalculationReport Report(
        string document,
        string accession,
        string unit = "EUR",
        decimal scale = Million,
        (int, int)? balanceDate = null
    ) =>
        new(
            new Guid(document),
            accession,
            "2026-03-18",
            unit,
            scale,
            balanceDate: balanceDate ?? (12, 31)
        );

    private static CalculationReport Elior() =>
        Report(
                "475d41d9-b01f-4d15-b5c9-617ab25c5b47",
                "969500XXXXXXXXXXXXXX-20250930-FR",
                balanceDate: (9, 30)
            )
            .Block(
                "StatementOfFinancialPosition",
                "ifrs:CurrentLiabilities",
                ("ifrs:TradeAndOtherCurrentPayablesToTradeSuppliers", 1m),
                ("ifrs:CurrentPayablesForPurchaseOfNoncurrentAssets", 1m),
                ("ifrs:CurrentPayablesOnSocialSecurityAndTaxesOtherThanIncomeTax", 1m),
                ("elior:DettesFinancieresACourtTerme", 1m),
                ("ifrs:CurrentLeaseLiabilities", 1m),
                ("ifrs:CurrentTaxLiabilitiesCurrent", 1m),
                ("ifrs:CurrentProvisions", 1m),
                ("ifrs:CurrentContractLiabilities", 1m),
                ("ifrs:OtherCurrentLiabilities", 1m),
                ("ifrs:LiabilitiesIncludedInDisposalGroupsClassifiedAsHeldForSale", 1m)
            )
            .Company(
                "elior:DettesFinancieresACourtTerme",
                "Short-term financial debt",
                under: ["CurrentFinancialLiabilities"],
                over:
                [
                    "BankOverdraftsClassifiedAsCashEquivalents",
                    "CurrentBorrowingsAndCurrentPortionOfNoncurrentBorrowings",
                ]
            )
            .V("elior:DettesFinancieresACourtTerme", 478, 324)
            .V("ifrs:CurrentContractLiabilities", 54, 58)
            .V("ifrs:CurrentLeaseLiabilities", 53, 65)
            .V("ifrs:CurrentLiabilities", 2063, 1891)
            .V("ifrs:CurrentPayablesForPurchaseOfNoncurrentAssets", 15, 13)
            .V("ifrs:CurrentPayablesOnSocialSecurityAndTaxesOtherThanIncomeTax", 706, 676)
            .V("ifrs:CurrentProvisions", 49, 57)
            .V("ifrs:CurrentTaxLiabilitiesCurrent", 15, 14)
            .V("ifrs:LiabilitiesIncludedInDisposalGroupsClassifiedAsHeldForSale", 0, 0)
            .V("ifrs:OtherCurrentLiabilities", 54, 47)
            .V("ifrs:TradeAndOtherCurrentPayablesToTradeSuppliers", 639, 636)
            .V("ifrs:LongtermBorrowings", 665, 887)
            .V("ifrs:NoncurrentLeaseLiabilities", 108, 129)
            .V("ifrs:BankOverdraftsClassifiedAsCashEquivalents", 43, 10);

    private static CalculationReport Emp() =>
        Report(
                "7293d539-3a4b-4e5e-95e2-7e0f9f586dfa",
                "969500YYYYYYYYYYYYYY-20251231-FR",
                unit: "USD",
                scale: 1000m
            )
            .Block(
                "tatdelasituationfinancire",
                "ifrs:CurrentLiabilities",
                ("ifrs:CurrentLeaseLiabilities", 1m),
                ("ifrs:OtherCurrentLiabilities", 1m),
                ("ifrs:TradeAndOtherCurrentPayablesToTradeSuppliers", 1m),
                ("ifrs:CurrentProvisions", 1m),
                ("ifrs:OtherCurrentPayables", 1m),
                ("ifrs:CurrentTaxLiabilitiesCurrent", 1m),
                ("emp:PretActionnaireCourant", 1m),
                ("emp:AutresEmpruntsEtDettesFinancieresCourants", 1m)
            )
            .Company(
                "emp:AutresEmpruntsEtDettesFinancieresCourants",
                "Other current borrowings and financial liabilities",
                under: ["CurrentBorrowingsAndCurrentPortionOfNoncurrentBorrowings"]
            )
            .Company(
                "emp:PretActionnaireCourant",
                "Current shareholder loan",
                under: ["CurrentBorrowingsAndCurrentPortionOfNoncurrentBorrowings"]
            )
            .Company(
                "emp:AutresEmpruntsEtDettesFinancieresNonCourants",
                "Other non-current borrowings and financial liabilities",
                under: ["LongtermBorrowings"]
            )
            .Company(
                "emp:PretActionnaireNonCourant",
                "Non-current shareholder loan",
                under: ["LongtermBorrowings"]
            )
            .V("emp:AutresEmpruntsEtDettesFinancieresCourants", 195253, 39561)
            .V("emp:PretActionnaireCourant", 15517, 15831)
            .V("ifrs:CurrentLeaseLiabilities", 1142, 1110)
            .V("ifrs:CurrentLiabilities", 541471, 368472)
            .V("ifrs:CurrentProvisions", 23492, 16761)
            .V("ifrs:CurrentTaxLiabilitiesCurrent", 52893, 11256)
            .V("ifrs:OtherCurrentLiabilities", 139336, 155958)
            .V("ifrs:OtherCurrentPayables", 1292, 35104)
            .V("ifrs:TradeAndOtherCurrentPayablesToTradeSuppliers", 112546, 92890)
            .V("emp:AutresEmpruntsEtDettesFinancieresNonCourants", 42958, 64900)
            .V("emp:PretActionnaireNonCourant", 26772, 41599);

    private static CalculationReport Bic() =>
        Report("b2a470a8-3c18-4fc6-a355-3e8a7386f10c", "969500ZZZZZZZZZZZZZZ-20251231-FR")
            .Block(
                "ias_1_role-210000",
                "ifrs:CurrentLiabilities",
                ("ifrs:TradeAndOtherCurrentPayablesToTradeSuppliers", 1m),
                ("bic:CurrentBorrowingsAndFinancialDebts", 1m),
                ("ifrs:CurrentTaxLiabilitiesCurrent", 1m),
                ("ifrs:OtherCurrentLiabilities", 1m),
                ("ifrs:CurrentDerivativeFinancialLiabilities", 1m)
            )
            .Company(
                "bic:CurrentBorrowingsAndFinancialDebts",
                "Current borrowings and financial debts",
                under: ["CurrentFinancialLiabilities"],
                over:
                [
                    "CurrentBorrowingsAndCurrentPortionOfNoncurrentBorrowings",
                    "CurrentLeaseLiabilities",
                ]
            )
            .V("bic:CurrentBorrowingsAndFinancialDebts", 163.627m, 167.392m)
            .V("ifrs:CurrentDerivativeFinancialLiabilities", 1.649m, 15.373m)
            .V("ifrs:CurrentLiabilities", 598.319m, 685.503m)
            .V("ifrs:CurrentTaxLiabilitiesCurrent", 10.97m, 27.096m)
            .V("ifrs:OtherCurrentLiabilities", 268.827m, 302.725m)
            .V("ifrs:TradeAndOtherCurrentPayablesToTradeSuppliers", 153.246m, 172.917m);

    private static CalculationReport Teleperformance() =>
        Report("862ea944-23bf-4777-ac42-6d99bbf1ed20", "549300FUXSAMQD81FO24-20251231-FR")
            .Block(
                "StatementOfFinancialPosition",
                "ifrs:CurrentLiabilities",
                ("ifrs:CurrentProvisions", 1m),
                ("ifrs:TradeAndOtherCurrentPayablesToTradeSuppliers", 1m),
                ("tep:OtherCurrentNonfinancialLiabilitiesIncludingTradePayablesAndTaxes", 1m),
                ("ifrs:CurrentLeaseLiabilities", 1m),
                (
                    "tep:OtherCurrentFinancialLiabilitiesIncludingDebtsExcludingObligationsRelatedToLeaseAgreements",
                    1m
                ),
                ("ifrs:CurrentTaxLiabilitiesCurrent", 1m),
                ("ifrs:CurrentDerivativeFinancialLiabilities", 1m)
            )
            .Company(
                "tep:OtherCurrentFinancialLiabilitiesIncludingDebtsExcludingObligationsRelatedToLeaseAgreements",
                "Other current financial liabilities including debts excluding obligations related to lease agreements",
                under: ["OtherCurrentFinancialLiabilities"]
            )
            .Company(
                "tep:OtherCurrentNonfinancialLiabilitiesIncludingTradePayablesAndTaxes",
                "Other current non financial liabilities including trade payables and taxes",
                under: ["CurrentLiabilities"],
                over:
                [
                    "CurrentAccruedExpensesAndOtherCurrentLiabilities",
                    "CurrentPayablesOnSocialSecurityAndTaxesOtherThanIncomeTax",
                    "CurrentTaxLiabilities",
                    "TradeAndOtherCurrentPayables",
                ]
            )
            .V("ifrs:CurrentDerivativeFinancialLiabilities", 0, 3)
            .V("ifrs:CurrentLeaseLiabilities", 198, 216)
            .V("ifrs:CurrentLiabilities", 3071, 3362)
            .V("ifrs:CurrentProvisions", 155, 170)
            .V("ifrs:CurrentTaxLiabilitiesCurrent", 171, 231)
            .V("ifrs:TradeAndOtherCurrentPayablesToTradeSuppliers", 388, 333)
            .V(
                "tep:OtherCurrentFinancialLiabilitiesIncludingDebtsExcludingObligationsRelatedToLeaseAgreements",
                1003,
                1147
            )
            .V("tep:OtherCurrentNonfinancialLiabilitiesIncludingTradePayablesAndTaxes", 1156, 1262);

    private static CalculationReport Kier() =>
        new CalculationReport(
            new Guid("69888406-dc82-43e6-b769-ba018cc79dc2"),
            "2138002RKCU2OM4Y7O48-20260630-GB",
            "2026-10-06",
            "GBP",
            Million,
            years: [2026, 2025],
            balanceDate: (6, 30)
        )
            .Block(
                "StatementOfFinancialPosition",
                "ifrs:CurrentLiabilities",
                ("ifrs:CurrentContractLiabilities", 1m),
                ("ifrs:CurrentProvisions", 1m),
                ("ifrs:CurrentLeaseLiabilities", 1m),
                ("ifrs:TradeAndOtherCurrentPayables", 1m),
                ("ifrs:BankOverdraftsClassifiedAsCashEquivalents", 1m)
            )
            .V("ifrs:CurrentContractLiabilities", 292.9m, 168m)
            .V("ifrs:CurrentProvisions", 81.6m, 53.1m)
            .V("ifrs:CurrentLeaseLiabilities", 52.7m, 40.8m)
            .V("ifrs:TradeAndOtherCurrentPayables", 1134.2m, 1105.7m)
            .V("ifrs:BankOverdraftsClassifiedAsCashEquivalents", 1402m, 1221.4m)
            .V("ifrs:CurrentLiabilities", 2963.4m, 2589m);

    // Made up when overdrafts names a company line: the overdrafts on a line of Johnson Matthey's own,
    // anchored under the IFRS one.
    private static CalculationReport JohnsonMatthey(
        string overdrafts = "ifrs:BankOverdraftsClassifiedAsCashEquivalents"
    )
    {
        var report = new CalculationReport(
            new Guid("ebbcd899-5305-42dc-8b92-e55291eedf1f"),
            "2138001AVBSD1HSC6Z10-20240331-GB",
            "2024-06-11",
            "GBP",
            Million,
            years: [2024, 2023],
            balanceDate: (3, 31)
        )
            .Block(
                "StatementOfFinancialPosition",
                "ifrs:CurrentLiabilities",
                ("ifrs:OtherCurrentFinancialLiabilities", 1m),
                ("ifrs:CurrentProvisions", 1m),
                ("ifrs:CurrentTaxLiabilities", 1m),
                ("ifrs:LiabilitiesIncludedInDisposalGroupsClassifiedAsHeldForSale", 1m),
                ("johnsonmattheyplc:CurrentBorrowingsAndRelatedSwaps", 1m),
                ("ifrs:CurrentLeaseLiabilities", 1m),
                (overdrafts, 1m),
                ("ifrs:TradeAndOtherCurrentPayables", 1m)
            )
            .Company(
                "johnsonmattheyplc:CurrentBorrowingsAndRelatedSwaps",
                "Current borrowings and related swaps",
                under: ["ShorttermBorrowings"]
            )
            .V("ifrs:OtherCurrentFinancialLiabilities", 11, 27)
            .V("ifrs:CurrentProvisions", 63, 63)
            .V("ifrs:CurrentTaxLiabilities", 75, 105)
            .V("ifrs:LiabilitiesIncludedInDisposalGroupsClassifiedAsHeldForSale", 35, 25)
            .V("johnsonmattheyplc:CurrentBorrowingsAndRelatedSwaps", 110, 155)
            .V("ifrs:CurrentLeaseLiabilities", 8, 9)
            .V(overdrafts, 12, 13)
            .V("ifrs:TradeAndOtherCurrentPayables", 2209, 2497)
            .V("ifrs:CurrentLiabilities", 2523, 2894);
        if (!overdrafts.StartsWith("ifrs:", StringComparison.Ordinal))
            report.Company(
                overdrafts,
                "Bank overdrafts",
                under: ["BankOverdraftsClassifiedAsCashEquivalents"]
            );
        return report;
    }

    [Fact]
    public void CalculatedSums_EliorOneLineOfShortTermFinancialDebt_SumsIt()
    {
        var sums = Elior().DebtSums(Debt);

        sums.Should().HaveCount(2);
        var sum = sums.Single(f => f.PeriodEnd == new DateOnly(2025, 9, 30));
        sum.Value.Should().Be(478m * Million);
        sum.FinancialConceptId.Should().Be(Debt.ConceptId);
        Debt.IsStandIn(sum).Should().BeTrue();
        sums.Single(f => f.PeriodEnd == new DateOnly(2024, 9, 30))
            .Value.Should()
            .Be(324m * Million);
    }

    [Fact]
    public void CalculatedSums_EmpTwoLinesUnderTheCurrentBorrowings_SumsBoth()
    {
        var sums = Emp().DebtSums(Debt);

        var sum = sums.Single(f => f.PeriodEnd == new DateOnly(2025, 12, 31));
        sum.Value.Should().Be(210_770_000m);
        sum.Unit.Should().Be("USD");
    }

    [Fact]
    public void CalculatedSums_BicLineOverTheCurrentLeaseLiabilities_GivesNone()
    {
        Bic().DebtSums(Debt).Should().BeEmpty();
    }

    [Fact]
    public void CalculatedSums_TeleperformanceDebtInALineNamedForDebtUnderNoBorrowing_GivesNone()
    {
        Teleperformance().DebtSums(Debt).Should().BeEmpty();
    }

    // Made up: Elior with a second line named for debt that states a balance and is no part.
    [Fact]
    public void CalculatedSums_ANonPartLineNamedForDebtStatesABalance_GivesNone()
    {
        var elior = Elior()
            .Company("elior:OtherBankDebt", "Other bank debt", under: ["OtherCurrentLiabilities"]);
        elior.V("elior:OtherBankDebt", 10, 10);
        var blocks = elior.Blocks.Single();
        var extended = blocks with
        {
            Children =
            [
                .. blocks.Children,
                new CalculationBlock.Child(elior.Id("elior:OtherBankDebt"), 1m),
            ],
        };
        var parent = elior.Facts.Where(f =>
            f.FinancialConceptId == elior.Id("ifrs:CurrentLiabilities")
        );
        foreach (var fact in parent)
            fact.Value += 10m * Million;

        var sums = Debt.Parts.CalculatedSums(
            elior.Facts,
            elior.IfrsTags,
            new HashSet<Guid> { elior.DocumentId },
            [extended],
            elior.DebtLines,
            ["CurrentBorrowingsAndCurrentPortionOfNoncurrentBorrowings"],
            Debt.ConceptId
        );

        sums.Should().BeEmpty();
    }

    // Made up: a newer report restates Elior's current liabilities of 30 September 2025 without calculation arcs, so it
    // decides that date and Elior's arcs no longer speak for it.
    [Fact]
    public void CalculatedSums_NewerReportWithoutArcsRestatesTheDate_GivesNoneForThatDate()
    {
        var elior = Elior();
        var newer = Guid.NewGuid();
        var restated = elior
            .Facts.Where(f =>
                f.FinancialConceptId == elior.Id("ifrs:CurrentLiabilities")
                && f.PeriodEnd == new DateOnly(2025, 9, 30)
            )
            .Select(f =>
            {
                var copy = f.Restamped(f.FiscalYear, f.FiscalPeriod);
                copy.DocumentId = newer;
                copy.AccessionNumber = Constructed;
                copy.FiledDate = new DateOnly(2026, 6, 1);
                return copy;
            })
            .ToList();

        var sums = Debt.Parts.CalculatedSums(
            [.. elior.Facts, .. restated],
            elior.IfrsTags,
            new HashSet<Guid> { elior.DocumentId, newer },
            elior.Blocks,
            elior.DebtLines,
            ["CurrentBorrowingsAndCurrentPortionOfNoncurrentBorrowings"],
            Debt.ConceptId
        );

        sums.Should().ContainSingle().Which.PeriodEnd.Should().Be(new DateOnly(2024, 9, 30));
    }

    // Made up: a second block of Elior's current liabilities, with no debt part, holds a line named for bank debt that
    // the report anchors nowhere.
    [Fact]
    public void CalculatedSums_LineNamedForDebtInABlockWithNoPart_GivesNone()
    {
        var elior = Elior()
            .Company("elior:OtherBankDebt", "Other bank debt")
            .V("elior:OtherBankDebt", 1424, 1255)
            .Block(
                "CurrentLiabilitiesNote",
                "ifrs:CurrentLiabilities",
                ("ifrs:TradeAndOtherCurrentPayablesToTradeSuppliers", 1m),
                ("elior:OtherBankDebt", 1m)
            );

        elior.DebtSums(Debt).Should().BeEmpty();
    }

    // Made up: Elior also states bank loans under other current financial liabilities, on a line outside its blocks.
    [Fact]
    public void CalculatedSums_LineNamedForDebtUnderAWiderLiabilityOutsideTheBlocks_GivesNone()
    {
        var elior = Elior()
            .Company(
                "elior:EmpruntsBancaires",
                "Bank loans",
                under: ["OtherCurrentFinancialLiabilities"]
            )
            .V("elior:EmpruntsBancaires", 30, 30);

        elior.DebtSums(Debt).Should().BeEmpty();
    }

    // Made up: Elior's line of short-term financial debt named for the leases it holds or leaves out.
    [Theory]
    [InlineData(" including lease liabilities", false)]
    [InlineData(" excluding lease liabilities", true)]
    public void CalculatedSums_PartNamedForLeases_GivesNoneUnlessItLeavesThemOut(
        string suffix,
        bool sums
    )
    {
        var elior = Elior();
        var debtLine = elior.Id("elior:DettesFinancieresACourtTerme");
        FinancialConceptAliases.TryResolve(Debt.Alias, out var family);

        var result = Debt.Parts.CalculatedSums(
            elior.Facts,
            elior.IfrsTags,
            new HashSet<Guid> { elior.DocumentId },
            elior.Blocks,
            [
                .. elior.DebtLines.Select(line =>
                    line.ConceptId == debtLine ? line with { Name = line.Name + suffix } : line
                ),
            ],
            [.. family.Where(r => r.Taxonomy == FactTaxonomy.IfrsFull).Select(r => r.Tag)],
            Debt.ConceptId
        );

        result.Should().HaveCount(sums ? 2 : 0);
    }

    // Made up: Elior's block whose lines no longer add up to current liabilities.
    [Fact]
    public void CalculatedSums_BlockThatDoesNotTie_GivesNone()
    {
        var elior = Elior();
        foreach (
            var fact in elior.Facts.Where(f =>
                f.FinancialConceptId == elior.Id("ifrs:CurrentLiabilities")
            )
        )
            fact.Value += 100m * Million;

        elior.DebtSums(Debt).Should().BeEmpty();
    }

    // Made up: Elior stating 400M of current financial liabilities, below the 478M its line sums to; the 2024 balance of
    // 324M fits under it.
    [Fact]
    public void CalculatedSums_SumAboveACeilingTheReportStates_GivesNoneForThatDate()
    {
        var elior = Elior().V("ifrs:CurrentFinancialLiabilities", 400, 400);

        var sums = elior.DebtSums(Debt);

        sums.Should().ContainSingle().Which.PeriodEnd.Should().Be(new DateOnly(2024, 9, 30));
    }

    // Made up: the long-term debt definition reads no calculation blocks.
    [Fact]
    public void CalculatedSums_LongTermDebt_ReadsNoBlocks()
    {
        Elior()
            .Block("role", "ifrs:NoncurrentLiabilities", ("ifrs:LongtermBorrowings", 1m))
            .DebtSums(AnchoredStandIns.LongTermDebt)
            .Should()
            .BeEmpty();
    }

    // Overdrafts Kier classifies inside cash and cash equivalents are no borrowing: its own short-term borrowings were 0
    // beside 1,221.4M of them at 30 June 2025, so the block proves no short-term debt.
    [Fact]
    public void CalculatedSums_KierOnlyOverdraftsClassifiedAsCash_GivesNone()
    {
        Kier().DebtSums(Debt).Should().BeEmpty();
    }

    [Theory]
    [InlineData("ifrs:BankOverdraftsClassifiedAsCashEquivalents")]
    [InlineData("johnsonmattheyplc:BankOverdrafts")]
    public void CalculatedSums_JohnsonMattheyBorrowingsBesideOverdraftsClassifiedAsCash_SumsTheBorrowingsAlone(
        string overdrafts
    )
    {
        var sums = JohnsonMatthey(overdrafts).DebtSums(Debt);

        sums.Should().HaveCount(2);
        sums.Single(f => f.PeriodEnd == new DateOnly(2024, 3, 31))
            .Value.Should()
            .Be(110m * Million);
        sums.Single(f => f.PeriodEnd == new DateOnly(2023, 3, 31))
            .Value.Should()
            .Be(155m * Million);
    }
}

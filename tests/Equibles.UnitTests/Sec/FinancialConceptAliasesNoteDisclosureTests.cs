using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

public class FinancialConceptAliasesNoteDisclosureTests
{
    // US-GAAP first, so a filer tagging both keeps its US-GAAP series and the IFRS 15
    // equivalent only fills an IFRS filer's periods.
    [Theory]
    [InlineData("rpo")]
    [InlineData("Remaining Performance Obligations")]
    [InlineData("remaining_performance_obligation")]
    public void TryResolve_RemainingPerformanceObligation_ReadsUsGaapThenIfrs(string phrasing)
    {
        FinancialConceptAliases.TryResolve(phrasing, out var refs).Should().BeTrue();

        refs.Select(r => (r.Taxonomy, r.Tag))
            .Should()
            .Equal(
                (FactTaxonomy.UsGaap, "RevenueRemainingPerformanceObligation"),
                (
                    FactTaxonomy.IfrsFull,
                    "TransactionPriceAllocatedToRemainingPerformanceObligations"
                )
            );
    }

    // The per-award-type tags (options, other than options) are parts: reading one as the
    // total would understate a filer that grants both.
    [Theory]
    [InlineData("unrecognized-sbc")]
    [InlineData("Unrecognized Stock-Based Compensation")]
    public void TryResolve_UnrecognizedShareBasedCompensation_ReadsTheTotalOnly(string phrasing)
    {
        FinancialConceptAliases.TryResolve(phrasing, out var refs).Should().BeTrue();

        refs.Select(r => (r.Taxonomy, r.Tag))
            .Should()
            .Equal(
                (
                    FactTaxonomy.UsGaap,
                    "EmployeeServiceShareBasedCompensationNonvestedAwardsTotalCompensationCostNotYetRecognized"
                )
            );
    }

    // Both are balances as of the period end, so a series of them is read by that date and
    // never summed or split into quarters like a flow.
    [Theory]
    [InlineData("rpo")]
    [InlineData("unrecognized-sbc")]
    public void NoteDisclosures_AreInstants_NotAdditiveFlows(string phrasing)
    {
        FinancialConceptAliases.IsInstant(phrasing).Should().BeTrue();
        FinancialConceptAliases.IsAdditiveFlow(phrasing).Should().BeFalse();
    }
}

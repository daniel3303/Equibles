using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

public class FinancialConceptAliasesDepreciationTests
{
    // The very parts DepreciationTotal sums, US GAAP first, so the concept and the D&A sum never disagree.
    [Theory]
    [InlineData("depreciation")]
    [InlineData("Depreciation")]
    public void TryResolve_Depreciation_ReadsTheDepreciationPartsOfTheTotal(string phrasing)
    {
        FinancialConceptAliases.TryResolve(phrasing, out var refs).Should().BeTrue();

        refs.Should().Equal(DepreciationTotal.DepreciationPartRefs);
        refs.Select(r => (r.Taxonomy, r.Tag))
            .Should()
            .Equal(
                (FactTaxonomy.UsGaap, "Depreciation"),
                (FactTaxonomy.IfrsFull, "AdjustmentsForDepreciationExpense"),
                (FactTaxonomy.IfrsFull, "DepreciationExpense")
            );
    }

    // The D&A rule stands: a depreciation part is never a member of the total.
    [Fact]
    public void TryResolve_DepreciationAndAmortization_StillHoldsNoDepreciationPart()
    {
        var resolved = FinancialConceptAliases.TryResolve(DepreciationTotal.Alias, out var refs);

        resolved.Should().BeTrue();
        refs.Should().NotIntersectWith(DepreciationTotal.DepreciationPartRefs);
        DepreciationTotal.IsFamily(refs).Should().BeTrue();
        FinancialConceptAliases.TryResolve("depreciation", out var depreciation);
        DepreciationTotal.IsFamily(depreciation).Should().BeFalse();
    }

    // A flow whose quarters add up to the year, like D&A, and a charge: a derived negative quarter is dropped.
    [Fact]
    public void Depreciation_IsANonNegativeAdditiveFlow()
    {
        FinancialConceptAliases.IsAdditiveFlow("depreciation").Should().BeTrue();
        FinancialConceptAliases.IsInstant("depreciation").Should().BeFalse();
        StatementQuarterDerivation.IsNonNegative("depreciation").Should().BeTrue();
    }
}

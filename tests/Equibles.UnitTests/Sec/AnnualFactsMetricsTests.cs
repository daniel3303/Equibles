using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

// A host states revenue, net income and diluted EPS; every synonym of those aliases reads the stated figures.
public class AnnualFactsMetricsTests
{
    [Theory]
    [InlineData("revenue", AnnualFactsMetric.Revenue)]
    [InlineData("sales", AnnualFactsMetric.Revenue)]
    [InlineData("total-revenue", AnnualFactsMetric.Revenue)]
    [InlineData("net-income", AnnualFactsMetric.NetIncome)]
    [InlineData("net-profit", AnnualFactsMetric.NetIncome)]
    [InlineData("eps-diluted", AnnualFactsMetric.DilutedEps)]
    [InlineData("diluted-eps", AnnualFactsMetric.DilutedEps)]
    public void Of_AliasOrSynonym_IsItsMetric(string alias, AnnualFactsMetric metric)
    {
        FinancialConceptAliases.TryResolve(alias, out var concepts).Should().BeTrue();

        AnnualFactsMetrics.Of(concepts).Should().Be(metric);
        AnnualFactsMetrics.OfAlias(alias).Should().Be(metric);
    }

    [Theory]
    [InlineData("operating-income")]
    [InlineData("eps-basic")]
    [InlineData("total-assets")]
    public void Of_OtherAlias_IsNoMetric(string alias)
    {
        FinancialConceptAliases.TryResolve(alias, out var concepts).Should().BeTrue();

        AnnualFactsMetrics.Of(concepts).Should().BeNull();
        AnnualFactsMetrics.OfAlias(alias).Should().BeNull();
    }

    [Fact]
    public void OfAlias_FilerLineOrNull_IsNoMetric()
    {
        AnnualFactsMetrics.OfAlias("reported:us-gaap:Revenues").Should().BeNull();
        AnnualFactsMetrics.OfAlias(null).Should().BeNull();
    }

    [Fact]
    public void AliasOf_EveryMetric_ResolvesBack()
    {
        foreach (var metric in Enum.GetValues<AnnualFactsMetric>())
            AnnualFactsMetrics.OfAlias(AnnualFactsMetrics.AliasOf(metric)).Should().Be(metric);
    }
}

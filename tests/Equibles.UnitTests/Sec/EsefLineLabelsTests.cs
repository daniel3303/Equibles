using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using FluentAssertions;

namespace Equibles.UnitTests.Sec;

public class EsefLineLabelsTests
{
    private static readonly Guid Combined = Guid.NewGuid();
    private static readonly Guid Revenue = Guid.NewGuid();
    private static readonly Dictionary<(FactTaxonomy, string), Guid> Ids = new()
    {
        [(FactTaxonomy.IfrsFull, "RevenueAndOperatingIncome")] = Combined,
        [(FactTaxonomy.IfrsFull, "Revenue")] = Revenue,
    };

    [Theory]
    [InlineData(null, "Revenue and other operating income")]
    [InlineData("Total operating income", "Total operating income")]
    public void For_CombinedTotalInTheRevenueLine_TakesTheFilingsNameOrTheStandardOne(
        string filed,
        string expected
    ) =>
        EsefLineLabels
            .For(Line(filed), Fact(Combined, DocumentType.EsefAnnualReport), Ids)
            .Should()
            .Be(expected);

    [Fact]
    public void For_RevenueOrAnotherSource_KeepsTheTemplateLabel()
    {
        EsefLineLabels
            .For(Line("Turnover"), Fact(Revenue, DocumentType.EsefAnnualReport), Ids)
            .Should()
            .Be("Revenue");
        EsefLineLabels
            .For(Line(null), Fact(Combined, DocumentType.TwentyF), Ids)
            .Should()
            .Be("Revenue");
    }

    // A figure no stored concept holds is named by the concept its filing states it under.
    [Theory]
    [InlineData("RevenueAndOperatingIncome", true, "Revenue and other operating income")]
    [InlineData("RevenueAndOperatingIncome", false, "Revenue")]
    [InlineData("Revenue", true, "Revenue")]
    public void For_AFigureWithNoStoredConcept_IsNamedAsAFactIs(
        string tag,
        bool isEsef,
        string expected
    ) =>
        EsefLineLabels
            .For(
                Line(null),
                isEsef ? DocumentType.EsefAnnualReport : DocumentType.TwentyF,
                new FinancialConceptAliases.ConceptRef(FactTaxonomy.IfrsFull, tag)
            )
            .Should()
            .Be(expected);

    [Theory]
    [InlineData("RevenueFromSaleOfGoods", "Revenue from sale of goods")]
    [InlineData("edp:ProvisionsExpenses", "Provisions expenses")]
    [InlineData("FinanceIncomeCost", "Finance income (cost)")]
    [InlineData(
        "GainsLossesOnFinancialAssetsMeasuredAtAmortisedCost",
        "Gains (losses) on financial assets measured at amortised cost"
    )]
    [InlineData(
        "DepreciationAmortisationAndImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLoss",
        "Depreciation, amortisation and impairment loss (reversal of impairment loss) recognised in profit or loss"
    )]
    [InlineData("ProfitLoss", "Profit (loss) for the year")]
    [InlineData("InsuranceServiceResultUnderIFRS17", "Insurance service result under IFRS17")]
    public void OfElement_NoLabelInThePackage_ReadsAsWords(string tag, string expected) =>
        EsefLineLabels.OfElement(tag).Should().Be(expected);

    private static StatementLine Line(string filed) =>
        new("revenue", "Revenue", [new(FactTaxonomy.IfrsFull, "Revenue")]) { FiledLabel = filed };

    private static FinancialFact Fact(Guid concept, DocumentType form) =>
        new() { FinancialConceptId = concept, Form = form };
}

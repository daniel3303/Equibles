using System.Reflection;
using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Tools;

namespace Equibles.UnitTests.Sec;

public class FinancialFactsToolsRenderFactHistoryTableLatestRestatedLabelTests
{
    // The default reading. The two headings mean opposite things, so a swap must fail here or in the sibling test.
    [Fact]
    public void RenderFactHistoryTable_AsOriginallyReportedFalse_HeadingSaysLatestRestated()
    {
        var method = typeof(FinancialFactsTools).GetMethod(
            "RenderFactHistoryTable",
            BindingFlags.NonPublic | BindingFlags.Static
        );

        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc."
        );
        var perPeriod = new List<FinancialFact>();

        var result = (string)
            method.Invoke(
                null,
                [
                    "Revenues",
                    stock,
                    false,
                    perPeriod,
                    0,
                    null,
                    Array.Empty<StockSplit>(),
                    new Dictionary<Guid, FinancialConceptAliases.ConceptRef>
                    {
                        [Guid.Empty] = new(FactTaxonomy.UsGaap, "Revenues"),
                    },
                ]
            );

        result.Should().Contain("latest restated");
        result.Should().NotContain("earliest available");
    }
}

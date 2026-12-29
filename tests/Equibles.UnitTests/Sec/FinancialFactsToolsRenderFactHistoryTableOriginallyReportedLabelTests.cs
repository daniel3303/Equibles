using System.Reflection;
using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Tools;

namespace Equibles.UnitTests.Sec;

public class FinancialFactsToolsRenderFactHistoryTableOriginallyReportedLabelTests
{
    [Fact]
    public void RenderFactHistoryTable_AsOriginallyReportedTrue_HeadingPromisesOnlyTheEarliestAvailable()
    {
        // The earliest filing on record can be a later report, so the heading must not call it the original one.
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
                    true,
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

        result.Should().Contain("earliest available filings").And.Contain("| Source Report |");
        result.Should().NotContain("latest restated").And.NotContain("originally reported");
    }
}

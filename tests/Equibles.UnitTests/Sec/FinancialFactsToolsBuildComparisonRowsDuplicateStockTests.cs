using System.Reflection;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Tools;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// A company's primary and secondary tickers (GOOGL/GOOG) resolve to the same
/// CommonStock, and BuildComparisonRows historically added one row per
/// requested string — 'GOOGL,GOOG' produced two identical GOOGL rows, and a
/// secondary-only request came back labeled with a ticker the caller never
/// asked for. One row per company; repeats are reported in the skip list; a
/// secondary-ticker row stays traceable to the caller's input.
/// </summary>
public class FinancialFactsToolsBuildComparisonRowsDuplicateStockTests
{
    private static readonly Guid AlphabetId = Guid.NewGuid();

    private static EquityIssuer Alphabet() =>
        Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: AlphabetId,
            Ticker: "GOOGL",
            Name: "Alphabet Inc.",
            SecondaryTickers: ["GOOG"]
        );

    private static FinancialFact Fact() =>
        new()
        {
            EquityIssuerId = AlphabetId,
            Value = 307_394_000_000m,
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new DateOnly(2023, 1, 1),
            PeriodEnd = new DateOnly(2023, 12, 31),
            FiscalYear = 2023,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Form = DocumentType.TenK,
            FiledDate = new DateOnly(2024, 1, 30),
            AccessionNumber = "acc-goog",
        };

    private static (
        List<(string Ticker, string Name, FinancialFact Fact)> Rows,
        List<string> Skipped
    ) Invoke(List<string> requested, Dictionary<string, EquityIssuer> stockByTicker)
    {
        var method = typeof(FinancialFactsTools).GetMethod(
            "BuildComparisonRows",
            BindingFlags.NonPublic | BindingFlags.Static
        );
        var bestByStock = new Dictionary<Guid, FinancialFact> { [AlphabetId] = Fact() };
        return ((List<(string Ticker, string Name, FinancialFact Fact)>, List<string>))
            method.Invoke(
                null,
                [requested, stockByTicker, bestByStock, new HashSet<Guid>(), new HashSet<Guid>()]
            );
    }

    [Fact]
    public void BuildComparisonRows_PrimaryAndSecondaryTickerOfSameStock_OneRowPlusDuplicateNotice()
    {
        EquityIssuer stock = Alphabet();
        var stockByTicker = new Dictionary<string, EquityIssuer>
        {
            ["GOOGL"] = stock,
            ["GOOG"] = stock,
        };

        var (rows, skipped) = Invoke(["GOOGL", "GOOG"], stockByTicker);

        rows.Should().HaveCount(1, "one company gets one comparison row");
        rows[0].Ticker.Should().Be("GOOGL");
        skipped.Should().ContainSingle(s => s.Contains("GOOG (same company as GOOGL)"));
    }

    [Fact]
    public void BuildComparisonRows_SecondaryTickerOnly_RowTraceableToRequestedTicker()
    {
        EquityIssuer stock = Alphabet();
        var stockByTicker = new Dictionary<string, EquityIssuer> { ["GOOG"] = stock };

        var (rows, skipped) = Invoke(["GOOG"], stockByTicker);

        rows.Should().HaveCount(1);
        rows[0].Ticker.Should().Be("GOOG (GOOGL)", "the caller asked for GOOG");
        skipped.Should().BeEmpty();
    }

    [Fact]
    public void BuildComparisonStockMap_DottedTicker_UsesOnlyExactAuthoritativeListing()
    {
        EquityIssuer exact = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "FDR.V"
        );
        EquityIssuer dash = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "FDR-V"
        );

        var stockByTicker = FinancialFactsTools.BuildComparisonStockMap(["FDR.V"], [dash, exact]);

        stockByTicker.Should().ContainKey("FDR.V").WhoseValue.Should().BeSameAs(exact);
    }

    [Fact]
    public void ParseComparisonTickers_DottedTicker_PreservesExactNormalizedSpelling()
    {
        var (tickers, error) = FinancialFactsTools.ParseComparisonTickers(" fdr.v,FDR.V ");

        error.Should().BeNull();
        tickers.Should().ContainSingle().Which.Should().Be("FDR.V");
    }

    [Fact]
    public void BuildComparisonStockMap_DottedTicker_DoesNotInferDashListing()
    {
        EquityIssuer dash = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "FDR-V"
        );

        var stockByTicker = FinancialFactsTools.BuildComparisonStockMap(["FDR.V"], [dash]);

        stockByTicker.Should().NotContainKey("FDR.V");
    }

    [Fact]
    public void BuildComparisonStockMap_PrimaryTicker_WinsOverSecondaryCollision()
    {
        EquityIssuer primary = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "DUP"
        );
        EquityIssuer secondary = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "ZZZ",
            SecondaryTickers: ["DUP"]
        );

        var stockByTicker = FinancialFactsTools.BuildComparisonStockMap(
            ["DUP"],
            [secondary, primary]
        );

        stockByTicker.Should().ContainKey("DUP").WhoseValue.Should().BeSameAs(primary);
    }

    [Fact]
    public void BuildComparisonStockMap_SecondaryCollision_IsIndependentOfQueryOrder()
    {
        EquityIssuer alphabeticallyFirst = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAA",
            SecondaryTickers: ["DUP"]
        );
        EquityIssuer alphabeticallyLast = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "ZZZ",
            SecondaryTickers: ["DUP"]
        );

        var forward = FinancialFactsTools.BuildComparisonStockMap(
            ["DUP"],
            [alphabeticallyFirst, alphabeticallyLast]
        );
        var reversed = FinancialFactsTools.BuildComparisonStockMap(
            ["DUP"],
            [alphabeticallyLast, alphabeticallyFirst]
        );

        forward["DUP"].Should().BeSameAs(alphabeticallyFirst);
        reversed["DUP"].Should().BeSameAs(alphabeticallyFirst);
    }

    [Fact]
    public void BuildComparisonRows_UnknownDottedTicker_PreservesCallerSpellingAndScope()
    {
        var (rows, skipped) = Invoke(["FDR.V"], new Dictionary<string, EquityIssuer>());

        rows.Should().BeEmpty();
        skipped
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be("FDR.V (not found in the tracked SEC issuer set)");
    }
}

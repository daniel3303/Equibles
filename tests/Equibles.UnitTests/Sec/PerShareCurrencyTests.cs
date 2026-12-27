using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Per-share figures a European report tags in a currency it never uses (Wolters Kluwer FY2025: EPS as AED
/// per share beside euro statements) follow the report's one money currency.
/// </summary>
public class PerShareCurrencyTests
{
    private static readonly HashSet<string> NoListings = [];
    private static readonly HashSet<string> NoOtherReports = [];

    [Fact]
    public void Correct_EarningsPerShareInAnUnusedCurrency_TakesTheReportCurrency()
    {
        var eps = Fact("DilutedEarningsLossPerShare", "AED/shares", 5.64m);
        var facts = new List<ParsedXbrlFact> { Fact("Revenue", "EUR", 6125000000m), eps };

        var currency = PerShareCurrency.ReportCurrency(facts);
        var (corrected, superseded) = PerShareCurrency.Correct(
            facts,
            currency,
            NoListings,
            NoOtherReports
        );

        currency.Should().Be("EUR");
        corrected[1].Unit.Should().Be("EUR/shares");
        corrected[1].Value.Should().Be(5.64m);
        superseded.Should().ContainSingle().Which.Should().BeSameAs(eps);
    }

    // A report that also states the figure in its own currency translated it (BEWI's FY2025 EPS in euros and
    // kroner): both stay as filed, so two values never compete for one slot.
    [Fact]
    public void Correct_FigureAlsoStatedInTheReportCurrency_LeavesTheTranslationAsFiled()
    {
        var facts = new List<ParsedXbrlFact>
        {
            Fact("Revenue", "EUR", 100m),
            Fact("BasicEarningsLossPerShareFromContinuingOperations", "EUR/shares", 0.08m),
            Fact("BasicEarningsLossPerShareFromContinuingOperations", "NOK/shares", 0.88m),
        };

        var (corrected, superseded) = PerShareCurrency.Correct(
            facts,
            "EUR",
            NoListings,
            NoOtherReports
        );

        corrected
            .Select(f => (f.Unit, f.Value))
            .Should()
            .Equal(facts.Select(f => (f.Unit, f.Value)));
        superseded.Should().BeEmpty();
    }

    [Fact]
    public void Correct_EarningsPerShareInAListingCurrency_StillTakesTheReportCurrency()
    {
        var facts = new List<ParsedXbrlFact>
        {
            Fact("Revenue", "EUR", 100m),
            Fact("BasicEarningsLossPerShareFromContinuingOperations", "GBP/shares", 1.2m),
        };

        var (corrected, _) = PerShareCurrency.Correct(
            facts,
            "EUR",
            new HashSet<string> { "GBP" },
            NoOtherReports
        );

        corrected[1].Unit.Should().Be("EUR/shares");
    }

    [Theory]
    // A dividend declared in a listing's currency is a real figure in that currency.
    [InlineData("GBP", "GBP/shares")]
    [InlineData("SEK", "EUR/shares")]
    public void Correct_DividendPerShare_KeepsAListingCurrency(
        string listingCurrency,
        string stored
    )
    {
        var facts = new List<ParsedXbrlFact>
        {
            Fact("Revenue", "EUR", 100m),
            Fact("DividendsRecognisedAsDistributionsToOwnersPerShare", "GBP/shares", 0.5m),
        };

        var (corrected, superseded) = PerShareCurrency.Correct(
            facts,
            "EUR",
            new HashSet<string> { listingCurrency },
            NoOtherReports
        );

        corrected[1].Unit.Should().Be(stored);
        // An earlier read may have stored the unit this one does not take, whichever that is.
        superseded
            .Should()
            .ContainSingle()
            .Which.Unit.Should()
            .Be(stored == "GBP/shares" ? "EUR/shares" : "GBP/shares");
    }

    // The report tags its money in euros and its per-share figures in the kroner its other reports use.
    [Theory]
    [InlineData("DKK", "DKK/shares")]
    [InlineData("SEK", "EUR/shares")]
    public void Correct_FiledCurrencyIsAnotherReportsMoney_StaysAsFiled(
        string otherReport,
        string expected
    )
    {
        var facts = new List<ParsedXbrlFact>
        {
            Fact("Revenue", "EUR", 100m),
            Fact("BasicEarningsLossPerShare", "DKK/shares", 16.99m),
        };

        var (corrected, _) = PerShareCurrency.Correct(
            facts,
            "EUR",
            NoListings,
            new HashSet<string> { otherReport }
        );

        corrected[1].Unit.Should().Be(expected);
    }

    [Fact]
    public void ReportCurrency_TwoMoneyCurrencies_StatesNone()
    {
        var facts = new List<ParsedXbrlFact>
        {
            Fact("Revenue", "EUR", 100m),
            Fact("Revenue", "USD", 110m),
            Fact("BasicEarningsLossPerShare", "USD/shares", 1m),
        };

        var currency = PerShareCurrency.ReportCurrency(facts);

        currency.Should().BeNull();
        PerShareCurrency.HasForeign(facts, currency).Should().BeFalse();
    }

    // A translation stated in two roundings used to be dropped, so counting it now would change the
    // currency of a figure an earlier read stored.
    [Fact]
    public void ReportCurrency_ATranslationChosenAmongRoundings_DoesNotCount()
    {
        var translated = new ParsedXbrlFact
        {
            Taxonomy = "ifrs-full",
            Tag = "Revenue",
            Unit = "USD",
            Value = 110m,
            ChosenAmongRoundings = true,
        };

        PerShareCurrency
            .ReportCurrency([Fact("Revenue", "EUR", 100m), translated])
            .Should()
            .Be("EUR");
    }

    [Fact]
    public void HasForeign_PerShareInTheReportCurrency_IsFalse()
    {
        var facts = new List<ParsedXbrlFact>
        {
            Fact("Revenue", "SEK", 100m),
            Fact("BasicEarningsLossPerShare", "SEK/shares", 1m),
            Fact("NumberOfSharesOutstanding", "shares", 1000m),
        };

        PerShareCurrency
            .HasForeign(facts, PerShareCurrency.ReportCurrency(facts))
            .Should()
            .BeFalse();
    }

    private static ParsedXbrlFact Fact(string tag, string unit, decimal value) =>
        new()
        {
            Taxonomy = "ifrs-full",
            Tag = tag,
            Unit = unit,
            Value = value,
            PeriodStart = new DateOnly(2025, 1, 1),
            PeriodEnd = new DateOnly(2025, 12, 31),
        };
}

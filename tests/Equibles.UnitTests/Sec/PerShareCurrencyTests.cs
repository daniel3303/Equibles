using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Per-share figures a European report tags in a currency it never uses (Wolters Kluwer FY2025: EPS as AED
/// per share beside euro statements) follow what the page prints, or the report's one money currency.
/// </summary>
public class PerShareCurrencyTests
{
    private static readonly HashSet<string> NoOtherReports = [];
    private static readonly string[] Kroner = ["DKK", "ISK", "NOK", "SEK"];

    [Fact]
    public void Correct_EarningsPerShareInAnUnusedCurrency_TakesTheReportCurrency()
    {
        var eps = Fact("DilutedEarningsLossPerShare", "AED/shares", 5.64m);
        var facts = new List<ParsedXbrlFact> { Fact("Revenue", "EUR", 6125000000m), eps };

        var currency = PerShareCurrency.ReportCurrency(facts);
        var (corrected, superseded) = PerShareCurrency.Correct(facts, currency, NoOtherReports);

        currency.Should().Be("EUR");
        corrected[1].Unit.Should().Be("EUR/shares");
        corrected[1].Value.Should().Be(5.64m);
        superseded.Should().ContainSingle().Which.Should().BeSameAs(eps);
    }

    [Fact]
    public void Correct_QualifiedFact_KeepsTheContextEvidence()
    {
        var figure = new ParsedXbrlFact
        {
            Taxonomy = "ifrs-full",
            Tag = "DilutedEarningsLossPerShare",
            Unit = "AED/shares",
            Value = 5.64m,
            FilerCik = "0001301236",
            HasUnparsedContext = true,
        };
        var facts = new List<ParsedXbrlFact> { Fact("Revenue", "EUR", 6125000000m), figure };

        var (corrected, _) = PerShareCurrency.Correct(facts, "EUR", NoOtherReports);

        corrected[1].Unit.Should().Be("EUR/shares");
        corrected[1].FilerCik.Should().Be(figure.FilerCik);
        corrected[1].HasUnparsedContext.Should().BeTrue();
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

        var (corrected, superseded) = PerShareCurrency.Correct(facts, "EUR", NoOtherReports);

        corrected
            .Select(f => (f.Unit, f.Value))
            .Should()
            .Equal(facts.Select(f => (f.Unit, f.Value)));
        // Neither row is one an earlier restatement left.
        superseded.Should().BeEmpty();
    }

    // A figure takes the one currency its page prints. IAS 33 has earnings per share stated in the report's currency, so
    // they take it without a print too; any other figure can be set in any currency and then stays as filed.
    [Theory]
    [InlineData("BasicEarningsLossPerShare", "AED", "", "EUR")]
    [InlineData("BasicEarningsLossPerShare", "AED", "EUR", "EUR")]
    [InlineData("BasicEarningsLossPerShare", "DKK", "DKK", "DKK")]
    [InlineData("BasicEarningsLossPerShare", "AED", "USD", "USD")]
    [InlineData("DividendsRecognisedAsDistributionsToOwnersPerShare", "AED", "", "AED")]
    [InlineData("DividendsRecognisedAsDistributionsToOwnersPerShare", "AED", "EUR", "EUR")]
    [InlineData("DividendsRecognisedAsDistributionsToOwnersPerShare", "USD", "USD", "USD")]
    // Pharos Energy's FY2023 dividend: dirham tags, pence on the page, dollar statements.
    [InlineData("DividendsRecognisedAsDistributionsToOwnersPerShare", "AED", "GBP", "GBP")]
    [InlineData("ParValuePerShare", "DKK", "", "DKK")]
    [InlineData("ParValuePerShare", "DKK", "EUR", "EUR")]
    public void Correct_FigureInAnotherCurrency_FollowsThePrint(
        string tag,
        string filed,
        string printed,
        string expected
    )
    {
        var facts = new List<ParsedXbrlFact>
        {
            Fact("Revenue", "EUR", 100m),
            Fact(tag, filed + "/shares", 0.5m, printed == "" ? [] : [printed]),
        };

        var (corrected, superseded) = PerShareCurrency.Correct(facts, "EUR", NoOtherReports);

        corrected[1].Unit.Should().Be(expected + "/shares");
        // An earlier read can have stored the filed currency and the report's; what this one keeps is neither.
        superseded
            .Select(fact => fact.Unit)
            .Should()
            .BeEquivalentTo(
                new[] { filed, "EUR" }
                    .Where(code => code != expected)
                    .Select(code => code + "/shares")
            );
    }

    // "kr" is printed for both, so it says nothing between them.
    [Theory]
    [InlineData("BasicEarningsLossPerShare", "SEK/shares")]
    [InlineData("DividendsRecognisedAsDistributionsToOwnersPerShare", "NOK/shares")]
    public void Correct_PrintBothCurrenciesShare_ProvesNeither(string tag, string expected)
    {
        var facts = new List<ParsedXbrlFact>
        {
            Fact("Revenue", "SEK", 100m),
            Fact(tag, "NOK/shares", 0.5m, Kroner),
        };

        var (corrected, _) = PerShareCurrency.Correct(facts, "SEK", NoOtherReports);

        corrected[1].Unit.Should().Be(expected);
    }

    // A dividend is printed in the notes and, without a currency, in a table. One place that says it is enough; two
    // that say different things are not.
    [Theory]
    [InlineData("", "EUR/shares")]
    [InlineData("AED", "AED/shares")]
    public void Correct_FigurePrintedInTwoPlaces_IsJudgedOnce(string elsewhere, string expected)
    {
        const string tag = "DividendsRecognisedAsDistributionsToOwnersPerShare";
        var facts = new List<ParsedXbrlFact>
        {
            Fact("Revenue", "EUR", 100m),
            Fact(tag, "AED/shares", 0.5m, ["EUR"]),
            Fact(tag, "AED/shares", 0.5m, elsewhere == "" ? [] : [elsewhere]),
        };

        var (corrected, _) = PerShareCurrency.Correct(facts, "EUR", NoOtherReports);

        corrected.Skip(1).Should().OnlyContain(fact => fact.Unit == expected);
    }

    // Equal amounts would merge into one figure and different ones cancel each other out.
    [Theory]
    [InlineData(0.5, "GBP")]
    [InlineData(0.6, "GBP")]
    [InlineData(0.6, "EUR")]
    public void Correct_TwoFiledCurrenciesWithOnePrint_KeepsBothAsFiled(
        double other,
        string printed
    )
    {
        const string tag = "DividendsRecognisedAsDistributionsToOwnersPerShare";
        var facts = new List<ParsedXbrlFact>
        {
            Fact("Revenue", "EUR", 100m),
            Fact(tag, "AED/shares", 0.5m, [printed]),
            Fact(tag, "USD/shares", (decimal)other, [printed]),
        };

        var (corrected, superseded) = PerShareCurrency.Correct(facts, "EUR", NoOtherReports);

        corrected.Select(fact => fact.Unit).Should().Equal("EUR", "AED/shares", "USD/shares");
        superseded.Should().OnlyContain(fact => fact.Unit == "EUR/shares");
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
        PerShareCurrency.Foreign(facts, currency).Should().BeEmpty();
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
    public void Foreign_PerShareInTheReportCurrency_IsNone()
    {
        var facts = new List<ParsedXbrlFact>
        {
            Fact("Revenue", "SEK", 100m),
            Fact("BasicEarningsLossPerShare", "SEK/shares", 1m),
            Fact("NumberOfSharesOutstanding", "shares", 1000m),
        };

        PerShareCurrency.Foreign(facts, PerShareCurrency.ReportCurrency(facts)).Should().BeEmpty();
    }

    private static ParsedXbrlFact Fact(
        string tag,
        string unit,
        decimal value,
        string[] printed = null
    ) =>
        new()
        {
            Taxonomy = "ifrs-full",
            Tag = tag,
            Unit = unit,
            Value = value,
            PrintedCurrencies = printed ?? [],
            PeriodStart = new DateOnly(2025, 1, 1),
            PeriodEnd = new DateOnly(2025, 12, 31),
        };
}

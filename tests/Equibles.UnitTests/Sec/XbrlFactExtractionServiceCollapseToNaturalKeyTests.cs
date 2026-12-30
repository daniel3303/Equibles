using System.Globalization;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.HostedService.Services;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Filings render the same fact more than once (statement vs notes), often at
/// different precision (decimals="-6" in the statement, "-3" in a note).
/// Postgres rejects an upsert batch that targets the same unique-index slot
/// twice, so the collapse must keep exactly one row per natural key — and it
/// must keep the most precise rendering, not whichever the parser met first.
/// </summary>
public class XbrlFactExtractionServiceCollapseToNaturalKeyTests
{
    private static XbrlFactExtractionService.PersistableXbrlFact Candidate(
        decimal value,
        int? decimals
    )
    {
        var fact = new ParsedXbrlFact
        {
            Taxonomy = "us-gaap",
            Tag = "Revenues",
            Unit = "USD",
            Value = value,
            IsInstant = false,
            PeriodStart = new DateOnly(2025, 1, 1),
            PeriodEnd = new DateOnly(2025, 3, 31),
            Dimensions =
            [
                new ParsedXbrlDimension
                {
                    Axis = "srt:ProductOrServiceAxis",
                    Member = "aapl:IPhoneMember",
                },
            ],
            Decimals = decimals,
        };
        return new XbrlFactExtractionService.PersistableXbrlFact
        {
            Fact = fact,
            Taxonomy = Equibles.Sec.FinancialFacts.Data.Enums.FactTaxonomy.UsGaap,
            DimensionsKey = "samekey",
        };
    }

    [Fact]
    public void CollapseToNaturalKey_DuplicateSlot_KeepsHighestPrecisionRendering()
    {
        var rounded = Candidate(46_200_000_000m, -8);
        var precise = Candidate(46_222_000_000m, -6);

        var collapsed = XbrlFactExtractionService.CollapseToNaturalKey([rounded, precise]);

        collapsed.Should().ContainSingle();
        collapsed[0].Fact.Value.Should().Be(46_222_000_000m);
    }

    // A quarterly report's statement states the cash balance and its notes repeat it, each rendering
    // written "value@decimals". The kept rendering is the most precise, or none when they conflict.
    [Theory]
    [InlineData("1339000@-3 1300000@-5", "1339000@-3")]
    [InlineData("1300000@-5 1339000@-3", "1339000@-3")]
    [InlineData("1000000000@-9 1339000000@-6 1339400000@-5", "1339400000@-5")]
    [InlineData("0@-6 339000@-3", "339000@-3")]
    // Half a unit of the coarser rendering rounds to either side of it.
    [InlineData("1250000@INF 1300000@-5", "1250000@INF")]
    [InlineData("1250000@INF 1200000@-5", "1250000@INF")]
    // A rendering without a stated precision is exact.
    [InlineData("1339000@ 1300000@-5", "1339000@")]
    [InlineData("1339000@ 1339000@-3", "1339000@-3")]
    // The largest amount a figure can hold leaves no room above it for its own rounding.
    [InlineData("79228162514264337593543950330@-2", "79228162514264337593543950330@-2")]
    [InlineData(
        "79228162514264337593543950330@-2 79228162514264337593543950300@-3",
        "79228162514264337593543950330@-2"
    )]
    [InlineData("-79228162514264337593543950330@-2", "-79228162514264337593543950330@-2")]
    // However coarse or fine the stated precision, half of its last digit is exact.
    [InlineData("0@-21 100000000000000000000@INF", "100000000000000000000@INF")]
    [InlineData("0@-21 600000000000000000000@INF", null)]
    [InlineData("0@-40 79228162514264337593543950335@INF", "79228162514264337593543950335@INF")]
    [InlineData("0.0000000000000000000000000001@28 0@27", "0.0000000000000000000000000001@28")]
    [InlineData("0.0000000000000000000000000001@INF 0@40", null)]
    // Beyond their precision the renderings disagree.
    [InlineData("1339000@-3 1400000@-5", null)]
    [InlineData("1339000@ 1339001@", null)]
    [InlineData("1300000@ 1339000@-3", null)]
    // Two renderings of one precision touch at a boundary, where only document order could choose.
    [InlineData("1339000@-3 1340000@-3", null)]
    // The coarse rendering agrees with each of the others, which do not agree with each other.
    [InlineData("1339000@-3 1310000@-4 1300000@-5", null)]
    public void CollapseToNaturalKey_ConsolidatedFactStatedAtSeveralPrecisions_KeepsTheAmountTheyShare(
        string renderings,
        string kept
    )
    {
        var facts = new InlineXbrlParser().Parse(QuarterlyReport(renderings));
        var candidates = XbrlFactExtractionService.SelectPersistable(
            facts,
            new Document
            {
                DocumentType = DocumentType.TenQ,
                Issuer = new EquityIssuer { Cik = "1234567" },
            },
            periodicFill: true
        );
        candidates.Should().HaveCount(renderings.Split(' ').Length);

        var collapsed = XbrlFactExtractionService.CollapseToNaturalKey(candidates);

        if (kept == null)
        {
            collapsed.Should().BeEmpty();
            return;
        }
        var (value, decimals) = Rendering(kept);
        collapsed.Should().ContainSingle();
        // The samples use the decimal point of the filing, whatever the test machine uses.
        var expected = decimal.Parse(value, CultureInfo.InvariantCulture);
        collapsed[0].Fact.Value.Should().Be(expected);
        collapsed[0]
            .Fact.Decimals.Should()
            .Be(
                decimals switch
                {
                    "" => null,
                    "INF" => int.MaxValue,
                    _ => int.Parse(decimals, CultureInfo.InvariantCulture),
                }
            );
    }

    // A filing Company Facts covers only gives its precision to rows already stored.
    [Theory]
    [InlineData("1339000@-3 1300000@-5", 0)]
    [InlineData("1339000@-3 1339000@-5", 1)]
    public void CollapseToNaturalKey_UnanimousOnly_DropsAFactStatedInTwoValues(
        string renderings,
        int kept
    )
    {
        var candidates = XbrlFactExtractionService.SelectPersistable(
            new InlineXbrlParser().Parse(QuarterlyReport(renderings)),
            new Document
            {
                DocumentType = DocumentType.TenQ,
                Issuer = new EquityIssuer { Cik = "1234567" },
            },
            periodicFill: true
        );

        XbrlFactExtractionService
            .CollapseToNaturalKey(candidates, unanimousOnly: true)
            .Should()
            .HaveCount(kept);
    }

    // 5.64 dirhams and 5.6 dollars a share, both restated in euros, are two figures and no roundings
    // of one.
    [Fact]
    public void CollapseToNaturalKey_FiguresRestatedFromTwoCurrencies_AreDropped()
    {
        XbrlFactExtractionService
            .CollapseToNaturalKey([Restated(5.64m, 2), Restated(5.6m, 1)])
            .Should()
            .BeEmpty();
    }

    private static XbrlFactExtractionService.PersistableXbrlFact Restated(
        decimal value,
        int decimals
    ) =>
        new()
        {
            Fact = new ParsedXbrlFact
            {
                Tag = "BasicEarningsLossPerShare",
                Unit = "EUR/shares",
                Value = value,
                Decimals = decimals,
                HasRestatedUnit = true,
            },
            Taxonomy = Equibles.Sec.FinancialFacts.Data.Enums.FactTaxonomy.IfrsFull,
            Tag = "BasicEarningsLossPerShare",
            DimensionsKey = "",
        };

    private static (string Value, string Decimals) Rendering(string rendering)
    {
        var parts = rendering.Split('@');
        return (parts[0], parts[1]);
    }

    private static string QuarterlyReport(string renderings)
    {
        var facts = renderings
            .Split(' ')
            .Select(Rendering)
            .Select(r =>
                "<ix:nonFraction name=\"us-gaap:CashAndCashEquivalentsAtCarryingValue\" contextRef=\"c\" unitRef=\"usd\""
                + (r.Decimals == "" ? "" : $" decimals=\"{r.Decimals}\"")
                + $">{r.Value}</ix:nonFraction>"
            );
        return "<html xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\" xmlns:xbrli=\"http://www.xbrl.org/2003/instance\" xmlns:us-gaap=\"http://fasb.org/us-gaap/2025\" xmlns:iso4217=\"http://www.xbrl.org/2003/iso4217\"><body>"
            + "<xbrli:context id=\"c\"><xbrli:entity><xbrli:identifier scheme=\"http://www.sec.gov/CIK\">0001234567</xbrli:identifier></xbrli:entity><xbrli:period><xbrli:instant>2026-03-31</xbrli:instant></xbrli:period></xbrli:context>"
            + "<xbrli:unit id=\"usd\"><xbrli:measure>iso4217:USD</xbrli:measure></xbrli:unit>"
            + string.Join(" ", facts)
            + "</body></html>";
    }
}

using System.Globalization;
using Equibles.EquityMarkets.BusinessLogic.Firds;
using Equibles.Prices.Data.Models;

namespace Equibles.UnitTests.EquityMarkets;

// Contract: the closes of two lines run on only when every one of the old line's last ones agrees with the new line's
// first, and with the new line's own of the same day; a close missing on either side says nothing.
public class SuccessionPriceEvidenceTests
{
    // Five changes of ISIN of 2026 as their closes are stored; "-" is a day without a trade.
    private const string Alzchem =
        "09-08 165.3|09-09 162.5|09-10 164.2|09-11 160.4|09-14 159.5|09-15 160.4|09-16 159.8";
    private const string AlzchemAfter = Alzchem + "|09-18 165.64|09-21 162.66";
    private const string Pfisterer =
        "09-28 64.3|09-29 64.4|09-30 63.8|10-01 63.25|10-02 63.45|10-05 65.25|10-06 68.75";
    private const string PfistererAfter = Pfisterer + "|10-07 66.6|10-08 66.6 -|10-09 64.51";
    private const string Sveafastigheter =
        "09-08 31|09-09 30.35|09-10 29.9|09-11 29.85|09-14 29.15|09-15 29.85|09-16 29.85|09-17 31.5";
    private const string SveafastigheterAfter = Sveafastigheter + "|09-18 31.85";
    private const string Medondo = "10-16 0.1605|10-19 0.1615|10-20 0.135|10-21 0.163|10-22 1.745";
    private const string MedondoAfter =
        "10-16 1.605|10-19 1.615|10-20 1.35|10-21 1.63|10-22 1.745|10-23 1.635|10-26 1.595";
    private const string Nakiki = "11-02 0.1445|11-05 0.1445|11-06 0.1695|11-09 0.111";
    private const string NakikiAfter =
        "11-02 0.7225|11-05 0.7225|11-06 0.8475 -|11-09 0.555|11-10 0.85|11-12 1.5";

    [Theory]
    [InlineData("09-17", Alzchem, AlzchemAfter, true)]
    [InlineData("10-08", Pfisterer, PfistererAfter, true)]
    [InlineData("09-18", Sveafastigheter, SveafastigheterAfter, true)]
    [InlineData("10-26", Medondo, MedondoAfter, false)]
    [InlineData("11-12", Nakiki, NakikiAfter, false)]
    public void ARecordedChange_RunsOnUnlessTheShareWasConsolidated(
        string effectiveOn,
        string replaced,
        string successor,
        bool runsOn
    ) => Read(replaced, successor, effectiveOn).RunsOn().Should().Be(runsOn);

    // medondo's last close was already restated, so read alone it would hide the ten old shares in each new one.
    [Fact]
    public void TheOldLinesLastCloseAlone_DoesNotDecide()
    {
        Read("10-22 1.745", MedondoAfter, "10-26").RunsOn().Should().BeTrue();
        Read("10-21 0.163|10-22 1.745", "10-26 1.595", "10-26").RunsOn().Should().BeFalse();
    }

    [Theory]
    [InlineData("a move of a tenth", "09-16 100", "09-17 110", true)]
    [InlineData("a five-for-four split", "09-16 100", "09-17 80", false)]
    [InlineData("a one-for-two consolidation", "09-16 100", "09-17 200", false)]
    [InlineData("an eleven-for-ten split", "09-16 100", "09-16 90.91|09-17 91", false)]
    [InlineData("a close before the reach", "09-06 20|09-16 100", "09-17 100", true)]
    public void AChangeOfBasis_ShowsInTheMoveOrOnADayBothHave(
        string because,
        string replaced,
        string successor,
        bool runsOn
    ) => Read(replaced, successor, "09-17").RunsOn().Should().Be(runsOn, because);

    [Theory]
    [InlineData("the old line has no close", "", "09-17 100")]
    [InlineData("the old line's closes ended long before", "09-06 100", "09-17 100")]
    [InlineData("the new line has no close", "09-16 100", "")]
    [InlineData("the new line only has the old one's", "09-16 100", "09-16 100")]
    [InlineData("the new line has not traded", "09-16 100", "09-17 100 -")]
    [InlineData("the new line first trades long after", "09-16 100", "09-28 100")]
    public void ACloseMissingOnEitherSide_SaysNothing(
        string because,
        string replaced,
        string successor
    ) => Read(replaced, successor, "09-17").Should().BeNull(because);

    // Pfisterer's new line opened on the 8th and first traded on the 9th; its old one last traded on the 6th.
    [Fact]
    public void TheHandover_ReachesFromTheLastOldTradeToTheFirstNewOne()
    {
        var closes = Read(Pfisterer, PfistererAfter, "10-08");

        (closes.From, closes.To).Should().Be((Day("10-07"), Day("10-09")));
    }

    private static SuccessionPriceEvidence Read(
        string replaced,
        string successor,
        string effectiveOn
    ) => SuccessionPriceEvidence.Read(Bars(replaced), Bars(successor), Day(effectiveOn));

    private static IEnumerable<EquityDailyStockPrice> Bars(string closes) =>
        from close in closes.Split('|', StringSplitOptions.RemoveEmptyEntries)
        let parts = close.Split(' ')
        select new EquityDailyStockPrice
        {
            Date = Day(parts[0]),
            Close = decimal.Parse(parts[1], CultureInfo.InvariantCulture),
            Volume = parts.Length == 2 ? 100 : 0,
        };

    private static DateOnly Day(string day) =>
        DateOnly.ParseExact($"2026-{day}", "yyyy-MM-dd", CultureInfo.InvariantCulture);
}

using Equibles.Fred.HostedService;
using Equibles.Fred.HostedService.Bcrp;

namespace Equibles.UnitTests.Fred;

// The BCRPData series API's answers as they were served on 2026-12-11.
public class BcrpSeriesSourcesTests
{
    private const string Gold = "Cotizaciones internacionales - Oro (Londres, US$ por onzas troy)";
    private const string Silver =
        "Cotizaciones internacionales - Plata (H.Harman, US$ por onzas troy)";
    private static readonly DateOnly Through = new(2026, 12, 11);

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fred", "Fixtures", name));

    // Asked gold then silver, the bank answered silver first: values follow its own list, never the order asked.
    [Fact]
    public void ValuesFollowTheAnswersOwnSeriesOrder()
    {
        var answered = BcrpSeriesSources.Parse(Fixture("bcrp-silver-gold-2025-09.json"), Through);

        answered.Select(series => series.Name).Should().Equal(Silver, Gold);
        var day = new DateOnly(2025, 9, 1);
        answered[0].Points.Single(point => point.Date == day).Value.Should().Be(40.6801m);
        answered[1].Points.Single(point => point.Date == day).Value.Should().Be(3476.07m);
    }

    // "01.Set.25" is 1 September; English months elsewhere in the same answer.
    [Fact]
    public void SeptemberReadsAsTheBankWritesIt()
    {
        var gold = BcrpSeriesSources.Parse(Fixture("bcrp-silver-gold-2025-09.json"), Through)[1];

        gold.Points.Select(point => point.Date)
            .Should()
            .StartWith(new DateOnly(2025, 8, 25))
            .And.Contain(new DateOnly(2025, 9, 10))
            .And.HaveCount(13);
    }

    // The configuration says two decimals; the values carry four, and every one is kept.
    [Fact]
    public void EveryStatedDecimalIsKept()
    {
        var silver = BcrpSeriesSources.Parse(Fixture("bcrp-silver-gold-2025-09.json"), Through)[0];

        silver
            .Points.Single(point => point.Date == new DateOnly(2025, 8, 27))
            .Value.Should()
            .Be(38.6135m);
        silver
            .Points.Single(point => point.Date == new DateOnly(2025, 9, 10))
            .Value.Should()
            .Be(41.145m);
    }

    // The newest business days are stated "n.d." until the bank fills them in.
    [Fact]
    public void ADayStatedWithoutAValueIsKeptEmpty()
    {
        var silver = BcrpSeriesSources.Parse(Fixture("bcrp-silver-2026-12.json"), Through).Single();

        silver.Name.Should().Be(Silver);
        silver.Points.Should().HaveCount(10);
        silver.Points[^1].Should().Be(new IndicatorPoint(new DateOnly(2026, 12, 11), null));
        silver.Points[^2].Value.Should().BeNull();
        silver.Points[^3].Should().Be(new IndicatorPoint(new DateOnly(2026, 12, 9), 47.0056m));
    }

    // Two-digit years fall in the century that keeps them on or before the last day asked for.
    [Fact]
    public void ALastCenturyYearReadsInItsCentury()
    {
        var gold = BcrpSeriesSources.Parse(Fixture("bcrp-gold-1997-01.json"), Through).Single();

        gold.Points[0].Should().Be(new IndicatorPoint(new DateOnly(1996, 12, 26), null));
        gold.Points.First(point => point.Value != null)
            .Should()
            .Be(new IndicatorPoint(new DateOnly(1997, 1, 2), 366.1m));
    }

    // On a London holiday the bank states the day before's value again; it is stored as stated.
    [Fact]
    public void AHolidayKeepsTheValueTheBankStates()
    {
        var gold = BcrpSeriesSources.Parse(Fixture("bcrp-gold-2025-12.json"), Through).Single();

        gold.Points.Single(point => point.Date == new DateOnly(2025, 12, 25))
            .Value.Should()
            .Be(4479.42m);
    }

    [Theory]
    [InlineData("15.Ene.24", 2024, 1, 15)]
    [InlineData("29.Feb.24", 2024, 2, 29)]
    [InlineData("02.Abr.24", 2024, 4, 2)]
    [InlineData("12.Ago.24", 2024, 8, 12)]
    [InlineData("09.Sep.24", 2024, 9, 9)]
    [InlineData("31.Dic.24", 2024, 12, 31)]
    public void SpanishMonthsReadToo(string period, int year, int month, int day)
    {
        var json =
            $$"""{"config":{"series":[{"name":"x","dec":"2"}]},"periods":[{"name":"{{period}}","values":["1.5"]}]}""";

        BcrpSeriesSources
            .Parse(json, Through)
            .Single()
            .Points.Single()
            .Date.Should()
            .Be(new DateOnly(year, month, day));
    }

    [Theory]
    [InlineData("<html><body>Error</body></html>")]
    [InlineData(
        """{"config":{"series":[{"name":"x"}]},"periods":[{"name":"02.Jan.97","values":["1","2"]}]}"""
    )]
    [InlineData(
        """{"config":{"series":[{"name":"x"}]},"periods":[{"name":"31.Feb.97","values":["1"]}]}"""
    )]
    [InlineData(
        """{"config":{"series":[{"name":"x"}]},"periods":[{"name":"02.Jan.97","values":["1,5"]}]}"""
    )]
    [InlineData("""{"config":{"series":[]},"periods":[]}""")]
    public void AnAnswerThatIsNotTheSeriesFormatIsRefused(string body)
    {
        var parse = () => BcrpSeriesSources.Parse(body, Through);

        parse.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void TheAddressAsksOneSeriesBetweenTwoDays()
    {
        BcrpSeriesSources
            .Address("PD04704XD", new DateOnly(1997, 1, 1), Through)
            .ToString()
            .Should()
            .Be(
                "https://estadisticas.bcrp.gob.pe/estadisticas/series/api/PD04704XD/json/1997-01-01/2026-12-11/ing"
            );
    }
}

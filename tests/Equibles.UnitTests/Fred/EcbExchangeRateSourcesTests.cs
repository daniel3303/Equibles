using System.Globalization;
using Equibles.Fred.HostedService;
using Equibles.Fred.HostedService.Ecb;

namespace Equibles.UnitTests.Fred;

// The ECB Data Portal's SDMX-JSON answers as they were served on 2026-12-06.
public class EcbExchangeRateSourcesTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fred", "Fixtures", name));

    [Fact]
    public void TheListNamesEveryRateFromTheEcbsOwnMetadata()
    {
        var listed = EcbExchangeRateSources.ParseList(Fixture("ecb-exr-list-2026-12-06.json"));

        listed.Should().HaveCount(44);
        listed
            .Single(series => series.Currency == "PLN")
            .Should()
            .Be(
                new EcbListedSeries(
                    "EXR.D.PLN.EUR.SP00.A",
                    "PLN",
                    "D",
                    "Polish zloty per euro (ECB reference exchange rate)",
                    "Polish zloty per euro",
                    new DateOnly(2026, 12, 4)
                )
            );
        listed
            .Single(series => series.Currency == "RUB")
            .LastObservation.Should()
            .Be(new DateOnly(2022, 3, 1));
    }

    // The ECB's title reads "Euro/Bulgarian lev" for a rate stated in lev per euro, so the direction comes from the
    // key's currency and denominator, never from the title.
    [Fact]
    public void ARetiredRateReadsInTheDirectionItsKeyStates()
    {
        var lev = EcbExchangeRateSources
            .ParseList(Fixture("ecb-exr-list-2026-12-06.json"))
            .Single(series => series.Currency == "BGN");

        lev.Units.Should().Be("Bulgarian lev per euro");
        lev.LastObservation.Should().Be(new DateOnly(2025, 12, 31));
    }

    [Fact]
    public void AnIndicativeRateIsNeverTitledAReferenceRate()
    {
        var peso = EcbExchangeRateSources
            .ParseList(Fixture("ecb-exr-list-2026-12-06.json"))
            .Single(series => series.Currency == "ARS");

        peso.Title.Should().Be("Argentine peso per euro (Indicative exchange rate)");
    }

    [Fact]
    public void TheWindowIsReadForEveryRate_WhateverTheMachineCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            var answer = EcbExchangeRateSources.ParseObservations(
                Fixture("ecb-exr-window-2026-11-23.json")
            );

            answer.Should().HaveCount(29);
            var zloty = answer["EXR.D.PLN.EUR.SP00.A"];
            zloty.Should().HaveCount(10);
            zloty[0].Should().Be(new IndicatorPoint(new DateOnly(2026, 11, 23), 4.4588m));
            zloty[^1].Should().Be(new IndicatorPoint(new DateOnly(2026, 12, 4), 4.449m));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // 1999-12-31 was a TARGET holiday: the ECB states the day without a rate.
    [Fact]
    public void ADayWithoutARateIsKeptWithoutAValue()
    {
        var zloty = EcbExchangeRateSources.ParseObservations(Fixture("ecb-exr-pln-1999-12.json"))[
            "EXR.D.PLN.EUR.SP00.A"
        ];

        zloty.Should().HaveCount(10);
        zloty
            .Should()
            .ContainSingle(point => point.Value == null)
            .Which.Date.Should()
            .Be(new DateOnly(1999, 12, 31));
        zloty[^1].Should().Be(new IndicatorPoint(new DateOnly(2000, 1, 7), 4.1897m));
    }

    // A window after a retired rate's last day is answered with an empty body, which holds no observation.
    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void AnEmptyAnswerHoldsNoObservation(string body)
    {
        EcbExchangeRateSources.ParseObservations(body).Should().BeEmpty();
    }

    [Theory]
    [InlineData("<html>Service unavailable</html>")]
    [InlineData("{}")]
    public void AnAnswerOfAnotherShapeIsRefused(string body)
    {
        var read = () => EcbExchangeRateSources.ParseObservations(body);

        read.Should().Throw<InvalidDataException>();
    }

    // A monthly average shares the currency but is not the daily rate its id would name.
    [Fact]
    public void ASeriesOtherThanADailyEuroRateIsRefused()
    {
        const string monthly = """
            {"dataSets":[{"series":{"0:0:0:0:0":{"observations":{"0":[4.25]}}}}],
             "structure":{"dimensions":{
               "series":[{"id":"FREQ","values":[{"id":"M"}]},{"id":"CURRENCY","values":[{"id":"PLN"}]},
                 {"id":"CURRENCY_DENOM","values":[{"id":"EUR"}]},{"id":"EXR_TYPE","values":[{"id":"SP00"}]},
                 {"id":"EXR_SUFFIX","values":[{"id":"A"}]}],
               "observation":[{"id":"TIME_PERIOD","values":[{"id":"2026-11-30"}]}]}}}
            """;

        var read = () => EcbExchangeRateSources.ParseObservations(monthly);

        read.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void AddressesNameTheKeyAndTheWindow()
    {
        EcbExchangeRateSources
            .ListAddress()
            .ToString()
            .Should()
            .Be(
                "https://data-api.ecb.europa.eu/service/data/EXR/D..EUR.SP00.A?lastNObservations=1&format=jsondata"
            );
        EcbExchangeRateSources
            .ObservationsAddress("EXR.D.PLN.EUR.SP00.A", new DateOnly(2026, 11, 3))
            .ToString()
            .Should()
            .Be(
                "https://data-api.ecb.europa.eu/service/data/EXR/D.PLN.EUR.SP00.A?format=jsondata&detail=dataonly&startPeriod=2026-11-03"
            );
        EcbExchangeRateSources
            .ObservationsAddress("EXR.D.PLN.EUR.SP00.A", null)
            .ToString()
            .Should()
            .EndWith("D.PLN.EUR.SP00.A?format=jsondata&detail=dataonly");
    }
}

using Equibles.Fred.Data;

namespace Equibles.UnitTests.Fred;

public class EuroExchangeRatesTests
{
    [Theory]
    [InlineData("PLN", "ECB-EXR.D.PLN.EUR.SP00.A")]
    [InlineData(" usd ", "ECB-EXR.D.USD.EUR.SP00.A")]
    public void SeriesId_NamesTheDailyRateOfTheCurrency(string currency, string seriesId)
    {
        EuroExchangeRates.SeriesId(currency).Should().Be(seriesId);
    }

    [Theory]
    [InlineData("EURO")]
    [InlineData("P1N")]
    [InlineData("")]
    [InlineData(null)]
    public void SeriesId_RefusesWhatIsNotACurrencyCode(string currency)
    {
        var name = () => EuroExchangeRates.SeriesId(currency);

        name.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("ECB-EXR.D.PLN.EUR.SP00.A", "PLN")]
    [InlineData("ecb-exr.d.jpy.eur.sp00.a", "JPY")]
    [InlineData("EXR.D.CHF.EUR.SP00.A", "CHF")]
    [InlineData("ECB-EXR.M.PLN.EUR.SP00.A", null)]
    [InlineData("ECB-EXR.D.PLN.USD.SP00.A", null)]
    [InlineData("ECB-EXR.D.PLN.EUR.SP00.E", null)]
    [InlineData("DEXUSEU", null)]
    [InlineData("BOC-AVG.INTWO", null)]
    [InlineData(null, null)]
    public void CurrencyOf_ReadsOnlyADailyEuroRate(string seriesId, string currency)
    {
        EuroExchangeRates.CurrencyOf(seriesId).Should().Be(currency);
    }

    [Theory]
    [InlineData(4.0, 0.25)]
    [InlineData(0.0, null)]
    [InlineData(-1.0, null)]
    [InlineData(null, null)]
    public void EurosPerUnit_InvertsAPositiveRate(double? unitsPerEuro, double? eurosPerUnit)
    {
        EuroExchangeRates.EurosPerUnit((decimal?)unitsPerEuro).Should().Be((decimal?)eurosPerUnit);
    }
}

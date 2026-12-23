namespace Equibles.Fred.Data;

// Series the Central Reserve Bank of Peru publishes through its BCRPData service. Each keeps the bank's own series code
// behind a publisher prefix, so one public id never names two series.
public static class BcrpSeries
{
    public const string SeriesIdPrefix = "BCRP-";

    // "Cotizaciones internacionales - Oro (Londres, US$ por onzas troy)": gold in London, US dollars per troy ounce.
    public const string GoldCode = "PD04704XD";

    // "Cotizaciones internacionales - Plata (H.Harman, US$ por onzas troy)": silver, US dollars per troy ounce.
    public const string SilverCode = "PD04702XD";

    public static readonly string Gold = SeriesId(GoldCode);
    public static readonly string Silver = SeriesId(SilverCode);

    // The public id of a series code, e.g. BCRP-PD04704XD for PD04704XD.
    public static string SeriesId(string code) => SeriesIdPrefix + code;
}

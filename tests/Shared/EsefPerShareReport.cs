using System.Globalization;
using System.Text;

namespace Equibles.TestSupport;

/// <summary>
/// A minimal European inline report: one consolidated line per call, printed in the comma-decimal style most of these
/// reports use, so a test states the text, the scale and the precision a filer tagged.
/// </summary>
internal sealed class EsefPerShareReport
{
    public const string BasicEps = "BasicEarningsLossPerShare";
    public const string DilutedEps = "DilutedEarningsLossPerShare";
    public const string Dividend = "DividendsRecognisedAsDistributionsToOwnersPerShare";
    public const string OwnersProfit = "ProfitLossAttributableToOwnersOfParent";
    public const string WeightedShares = "WeightedAverageShares";
    public const string SharesIssued = "NumberOfSharesIssued";

    private const string PerShareUnit = "eps";
    private const string MoneyUnit = "eur";
    private const string SharesUnit = "shares";

    private readonly StringBuilder _lines = new();
    private readonly SortedSet<int> _years = [];

    public EsefPerShareReport PerShare(
        string tag,
        int year,
        string text,
        int? scale = null,
        int? decimals = 2
    ) => Line(tag, year, PerShareUnit, text, scale, decimals);

    public EsefPerShareReport Money(string tag, int year, string text, int? scale = null) =>
        Line(tag, year, MoneyUnit, text, scale, null);

    public EsefPerShareReport Shares(string tag, int year, string text, int? scale = null) =>
        Line(tag, year, SharesUnit, text, scale, null);

    /// <summary>A printed line without a tag, such as a heading, a row label or the unit after a number.</summary>
    public EsefPerShareReport Text(string text)
    {
        _lines.Append(CultureInfo.InvariantCulture, $"<p>{text}</p>");
        return this;
    }

    public string Build(
        string legalEntityIdentifier,
        string currency = "EUR",
        string perShareCurrency = null
    )
    {
        var contexts = string.Concat(
            _years.Select(year =>
                $"<xbrli:context id=\"y{year}\"><xbrli:entity><xbrli:identifier "
                + $"scheme=\"http://standards.iso.org/iso/17442\">{legalEntityIdentifier}</xbrli:identifier></xbrli:entity>"
                + $"<xbrli:period><xbrli:startDate>{year}-01-01</xbrli:startDate><xbrli:endDate>{year}-12-31</xbrli:endDate>"
                + "</xbrli:period></xbrli:context>"
            )
        );
        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
            + "<html xmlns=\"http://www.w3.org/1999/xhtml\" xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\" "
            + "xmlns:ixt=\"http://www.xbrl.org/inlineXBRL/transformation/2022-02-16\" "
            + "xmlns:ifrs-full=\"https://xbrl.ifrs.org/taxonomy/2024-03-27/ifrs-full\" "
            + "xmlns:iso4217=\"http://www.xbrl.org/2003/iso4217\" xmlns:xbrli=\"http://www.xbrl.org/2003/instance\">"
            + "<head><title>Annual report</title></head><body><ix:header><ix:resources>"
            + contexts
            + $"<xbrli:unit id=\"{MoneyUnit}\"><xbrli:measure>iso4217:{currency}</xbrli:measure></xbrli:unit>"
            + $"<xbrli:unit id=\"{SharesUnit}\"><xbrli:measure>xbrli:shares</xbrli:measure></xbrli:unit>"
            + $"<xbrli:unit id=\"{PerShareUnit}\"><xbrli:divide><xbrli:unitNumerator><xbrli:measure>iso4217:"
            + $"{perShareCurrency ?? currency}</xbrli:measure></xbrli:unitNumerator><xbrli:unitDenominator><xbrli:measure>xbrli:shares</xbrli:measure>"
            + "</xbrli:unitDenominator></xbrli:divide></xbrli:unit></ix:resources></ix:header>"
            + _lines
            + "</body></html>";
    }

    public EsefPerShareReport DotDecimal(string tag, int year, string text, int? scale = null) =>
        Line(tag, year, PerShareUnit, text, scale, 2, "num-dot-decimal");

    private EsefPerShareReport Line(
        string tag,
        int year,
        string unit,
        string text,
        int? scale,
        int? decimals,
        string format = "num-comma-decimal"
    )
    {
        _years.Add(year);
        _lines.Append(
            CultureInfo.InvariantCulture,
            $"<p><ix:nonFraction format=\"ixt:{format}\" name=\"ifrs-full:{tag}\" contextRef=\"y{year}\" "
        );
        _lines.Append(CultureInfo.InvariantCulture, $"unitRef=\"{unit}\"");
        if (scale != null)
            _lines.Append(CultureInfo.InvariantCulture, $" scale=\"{scale}\"");
        if (decimals != null)
            _lines.Append(CultureInfo.InvariantCulture, $" decimals=\"{decimals}\"");
        _lines.Append(CultureInfo.InvariantCulture, $">{text}</ix:nonFraction></p>");
        return this;
    }
}

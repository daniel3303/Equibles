using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// A number whose separators do not fit its declared format. Martela's FY2020 report files a loss per share of 1,16 as
/// dot-decimal beside a loss of 4,806 thousand: the first can only be 1.16, the second is a grouped number.
/// </summary>
public class InlineXbrlParserSeparatorFitTests
{
    [Theory]
    // The only separator is the grouping one and too few digits follow it: it is the decimal separator.
    [InlineData("ixt:num-dot-decimal", "1,16", 1.16, 116.0)]
    [InlineData("ixt:num-dot-decimal", "2,6", 2.6, 26.0)]
    [InlineData("ixt:numdotdecimal", "12,50", 12.5, 1250.0)]
    [InlineData("ixt:num-comma-decimal", "1.16", 1.16, 116.0)]
    [InlineData("ixt:numcommadecimal", "(0.61)", -0.61, -61.0)]
    // Everything that fits its format reads as declared.
    [InlineData("ixt:num-dot-decimal", "4,806", 4806.0, null)]
    [InlineData("ixt:num-dot-decimal", "0,818", 818.0, null)]
    [InlineData("ixt:num-dot-decimal", "1,234,567.89", 1234567.89, null)]
    [InlineData("ixt:num-dot-decimal", "1.16", 1.16, null)]
    [InlineData("ixt:num-dot-decimal", "2.123456", 2.123456, null)]
    [InlineData("ixt:num-comma-decimal", "1.234.567,8", 1234567.8, null)]
    [InlineData("ixt:num-comma-decimal", "1 234 567", 1234567.0, null)]
    [InlineData("ixt:num-comma-decimal", "0,818", 0.818, null)]
    // Indian grouping has one reading too.
    [InlineData("ixt:num-dot-decimal", "12,34,567", 1234567.0, null)]
    // Formats that say nothing about separators, and no format, keep the tolerant reading.
    [InlineData("ixt:num-dot-decimal-in", "1,16", 116.0, null)]
    [InlineData(null, "1,16", 116.0, null)]
    [InlineData(null, "1,2,3", 123.0, null)]
    public void Parse_SeparatorsAgainstTheFormat(
        string format,
        string text,
        double expected,
        double? earlierRead
    )
    {
        var fact = Parse(format, text).Should().ContainSingle().Subject;

        fact.Value.Should().Be((decimal)expected);
        fact.EarlierReadValue.Should().Be((decimal?)earlierRead);
    }

    [Theory]
    [InlineData("ixt:num-dot-decimal", "1.234,56")]
    [InlineData("ixt:num-dot-decimal", "1,2345")]
    [InlineData("ixt:num-dot-decimal", "1,234,56")]
    [InlineData("ixt:num-dot-decimal", "1,16.5")]
    [InlineData("ixt:num-comma-decimal", "1,234.56")]
    [InlineData("ixt:num-comma-decimal", "1.234.5")]
    public void Parse_SeparatorsWithNoSingleReading_GiveNoFact(string format, string text)
    {
        Parse(format, text).Should().BeEmpty();
    }

    [Fact]
    public void Parse_LostSeparatorWithAScale_AppliesTheScaleToBothReadings()
    {
        var fact = Parse("ixt:num-dot-decimal", "2,60", " scale=\"3\"").Single();

        fact.Value.Should().Be(2600m);
        fact.EarlierReadValue.Should().Be(260_000m);
    }

    [Theory]
    [InlineData("0,818", LoneGroupSeparator.AfterZero)]
    [InlineData("3,841", LoneGroupSeparator.AfterDigits)]
    [InlineData("-3,285", LoneGroupSeparator.AfterDigits)]
    [InlineData("3841", LoneGroupSeparator.None)]
    [InlineData("3,841.5", LoneGroupSeparator.None)]
    [InlineData("3,841,000", LoneGroupSeparator.None)]
    public void Parse_LoneGroup_IsMarked(string text, LoneGroupSeparator expected)
    {
        Parse("ixt:num-dot-decimal", text).Single().LoneGroup.Should().Be(expected);
    }

    private static List<ParsedXbrlFact> Parse(string format, string text, string attributes = "") =>
        new InlineXbrlParser().Parse(
            "<html xmlns=\"http://www.w3.org/1999/xhtml\" xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\" "
                + "xmlns:ixt=\"http://www.xbrl.org/inlineXBRL/transformation/2022-02-16\" "
                + "xmlns:xbrli=\"http://www.xbrl.org/2003/instance\" "
                + "xmlns:ifrs-full=\"https://xbrl.ifrs.org/taxonomy/2024-03-27/ifrs-full\"><body><ix:header><ix:resources>"
                + "<xbrli:context id=\"c\"><xbrli:entity><xbrli:identifier scheme=\"x\">0</xbrli:identifier></xbrli:entity>"
                + "<xbrli:period><xbrli:instant>2024-12-31</xbrli:instant></xbrli:period></xbrli:context>"
                + "<xbrli:unit id=\"u\"><xbrli:measure>iso4217:EUR</xbrli:measure></xbrli:unit></ix:resources></ix:header>"
                + $"<ix:nonFraction name=\"ifrs-full:Revenue\" contextRef=\"c\" unitRef=\"u\"{attributes}"
                + (format == null ? "" : $" format=\"{format}\"")
                + $">{text}</ix:nonFraction></body></html>"
        );
}

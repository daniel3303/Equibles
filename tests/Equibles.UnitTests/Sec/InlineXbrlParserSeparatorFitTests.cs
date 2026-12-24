using System.Globalization;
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
    // One separator left at the end closes the figure.
    [InlineData("ixt:num-dot-decimal", "1234,", 1234.0, null)]
    [InlineData("ixt:num-dot-decimal", "1,234,", 1234.0, null)]
    [InlineData("ixt:num-comma-decimal", "1234,", 1234.0, null)]
    [InlineData("ixt:num-comma-decimal", "1.234.", 1234.0, null)]
    // A whole last group and no lost digit make a whole number, by lakhs and crores or by a slip.
    [InlineData("ixt:num-dot-decimal", "12,34,567", 1234567.0, null)]
    [InlineData("ixt:num-dot-decimal", "1,0,700,955", 10700955.0, null)]
    // Two groups that lost the separator between them (net loss of a TenQ, equal in the next one).
    [InlineData("ixt:num-dot-decimal", "28,311612", 28311612.0, null)]
    // Nothing is grouped after a lone zero.
    [InlineData("ixt:num-dot-decimal", "0,3128", 0.3128, 3128.0)]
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
    // The tag starts after the first digits: the page prints 2,241,133.
    [InlineData("ixt:num-dot-decimal", ",241,133")]
    // Misprint of 9,999,990.
    [InlineData("ixt:num-dot-decimal", "9,9999,990")]
    public void Parse_SeparatorsWithNoSingleReading_GiveNoFact(string format, string text)
    {
        Parse(format, text).Should().BeEmpty();
    }

    [Theory]
    [InlineData("1,234,56", 123_456_000.0)]
    [InlineData("(1,234,56)", -123_456_000.0)]
    // The earlier read failed on this one too, so no row can hold it.
    [InlineData("1.234.56", null)]
    public void ParseEnvelope_RefusedText_IsReportedWithWhatAnEarlierReadMadeOfIt(
        string text,
        double? earlier
    )
    {
        var result = new InlineXbrlParser().ParseEnvelope(
            Report("ixt:num-dot-decimal", text, " scale=\"3\"")
        );

        result.Facts.Should().BeEmpty();
        var figure = result.UnreadableFigures.Should().ContainSingle().Subject;
        figure.Text.Should().Be(text);
        figure.Fact.Tag.Should().Be("Revenue");
        figure.Fact.FiledFormat.Should().Be("num-dot-decimal");
        figure.Fact.EarlierReadValue.Should().Be((decimal?)earlier);
    }

    // A dash or a word was never read as a number, so it is no refusal.
    [Fact]
    public void ParseEnvelope_TextThatIsNoNumber_IsNotReported()
    {
        new InlineXbrlParser()
            .ParseEnvelope(Report("ixt:num-dot-decimal", "n/a"))
            .UnreadableFigures.Should()
            .BeEmpty();
    }

    [Fact]
    public void Parse_LostSeparatorWithAScale_AppliesTheScaleToBothReadings()
    {
        var fact = Parse("ixt:num-dot-decimal", "2,60", " scale=\"3\"").Single();

        fact.Value.Should().Be(2600m);
        fact.EarlierReadValue.Should().Be(260_000m);
    }

    [Theory]
    // More decimals than a group on a figure per share; on an amount, a misprint.
    [InlineData("1,0748", "EUR/shares", null, 1.0748, 10748.0)]
    // The scale makes up for the separator the filer's own reader dropped: 22.21 per share and 738.2 million.
    [InlineData("22,21", "EUR/shares", "-2", 22.21, null)]
    [InlineData("738,2", "SEK", "5", 738200000.0, null)]
    // A percentage is filed at scale -2 as a matter of course.
    [InlineData("7,5", "pure", "-2", 0.075, 0.75)]
    [InlineData("26,50", "SEK/shares", null, 26.5, 2650.0)]
    [InlineData("292,8", "SEK", "6", 292800000.0, 2928000000.0)]
    public void Parse_LoneSeparator_ReadsByUnitAndScale(
        string text,
        string unit,
        string scale,
        double expected,
        double? earlierRead
    )
    {
        var fact = Parse("ixt:num-dot-decimal", text, Scale(scale), unit).Single();

        fact.Value.Should().Be((decimal)expected);
        fact.EarlierReadValue.Should().Be((decimal?)earlierRead);
    }

    // Boliden's FY2022 report tags the note column of its balance sheet as amounts in millions.
    [Theory]
    [InlineData("26, 27")]
    [InlineData("12, 2 6")]
    [InlineData("26, 27, 29")]
    public void Parse_NoteNumbersTaggedAsAnAmount_GiveNoFact(string text)
    {
        Parse("ixt:num-dot-decimal", text, Scale("6"), "SEK").Should().BeEmpty();
    }

    // Every distinct text a survey of 4,371 stored filings holds outside its declared format, each reading checked
    // against other filings of the figure or the page around it where one exists.
    [Fact]
    public void Parse_EveryRecordedMisfit_ReadsAsChecked()
    {
        var wrong = new List<string>();
        var lines = File.ReadAllLines(
            Path.Combine(AppContext.BaseDirectory, "Sec", "Fixtures", "inline-separator-shapes.csv")
        );
        foreach (var line in lines.Skip(1))
        {
            // format,unit,scale,"text",reading,value,declared: only the text can hold a comma.
            var head = line.Split(',', 4);
            var tail = head[3].Split(',');
            var text = string.Join(',', tail[..^3]).Trim('"');
            var (reading, value, declared) = (tail[^3], tail[^2], Number(tail[^1]));

            var result = new InlineXbrlParser().ParseEnvelope(
                Report($"ixt:{head[0]}", text, Scale(head[2]), head[1])
            );

            var fact = result.Facts.SingleOrDefault();
            var refused = result.UnreadableFigures.SingleOrDefault()?.Fact;
            var asChecked = reading switch
            {
                "none" => fact == null && refused?.EarlierReadValue == declared,
                "decimal" => fact?.Value == Number(value) && fact.EarlierReadValue == declared,
                _ => fact?.Value == Number(value) && fact.EarlierReadValue == null,
            };
            if (!asChecked)
                wrong.Add(
                    $"{line} -> {fact?.Value} (earlier {(fact ?? refused)?.EarlierReadValue})"
                );
        }

        lines.Should().HaveCount(654);
        wrong.Should().BeEmpty();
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

    private static decimal Number(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);

    private static string Scale(string scale) =>
        string.IsNullOrEmpty(scale) ? "" : $" scale=\"{scale}\"";

    private static List<ParsedXbrlFact> Parse(
        string format,
        string text,
        string attributes = "",
        string unit = "EUR"
    ) => new InlineXbrlParser().Parse(Report(format, text, attributes, unit));

    private static string Report(
        string format,
        string text,
        string attributes = "",
        string unit = "EUR"
    ) =>
        "<html xmlns=\"http://www.w3.org/1999/xhtml\" xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\" "
        + "xmlns:ixt=\"http://www.xbrl.org/inlineXBRL/transformation/2022-02-16\" "
        + "xmlns:xbrli=\"http://www.xbrl.org/2003/instance\" "
        + "xmlns:ifrs-full=\"https://xbrl.ifrs.org/taxonomy/2024-03-27/ifrs-full\"><body><ix:header><ix:resources>"
        + "<xbrli:context id=\"c\"><xbrli:entity><xbrli:identifier scheme=\"x\">0</xbrli:identifier></xbrli:entity>"
        + "<xbrli:period><xbrli:instant>2024-12-31</xbrli:instant></xbrli:period></xbrli:context>"
        + $"<xbrli:unit id=\"u\">{Measures(unit)}</xbrli:unit></ix:resources></ix:header>"
        + $"<ix:nonFraction name=\"ifrs-full:Revenue\" contextRef=\"c\" unitRef=\"u\"{attributes}"
        + (format == null ? "" : $" format=\"{format}\"")
        + $">{text}</ix:nonFraction></body></html>";

    private static string Measures(string unit)
    {
        var parts = unit.Split('/').Select(m => $"<xbrli:measure>x:{m}</xbrli:measure>").ToList();
        return parts.Count == 1
            ? parts[0]
            : $"<xbrli:divide><xbrli:unitNumerator>{parts[0]}</xbrli:unitNumerator>"
                + $"<xbrli:unitDenominator>{parts[1]}</xbrli:unitDenominator></xbrli:divide>";
    }
}

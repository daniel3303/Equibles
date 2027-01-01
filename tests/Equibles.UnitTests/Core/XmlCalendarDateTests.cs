using System.Xml.Linq;
using Equibles.Core.Extensions;
using Equibles.Holdings.HostedService.Services;
using Equibles.InsiderTrading.BusinessLogic;
using Equibles.Sec.HostedService.Helpers;
using Equibles.Sec.HostedService.Services;

namespace Equibles.UnitTests.Core;

// An XML Schema date may carry a time zone. Some ownership filings write one on every date, and the
// parsers refused them, so each trade was dropped. Every caller reads the day as written and keeps
// its own answer for a date it cannot read.
public class XmlCalendarDateTests
{
    [Theory]
    [InlineData("2026-09-08-05:00", "2026-09-08")]
    [InlineData("2026-09-08+14:00", "2026-09-08")]
    [InlineData(" 2026-09-08Z ", "2026-09-08")]
    [InlineData("2026-09-08", "2026-09-08")]
    [InlineData("09/08/2026", "09/08/2026")]
    [InlineData("2026-09-08-5:00", "2026-09-08-5:00")]
    [InlineData("2026-09-08-14:30", "2026-09-08-14:30")]
    [InlineData("2026-09-08T00:00:00-05:00", "2026-09-08T00:00:00-05:00")]
    [InlineData("", "")]
    [InlineData(null, null)]
    public void WithoutZone_DropsOnlyAValidZone(string written, string expected) =>
        XmlCalendarDate.WithoutZone(written).Should().Be(expected);

    private const string Zoned = "2026-09-08-05:00";
    private const string BadZone = "2026-09-08-5:00";
    private static readonly DateOnly Day = new(2026, 9, 8);

    [Fact]
    public void InsiderFiling_ReadsTheDayOfEveryDate()
    {
        InsiderFilingParser.TryParseTransactionDate(Zoned, out var traded).Should().BeTrue();
        traded.Should().Be(Day);
        InsiderFilingParser.TryParseTransactionDate(BadZone, out _).Should().BeFalse();

        static XElement Document(string date) =>
            new(
                "ownershipDocument",
                new XElement("periodOfReport", date),
                new XElement("dateOfOriginalSubmission", date)
            );
        InsiderFilingParser.ParsePeriodOfReport(Document(Zoned)).Should().Be(Day);
        InsiderFilingParser.ParseDateOfOriginalSubmission(Document(Zoned)).Should().Be(Day);
        InsiderFilingParser.ParsePeriodOfReport(Document(BadZone)).Should().BeNull();
        InsiderFilingParser.ParseDateOfOriginalSubmission(Document(BadZone)).Should().BeNull();
    }

    [Fact]
    public void SubmissionParser_KeepsItsFormats()
    {
        EdgarXmlSubmissionParser.ParseDate(Zoned, ["yyyy-MM-dd"]).Should().Be(Day);
        EdgarXmlSubmissionParser.ParseDate(BadZone, ["yyyy-MM-dd"]).Should().BeNull();
        // A form that takes no ISO date still takes none.
        Form144FilingProcessor.ParseDate(Zoned).Should().BeNull();
        Form144FilingProcessor.ParseDate("09/08/2026").Should().Be(Day);
    }

    [Theory]
    [InlineData(Zoned, true)]
    [InlineData(BadZone, false)]
    public void Form13F_ReadsTheZonedPeriod(string period, bool readable) =>
        new Filing13FXmlParser()
            .ParseCoverPage(
                $"""
                <edgarSubmission xmlns="http://www.sec.gov/edgar/thirteenffiler">
                  <formData><coverPage>
                    <reportCalendarOrQuarter>{period}</reportCalendarOrQuarter>
                    <filingManager><name>BIG FUND</name></filingManager>
                  </coverPage></formData>
                </edgarSubmission>
                """,
                "0001067983-26-000900",
                "0001067983",
                new DateOnly(2026, 11, 20)
            )
            .PeriodOfReport.Should()
            .Be(readable ? Day : DateOnly.MinValue);

    [Theory]
    [InlineData(Zoned, true)]
    [InlineData(BadZone, false)]
    public void Schedule13G_ReadsTheZonedEventDate(string date, bool readable)
    {
        var recorded = File.ReadAllText(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Holdings13DG",
                "sc13g-citadel-spirit.xml"
            )
        );
        var xml = recorded.Replace("04/29/2025", date, StringComparison.Ordinal);
        xml.Should().NotBe(recorded);

        new Filing13DGXmlParser()
            .ParseFiling(xml, "0001104659-25-045128", "0001423053", new DateOnly(2026, 9, 10))
            .DateOfEvent.Should()
            .Be(readable ? Day : DateOnly.MinValue);
    }
}

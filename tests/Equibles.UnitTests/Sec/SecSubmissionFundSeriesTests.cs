using Equibles.Sec.BusinessLogic.FundSections;

namespace Equibles.UnitTests.Sec;

public class SecSubmissionFundSeriesTests
{
    [Fact]
    public void Parse_RecordedHeader_ReadsEverySeriesWithItsClass()
    {
        var header = File.ReadAllText(
            Path.Combine(
                AppContext.BaseDirectory,
                "Sec",
                "Fixtures",
                "FundReports",
                "horizon-485bpos.hdr.sgml"
            )
        );

        var funds = SecSubmissionFundSeries.Parse(header);

        funds
            .Select(fund => (fund.SeriesId, fund.Name, fund.Classes.Single().ClassId))
            .Should()
            .Equal(
                ("S000096535", "HORIZON INTERNATIONAL EQUITY ETF", "C000265415"),
                ("S000096536", "HORIZON INTERNATIONAL MANAGED RISK ETF", "C000265416"),
                ("S000096537", "HORIZON SMALL/MID CAP CORE EQUITY ETF", "C000265417")
            );
    }

    [Fact]
    public void Parse_SeriesWithSeveralClasses_KeepsNamesTickersAndDecodedText()
    {
        const string header = """
            <SEC-HEADER>
            <SERIES>
            <SERIES-ID>S000000001
            <SERIES-NAME>Growth &amp; Income Fund
            <CLASS-CONTRACT>
            <CLASS-CONTRACT-ID>C000000001
            <CLASS-CONTRACT-NAME>Class A
            <CLASS-CONTRACT-TICKER-SYMBOL>GRWAX
            </CLASS-CONTRACT>
            <CLASS-CONTRACT>
            <CLASS-CONTRACT-ID>C000000002
            <CLASS-CONTRACT-NAME>Class I
            </CLASS-CONTRACT>
            </SERIES>
            <SERIES>
            <SERIES-ID>S000000001
            <SERIES-NAME>Growth &amp; Income Fund
            </SERIES>
            </SEC-HEADER>
            """;

        var fund = SecSubmissionFundSeries.Parse(header).Should().ContainSingle().Subject;

        fund.Name.Should().Be("Growth & Income Fund");
        fund.Classes.Should()
            .Equal(
                new DeclaredFundClass("C000000001", "Class A", "GRWAX"),
                new DeclaredFundClass("C000000002", "Class I", "")
            );
    }

    [Fact]
    public void Parse_RepeatedSeriesId_MergesDistinctClassesAndFillsMissingDetails()
    {
        const string header = """
            <SEC-HEADER>
            <SERIES>
            <SERIES-ID>S000000001
            <CLASS-CONTRACT>
            <CLASS-CONTRACT-ID>C000000001
            <CLASS-CONTRACT-NAME>Class A
            </CLASS-CONTRACT>
            </SERIES>
            <SERIES>
            <SERIES-ID>S000000001
            <SERIES-NAME>Growth Fund
            <CLASS-CONTRACT>
            <CLASS-CONTRACT-ID>C000000001
            <CLASS-CONTRACT-TICKER-SYMBOL>GRWAX
            </CLASS-CONTRACT>
            <CLASS-CONTRACT>
            <CLASS-CONTRACT-ID>C000000002
            <CLASS-CONTRACT-NAME>Class I
            <CLASS-CONTRACT-TICKER-SYMBOL>GRWIX
            </CLASS-CONTRACT>
            </SERIES>
            </SEC-HEADER>
            """;

        var fund = SecSubmissionFundSeries.Parse(header).Should().ContainSingle().Subject;

        fund.SeriesId.Should().Be("S000000001");
        fund.Name.Should().Be("Growth Fund");
        fund.Classes.Should()
            .Equal(
                new DeclaredFundClass("C000000001", "Class A", "GRWAX"),
                new DeclaredFundClass("C000000002", "Class I", "GRWIX")
            );
    }

    [Fact]
    public void Parse_SeriesWithoutValidId_PreservesIncompleteDeclaration()
    {
        const string header = """
            <SEC-HEADER>
            <SERIES>
            <SERIES-ID>S000000001
            <SERIES-NAME>Growth Fund
            </SERIES>
            <SERIES>
            <SERIES-NAME>Value Fund
            <CLASS-CONTRACT>
            <CLASS-CONTRACT-ID>C000000002
            <CLASS-CONTRACT-TICKER-SYMBOL>VALUX
            </CLASS-CONTRACT>
            </SERIES>
            </SEC-HEADER>
            """;

        var funds = SecSubmissionFundSeries.Parse(header);

        funds
            .Select(fund => (fund.SeriesId, fund.Name, fund.Classes.Count))
            .Should()
            .Equal(("S000000001", "Growth Fund", 0), ("", "Value Fund", 1));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("<SEC-HEADER>\n<TYPE>10-K\n</SEC-HEADER>\n<SERIES>\n<SERIES-ID>S000000001\n")]
    [InlineData("<SERIES>\n<SERIES-ID>S000000001\n</SERIES>")]
    public void Parse_NoSeriesInTheHeader_ReadsNone(string submission)
    {
        SecSubmissionFundSeries.Parse(submission).Should().BeEmpty();
    }
}

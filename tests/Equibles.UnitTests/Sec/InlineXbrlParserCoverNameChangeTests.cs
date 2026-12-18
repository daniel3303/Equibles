using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

namespace Equibles.UnitTests.Sec;

public class InlineXbrlParserCoverNameChangeTests
{
    private const string Cik = "0000798528";

    private const string DocOpen =
        "<html "
        + "xmlns=\"http://www.w3.org/1999/xhtml\" "
        + "xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\" "
        + "xmlns:xbrli=\"http://www.xbrl.org/2003/instance\" "
        + "xmlns:xbrldi=\"http://xbrl.org/2006/xbrldi\" "
        + "xmlns:dei=\"http://xbrl.sec.gov/dei/2026\" "
        + "xmlns:acme=\"http://www.acme.example/20261209\">"
        + "<body><ix:header><ix:resources>"
        + "<xbrli:context id=\"c-1\"><xbrli:entity><xbrli:identifier scheme=\"http://www.sec.gov/CIK\">"
        + Cik
        + "</xbrli:identifier></xbrli:entity>"
        + "<xbrli:period><xbrli:startDate>2026-12-09</xbrli:startDate><xbrli:endDate>2026-12-09</xbrli:endDate></xbrli:period></xbrli:context>"
        + "<xbrli:context id=\"c-sub\"><xbrli:entity><xbrli:identifier scheme=\"http://www.sec.gov/CIK\">"
        + Cik
        + "</xbrli:identifier><xbrli:segment><xbrldi:explicitMember dimension=\"dei:LegalEntityAxis\">acme:SubMember</xbrldi:explicitMember></xbrli:segment></xbrli:entity>"
        + "<xbrli:period><xbrli:startDate>2026-12-09</xbrli:startDate><xbrli:endDate>2026-12-09</xbrli:endDate></xbrli:period></xbrli:context>"
        + "</ix:resources></ix:header>";

    private const string DocClose = "</body></html>";

    [Fact]
    public void ParseEnvelope_Real8KWithCssHiddenLink_ExtractsDisplayedRegistrantAndFormerName()
    {
        var html = File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "Sec", "8k-cover-rename-aomc.htm")
        );

        var change = new InlineXbrlParser()
            .ParseEnvelope(html)
            .CoverNameChanges.Should()
            .ContainSingle()
            .Subject;

        change.Cik.Should().Be("0000798528");
        change.RegistrantName.Should().Be("AMERICAN OCEAN MINERALS CORPORATION");
        change.FormerName.Should().Be("Odyssey Marine Exploration, Inc.");
        change.EventDate.Should().Be(new DateOnly(2026, 12, 9));
    }

    [Fact]
    public void ParseEnvelope_VisibleRegistrantAndFormerName_ExtractsCoverNameChange()
    {
        var html =
            DocOpen
            + "<ix:nonNumeric contextRef=\"c-1\" name=\"dei:EntityRegistrantName\">New Name Corp.</ix:nonNumeric>"
            + "<ix:nonNumeric contextRef=\"c-1\" name=\"dei:EntityInformationFormerLegalOrRegisteredName\">Old Name Inc.</ix:nonNumeric>"
            + DocClose;

        var change = new InlineXbrlParser()
            .ParseEnvelope(html)
            .CoverNameChanges.Should()
            .ContainSingle()
            .Subject;

        change.RegistrantName.Should().Be("New Name Corp.");
        change.FormerName.Should().Be("Old Name Inc.");
        change.EventDate.Should().Be(new DateOnly(2026, 12, 9));
    }

    [Fact]
    public void ParseEnvelope_SameNameIgnoringPunctuation_YieldsNothing()
    {
        var html =
            DocOpen
            + "<ix:nonNumeric contextRef=\"c-1\" name=\"dei:EntityRegistrantName\">ODYSSEY MARINE EXPLORATION INC</ix:nonNumeric>"
            + "<ix:nonNumeric contextRef=\"c-1\" name=\"dei:EntityInformationFormerLegalOrRegisteredName\">Odyssey Marine Exploration, Inc.</ix:nonNumeric>"
            + DocClose;

        new InlineXbrlParser().ParseEnvelope(html).CoverNameChanges.Should().BeEmpty();
    }

    [Theory]
    [InlineData("N/A")]
    [InlineData("None")]
    [InlineData("Not Applicable.")]
    [InlineData("No change")]
    [InlineData("Same as above")]
    [InlineData("Former name or former address, if changed since last report")]
    [InlineData("205 S. Hoover Blvd., Suite 210, Tampa, FL 33609")]
    [InlineData("123 Main Street")]
    [InlineData("P.O. Box 10240, Wilmington, DE 19801")]
    public void ParseEnvelope_PlaceholderOrFormerAddress_YieldsNothing(string placeholder)
    {
        var html =
            DocOpen
            + "<ix:nonNumeric contextRef=\"c-1\" name=\"dei:EntityRegistrantName\">New Name Corp.</ix:nonNumeric>"
            + $"<ix:nonNumeric contextRef=\"c-1\" name=\"dei:EntityInformationFormerLegalOrRegisteredName\">{placeholder}</ix:nonNumeric>"
            + DocClose;

        new InlineXbrlParser().ParseEnvelope(html).CoverNameChanges.Should().BeEmpty();
    }

    [Theory]
    [InlineData("3M Company")]
    [InlineData("Main Street Capital Corporation")]
    public void ParseEnvelope_LegitimateCompanyNameWithDigitsOrStreetWord_IsAccepted(
        string formerName
    )
    {
        var html =
            DocOpen
            + "<ix:nonNumeric contextRef=\"c-1\" name=\"dei:EntityRegistrantName\">New Holdings Corp.</ix:nonNumeric>"
            + $"<ix:nonNumeric contextRef=\"c-1\" name=\"dei:EntityInformationFormerLegalOrRegisteredName\">{formerName}</ix:nonNumeric>"
            + DocClose;

        new InlineXbrlParser()
            .ParseEnvelope(html)
            .CoverNameChanges.Should()
            .ContainSingle()
            .Which.FormerName.Should()
            .Be(formerName);
    }

    [Fact]
    public void ParseEnvelope_ConflictingCssHiddenDisplayLinks_YieldsNothing()
    {
        var html =
            "<html xmlns=\"http://www.w3.org/1999/xhtml\" xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\" "
            + "xmlns:xbrli=\"http://www.xbrl.org/2003/instance\" xmlns:dei=\"http://xbrl.sec.gov/dei/2026\"><body>"
            + "<ix:header><ix:hidden>"
            + "<ix:nonNumeric id=\"hid-name\" contextRef=\"c-1\" name=\"dei:EntityRegistrantName\">OLD NAME INC</ix:nonNumeric>"
            + "<ix:nonNumeric contextRef=\"c-1\" name=\"dei:EntityInformationFormerLegalOrRegisteredName\">Old Name Inc.</ix:nonNumeric>"
            + "</ix:hidden><ix:resources>"
            + "<xbrli:context id=\"c-1\"><xbrli:entity><xbrli:identifier scheme=\"http://www.sec.gov/CIK\">0000798528</xbrli:identifier></xbrli:entity>"
            + "<xbrli:period><xbrli:startDate>2026-12-09</xbrli:startDate><xbrli:endDate>2026-12-09</xbrli:endDate></xbrli:period></xbrli:context>"
            + "</ix:resources></ix:header>"
            + "<span style=\"-sec-ix-hidden:hid-name\">First New Name Corp</span>"
            + "<span style=\"-sec-ix-hidden:hid-name\">Second New Name Corp</span>"
            + "</body></html>";

        new InlineXbrlParser().ParseEnvelope(html).CoverNameChanges.Should().BeEmpty();
    }

    [Fact]
    public void ParseEnvelope_DimensionedCoRegistrantContext_IsIgnored()
    {
        var html =
            DocOpen
            + "<ix:nonNumeric contextRef=\"c-sub\" name=\"dei:EntityRegistrantName\">New Sub Corp</ix:nonNumeric>"
            + "<ix:nonNumeric contextRef=\"c-sub\" name=\"dei:EntityInformationFormerLegalOrRegisteredName\">Old Sub Corp</ix:nonNumeric>"
            + DocClose;

        new InlineXbrlParser().ParseEnvelope(html).CoverNameChanges.Should().BeEmpty();
    }
}

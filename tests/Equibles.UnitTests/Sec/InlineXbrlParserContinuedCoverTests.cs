using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Inline XBRL lets a cover fact be split over <c>ix:continuation</c> fragments and hold <c>ix:exclude</c>
/// text that is not part of it. Pins that a 12(b) title is read to its end before it names a security, and
/// that a title whose end cannot be found names nothing.
/// </summary>
public class InlineXbrlParserContinuedCoverTests
{
    private const string DocOpen =
        "<html "
        + "xmlns=\"http://www.w3.org/1999/xhtml\" "
        + "xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\" "
        + "xmlns:xbrli=\"http://www.xbrl.org/2003/instance\" "
        + "xmlns:dei=\"http://xbrl.sec.gov/dei/2025\""
        + "><body>";

    private const string Context =
        "<ix:header><ix:resources><xbrli:context id=\"C\"><xbrli:entity>"
        + "<xbrli:identifier scheme=\"http://www.sec.gov/CIK\">0000000001</xbrli:identifier></xbrli:entity>"
        + "<xbrli:period><xbrli:startDate>2026-01-01</xbrli:startDate><xbrli:endDate>2026-09-30</xbrli:endDate>"
        + "</xbrli:period></xbrli:context></ix:resources></ix:header>";

    private const string Symbol =
        "<ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"C\">ACME</ix:nonNumeric>";

    [Theory]
    [InlineData("Common", "Common", ListedSecurityType.CommonShares)]
    [InlineData(" COMMON\n", "COMMON", ListedSecurityType.CommonShares)]
    [InlineData(
        "Common Stock, par value $0.01 per share",
        "Common Stock, par value $0.01 per share",
        ListedSecurityType.CommonShares
    )]
    [InlineData("<b>Common</b> <i>Units</i>", "Common Units", ListedSecurityType.Units)]
    public void An_unfragmented_title_reads_as_it_is_written(
        string content,
        string title,
        ListedSecurityType type
    )
    {
        var listing = Cover(Title(content)).Should().ContainSingle().Subject;

        listing.Title.Should().Be(title);
        listing.IsTitleIncomplete.Should().BeFalse();
        ListedSecurityClassifier.Classify(listing.Title).Should().Be(type);
    }

    [Theory]
    // The fragments join with nothing between them, so the space is the filer's own.
    [InlineData(" Units", "Common Units", ListedSecurityType.Units)]
    [InlineData("wealth Units", "Commonwealth Units", ListedSecurityType.Units)]
    [InlineData(" Stock", "Common Stock", ListedSecurityType.CommonShares)]
    [InlineData("<ix:exclude>Page 1</ix:exclude> Units", "Common Units", ListedSecurityType.Units)]
    // An empty last fragment leaves the word whole.
    [InlineData(" ", "Common", ListedSecurityType.CommonShares)]
    public void A_continued_title_is_read_to_its_end(
        string continuation,
        string title,
        ListedSecurityType type
    )
    {
        var listing = Cover(Title("Common", "c1") + Fragment("c1", continuation))
            .Should()
            .ContainSingle()
            .Subject;

        listing.Title.Should().Be(title);
        ListedSecurityClassifier.Classify(listing.Title).Should().Be(type);
    }

    [Fact]
    public void A_chain_of_fragments_is_followed_in_its_own_order_not_the_pages()
    {
        var listing = Cover(
                Fragment("c2", " Limited Partner Interests")
                    + Title("Common", "c1")
                    + Fragment("c1", " Units Representing", "c2")
            )
            .Should()
            .ContainSingle()
            .Subject;

        listing.Title.Should().Be("Common Units Representing Limited Partner Interests");
    }

    [Fact]
    public void Excluded_text_inside_the_tag_is_not_part_of_the_title()
    {
        var listing = Cover(Title("Common<ix:exclude> (see page 2)</ix:exclude>"))
            .Should()
            .ContainSingle()
            .Subject;

        listing.Title.Should().Be("Common");
    }

    public static TheoryData<string, string> BrokenChains =>
        new()
        {
            { "missing", Title("Common", "c9") + Fragment("c1", " Units") },
            { "blank reference", Title("Common", "") },
            { "no continuation element", Title("Common", "c1") + "<p id=\"c1\"> Units</p>" },
            {
                "two targets",
                Title("Common", "c1") + Fragment("c1", " Units") + Fragment("c1", " Stock")
            },
            { "second hop missing", Title("Common", "c1") + Fragment("c1", " Units", "c2") },
            { "own target", Title("Common", "c1") + Fragment("c1", " Units", "c1") },
            {
                "cycle",
                Title("Common", "c1") + Fragment("c1", " Units", "c2") + Fragment("c2", " of", "c1")
            },
            { "nested target", Title("Common" + Fragment("c1", " Units"), "c1") },
        };

    [Theory]
    [MemberData(nameof(BrokenChains))]
    public void A_title_whose_end_cannot_be_found_is_reported_without_its_first_part(
        string reason,
        string title
    )
    {
        var listing = Cover(title).Should().ContainSingle(reason).Subject;

        listing.Title.Should().BeNull();
        listing.IsTitleIncomplete.Should().BeTrue();
        listing.TradingSymbol.Should().Be("ACME");
    }

    [Theory]
    [MemberData(nameof(BrokenChains))]
    public void The_filings_evidence_never_takes_the_first_part_of_a_broken_title_for_all_of_it(
        string reason,
        string title
    )
    {
        var row = Parse(title + Symbol).CoverRegistrations.Should().ContainSingle(reason).Subject;

        row.Conflicts.Should().Be(CoverFieldConflict.Title);
        row.TradingSymbol.Should().Be("ACME");
    }

    public static TheoryData<string, string> WholeTitles =>
        new()
        {
            { Title("Common"), "Common" },
            { Title("Common", "c1") + Fragment("c1", " Units"), "Common Units" },
            { Title("Common", "c1") + Fragment("c1", "wealth Units"), "Commonwealth Units" },
            { Title("Common", " c1 ") + Fragment("c1 ", " Units"), "Common Units" },
            {
                Fragment("c2", " Interests")
                    + Title("Common", "c1")
                    + Fragment("c1", " Units Representing", "c2"),
                "Common Units Representing Interests"
            },
            {
                Title("Common", "c1") + Fragment("c1", "<ix:exclude> Units</ix:exclude>"),
                "Common"
            },
            { Title("Common<ix:exclude> (see page 2)</ix:exclude>"), "Common" },
            { Cell(Title("Common") + " Units"), "Common Units" },
            { Cell(Title("Common", "c1") + Fragment("c1", " ") + " Units"), "Common Units" },
            { Cell("Class A " + Title("Common") + " Stock"), "Class A Common Stock" },
            { Cell(Title("Common") + "<sup>(1)</sup>"), "Common" },
            { Cell(Title("Common") + "<ix:exclude> Units</ix:exclude>"), "Common" },
        };

    [Theory]
    [MemberData(nameof(WholeTitles))]
    public void The_filings_evidence_and_the_latest_title_read_a_title_to_the_same_end(
        string body,
        string title
    )
    {
        var cover = Parse(body + Symbol);

        cover.CoverListings.Should().ContainSingle().Which.Title.Should().Be(title);
        var row = cover.CoverRegistrations.Should().ContainSingle().Subject;
        row.Title.Should().Be(title);
        row.Conflicts.Should().Be(CoverFieldConflict.None);
    }

    // The evidence keeps the line as printed; the latest title needs only what names the security.
    [Fact]
    public void The_filings_evidence_keeps_the_untagged_rest_of_a_title_that_names_its_security()
    {
        var cover = Parse(Cell(Title("Common Stock") + ", par value $0.01") + Symbol);

        cover.CoverListings.Should().ContainSingle().Which.Title.Should().Be("Common Stock");
        cover
            .CoverRegistrations.Should()
            .ContainSingle()
            .Which.Title.Should()
            .Be("Common Stock, par value $0.01");
    }

    [Fact]
    public void A_european_report_gives_no_cover_evidence()
    {
        var html = DocOpen + Context + Title("Common") + Symbol + "</body></html>";

        var cover = new InlineXbrlParser().ParseEnvelope(html, readPrintedCurrency: true);

        cover.CoverRegistrations.Should().BeEmpty();
        cover.CoverShareCounts.Should().BeEmpty();
    }

    [Fact]
    public void A_broken_title_leaves_the_covers_other_rows_and_never_takes_their_title()
    {
        var listings = Cover(
            Title("Common", "c9")
                + Title("Warrants to purchase Common Stock")
                + "<ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"N\">Notes due 2030</ix:nonNumeric>"
                + "<ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"N\">ACMEN</ix:nonNumeric>"
        );

        listings
            .Select(listing => (listing.TradingSymbol, listing.Title))
            .Should()
            .Equal(("ACMEN", "Notes due 2030"), ("ACME", null));
    }

    [Theory]
    // A filed cover tags the first word alone and leaves the rest of the cell as plain text.
    [InlineData(
        "<td><span>{0}</span><span> Stock, par value $0.0001 per share</span></td>",
        "Common Stock, par value $0.0001 per share"
    )]
    [InlineData("<td><div>{0} Units</div></td>", "Common Units")]
    [InlineData("<td>Warrants to purchase {0}</td>", "Warrants to purchase Common")]
    [InlineData("<p>{0} Units</p>", "Common Units")]
    // Marks, excluded text and another fact's words say nothing about the title.
    [InlineData("<td>{0}<sup>(1)</sup></td>", "Common")]
    [InlineData("<td>{0}<ix:exclude> Units</ix:exclude></td>", "Common")]
    [InlineData(
        "<td>{0}, <ix:nonNumeric name=\"dei:SecurityExchangeName\" contextRef=\"C\">NYSE</ix:nonNumeric> listed</td>",
        "Common"
    )]
    [InlineData("<td>{0}</td><td>Units of interest</td>", "Common")]
    [InlineData("<td><ix:hidden>{0} Units</ix:hidden></td>", "Common")]
    public void A_lone_common_takes_the_untagged_words_of_its_own_cell(string cells, string title)
    {
        var body = string.Format(cells, Title("Common"));

        Cover($"<table><tr>{body}</tr></table>")
            .Should()
            .ContainSingle()
            .Which.Title.Should()
            .Be(title);
    }

    // Any other title is classified by the words it holds, so its cell's further text stays out.
    [Fact]
    public void A_title_that_names_its_security_keeps_only_its_tagged_text()
    {
        Cover($"<table><tr><td>{Title("Common Stock")}, par value $0.01</td></tr></table>")
            .Should()
            .ContainSingle()
            .Which.Title.Should()
            .Be("Common Stock");
    }

    [Fact]
    public void The_covers_other_facts_are_read_to_their_end_or_not_at_all()
    {
        string Fact(string name, string value, string continuedAt) =>
            $"<ix:nonNumeric name=\"dei:{name}\" contextRef=\"C\" continuedAt=\"{continuedAt}\">{value}</ix:nonNumeric>";
        var whole = Parse(
            Title("Common Stock")
                + Fact("TradingSymbol", "BRK", "s")
                + Fragment("s", ".B")
                + Fact("SecurityExchangeName", "NY", "e")
                + Fragment("e", "SE")
                + Fact("EntityFileNumber", "001-", "f")
                + Fragment("f", "12345")
        );

        var listing = whole.CoverListings.Should().ContainSingle().Subject;
        (listing.TradingSymbol, listing.ExchangeName).Should().Be(("BRK.B", "NYSE"));
        whole.RegistrantCovers.Should().ContainSingle().Which.FileNumber.Should().Be("001-12345");

        var broken = Parse(
            Title("Common Stock")
                + Fact("TradingSymbol", "BRK", "s")
                + Fact("SecurityExchangeName", "NY", "e")
                + Fact("EntityFileNumber", "001-", "f")
        );

        listing = broken.CoverListings.Should().ContainSingle().Subject;
        listing.TradingSymbol.Should().BeNull();
        listing.ExchangeName.Should().BeNull();
        broken.RegistrantCovers.Should().BeEmpty();
    }

    private static List<ParsedSecurityListing> Cover(string body) =>
        Parse(body + Symbol).CoverListings;

    private static InlineXbrlParseResult Parse(string body) =>
        new InlineXbrlParser().ParseEnvelope(DocOpen + Context + body + "</body></html>");

    private static string Cell(string content) =>
        $"<table><tr><td>{content}</td></tr></table>";

    private static string Title(string content, string continuedAt = null) =>
        "<ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"C\""
        + (continuedAt == null ? "" : $" continuedAt=\"{continuedAt}\"")
        + $">{content}</ix:nonNumeric>";

    private static string Fragment(string id, string content, string continuedAt = null) =>
        $"<ix:continuation id=\"{id}\""
        + (continuedAt == null ? "" : $" continuedAt=\"{continuedAt}\"")
        + $">{content}</ix:continuation>";
}

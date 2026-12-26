using Equibles.Sec.BusinessLogic.FundSections;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Shareholder reports of five sponsors as they are stored (see Sec/Fixtures/README.md), each with the funds its
/// filing covers. A line belongs to the fund whose part of the report it stands in, and to none when it is shared.
/// </summary>
public class FundSectionReaderTests
{
    private const string Nobody = null;

    [Theory]
    // The two sides of the boundary between siblings.
    [InlineData("pzena", "TSR-SAR-00770X667", "Pzena Mid Cap Value Fund")]
    [InlineData("pzena", "Institutional Class \\| PZIEX", "Pzena Emerging Markets Value Fund")]
    [InlineData("pzena", "TSR-SAR-00770X683", "Pzena Emerging Markets Value Fund")]
    [InlineData("voya", "CDX North American High Yield Index", "Voya Core Bond ETF")]
    [InlineData("natixis", "# GQI", "Natixis Gateway Quality Income ETF")]
    [InlineData("natixis", "TGQI88-0626", "Natixis Gateway Quality Income ETF")]
    [InlineData("natixis", "# LSTB", "Natixis Loomis Sayles Total Return Bond ETF")]
    [InlineData("natixis", "TTRB88-0626", "Natixis Loomis Sayles Total Return Bond ETF")]
    // The registrant's name stands beside the fund's, which is set over two rows.
    [InlineData("cibc-atlas", "**DISCIPLINED EQUITY FUND**", "CIBC ATLAS DISCIPLINED EQUITY FUND")]
    [InlineData("cibc-atlas", "**MID CAP EQUITY FUND**", "CIBC ATLAS MID CAP EQUITY FUND")]
    [InlineData("kopernik", "comparative indices on page 9", "Kopernik Global All-Cap Fund")]
    [InlineData("kopernik", "comparative index on page 15", "Kopernik International Fund")]
    // One fund's rows inside a note that all funds share.
    [InlineData("kopernik", "Class A Shares | | |", "Kopernik Global All-Cap Fund")]
    [InlineData("kopernik", "19,112,691", "Kopernik International Fund")]
    [InlineData("voya", "$134,409,087", "Voya Ultra Short Income ETF")]
    // The cover, the items of the form and a contents page that names every fund.
    [InlineData("pzena", "Date of reporting period", Nobody)]
    [InlineData("pzena", "Item 2. Code of Ethics", Nobody)]
    [InlineData("voya", "[Financial Highlights - Voya Multi-Sector Income ETF]", Nobody)]
    [InlineData("cibc-atlas", "| CIBC Atlas Mid Cap Equity Fund | 4 |", Nobody)]
    [InlineData("cibc-atlas", "| CIBC Atlas International Growth Fund | 19 |", Nobody)]
    [InlineData("cibc-atlas", "| Notes to Financial Statements | 39 |", Nobody)]
    // Combined statements and shared notes.
    [InlineData("voya", "**Statements of Assets and Liabilities**", Nobody)]
    [InlineData("voya", "summary of the inputs used to value each Fund's", Nobody)]
    [InlineData("kopernik", "The unobservable inputs used to determine fair value", Nobody)]
    [InlineData("kopernik", "**7. Investment Transactions:**", Nobody)]
    [InlineData("natixis", "8.Line of Credit", Nobody)]
    // A sibling that this list of funds does not hold.
    [InlineData("natixis", "Common Stocks — 94.8% of Net Assets", Nobody)]
    public void Read_ReportForSeveralFunds_GivesEachLineToItsFund(
        string report,
        string words,
        string expected
    )
    {
        var (text, funds) = Load(report);

        var sections = FundSectionReader.Read(text, funds);

        var position = text.IndexOf(words, StringComparison.Ordinal);
        position.Should().BePositive();
        var owner = sections
            .Where(section => section.Start <= position && position < section.End)
            .Select(section => funds.Single(fund => fund.SeriesId == section.SeriesId).Name)
            .SingleOrDefault();
        owner.Should().Be(expected);
    }

    [Theory]
    [InlineData("pzena", 7)]
    [InlineData("voya", 3)]
    [InlineData("cibc-atlas", 6)]
    [InlineData("kopernik", 2)]
    [InlineData("natixis", 2)]
    public void Read_ReportForSeveralFunds_FindsEveryFundInOrderedWholeLines(
        string report,
        int fundCount
    )
    {
        var (text, funds) = Load(report);

        var sections = FundSectionReader.Read(text, funds);

        sections.Select(section => section.SeriesId).Distinct().Should().HaveCount(fundCount);
        var previousEnd = 0;
        foreach (var section in sections)
        {
            section.Start.Should().BeGreaterThanOrEqualTo(previousEnd);
            section.End.Should().BeInRange(section.Start + 1, text.Length);
            (section.Start == 0 || text[section.Start - 1] == '\n').Should().BeTrue();
            (section.End == text.Length || text[section.End - 1] == '\n').Should().BeTrue();
            previousEnd = section.End;
        }
    }

    [Fact]
    public void Read_FilingForOneFund_GivesItTheWholeText()
    {
        const string text = "Annual report\n\nNotes to Financial Statements\n";

        var sections = FundSectionReader.Read(text, [new("S000000001", "Any Fund", [])]);

        sections.Should().Equal(new FundSection("S000000001", 0, text.Length));
    }

    [Fact]
    public void Read_TwoSeriesUnderOneName_LeavesTheirPartsUnowned()
    {
        const string text = "Growth Fund\n\nAlpha\n\nValue Fund\n\nBeta\n";

        var sections = FundSectionReader.Read(
            text,
            [
                new("S000000001", "Growth Fund", []),
                new("S000000002", "Growth Fund", []),
                new("S000000003", "Value Fund", []),
            ]
        );

        sections
            .Should()
            .Equal(
                new FundSection(
                    "S000000003",
                    text.IndexOf("Value", StringComparison.Ordinal),
                    text.Length
                )
            );
    }

    [Fact]
    public void Read_NoDeclaredFund_FindsNoSection()
    {
        FundSectionReader.Read("Growth Fund\n\nAlpha\n", []).Should().BeEmpty();
    }

    [Fact]
    public void Read_NumberedPagesAcrossSiblingOrSharedBoundary_DoesNotOverwrite()
    {
        IReadOnlyList<DeclaredFundSeries> funds =
        [
            new("S000000001", "Growth Fund", []),
            new("S000000002", "Value Fund", []),
        ];

        const string sibling = "Growth Fund | 12\nValue Fund\nBeta.\nGrowth Fund | 13";
        OwnerOf(sibling, "Beta.", FundSectionReader.Read(sibling, funds), funds)
            .Should()
            .Be("Value Fund");
        OwnerOf(sibling, "Growth Fund | 12", FundSectionReader.Read(sibling, funds), funds)
            .Should()
            .BeNull();

        const string shared =
            "Growth Fund | 12\nNotes to Financial Statements\nShared.\nGrowth Fund | 13";
        FundSectionReader.Read(shared, funds).Should().BeEmpty();

        const string legend =
            "Growth Fund | 12\n"
            + "This shareholder report contains important information about Value Fund.\n"
            + "Beta.\nGrowth Fund | 13";
        OwnerOf(legend, "Beta.", FundSectionReader.Read(legend, funds), funds)
            .Should()
            .Be("Value Fund");

        const string unbroken = "Growth Fund | 12\nAlpha.\n***\nBeta.\nGrowth Fund | 13";
        FundSectionReader
            .Read(unbroken, funds)
            .Should()
            .Equal(new FundSection("S000000001", 0, unbroken.Length));
    }

    [Fact]
    public void Read_MixedFundTableAfterOpenFund_ClearsInheritedOwnerBeforeAssigningRows()
    {
        IReadOnlyList<DeclaredFundSeries> funds =
        [
            new("S000000001", "Growth Fund", []),
            new("S000000002", "Value Fund", []),
        ];

        const string summary = "Growth Fund\nAlpha.\n| Growth Fund | 10 |\n| Value Fund | 20 |";
        var summarySections = FundSectionReader.Read(summary, funds);
        OwnerOf(summary, "Alpha.", summarySections, funds).Should().Be("Growth Fund");
        OwnerOf(summary, "| Growth Fund | 10 |", summarySections, funds).Should().BeNull();
        OwnerOf(summary, "| Value Fund | 20 |", summarySections, funds).Should().BeNull();

        const string titledRows =
            "Growth Fund\nAlpha.\n| Header | Amount |\n| --- | --- |\n"
            + "| Growth Fund | |\n| Shares | 10 |\n| Value Fund | |\n| Shares | 20 |";
        var titledSections = FundSectionReader.Read(titledRows, funds);
        OwnerOf(titledRows, "| Header | Amount |", titledSections, funds).Should().BeNull();
        OwnerOf(titledRows, "| Shares | 10 |", titledSections, funds).Should().Be("Growth Fund");
        OwnerOf(titledRows, "| Shares | 20 |", titledSections, funds).Should().Be("Value Fund");
    }

    [Fact]
    public void Read_IncompleteSiblingDeclaration_DoesNotAttributeWholeReportToRemainingFund()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "Sec", "Fixtures", "FundReports");
        var text = File.ReadAllText(Path.Combine(folder, "natixis.md"));
        var header = File.ReadAllText(Path.Combine(folder, "natixis.hdr.sgml"))
            .Replace("<SERIES-ID>S000105352", "");
        var funds = SecSubmissionFundSeries.Parse(header);

        var sections = FundSectionReader.Read(text, funds);

        sections.Should().NotBeEmpty().And.OnlyContain(section => section.SeriesId == "S000083143");
        OwnerOf(text, "TGQI88-0626", sections, funds)
            .Should()
            .Be("Natixis Gateway Quality Income ETF");
        OwnerOf(text, "Ultra 10 Year U.S. Treasury Notes Futures", sections, funds)
            .Should()
            .BeNull();
        OwnerOf(text, "# LSTB", sections, funds).Should().BeNull();
        OwnerOf(text, "8.Line of Credit", sections, funds).Should().BeNull();

        FundSectionReader
            .Read("Growth Fund\nAlpha.\n", [new("", "Growth Fund", [])])
            .Should()
            .BeEmpty();
    }

    [Fact]
    public void Read_SharedOrAmbiguousMultiFundHeading_LeavesFollowingTextUnowned()
    {
        IReadOnlyList<DeclaredFundSeries> funds =
        [
            new("S000000001", "Growth Fund", []),
            new("S000000002", "Value Fund", []),
        ];

        const string sharedHeading =
            "Growth Fund\nAlpha.\nNotes to Financial Statements\nGrowth Fund\nValue Fund\nShared.";
        var sharedSections = FundSectionReader.Read(sharedHeading, funds);
        OwnerOf(sharedHeading, "Alpha.", sharedSections, funds).Should().Be("Growth Fund");
        OwnerOf(sharedHeading, "Notes to Financial Statements", sharedSections, funds)
            .Should()
            .BeNull();
        OwnerOf(sharedHeading, "Shared.", sharedSections, funds).Should().BeNull();

        const string bareList = "Growth Fund\nAlpha.\n\nGrowth Fund\nValue Fund\nShared.";
        var bareSections = FundSectionReader.Read(bareList, funds);
        OwnerOf(bareList, "Alpha.", bareSections, funds).Should().Be("Growth Fund");
        OwnerOf(bareList, "Shared.", bareSections, funds).Should().BeNull();

        const string pageFooter = "Growth Fund\nAlpha.\nGrowth Fund | Page 2\nValue Fund\nBeta.";
        var footerSections = FundSectionReader.Read(pageFooter, funds);
        OwnerOf(pageFooter, "Growth Fund | Page 2", footerSections, funds)
            .Should()
            .Be("Growth Fund");
        OwnerOf(pageFooter, "Beta.", footerSections, funds).Should().Be("Value Fund");
    }

    [Fact]
    public void Read_ConsecutiveAndAlternatingLegends_KeepsEachSectionAndScalesLinearly()
    {
        IReadOnlyList<DeclaredFundSeries> funds =
        [
            new("S000000001", "Growth Fund", []),
            new("S000000002", "Value Fund", []),
        ];

        const string growthLegend =
            "This shareholder report contains important information about Growth Fund.";
        const string valueLegend =
            "This shareholder report contains important information about Value Fund.";
        var consecutive = $"{growthLegend}\n{valueLegend}";

        var sections = FundSectionReader.Read(consecutive, funds);

        OwnerOf(consecutive, growthLegend, sections, funds).Should().Be("Growth Fund");
        OwnerOf(consecutive, valueLegend, sections, funds).Should().Be("Value Fund");

        const string withNonTitleAbove =
            "Item 1. Reports to Stockholders.\nValue.\n# Value\n# Fund\n" + valueLegend;
        var bounded = FundSectionReader.Read(withNonTitleAbove, funds);
        OwnerOf(withNonTitleAbove, "Item 1.", bounded, funds).Should().BeNull();
        OwnerOf(withNonTitleAbove, "Value.", bounded, funds).Should().BeNull();
        OwnerOf(withNonTitleAbove, "# Value", bounded, funds).Should().Be("Value Fund");

        var many = string.Join(
            '\n',
            Enumerable.Range(0, 4000).Select(index => index % 2 == 0 ? growthLegend : valueLegend)
        );
        FundSectionReader.Read(many, funds).Should().HaveCount(4000);
    }

    [Fact]
    public void Read_UncorroboratedTickerHeading_DoesNotOpenSiblingFund()
    {
        IReadOnlyList<DeclaredFundSeries> funds =
        [
            new("S000000001", "Growth Fund", [new("C1", "Growth", "GRW")]),
            new("S000000002", "Value Fund", [new("C2", "Value", "VAL")]),
        ];

        const string uncorroborated = "# GRW\n# Growth Fund\nAlpha.\n# VAL\nStill Growth.";
        var sections = FundSectionReader.Read(uncorroborated, funds);

        OwnerOf(uncorroborated, "# GRW", sections, funds).Should().Be("Growth Fund");
        OwnerOf(uncorroborated, "Still Growth.", sections, funds).Should().Be("Growth Fund");
    }

    private static string OwnerOf(
        string text,
        string words,
        IReadOnlyList<FundSection> sections,
        IReadOnlyList<DeclaredFundSeries> funds
    )
    {
        var position = text.IndexOf(words, StringComparison.Ordinal);
        position.Should().BeGreaterThanOrEqualTo(0);
        return sections
            .Where(section => section.Start <= position && position < section.End)
            .Select(section => funds.Single(fund => fund.SeriesId == section.SeriesId).Name)
            .SingleOrDefault();
    }

    private static (string Text, IReadOnlyList<DeclaredFundSeries> Funds) Load(string report)
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "Sec", "Fixtures", "FundReports");
        var text = File.ReadAllText(Path.Combine(folder, $"{report}.md"));
        var header = File.ReadAllText(Path.Combine(folder, $"{report}.hdr.sgml"));
        return (text, SecSubmissionFundSeries.Parse(header));
    }
}

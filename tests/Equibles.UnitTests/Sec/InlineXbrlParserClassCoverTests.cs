using System.Text;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using FluentAssertions;
using Xunit;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Pins the share class and registrant a cover page proves for each 12(b) row and share count, read from recorded
/// EDGAR covers: only the class member of the statement's own context is proof, and what the cover leaves out or
/// contradicts stays visible as such.
/// </summary>
public class InlineXbrlParserClassCoverTests
{
    private const string ClassAxis = "us-gaap:StatementClassOfStockAxis";
    private const string ClassA = "us-gaap:CommonClassAMember";
    private const string ClassB = "us-gaap:CommonClassBMember";

    [Fact]
    public void ParseEnvelope_TwoListedClasses_KeepsEachRowsAndEachCountsClassMember()
    {
        var cover = Parse("ClassCovers", "liberty-tripadvisor-10k-2020.htm.gz");

        cover
            .CoverListings.Select(row =>
                (row.TradingSymbol, row.Title, row.Context?.ClassMember, row.Context?.ClassEvidence)
            )
            .Should()
            .Equal(
                ("LTRPA", "Series A common stock", ClassA, CoverClassEvidence.Stated),
                ("LTRPB", "Series B common stock", ClassB, CoverClassEvidence.Stated)
            );
        cover
            .CoverListings.Should()
            .OnlyContain(row =>
                row.Context.ClassAxis == ClassAxis
                && row.Context.RegistrantCik == "1606745"
                && row.Context.RegistrantEvidence == CoverRegistrantEvidence.Stated
                && row.Context.PeriodStart == new DateOnly(2020, 1, 1)
                && row.Context.PeriodEnd == new DateOnly(2020, 12, 31)
                && !row.Context.IsInstant
                && row.Conflicts == CoverFieldConflict.None
            );
        cover
            .CoverShareCounts.Select(count =>
                (count.Value, count.Unit, count.Context.ClassMember, count.Context.PeriodEnd)
            )
            .Should()
            .Equal(
                (72_227_256m, "shares", ClassA, new DateOnly(2021, 1, 31)),
                (2_973_665m, "shares", ClassB, new DateOnly(2021, 1, 31))
            );
        cover.CoverShareCounts.Should().OnlyContain(count => count.Context.IsInstant);
    }

    [Fact]
    public void ParseEnvelope_ClassNamedOnlyInTheTitle_StatesNoClass()
    {
        // The title says Class A and one of the counts is tagged Class A; neither ties the row to that member.
        var cover = Parse("ClassCovers", "cf-acquisition-vii-10k-2022.htm.gz");

        var row = cover.CoverListings.Should().ContainSingle().Subject;
        row.Title.Should().StartWith("Class A common stock");
        row.TradingSymbol.Should().Be("CFFS");
        row.Context.Should().NotBeNull();
        row.Context.ClassEvidence.Should().Be(CoverClassEvidence.NotStated);
        row.Context.ClassMember.Should().BeNull();
        row.Context.Dimensions.Should().BeEmpty();
        cover
            .CoverShareCounts.Select(count => (count.Value, count.Context.ClassMember))
            .Should()
            .Equal((18_700_000m, ClassA), (4_562_500m, ClassB));
    }

    [Fact]
    public void ParseEnvelope_AmendmentWithAFilersOwnMember_KeepsItAsFiledAndTheCountUnclassed()
    {
        var cover = Parse("ClassCovers", "globalink-10ka-2021.htm.gz");

        cover
            .CoverListings.Select(row => (row.TradingSymbol, row.Context?.ClassMember))
            .Should()
            .Equal(
                ("GLLI", "us-gaap:CommonStockMember"),
                ("GLLIW", "us-gaap:WarrantMember"),
                ("GLLIR", "us-gaap:RightsMember"),
                ("GLLIU", "GLLI:UnitsMember")
            );
        var count = cover.CoverShareCounts.Should().ContainSingle().Subject;
        count.Value.Should().Be(14_945_000m);
        count.Context.ClassEvidence.Should().Be(CoverClassEvidence.NotStated);
        count.Context.RegistrantCik.Should().Be("1888734");
    }

    [Fact]
    public void ParseEnvelope_CombinedCover_ProvesTheCountsRegistrantsAndLeavesTheRowsOpen()
    {
        // Rows of both registrants sit on class axes alone; the counts sit on the filer's unqualified context and on
        // the utility's member, whose CIK the cover states.
        var cover = Parse("CombinedCovers", "cms-10q-2026-09-30.htm.gz");

        cover.CoverListings.Should().HaveCount(6);
        cover
            .CoverListings.Should()
            .OnlyContain(row =>
                row.Context.RegistrantEvidence == CoverRegistrantEvidence.Unresolved
                && row.Context.RegistrantCik == null
                && row.Context.FilerCik == "0000811156"
                && row.Context.ClassEvidence == CoverClassEvidence.Stated
            );
        cover
            .CoverShareCounts.Select(count =>
                (count.Value, count.Context.RegistrantCik, count.Context.ClassEvidence)
            )
            .Should()
            .Equal(
                (313_625_618m, "811156", CoverClassEvidence.NotStated),
                (84_108_789m, "201533", CoverClassEvidence.NotStated)
            );
    }

    [Fact]
    public void ParseEnvelope_RowsOnExchangeAndEntityMembers_KeepTheWholeContext()
    {
        var cover = Parse("CombinedCovers", "entergy-8k-2026-11-02.htm.gz");

        // The parent's one share is registered on two exchanges and names no class.
        cover
            .CoverListings.Where(row => row.TradingSymbol == "ETR")
            .Select(row => (row.Context.ClassEvidence, row.Context.Dimensions.Single().Member))
            .Should()
            .Equal(
                (CoverClassEvidence.NotStated, "exch:XNYS"),
                (CoverClassEvidence.NotStated, "exch:XCHI")
            );
        var bond = cover.CoverListings.Single(row => row.TradingSymbol == "EAI").Context;
        bond.ClassMember.Should().Be("etr:MortgageBonds4875SeriesDueSeptember2066Member");
        bond.LegalEntityMember.Should().Be("etr:EntergyArkansasMember");
        bond.RegistrantCik.Should().Be("7323");
        bond.Dimensions.Should().HaveCount(3);
    }

    [Fact]
    public void ParseEnvelope_ShareRowPrintedWithoutTags_IsMarkedAndTakesNoContext()
    {
        var cover = Parse("AttachedRights", "regis-8k-2026-12-07.htm.gz");

        cover
            .CoverListings.Select(row => (row.Title.Split(',')[0], row.Context?.ClassEvidence))
            .Should()
            .Equal(
                (
                    "Rights to Purchase Series A Junior Participating Preferred Stock",
                    CoverClassEvidence.NotStated
                ),
                ("Common Stock", CoverClassEvidence.UntaggedRow)
            );
        cover.CoverListings[1].Context.ContextId.Should().BeNull();
        cover.CoverListings[1].Context.ClassMember.Should().BeNull();
    }

    [Theory]
    [InlineData("two members", CoverClassEvidence.Ambiguous)]
    [InlineData("typed member", CoverClassEvidence.Unresolved)]
    [InlineData("repeated context", CoverClassEvidence.Unresolved)]
    [InlineData("missing context", CoverClassEvidence.Unresolved)]
    [InlineData("undeclared member", CoverClassEvidence.Unresolved)]
    [InlineData("axis of another taxonomy", CoverClassEvidence.NotStated)]
    public void ParseEnvelope_ContextThatProvesNoOneClass_NamesNone(
        string shape,
        CoverClassEvidence evidence
    )
    {
        var member = Member(ClassAxis, ClassA);
        var contexts = shape switch
        {
            "two members" => Context(
                "C",
                member + Member("ifrs-full:ClassesOfShareCapitalAxis", "x:OrdinaryMember")
            ),
            "typed member" => Context(
                "C",
                "<xbrldi:typedMember dimension=\"us-gaap:StatementClassOfStockAxis\"><x:c>A</x:c></xbrldi:typedMember>"
            ),
            "repeated context" => Context("C", Member(ClassAxis, ClassB)) + Context("C", member),
            "undeclared member" => Context("C", Member(ClassAxis, "undeclared:AMember")),
            "axis of another taxonomy" => Context(
                "C",
                Member("x:StatementClassOfStockAxis", ClassA)
            ),
            _ => "",
        };

        var cover = Parse(
            contexts,
            Fact("Security12bTitle", "Class A Common Stock")
                + Fact("TradingSymbol", "ACME")
                + Count("1,000")
        );

        var row = cover.CoverListings.Should().ContainSingle().Subject;
        row.Context.ClassEvidence.Should().Be(evidence);
        row.Context.ClassMember.Should().BeNull();
        row.Context.ContextId.Should().Be("C");
        var count = cover.CoverShareCounts.Should().ContainSingle().Subject;
        count.Value.Should().Be(1_000m);
        count.Context.ClassEvidence.Should().Be(evidence);
    }

    [Fact]
    public void ParseEnvelope_ContextStatingTwoSecurities_FlagsTheFieldsThatDisagree()
    {
        // A filer that tags every row in one context: the first rendering stays, as before, but is marked.
        var cover = Parse(
            Context("C", ""),
            Fact("Security12bTitle", "Common Stock")
                + Fact("TradingSymbol", "ACME.A")
                + Fact("SecurityExchangeName", "NYSE")
                + Fact("Security12bTitle", "Warrants")
                + Fact("TradingSymbol", "ACMEW")
                + Fact("SecurityExchangeName", "nyse")
        );

        var row = cover.CoverListings.Should().ContainSingle().Subject;
        row.TradingSymbol.Should().Be("ACME.A");
        row.Conflicts.Should().Be(CoverFieldConflict.Title | CoverFieldConflict.TradingSymbol);
    }

    [Fact]
    public void ParseEnvelope_RepeatedCounts_CollapseOnlyWhenTheyAgree()
    {
        var agreeing = Parse(Context("C", ""), Count("72,227,256") + Count("72.2", 6, "-5"));
        var differing = Parse(Context("C", ""), Count("1,000") + Count("2,000"));

        var count = agreeing.CoverShareCounts.Should().ContainSingle().Subject;
        count.Value.Should().Be(72_227_256m);
        count.Conflicts.Should().Be(CoverFieldConflict.None);
        differing.CoverShareCounts.Select(c => c.Value).Should().Equal(1_000m, 2_000m);
        differing
            .CoverShareCounts.Should()
            .OnlyContain(c => c.Conflicts == CoverFieldConflict.ShareCount);
    }

    [Fact]
    public void ParseEnvelope_CountStatedAsNone_IsKeptWithoutAValue()
    {
        // Crestwood's 2019 10-K tags its co-registrant's count this way (0001136352-20-000003).
        var cover = Parse(Context("C", ""), Count("None", format: "ixt-sec:numwordsen"));

        cover.CoverShareCounts.Should().ContainSingle().Which.Value.Should().BeNull();
    }

    private static InlineXbrlParseResult Parse(string folder, string body)
    {
        var html = body.EndsWith(".gz", StringComparison.Ordinal)
            ? Encoding.UTF8.GetString(
                GzipCompressor.Decompress(
                    File.ReadAllBytes(Path.Combine("TestAssets", "Sec", folder, body))
                )
            )
            : "<html xmlns=\"http://www.w3.org/1999/xhtml\" xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\" "
                + "xmlns:xbrli=\"http://www.xbrl.org/2003/instance\" xmlns:xbrldi=\"http://xbrl.org/2006/xbrldi\" "
                + "xmlns:dei=\"http://xbrl.sec.gov/dei/2024\" xmlns:us-gaap=\"http://fasb.org/us-gaap/2024\" "
                + "xmlns:ifrs-full=\"http://xbrl.ifrs.org/taxonomy/2024-03-27/ifrs-full\" "
                + "xmlns:x=\"http://www.acme.example/20251231\"><body><ix:header><ix:resources>"
                + folder
                + "<xbrli:unit id=\"shares\"><xbrli:measure>xbrli:shares</xbrli:measure></xbrli:unit>"
                + "</ix:resources></ix:header>"
                + body
                + "</body></html>";
        return new InlineXbrlParser().ParseEnvelope(html);
    }

    private static string Member(string axis, string member) =>
        $"<xbrldi:explicitMember dimension=\"{axis}\">{member}</xbrldi:explicitMember>";

    private static string Context(string id, string members) =>
        $"<xbrli:context id=\"{id}\"><xbrli:entity><xbrli:identifier scheme=\"http://www.sec.gov/CIK\">0000000001</xbrli:identifier>"
        + (members == "" ? "" : $"<xbrli:segment>{members}</xbrli:segment>")
        + "</xbrli:entity><xbrli:period><xbrli:instant>2026-01-31</xbrli:instant></xbrli:period></xbrli:context>";

    private static string Fact(string name, string value) =>
        $"<ix:nonNumeric name=\"dei:{name}\" contextRef=\"C\">{value}</ix:nonNumeric>";

    private static string Count(
        string text,
        int scale = 0,
        string decimals = "INF",
        string format = "ixt:num-dot-decimal"
    ) =>
        "<ix:nonFraction name=\"dei:EntityCommonStockSharesOutstanding\" contextRef=\"C\" unitRef=\"shares\" "
        + $"format=\"{format}\" scale=\"{scale}\" decimals=\"{decimals}\">{text}</ix:nonFraction>";
}

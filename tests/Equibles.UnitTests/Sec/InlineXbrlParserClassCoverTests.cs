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
            .CoverRegistrations.Select(row =>
                (row.TradingSymbol, row.Title, row.Context?.ClassMember, row.Context?.ClassEvidence)
            )
            .Should()
            .Equal(
                ("LTRPA", "Series A common stock", ClassA, CoverClassEvidence.Stated),
                ("LTRPB", "Series B common stock", ClassB, CoverClassEvidence.Stated)
            );
        cover
            .CoverRegistrations.Should()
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

        var row = cover.CoverRegistrations.Should().ContainSingle().Subject;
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
            .CoverRegistrations.Select(row => (row.TradingSymbol, row.Context?.ClassMember))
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

        cover.CoverRegistrations.Should().HaveCount(6);
        cover
            .CoverRegistrations.Should()
            .OnlyContain(row =>
                row.Context.RegistrantEvidence == CoverRegistrantEvidence.Unresolved
                && row.Context.RegistrantCik == null
                && row.Context.FilerCik.TrimStart('0') == "811156"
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
            .CoverRegistrations.Where(row => row.TradingSymbol == "ETR")
            .Select(row => (row.Context.ClassEvidence, row.Context.Dimensions.Single().Member))
            .Should()
            .Equal(
                (CoverClassEvidence.NotStated, "exch:XCHI"),
                (CoverClassEvidence.NotStated, "exch:XNYS")
            );
        var bond = cover.CoverRegistrations.Single(row => row.TradingSymbol == "EAI").Context;
        bond.ClassMember.Should().Be("etr:MortgageBonds4875SeriesDueSeptember2066Member");
        bond.LegalEntityMember.Should().Be("etr:EntergyArkansasMember");
        bond.RegistrantCik.Should().Be("7323");
        bond.Dimensions.Should().HaveCount(3);
    }

    [Fact]
    public void ParseEnvelope_ShareRowPrintedWithoutTags_IsNoEvidence()
    {
        // The latest-title reader still recovers the share's plain row; it proves nothing about a class.
        var cover = Parse("AttachedRights", "regis-8k-2026-12-07.htm.gz");

        cover.CoverListings.Should().HaveCount(2);
        var right = cover.CoverRegistrations.Should().ContainSingle().Subject;
        right.Title.Should().StartWith("Rights to Purchase Series A Junior");
        right.Context.ClassEvidence.Should().Be(CoverClassEvidence.NotStated);
    }

    [Theory]
    [InlineData("two members", CoverClassEvidence.Ambiguous)]
    [InlineData("typed member", CoverClassEvidence.Unresolved)]
    [InlineData("repeated context", CoverClassEvidence.Unresolved)]
    [InlineData("missing context", CoverClassEvidence.Unresolved)]
    [InlineData("undeclared member", CoverClassEvidence.Unresolved)]
    [InlineData("member that is no name", CoverClassEvidence.Unresolved)]
    [InlineData("member with an empty name", CoverClassEvidence.Unresolved)]
    [InlineData("class beside a typed class", CoverClassEvidence.Unresolved)]
    [InlineData("class beside another typed axis", CoverClassEvidence.Unresolved)]
    [InlineData("class beside free text", CoverClassEvidence.Unresolved)]
    [InlineData("class beside an unknown element", CoverClassEvidence.Unresolved)]
    [InlineData("class twice", CoverClassEvidence.Ambiguous)]
    [InlineData("class axis of another year's look-alike", CoverClassEvidence.NotStated)]
    [InlineData("context under another namespace", CoverClassEvidence.Unresolved)]
    [InlineData("member under another namespace", CoverClassEvidence.Unresolved)]
    [InlineData("two periods", CoverClassEvidence.Unresolved)]
    [InlineData("day in another order", CoverClassEvidence.Unresolved)]
    [InlineData("entity of another register", CoverClassEvidence.Unresolved)]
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
            "member that is no name" => Context("C", Member(ClassAxis, "us-gaap:Class A")),
            "member with an empty name" => Context("C", Member(ClassAxis, "us-gaap:")),
            "class beside a typed class" => Context("C", member + Typed(ClassAxis)),
            "class beside another typed axis" => Context("C", member + Typed("x:LotAxis")),
            "class beside free text" => Context("C", member + "Class A only"),
            "class beside an unknown element" => Context("C", member + "<x:note>B</x:note>"),
            "class twice" => Context("C", member + Member(ClassAxis, ClassB)),
            "class axis of another year's look-alike" => Context(
                "C",
                Member("look:StatementClassOfStockAxis", ClassA)
            ),
            "context under another namespace" => Context("C", member)
                .Replace(
                    "<xbrli:context ",
                    "<xbrli:context xmlns:xbrli=\"http://acme.example/x\" "
                ),
            "member under another namespace" => Context("C", member)
                .Replace(
                    "<xbrldi:explicitMember ",
                    "<xbrldi:explicitMember xmlns:xbrldi=\"http://acme.example/x\" "
                ),
            "two periods" => Context("C", member)
                .Replace(
                    "</xbrli:entity>",
                    "</xbrli:entity><xbrli:period><xbrli:instant>2025-01-31</xbrli:instant></xbrli:period>"
                ),
            "day in another order" => Context("C", member).Replace("2026-01-31", "01/31/2026"),
            "entity of another register" => Context("C", member)
                .Replace("http://www.sec.gov/CIK", "http://standards.iso.org/iso/17442"),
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

        var row = cover.CoverRegistrations.Should().ContainSingle().Subject;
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

        var row = cover.CoverRegistrations.Should().ContainSingle().Subject;
        row.TradingSymbol.Should().Be("ACME.A");
        row.Conflicts.Should().Be(CoverFieldConflict.Title | CoverFieldConflict.TradingSymbol);
    }

    [Fact]
    public void ParseEnvelope_RepeatedCounts_CollapseOnlyWhenTheyAgree()
    {
        var agreeing = Parse(Context("C", ""), Count("72,227,256") + Count("72.2", "6", "-5"));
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

    [Fact]
    public void ParseEnvelope_DeiPrefixBoundElsewhere_ProvesNothing()
    {
        // The latest-title reader goes by the prefix and still reads this page; the evidence does not.
        var html = Page(
                Context("C", Member(ClassAxis, ClassA)),
                Row("Class A", "ACME") + Count("5")
            )
            .Replace("http://xbrl.sec.gov/dei/2024", "http://www.acme.example/dei/2024");

        var cover = new InlineXbrlParser().ParseEnvelope(html);

        cover.CoverListings.Should().ContainSingle();
        cover.CoverRegistrations.Should().BeEmpty();
        cover.CoverShareCounts.Should().BeEmpty();
    }

    [Fact]
    public void ParseEnvelope_RecordedCoverUnderOtherPrefixes_ReadsTheSame()
    {
        // Every prefix of the recorded report is the filer's choice; only the namespaces are fixed.
        var html = Recorded("ClassCovers", "liberty-tripadvisor-10k-2020.htm.gz")
            .Replace("xmlns:dei=", "xmlns:cover=")
            .Replace("dei:", "cover:")
            .Replace("xmlns:us-gaap=", "xmlns:gaap=")
            .Replace("us-gaap:", "gaap:");

        var cover = new InlineXbrlParser().ParseEnvelope(html);

        cover
            .CoverRegistrations.Select(row =>
                (row.TradingSymbol, row.Context.ClassEvidence, row.Context.ClassMember)
            )
            .Should()
            .Equal(
                ("LTRPA", CoverClassEvidence.Stated, "gaap:CommonClassAMember"),
                ("LTRPB", CoverClassEvidence.Stated, "gaap:CommonClassBMember")
            );
        cover.CoverShareCounts.Select(c => c.Value).Should().Equal(72_227_256m, 2_973_665m);
    }

    [Theory]
    [InlineData("rebound on the tag")]
    [InlineData("rebound around the tag")]
    [InlineData("two roots bind it differently")]
    [InlineData("two spellings")]
    public void ParseEnvelope_DeiPrefixNotTheSecsWhereItIsUsed_ProvesNothing(string shape)
    {
        const string other = "xmlns:dei=\"http://www.acme.example/dei\"";
        var body = Row("Class A", "ACME") + Count("5");
        var context = Context("C", Member(ClassAxis, ClassA));
        var html = shape switch
        {
            "rebound on the tag" => Page(
                context,
                body.Replace("<ix:nonNumeric ", $"<ix:nonNumeric {other} ")
                    .Replace("<ix:nonFraction ", $"<ix:nonFraction {other} ")
            ),
            "rebound around the tag" => Page(context, $"<div {other}>{body}</div>"),
            "two roots bind it differently" => Page(context, body)
                + $"<html {other}><body></body></html>",
            _ => Page(context, body)
                .Replace("<body>", "<body xmlns:DEI=\"http://www.acme.example/dei\">"),
        };

        var cover = new InlineXbrlParser().ParseEnvelope(html);

        cover.CoverRegistrations.Should().BeEmpty();
        cover.CoverShareCounts.Should().BeEmpty();
    }

    [Fact]
    public void ParseEnvelope_MemberStatingTwoCiks_NamesNoRegistrant()
    {
        var cover = Parse(
            Context("F", "")
                + Context("M", Member("dei:LegalEntityAxis", "x:FundMember"))
                + Context(
                    "C",
                    Member("dei:LegalEntityAxis", "x:FundMember") + Member(ClassAxis, ClassA)
                ),
            Fact("EntityCentralIndexKey", "0000000001", "F")
                + Fact("EntityCentralIndexKey", "0000000002", "M")
                + Fact("EntityCentralIndexKey", "0000000003", "M")
                + Row("Fund Units", "FUND")
                + Count("5")
        );

        foreach (
            var context in cover
                .CoverRegistrations.Select(row => row.Context)
                .Concat(cover.CoverShareCounts.Select(count => count.Context))
        )
        {
            context.RegistrantEvidence.Should().Be(CoverRegistrantEvidence.Unresolved);
            context.RegistrantCik.Should().BeNull();
        }
        cover.CoverRegistrations.Should().ContainSingle();
    }

    [Theory]
    [InlineData("x:FirstMember", "x:SecondMember")]
    [InlineData("x:SecondMember", "x:FirstMember")]
    public void ParseEnvelope_RowOnTwoLegalEntities_NamesNeither(string first, string second)
    {
        const string axis = "dei:LegalEntityAxis";
        var cover = Parse(
            Context("F", "")
                + Context("A", Member(axis, "x:FirstMember"))
                + Context("B", Member(axis, "x:SecondMember"))
                + Context("C", Member(axis, first) + Member(axis, second)),
            Fact("EntityCentralIndexKey", "0000000001", "F")
                + Fact("EntityCentralIndexKey", "0000000002", "A")
                + Fact("EntityCentralIndexKey", "0000000003", "B")
                + Row("Notes", "NOTE")
        );

        var context = cover.CoverRegistrations.Should().ContainSingle().Subject.Context;
        context.RegistrantEvidence.Should().Be(CoverRegistrantEvidence.Unresolved);
        context.RegistrantCik.Should().BeNull();
        context.LegalEntityMember.Should().BeNull();
    }

    [Theory]
    [InlineData("continuations")]
    [InlineData("rows below")]
    [InlineData("a broken continuation")]
    public void ParseEnvelope_TitlesThatPartAfterTheirFirstWords_Conflict(string shape)
    {
        static string Tagged(string text, string next) =>
            $"<ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"C\" continuedAt=\"{next}\">{text}</ix:nonNumeric>";
        static string Next(string id, string text) =>
            $"<ix:continuation id=\"{id}\">{text}</ix:continuation>";
        static string Lines(string end) =>
            $"<tr><td>{Fact("Security12bTitle", "Depositary Shares of")}</td><td>x</td></tr><tr><td>{end}</td><td></td></tr>";
        var body = shape switch
        {
            "continuations" => Tagged("Series", "a")
                + Tagged("Series", "b")
                + Next("a", "A Common Stock")
                + Next("b", "B Common Stock"),
            "rows below" => "<table>"
                + Lines("Series A Preferred Stock")
                + "</table><table>"
                + Lines("Series B Preferred Stock")
                + "</table>",
            _ => Tagged("Series", "missing"),
        };

        var cover = Parse(Context("C", Member(ClassAxis, ClassA)), body);

        cover
            .CoverRegistrations.Should()
            .ContainSingle()
            .Which.Conflicts.Should()
            .Be(CoverFieldConflict.Title);
    }

    [Fact]
    public void ParseEnvelope_EqualContextsWithDifferentIds_ConflictAsOne()
    {
        var member = Member(ClassAxis, ClassA);
        var twice = Context("C", member) + Context("D", member);

        var counts = Parse(twice, Count("1,000") + Count("2,000", context: "D")).CoverShareCounts;
        counts
            .Select(count => (count.Context.ContextId, count.Value, count.Conflicts))
            .Should()
            .Equal(
                ("C", 1_000m, CoverFieldConflict.ShareCount),
                ("D", 2_000m, CoverFieldConflict.ShareCount)
            );
        Parse(twice, Count("1,000") + Count("1,000", context: "D"))
            .CoverShareCounts.Should()
            .ContainSingle()
            .Which.Conflicts.Should()
            .Be(CoverFieldConflict.None);

        var rows = Parse(twice, Row("Class A", "ACME") + Row("Class A", "OTHER", "D"));
        rows.CoverRegistrations.Select(row => (row.TradingSymbol, row.Conflicts))
            .Should()
            .Equal(
                ("ACME", CoverFieldConflict.TradingSymbol),
                ("OTHER", CoverFieldConflict.TradingSymbol)
            );
    }

    [Fact]
    public void ParseEnvelope_MemberNamingTheFilerWithAnotherCount_ConflictsWithTheFilers()
    {
        // Sotherly's 10-K gives its partnership the REIT's CIK. Two counts under one CIK leave neither proven.
        var cover = Parse(
            Context("C", "") + Context("M", Member("dei:LegalEntityAxis", "x:PartnershipMember")),
            Fact("EntityCentralIndexKey", "0000000001")
                + Fact("EntityCentralIndexKey", "0000000001", "M")
                + Count("20,000")
                + Count("100", context: "M")
        );

        cover.CoverShareCounts.Should().HaveCount(2);
        cover
            .CoverShareCounts.Should()
            .OnlyContain(count => count.Conflicts == CoverFieldConflict.ShareCount);
    }

    [Theory]
    [InlineData("12", "oops", "INF", "ixt:num-dot-decimal", "shares")]
    [InlineData("12", "1.5", "INF", "ixt:num-dot-decimal", "shares")]
    [InlineData("12", "", "INF", "ixt:num-dot-decimal", "shares")]
    [InlineData("12", "400", "INF", "ixt:num-dot-decimal", "shares")]
    [InlineData("12", "-2147483648", "INF", "ixt:num-dot-decimal", "shares")]
    [InlineData("12", "2147483647", "INF", "ixt:num-dot-decimal", "shares")]
    [InlineData("12", "-29", "INF", "ixt:num-dot-decimal", "shares")]
    [InlineData("0.1", "-28", "INF", "ixt:num-dot-decimal", "shares")]
    [InlineData("1.5", "-28", "INF", "ixt:num-dot-decimal", "shares")]
    [InlineData("0.00000000000000000000000000001", "0", "INF", "ixt:num-dot-decimal", "shares")]
    [InlineData("99999999999999999999999999999", "0", "INF", "ixt:num-dot-decimal", "shares")]
    [InlineData("12", "0", "many", "ixt:num-dot-decimal", "shares")]
    [InlineData("12", "0", "INF", "x:num-dot-decimal", "shares")]
    [InlineData("12", "0", "INF", "ixt:date-day-month", "shares")]
    [InlineData("1,23,456", "0", "INF", "ixt:num-dot-decimal", "shares")]
    [InlineData("(12)", "0", "INF", "ixt:num-dot-decimal", "shares")]
    [InlineData("1,000", "0", "INF", "", "shares")]
    [InlineData("12", "0", "INF", "ixt:num-dot-decimal", "missing")]
    [InlineData("12", "0", "INF", "ixt:num-dot-decimal", "own")]
    [InlineData("12", "0", "INF", "ixt:num-dot-decimal", "rebound")]
    [InlineData("12", "0", "INF", "ixt:num-dot-decimal", "ratio")]
    [InlineData("12", "0", "INF", "ixt:num-dot-decimal", "twice")]
    public void ParseEnvelope_CountThatIsNotAValidNumberOfShares_KeepsNoValue(
        string text,
        string scale,
        string decimals,
        string format,
        string unit
    )
    {
        const string units =
            "<xbrli:unit id=\"own\"><xbrli:measure>x:shares</xbrli:measure></xbrli:unit>"
            + "<xbrli:unit id=\"rebound\" xmlns:xbrli=\"http://www.acme.example/x\"><xbrli:measure>xbrli:shares</xbrli:measure></xbrli:unit>"
            + "<xbrli:unit id=\"ratio\"><xbrli:divide><xbrli:unitNumerator><xbrli:measure>xbrli:shares</xbrli:measure></xbrli:unitNumerator>"
            + "<xbrli:unitDenominator><xbrli:measure>xbrli:shares</xbrli:measure></xbrli:unitDenominator></xbrli:divide></xbrli:unit>"
            + "<xbrli:unit id=\"twice\"><xbrli:measure>xbrli:shares</xbrli:measure></xbrli:unit>"
            + "<xbrli:unit id=\"twice\"><xbrli:measure>xbrli:shares</xbrli:measure></xbrli:unit>";
        var cover = Parse(
            Context("C", Member(ClassAxis, ClassA)) + units,
            Count(text, scale, decimals, format, unit: unit)
        );

        var count = cover.CoverShareCounts.Should().ContainSingle().Subject;
        count.Value.Should().BeNull();
        count.Conflicts.Should().Be(CoverFieldConflict.ShareCount);
        count.Unit.Should().Be(unit == "shares" ? "shares" : null);
    }

    [Fact]
    public void ParseEnvelope_RecordedCoverWithAnImpossibleScale_WithholdsThatCountAlone()
    {
        // The recorded report with one attribute changed: the first of its two counts is filed at scale 0.
        var html = Recorded("ClassCovers", "liberty-tripadvisor-10k-2020.htm.gz");
        var tag = html.LastIndexOf(
            "<ix:nonFraction",
            html.IndexOf(">72,227,256<", StringComparison.Ordinal),
            StringComparison.Ordinal
        );
        var scale = html.IndexOf("scale=\"0\"", tag, StringComparison.Ordinal);
        html = html[..scale] + "scale=\"-2147483648\"" + html[(scale + "scale=\"0\"".Length)..];

        var cover = new InlineXbrlParser().ParseEnvelope(html);

        cover
            .CoverShareCounts.Select(count =>
                (count.Value, count.Context.ClassMember, count.Conflicts)
            )
            .Should()
            .Equal(
                (null, ClassA, CoverFieldConflict.ShareCount),
                (2_973_665m, ClassB, CoverFieldConflict.None)
            );
        cover
            .CoverRegistrations.Select(row => (row.TradingSymbol, row.Context.ClassMember))
            .Should()
            .Equal(("LTRPA", ClassA), ("LTRPB", ClassB));
        cover.CoverListings.Should().HaveCount(2);
    }

    [Fact]
    public void ParseEnvelope_CountsScaledWithoutLoss_KeepEveryDigit()
    {
        decimal? Scaled(string text, string scale) =>
            Parse(Context("C", ""), Count(text, scale))
                .CoverShareCounts.Should()
                .ContainSingle(count => count.Conflicts == CoverFieldConflict.None)
                .Subject.Value;

        Scaled("225.5", "3").Should().Be(225_500m);
        Scaled("1,234,567", "-2").Should().Be(12_345.67m);
        Scaled("0", "-28").Should().Be(0m);
        Scaled("1", "-28").Should().Be(0.0000000000000000000000000001m);
        // Neither number fits a decimal before its scale is applied, and both do after it.
        Scaled("0.00000000000000000000000000001", "28").Should().Be(0.1m);
        Scaled("12345678901234567890123456789000", "-6")
            .Should()
            .Be(12345678901234567890123456.789m);
    }

    [Theory]
    [InlineData("1.234.567", "0", "ixt:num-comma-decimal", 1_234_567)]
    [InlineData("225,481.09", "0", "ixt:numdotdecimal", 225_481.09)]
    [InlineData("1", "3", "ixt:num-dot-decimal", 1_000)]
    [InlineData("\u2014", "0", "ixt:fixed-zero", 0)]
    [InlineData("1000", "0", "", 1_000)]
    public void ParseEnvelope_ValidCountShapes_KeepTheirValue(
        string text,
        string scale,
        string format,
        double value
    )
    {
        var count = Parse(Context("C", ""), Count(text, scale, format: format))
            .CoverShareCounts.Should()
            .ContainSingle()
            .Subject;

        count.Value.Should().Be((decimal)value);
        count.Conflicts.Should().Be(CoverFieldConflict.None);
    }

    private static InlineXbrlParseResult Parse(string folder, string body) =>
        new InlineXbrlParser().ParseEnvelope(
            body.EndsWith(".gz", StringComparison.Ordinal)
                ? Recorded(folder, body)
                : Page(folder, body)
        );

    private static string Recorded(string folder, string name) =>
        Encoding.UTF8.GetString(
            GzipCompressor.Decompress(
                File.ReadAllBytes(Path.Combine("TestAssets", "Sec", folder, name))
            )
        );

    private static string Page(string contexts, string body) =>
        "<html xmlns=\"http://www.w3.org/1999/xhtml\" xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\" "
        + "xmlns:xbrli=\"http://www.xbrl.org/2003/instance\" xmlns:xbrldi=\"http://xbrl.org/2006/xbrldi\" "
        + "xmlns:dei=\"http://xbrl.sec.gov/dei/2024\" xmlns:us-gaap=\"http://fasb.org/us-gaap/2024\" "
        + "xmlns:ifrs-full=\"http://xbrl.ifrs.org/taxonomy/2024-03-27/ifrs-full\" "
        + "xmlns:look=\"http://fasb.org.acme.example/us-gaap/2024\" "
        + "xmlns:ixt=\"http://www.xbrl.org/inlineXBRL/transformation/2022-02-16\" "
        + "xmlns:ixt-sec=\"http://www.sec.gov/inlineXBRL/transformation/2015-08-31\" "
        + "xmlns:x=\"http://www.acme.example/20251231\"><body><ix:header><ix:resources>"
        + contexts
        + "<xbrli:unit id=\"shares\"><xbrli:measure>xbrli:shares</xbrli:measure></xbrli:unit>"
        + "</ix:resources></ix:header>"
        + body
        + "</body></html>";

    private static string Member(string axis, string member) =>
        $"<xbrldi:explicitMember dimension=\"{axis}\">{member}</xbrldi:explicitMember>";

    private static string Context(string id, string members) =>
        $"<xbrli:context id=\"{id}\"><xbrli:entity><xbrli:identifier scheme=\"http://www.sec.gov/CIK\">0000000001</xbrli:identifier>"
        + (members == "" ? "" : $"<xbrli:segment>{members}</xbrli:segment>")
        + "</xbrli:entity><xbrli:period><xbrli:instant>2026-01-31</xbrli:instant></xbrli:period></xbrli:context>";

    private static string Fact(string name, string value, string context = "C") =>
        $"<ix:nonNumeric name=\"dei:{name}\" contextRef=\"{context}\">{value}</ix:nonNumeric>";

    private static string Typed(string axis) =>
        $"<xbrldi:typedMember dimension=\"{axis}\"><x:c>A</x:c></xbrldi:typedMember>";

    private static string Row(string title, string symbol, string context = "C") =>
        Fact("Security12bTitle", title, context) + Fact("TradingSymbol", symbol, context);

    private static string Count(
        string text,
        string scale = "0",
        string decimals = "INF",
        string format = "ixt:num-dot-decimal",
        string context = "C",
        string unit = "shares"
    ) =>
        $"<ix:nonFraction name=\"dei:EntityCommonStockSharesOutstanding\" contextRef=\"{context}\" unitRef=\"{unit}\" "
        + $"format=\"{format}\" scale=\"{scale}\" decimals=\"{decimals}\">{text}</ix:nonFraction>";
}

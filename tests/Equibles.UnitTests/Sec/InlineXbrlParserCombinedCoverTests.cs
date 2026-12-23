using System.Text;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using FluentAssertions;
using Xunit;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Pins which registrant a combined filing's cover names for each 12(b) row, read from recorded
/// EDGAR covers (TestAssets/Sec/CombinedCovers): only a legal-entity member the cover states its
/// own CIK for names a row on a cover with several registrants.
/// </summary>
public class InlineXbrlParserCombinedCoverTests
{
    private const string DocOpen =
        "<html "
        + "xmlns=\"http://www.w3.org/1999/xhtml\" "
        + "xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\" "
        + "xmlns:xbrli=\"http://www.xbrl.org/2003/instance\" "
        + "xmlns:xbrldi=\"http://xbrl.org/2006/xbrldi\" "
        + "xmlns:dei=\"http://xbrl.sec.gov/dei/2024\""
        + "><body>";

    [Fact]
    public void ParseEnvelope_EightKFiledByThePartnership_LeavesThePreferredRowsOpen()
    {
        var cover = Parse("sotherly-8k-2026-02-27.htm.gz");

        cover.CoverRegistrants.Ciks.Should().BeEquivalentTo("1313536", "1301236");
        cover.CoverRegistrants.NamesRegistrantWithoutCik.Should().BeFalse();
        cover
            .CoverListings.Select(l => (l.TradingSymbol, l.RegistrantCik, l.IsSoleCoRegistrantRow))
            .Should()
            .Equal(("SOHOB", null, false), ("SOHOO", null, false), ("SOHON", null, false));
    }

    [Fact]
    public void ParseEnvelope_MemberStatingTheFilersOwnCik_NamesTheFilerForEveryRow()
    {
        // The 10-K's partnership member context states the REIT's CIK, so it names no other registrant.
        var cover = Parse("sotherly-10k-2025.htm.gz");

        cover.CoverRegistrants.Ciks.Should().Equal("1301236");
        cover
            .CoverListings.Select(l => (l.TradingSymbol, l.RegistrantCik))
            .Should()
            .Equal(("SOHOB", "1301236"), ("SOHOO", "1301236"), ("SOHON", "1301236"));
    }

    [Fact]
    public void ParseEnvelope_SubsidiaryRowsOnMembersWithCiks_NameEachSubsidiary()
    {
        var cover = Parse("entergy-8k-2026-11-02.htm.gz");

        cover
            .CoverRegistrants.Ciks.Should()
            .BeEquivalentTo("65984", "7323", "1348952", "66901", "71508", "1427437", "202584");
        cover.CoverRegistrants.NamesRegistrantWithoutCik.Should().BeFalse();
        cover
            .CoverListings.Select(l => (l.TradingSymbol, l.RegistrantCik))
            .Should()
            .Equal(
                ("ETR", null),
                ("ETR", null),
                ("EAI", "7323"),
                ("ELC", "1348952"),
                ("EMP", "66901"),
                ("ENJ", "71508"),
                ("ENO", "71508"),
                ("ETI/PR", "1427437")
            );
    }

    [Fact]
    public void ParseEnvelope_FundMembersWithFileNumbersOnly_LeaveEveryRowOpen()
    {
        var cover = Parse("invesco-db-8k-2026-10-21.htm.gz");

        cover.CoverRegistrants.Ciks.Should().Equal("1367306");
        cover.CoverRegistrants.NamesRegistrantWithoutCik.Should().BeTrue();
        cover.CoverListings.Should().HaveCount(5);
        cover
            .CoverListings.Should()
            .OnlyContain(l => l.RegistrantCik == null && !l.IsSoleCoRegistrantRow);
    }

    [Fact]
    public void ParseEnvelope_SecurityMembersOnTheLegalEntityAxis_AreNoRegistrant()
    {
        // The subsidiary is a registrant, but its notes carry security members, not its own.
        var cover = Parse("centurylink-8k-2020-12-14.htm.gz");

        cover.CoverRegistrants.Ciks.Should().BeEquivalentTo("18926", "68622");
        cover.CoverRegistrants.NamesRegistrantWithoutCik.Should().BeFalse();
        cover.CoverListings.Should().OnlyContain(l => l.RegistrantCik == null);
    }

    [Fact]
    public void ParseEnvelope_SoleCoRegistrantWithoutCik_GivesItsMemberRowsToIt()
    {
        var html =
            DocOpen
            + "<ix:header><ix:resources>"
            + Context("D", "0000000001", null)
            + Context("Fund", "0000000001", "x:FundMember")
            + Context("FundUnits", "0000000001", "x:FundMember", "x:UnitsMember")
            + Context("TrustUnits", "0000000001", null, "x:TrustUnitsMember")
            + "</ix:resources></ix:header>"
            + Fact("EntityCentralIndexKey", "D", "0000000001")
            + Fact("EntityFileNumber", "D", "001-00001")
            + Fact("EntityFileNumber", "Fund", "001-00002")
            + Fact("Security12bTitle", "FundUnits", "Fund Units")
            + Fact("TradingSymbol", "FundUnits", "FUND")
            + Fact("Security12bTitle", "TrustUnits", "Trust Units")
            + Fact("TradingSymbol", "TrustUnits", "TRST")
            + "</body></html>";

        var cover = new InlineXbrlParser().ParseEnvelope(html);

        cover.CoverRegistrants.Ciks.Should().Equal("1");
        cover.CoverRegistrants.FileNumbersWithoutCik.Should().Equal("001-00002");
        cover
            .CoverListings.Select(l => (l.TradingSymbol, l.RegistrantCik, l.IsSoleCoRegistrantRow))
            .Should()
            .Equal(("FUND", null, true), ("TRST", null, false));
    }

    [Fact]
    public void ParseEnvelope_TwoMembersStatingOneCik_NameNeitherButCountItsRegistrant()
    {
        var html =
            DocOpen
            + "<ix:header><ix:resources>"
            + Context("D", "0000000001", null)
            + Context("A", "0000000001", "x:AMember")
            + Context("B", "0000000001", "x:BMember")
            + Context("ANotes", "0000000001", "x:AMember", "x:NotesMember")
            + "</ix:resources></ix:header>"
            + Fact("EntityCentralIndexKey", "D", "0000000001")
            + Fact("EntityCentralIndexKey", "A", "0000000002")
            + Fact("EntityCentralIndexKey", "B", "0000000002")
            + Fact("Security12bTitle", "ANotes", "Notes")
            + Fact("TradingSymbol", "ANotes", "ANOT")
            + "</body></html>";

        var cover = new InlineXbrlParser().ParseEnvelope(html);

        cover.CoverRegistrants.Ciks.Should().BeEquivalentTo("1", "2");
        cover.CoverRegistrants.NamesRegistrantWithoutCik.Should().BeFalse();
        var row = cover.CoverListings.Should().ContainSingle().Subject;
        row.RegistrantCik.Should().BeNull();
        row.IsSoleCoRegistrantRow.Should().BeFalse("two registrants share that member's CIK");
    }

    private static InlineXbrlParseResult Parse(string fixture) =>
        new InlineXbrlParser().ParseEnvelope(
            Encoding.UTF8.GetString(
                GzipCompressor.Decompress(
                    File.ReadAllBytes(Path.Combine("TestAssets", "Sec", "CombinedCovers", fixture))
                )
            )
        );

    private static string Context(
        string id,
        string cik,
        string legalEntity,
        string security = null
    ) =>
        $"<xbrli:context id=\"{id}\"><xbrli:entity><xbrli:identifier scheme=\"http://www.sec.gov/CIK\">{cik}</xbrli:identifier>"
        + (
            legalEntity == null && security == null
                ? ""
                : "<xbrli:segment>"
                    + (
                        legalEntity == null
                            ? ""
                            : $"<xbrldi:explicitMember dimension=\"dei:LegalEntityAxis\">{legalEntity}</xbrldi:explicitMember>"
                    )
                    + (
                        security == null
                            ? ""
                            : $"<xbrldi:explicitMember dimension=\"us-gaap:StatementClassOfStockAxis\">{security}</xbrldi:explicitMember>"
                    )
                    + "</xbrli:segment>"
        )
        + "</xbrli:entity><xbrli:period><xbrli:startDate>2026-01-02</xbrli:startDate>"
        + "<xbrli:endDate>2026-01-02</xbrli:endDate></xbrli:period></xbrli:context>";

    private static string Fact(string name, string context, string value) =>
        $"<ix:nonNumeric name=\"dei:{name}\" contextRef=\"{context}\">{value}</ix:nonNumeric>";
}

using System.Text;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.TestSupport;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Pins whose figures a filing with several registrants states, on recorded filings
/// (TestAssets/Sec/CombinedCovers) and on the covers that settle nothing.
/// </summary>
public class RegistrantOwnershipTests
{
    private const string CmsEnergy = "811156";
    private const string ConsumersEnergy = "0000201533";
    private const string ConsumersMember = "cms:ConsumersEnergyCompanyMember";
    private static readonly DateOnly CmsReportDate = new(2026, 9, 30);

    [Fact]
    public void Resolve_RecordedParentFiling_NamesTheFilerAndTheSubsidiarysMember()
    {
        var registrants = Parse("cms-10q-2026-09-30.htm.gz").Registrants;

        RegistrantOwnership
            .Resolve(registrants, [CmsEnergy], "001-09513", true)
            .Should()
            .Be(new RegistrantClaim(FilingRegistrantRole.Filer, null, true));
        RegistrantOwnership
            .Resolve(registrants, [ConsumersEnergy], "001-05611", true)
            .Should()
            .Be(new RegistrantClaim(FilingRegistrantRole.CoRegistrant, ConsumersMember, true));
    }

    [Fact]
    public void Resolve_MemberStatingTheParentsCik_IsNamedByItsFileNumber()
    {
        // Sotherly's covers repeat the REIT's CIK under the partnership's member; its file number is its own.
        var registrants = Parse("sotherly-10k-2025.htm.gz").Registrants;

        RegistrantOwnership
            .Resolve(registrants, ["1313536"], "001-36091", true)
            .Should()
            .Be(
                new RegistrantClaim(
                    FilingRegistrantRole.CoRegistrant,
                    "soho:SotherlyHotelsLpMember",
                    true
                )
            );
    }

    [Fact]
    public void OwnFigures_RecordedParentFiling_AreTheSubsidiarysBalanceSheetAndNothingOfTheParents()
    {
        var facts = Parse("cms-10q-2026-09-30.htm.gz").Facts;

        var own = RegistrantOwnership.OwnFigures(facts, ConsumersMember, ConsumersEnergy);

        // The filing's untagged total is the parent's: $41,683 million.
        Undimensioned(own, "Assets").Should().Equal(39_204_000_000m);
        own.Where(fact => fact.Tag == "Assets" && fact.Dimensions.Count == 0)
            .Should()
            .OnlyContain(fact => fact.FilerCik != null && fact.FilerCik.TrimStart('0') == "811156");
        Undimensioned(own, "LiabilitiesAndStockholdersEquity").Should().Equal(39_204_000_000m);
        own.SelectMany(fact => fact.Dimensions)
            .Should()
            .NotContain(dimension => dimension.Axis == "dei:LegalEntityAxis");
        own.Should().Contain(fact => fact.Dimensions.Count > 0);
        own.Where(fact => fact.Dimensions.Count == 0)
            .Should()
            .OnlyContain(fact => fact.ConsolidatedCik == ConsumersEnergy);
        RegistrantOwnership.StatesBalanceSheet(own, CmsReportDate).Should().BeTrue();
    }

    // Taking the member off changes whose the figure is and nothing the filing says of it, the currency its page
    // prints included. A page in cents, tagged in dirhams beside euro money, fills that evidence.
    [Fact]
    public void OwnFigures_FigureWithPrintedUnitEvidence_KeepsEverythingButItsMember()
    {
        const string member = "own:SubsidiaryMember";
        var envelope = new EsefPerShareReport()
            .Money("Revenue", 2024, "6")
            .PerShare(EsefPerShareReport.BasicEps, 2025, "40")
            .Build("549300JUGBT2EH17X827", "EUR", "AED")
            .Replace(
                "<html ",
                "<html xmlns:own=\"https://own.example\" "
                    + "xmlns:dei=\"http://xbrl.sec.gov/dei/2025\" xmlns:xbrldi=\"http://xbrl.org/2006/xbrldi\" "
            )
            .Replace("40</ix:nonFraction>", "40</ix:nonFraction> cents per share");
        var context = envelope.IndexOf("<xbrli:context id=\"y2025\">", StringComparison.Ordinal);
        envelope =
            envelope[..context]
            + envelope[context..]
                .Replace(
                    "</xbrli:entity>",
                    "<xbrli:segment><xbrldi:explicitMember dimension=\"dei:LegalEntityAxis\">"
                        + $"{member}</xbrldi:explicitMember></xbrli:segment></xbrli:entity>"
                );
        var filed = EsefInlineXbrlParser
            .Parse(envelope)
            .Single(fact => fact.Tag == EsefPerShareReport.BasicEps);
        filed.PrintedCurrencies.Should().Contain("EUR");
        filed.PrintsMinorUnit.Should().BeTrue();

        var own = RegistrantOwnership
            .OwnFigures([filed], member, ConsumersEnergy)
            .Should()
            .ContainSingle()
            .Which;

        own.PrintedCurrencies.Should().Equal(filed.PrintedCurrencies);
        own.PrintsMinorUnit.Should().BeTrue();
        own.Dimensions.Should().BeEmpty();
        own.ConsolidatedCik.Should().Be(ConsumersEnergy);
        own.Should()
            .BeEquivalentTo(
                filed,
                options =>
                    options
                        .Excluding(fact => fact.Dimensions)
                        .Excluding(fact => fact.ConsolidatedCik)
            );
    }

    [Fact]
    public void StatesBalanceSheet_MissingEitherTotalAtTheReportDate_IsFalse()
    {
        var own = RegistrantOwnership.OwnFigures(
            Parse("cms-10q-2026-09-30.htm.gz").Facts,
            ConsumersMember,
            ConsumersEnergy
        );

        RegistrantOwnership.StatesBalanceSheet(own, CmsReportDate.AddDays(1)).Should().BeFalse();
        RegistrantOwnership
            .StatesBalanceSheet(own.Where(fact => fact.Tag != "Assets").ToList(), CmsReportDate)
            .Should()
            .BeFalse();
        RegistrantOwnership.StatesBalanceSheet([], CmsReportDate).Should().BeFalse();
    }

    [Theory]
    // The cover ties the issuer to no member, but another issuer stores the filing: it owns nothing there.
    [InlineData("99", null, true, FilingRegistrantRole.CoRegistrant, null)]
    // A filing nobody else stores is left to the rules that already read it.
    [InlineData("99", null, false, FilingRegistrantRole.Unresolved, null)]
    // Padding differs between EDGAR and the cover; the registration does not.
    [InlineData("99", "001-03672", true, FilingRegistrantRole.CoRegistrant, "x:ByNumberMember")]
    // Two members answering to one identifier name neither.
    [InlineData("99", "001-00007", true, FilingRegistrantRole.CoRegistrant, null)]
    [InlineData("20", null, true, FilingRegistrantRole.CoRegistrant, "x:ByCikMember")]
    [InlineData("30", null, true, FilingRegistrantRole.CoRegistrant, null)]
    // The member states another company's CIK, so a file number typed beside it proves nothing.
    [InlineData("99", "001-00020", true, FilingRegistrantRole.CoRegistrant, null)]
    [InlineData("99", "001-00021", true, FilingRegistrantRole.CoRegistrant, null)]
    [InlineData("99", "001-00021", false, FilingRegistrantRole.CoRegistrant, null)]
    public void Resolve_IssuerOtherThanTheFiler_GetsAMemberOnlyWhenOneIsItsOwn(
        string cik,
        string fileNumber,
        bool shared,
        FilingRegistrantRole role,
        string member
    )
    {
        var registrants = new FilingRegistrants
        {
            FilerCik = "10",
            Members =
            [
                Member("x:ByCikMember", ["20"], ["001-00020"]),
                Member("x:ConflictingCikMember", ["21"], ["001-00021"]),
                Member("x:NoCikMember", [], ["1-21"]),
                Member("x:ByNumberMember", ["10"], ["1-3672"]),
                Member("x:TwinAMember", ["30"], ["1-7"]),
                Member("x:TwinBMember", ["30"], []),
                Member("x:SameNumberAMember", [], ["1-7"]),
                Member("x:SameNumberBMember", [], ["1-7"]),
            ],
        };

        RegistrantOwnership
            .Resolve(registrants, [cik], fileNumber, shared)
            .Should()
            .Be(new RegistrantClaim(role, member, shared));
    }

    [Fact]
    public void Resolve_UnreadableFiler_ClaimsNothingForAnyone()
    {
        RegistrantOwnership
            .Resolve(new FilingRegistrants(), ["10"], "001-00001", true)
            .Role.Should()
            .Be(FilingRegistrantRole.Unresolved);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ParseRegistrants_ConflictingContextId_CannotClaimCoverOrNumericFacts(bool inline)
    {
        const string ci = "http://www.sec.gov/CIK";
        const string dei = "http://xbrl.sec.gov/dei/2026";
        const string dates = "<period><instant>2026-06-30</instant></period>";
        string Context(string id, string member = null) =>
            $"<context id=\"{id}\"><entity><identifier scheme=\"{ci}\">10</identifier>"
            + (
                member == null
                    ? ""
                    : $"<segment><xbrldi:explicitMember dimension=\"dei:LegalEntityAxis\">x:{member}</xbrldi:explicitMember></segment>"
            )
            + $"</entity>{dates}</context>";
        var contexts =
            Context("parent")
            + Context("duplicate", "First")
            + Context("duplicate", "Last")
            + Context("clean", "Last");
        var cover =
            "<dei:EntityCentralIndexKey contextRef=\"parent\">10</dei:EntityCentralIndexKey>"
            + "<dei:EntityCentralIndexKey contextRef=\"duplicate\">20</dei:EntityCentralIndexKey>"
            + "<dei:EntityFileNumber contextRef=\"duplicate\">001-00020</dei:EntityFileNumber>";
        var standalone =
            $"<xbrl xmlns=\"http://www.xbrl.org/2003/instance\" xmlns:xbrldi=\"http://xbrl.org/2006/xbrldi\" xmlns:dei=\"{dei}\" xmlns:gaap=\"urn:gaap\">"
            + contexts
            + "<unit id=\"u\"><measure>iso4217:USD</measure></unit>"
            + cover
            + "<gaap:Assets contextRef=\"duplicate\" unitRef=\"u\">500</gaap:Assets>"
            + "<gaap:Assets contextRef=\"clean\" unitRef=\"u\">100</gaap:Assets></xbrl>";
        var html =
            $"<html xmlns:xbrli=\"http://www.xbrl.org/2003/instance\" xmlns:xbrldi=\"http://xbrl.org/2006/xbrldi\" xmlns:dei=\"{dei}\"><body>"
            + contexts
                .Replace("<", "<xbrli:")
                .Replace("<xbrli:/", "</xbrli:")
                .Replace("xbrli:xbrldi:", "xbrldi:")
            + "<xbrli:unit id=\"u\"><xbrli:measure>iso4217:USD</xbrli:measure></xbrli:unit>"
            + "<ix:nonNumeric name=\"dei:EntityCentralIndexKey\" contextRef=\"parent\">10</ix:nonNumeric>"
            + "<ix:nonNumeric name=\"dei:EntityCentralIndexKey\" contextRef=\"duplicate\">20</ix:nonNumeric>"
            + "<ix:nonNumeric name=\"dei:EntityFileNumber\" contextRef=\"duplicate\">001-00020</ix:nonNumeric>"
            + "<ix:nonFraction name=\"gaap:Assets\" contextRef=\"duplicate\" unitRef=\"u\">500</ix:nonFraction>"
            + "<ix:nonFraction name=\"gaap:Assets\" contextRef=\"clean\" unitRef=\"u\">100</ix:nonFraction></body></html>";
        var standaloneParser = new StandaloneXbrlParser();
        var inlineResult = inline ? new InlineXbrlParser().ParseEnvelope(html) : null;
        var registrants =
            inlineResult?.Registrants ?? standaloneParser.ParseRegistrants(standalone);
        var facts = inlineResult?.Facts ?? standaloneParser.Parse(standalone);

        registrants.FilerCik.Should().Be("10");
        RegistrantOwnership
            .Resolve(registrants, ["20"], "001-00020", true)
            .Member.Should()
            .BeNull();
        RegistrantOwnership
            .OwnFigures(facts, "x:Last", "20")
            .Select(fact => fact.Value)
            .Should()
            .Equal(100m);
    }

    [Theory]
    [InlineData("001-32379", "soho:SotherlyHotelsLpMember")]
    [InlineData("1-36091", null)]
    public void ParseRegistrants_StandaloneInstance_ReservesTheFilersFileNumber(
        string filerNumber,
        string expectedMember
    )
    {
        // Shape of Sotherly's standalone 10-K for 2019 (0001564590-20-011160).
        const string Cik = "<identifier scheme=\"http://www.sec.gov/CIK\">0001301236</identifier>";
        const string Period =
            "<period><startDate>2019-01-01</startDate><endDate>2019-12-31</endDate></period>";
        var instance =
            "<xbrl xmlns=\"http://www.xbrl.org/2003/instance\" xmlns:xbrldi=\"http://xbrl.org/2006/xbrldi\" "
            + "xmlns:dei=\"http://xbrl.sec.gov/dei/2019-01-31\">"
            + $"<context id=\"d\"><entity>{Cik}</entity>{Period}</context>"
            + $"<context id=\"lp\"><entity>{Cik}<segment><xbrldi:explicitMember dimension=\"dei:LegalEntityAxis\">"
            + $"soho:SotherlyHotelsLpMember</xbrldi:explicitMember></segment></entity>{Period}</context>"
            + "<dei:EntityCentralIndexKey contextRef=\"d\">0001301236</dei:EntityCentralIndexKey>"
            + "<dei:EntityCentralIndexKey contextRef=\"lp\">0001301236</dei:EntityCentralIndexKey>"
            + $"<dei:EntityFileNumber contextRef=\"d\">{filerNumber}</dei:EntityFileNumber>"
            + "<dei:EntityFileNumber contextRef=\"lp\">001-36091</dei:EntityFileNumber>"
            + "</xbrl>";

        var registrants = new StandaloneXbrlParser().ParseRegistrants(instance);

        registrants.FilerCik.Should().Be("1301236");
        RegistrantOwnership
            .Resolve(registrants, ["1313536"], "001-36091", true)
            .Member.Should()
            .Be(expectedMember);
    }

    private static IEnumerable<decimal> Undimensioned(
        IEnumerable<ParsedXbrlFact> facts,
        string tag
    ) =>
        facts
            .Where(fact =>
                fact.Tag == tag && fact.Dimensions.Count == 0 && fact.PeriodEnd == CmsReportDate
            )
            .Select(fact => fact.Value)
            .Distinct();

    private static FilingRegistrantMember Member(
        string member,
        List<string> ciks,
        List<string> fileNumbers
    ) =>
        new()
        {
            Member = member,
            Ciks = ciks,
            FileNumbers = fileNumbers,
        };

    private static InlineXbrlParseResult Parse(string fixture) =>
        new InlineXbrlParser().ParseEnvelope(
            Encoding.UTF8.GetString(
                GzipCompressor.Decompress(
                    File.ReadAllBytes(Path.Combine("TestAssets", "Sec", "CombinedCovers", fixture))
                )
            )
        );
}

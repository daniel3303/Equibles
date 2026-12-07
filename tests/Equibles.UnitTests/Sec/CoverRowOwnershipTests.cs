using System.Text;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.TestSupport;
using FluentAssertions;
using Xunit;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Pins which copy of a recorded combined filing (TestAssets/Sec/CombinedCovers) keeps each 12(b)
/// row. The directory holders are SEC ticker directory spans as production recorded them on
/// 2026-12-07; every copy of one filing must settle the same single owner per row, or none.
/// </summary>
public class CoverRowOwnershipTests
{
    private static readonly Dictionary<string, string[]> NoDirectory = [];

    [Fact]
    public void IsIssuersRow_PartnershipFiledEightK_GivesThePreferredsToNoCopy()
    {
        // The partnership is this 8-K's filer CIK, yet the preferreds are the REIT's; an 8-K carries
        // no statements to say whose they are, and SEC's directory lists neither registrant.
        var cover = Parse("sotherly-8k-2026-02-27.htm.gz");

        Kept(cover, "1313536", carriesFinancialStatements: false, NoDirectory).Should().BeEmpty();
        Kept(cover, "1301236", carriesFinancialStatements: false, NoDirectory).Should().BeEmpty();
    }

    [Fact]
    public void IsIssuersRow_ReitFiledTenK_GivesThePreferredsToTheReitOnly()
    {
        var cover = Parse("sotherly-10k-2025.htm.gz");

        Kept(cover, "1301236", carriesFinancialStatements: true, NoDirectory)
            .Should()
            .Equal("SOHOB", "SOHON", "SOHOO");
        Kept(cover, "1313536", carriesFinancialStatements: true, NoDirectory).Should().BeEmpty();
    }

    [Fact]
    public void IsIssuersRow_UtilityFiledEightK_GivesTheParentsSymbolsToTheParent()
    {
        var cover = Parse("sempra-8k-2026-08-21.htm.gz");
        var directory = new Dictionary<string, string[]>
        {
            ["SRE"] = ["1032208"],
            ["SREA"] = ["1032208"],
        };

        Kept(cover, "1032208", carriesFinancialStatements: false, directory)
            .Should()
            .Equal("SRE", "SREA");
        Kept(cover, "92108", carriesFinancialStatements: false, directory).Should().BeEmpty();
    }

    [Fact]
    public void IsIssuersRow_FundingLlcFiledEightK_SplitsTheRowsByTheDirectory()
    {
        var cover = Parse("pge-8k-2022-05-06.htm.gz");
        var directory = new Dictionary<string, string[]> { ["PCG"] = ["1004980"] };
        foreach (
            var preferred in new[]
            {
                "PCGPA",
                "PCGPB",
                "PCGPC",
                "PCGPD",
                "PCGPE",
                "PCGPG",
                "PCGPH",
                "PCGPI",
            }
        )
            directory[preferred] = ["75488"];

        Kept(cover, "1004980", carriesFinancialStatements: false, directory).Should().Equal("PCG");
        Kept(cover, "75488", carriesFinancialStatements: false, directory)
            .Should()
            .Equal("PCGPA", "PCGPB", "PCGPC", "PCGPD", "PCGPE", "PCGPG", "PCGPH", "PCGPI");
        Kept(cover, "1918072", carriesFinancialStatements: false, directory).Should().BeEmpty();
    }

    [Fact]
    public void IsIssuersRow_SubsidiaryMembersWithCiks_GiveEachSubsidiaryOnlyItsOwnRows()
    {
        var cover = Parse("entergy-8k-2026-11-02.htm.gz");
        var directory = new Dictionary<string, string[]> { ["ETR"] = ["65984"] };

        Kept(cover, "65984", false, directory).Should().Equal("ETR");
        Kept(cover, "7323", false, directory).Should().Equal("EAI");
        Kept(cover, "1348952", false, directory).Should().Equal("ELC");
        Kept(cover, "66901", false, directory).Should().Equal("EMP");
        Kept(cover, "71508", false, directory).Should().Equal("ENJ", "ENO");
        Kept(cover, "1427437", false, directory).Should().Equal("ETIPR");
    }

    [Fact]
    public void IsIssuersRow_FundMembersWithoutCiks_FollowTheDirectoryOrGoToNoOne()
    {
        var cover = Parse("invesco-db-8k-2026-10-21.htm.gz");
        var directory = new Dictionary<string, string[]>
        {
            ["DBA"] = ["1383082"],
            ["DBB"] = ["1383084"],
            ["DBE"] = ["1383062"],
            ["DBO"] = ["1383058"],
            ["DBP"] = ["1383057"],
        };

        Kept(cover, "1383082", false, directory).Should().Equal("DBA");
        Kept(cover, "1383058", false, directory).Should().Equal("DBO");
        Kept(cover, "1383082", false, NoDirectory).Should().BeEmpty();
    }

    [Fact]
    public void IsIssuersRow_SymbolTheDirectoryNowGivesAnotherCompany_IsNoEvidence()
    {
        // CTY and CTAA now trade for unrelated registrants; that says nothing about this 2020 cover.
        var cover = Parse("centurylink-8k-2020-12-14.htm.gz");
        var directory = new Dictionary<string, string[]>
        {
            ["LUMN"] = ["18926"],
            ["CTY"] = ["2143850"],
            ["CTAA"] = ["2094073"],
        };

        Kept(cover, "18926", false, directory).Should().Equal("LUMN");
        Kept(cover, "68622", false, directory).Should().BeEmpty();
    }

    [Fact]
    public void IsIssuersRow_PeriodicReportListingTheSubsidiarysPreferred_FollowsTheDirectory()
    {
        // The parent's 10-Q tags the subsidiary's preferred without a member; the directory outranks
        // the filer CIK, and a symbol it does not list stays with the filer.
        var cover = Parse("cms-10q-2026-09-30.htm.gz");
        var directory = new Dictionary<string, string[]>
        {
            ["CMS"] = ["811156"],
            ["CMSA"] = ["811156"],
            ["CMSC"] = ["811156"],
            ["CMSD"] = ["811156"],
            ["CMSPB"] = ["201533"],
        };

        Kept(cover, "811156", true, directory)
            .Should()
            .Equal("CMS", "CMSA", "CMSC", "CMSD", "CMSPRC");
        Kept(cover, "201533", true, directory).Should().Equal("CMSPB");
    }

    [Fact]
    public void IsIssuersRow_DirectoryNamingTwoOfTheCoversRegistrants_IsNoEvidence()
    {
        var listing = new ParsedSecurityListing
        {
            Title = "Preferred Stock",
            TradingSymbol = "PRF",
            FilerCik = "0000000001",
        };
        var issuer = EquityIssuerSeed.Create(Ticker: "PRF", Cik: "0000000001");

        var cover = new CoverRegistrantSet { Ciks = ["1", "2"] };

        CoverRowOwnership
            .IsIssuersRow(listing, issuer, cover, ["1", "2"], carriesFinancialStatements: false)
            .Should()
            .BeFalse();
        CoverRowOwnership
            .IsIssuersRow(listing, issuer, cover, ["1", "2"], carriesFinancialStatements: true)
            .Should()
            .BeTrue();
    }

    // A 10-Q filed by CIK 1 names a co-registrant by file number 001-00002 only and lists a
    // member-less row; the directory lists that row's symbol under one holder. The cases cover a
    // file number another issuer's own covers state (CIK 2) and one no issuer states.
    [Theory]
    // The holder is the file number's CIK: the co-registrant keeps the row, the filer steps aside.
    [InlineData("2", "0000000002", "0000000002")]
    // An unrelated company reuses the symbol: the filer keeps its row through the fallback.
    [InlineData("2", "0000000009", "0000000001")]
    // The file number names no known CIK: any holder may be the co-registrant, so the filer steps
    // aside and the holder's copy alone keeps the row.
    [InlineData(null, "0000000002", "0000000002")]
    [InlineData(null, "0000000009", "0000000009")]
    public void IsIssuersRow_CoRegistrantNamedByFileNumberOnly_FollowsTheFileNumbersCik(
        string fileNumberCik,
        string holder,
        string owner
    )
    {
        var listing = new ParsedSecurityListing
        {
            Title = "Series A Preferred Units",
            TradingSymbol = "SUBP",
            FilerCik = "0000000001",
        };
        var parsed = new CoverRegistrantSet { Ciks = ["1"], FileNumbersWithoutCik = ["001-00002"] };
        var ciksByFileNumber = new Dictionary<string, IReadOnlyCollection<string>>();
        if (fileNumberCik != null)
            ciksByFileNumber["001-00002"] = [fileNumberCik];
        var cover = CoverRowOwnership.WithFileNumberCiks(parsed, ciksByFileNumber);

        var keptBy = new[] { "0000000001", "0000000002", "0000000009" }
            .Where(cik =>
                CoverRowOwnership.IsIssuersRow(
                    listing,
                    EquityIssuerSeed.Create(Ticker: $"T{cik}", Cik: cik),
                    cover,
                    [holder],
                    carriesFinancialStatements: true
                )
            )
            .ToList();

        keptBy.Should().Equal(owner);
    }

    [Fact]
    public void WithFileNumberCiks_MapsOnlyTheFileNumbersAnIssuerStates()
    {
        var parsed = new CoverRegistrantSet
        {
            Ciks = ["1"],
            FileNumbersWithoutCik = ["001-00002", "001-00003"],
        };

        var cover = CoverRowOwnership.WithFileNumberCiks(
            parsed,
            new Dictionary<string, IReadOnlyCollection<string>>
            {
                ["001-00002"] = ["0000000002", "0000000012"],
            }
        );

        cover.Ciks.Should().Equal("1", "2", "12");
        cover.FileNumbersWithoutCik.Should().Equal("001-00003");
    }

    // One company is never two of a cover's registrants, so a number that resolves to a CIK the cover
    // already states was misstated and stays unresolved.
    [Fact]
    public void WithFileNumberCiks_NumberResolvingToAStatedCik_StaysUnresolved()
    {
        var parsed = new CoverRegistrantSet
        {
            Ciks = ["1", "3"],
            FileNumbersWithoutCik = ["001-00002"],
        };

        var cover = CoverRowOwnership.WithFileNumberCiks(
            parsed,
            new Dictionary<string, IReadOnlyCollection<string>> { ["001-00002"] = ["0000000003"] }
        );

        cover.Ciks.Should().Equal("1", "3");
        cover.FileNumbersWithoutCik.Should().Equal("001-00002");
    }

    // Two numbers on one cover resolving to the same CIK cannot both be that company's, so neither
    // resolves; a third number resolving elsewhere still does.
    [Fact]
    public void WithFileNumberCiks_TwoNumbersResolvingToOneCik_BothStayUnresolved()
    {
        var parsed = new CoverRegistrantSet
        {
            Ciks = ["1"],
            FileNumbersWithoutCik = ["001-00002", "001-00003", "001-00004"],
        };

        var cover = CoverRowOwnership.WithFileNumberCiks(
            parsed,
            new Dictionary<string, IReadOnlyCollection<string>>
            {
                ["001-00002"] = ["0000000002"],
                ["001-00003"] = ["0000000002"],
                ["001-00004"] = ["0000000004"],
            }
        );

        cover.Ciks.Should().Equal("1", "4");
        cover.FileNumbersWithoutCik.Should().Equal("001-00002", "001-00003");
    }

    private static List<string> Kept(
        InlineXbrlParseResult cover,
        string cik,
        bool carriesFinancialStatements,
        Dictionary<string, string[]> directory
    )
    {
        var issuer = EquityIssuerSeed.Create(Ticker: $"T{cik}", Cik: cik);
        return cover
            .CoverListings.Where(listing =>
                XbrlFactExtractionService.NormalizeTradingSymbol(listing.TradingSymbol) != null
                && CoverRowOwnership.IsIssuersRow(
                    listing,
                    issuer,
                    cover.CoverRegistrants,
                    directory.GetValueOrDefault(
                        XbrlFactExtractionService.NormalizeTradingSymbol(listing.TradingSymbol)
                    ) ?? [],
                    carriesFinancialStatements
                )
            )
            .Select(listing =>
                XbrlFactExtractionService.NormalizeTradingSymbol(listing.TradingSymbol)
            )
            .Distinct()
            .OrderBy(symbol => symbol, StringComparer.Ordinal)
            .ToList();
    }

    private static InlineXbrlParseResult Parse(string fixture) =>
        new InlineXbrlParser().ParseEnvelope(
            Encoding.UTF8.GetString(
                GzipCompressor.Decompress(
                    File.ReadAllBytes(Path.Combine("TestAssets", "Sec", "CombinedCovers", fixture))
                )
            )
        );
}

using System.Xml.Linq;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Helpers;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Mcp.Tools;
using Equibles.Sec.Repositories;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// Pins the market-wide crowdfunding and Form D tools against ParadeDB, over notices parsed from the
/// recorded EDGAR submissions: the latest-notice-per-file-number rule and the ILIKE filters only
/// translate on the real provider.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class ExemptOfferingSearchToolsTests : ParadeDbMcpTestBase
{
    public ExemptOfferingSearchToolsTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private CrowdfundingTools Crowdfunding() =>
        new(
            new CrowdfundingOfferingRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            ErrorManager,
            NullLogger<CrowdfundingTools>()
        );

    private FormDTools FormD() =>
        new(
            new FormDFilingRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            ErrorManager,
            NullLogger<FormDTools>()
        );

    private async Task SeedCrowdfunding(Guid? eliazIssuerId = null)
    {
        foreach (
            var (fixture, form) in new[]
            {
                ("c-eliaz-0001872856-26-000220", "C"),
                ("cu-eliaz-0001872856-26-000237", "C-U"),
                ("ca-eliaz-0001872856-26-000381", "C/A"),
                ("c-violet-marlowe-0002165143-26-000001", "C"),
                ("c-my-trail-0001670254-16-000043", "C"),
            }
        )
        {
            var notice = ParseNotice(fixture, form);
            if (notice.FilerCik == "0002042609")
                notice.EquityIssuerId = eliazIssuerId;
            await OfferingNoticeChain.Stage(
                new CrowdfundingOfferingRepository(DbContext),
                notice,
                CancellationToken.None
            );
            DbContext.Add(notice);
            await DbContext.SaveChangesAsync();
        }
    }

    private async Task StoreCrowdfunding(params (string Fixture, string Form)[] notices)
    {
        foreach (var (fixture, form) in notices)
        {
            var notice = ParseNotice(fixture, form);
            await OfferingNoticeChain.Stage(
                new CrowdfundingOfferingRepository(DbContext),
                notice,
                CancellationToken.None
            );
            DbContext.Add(notice);
            await DbContext.SaveChangesAsync();
        }
    }

    // Stores each notice the way the writers do, so the offering's latest flag moves with it.
    private async Task StoreFormD(params FormDFiling[] notices)
    {
        foreach (var notice in notices)
        {
            await OfferingNoticeChain.Stage(
                new FormDFilingRepository(DbContext),
                notice,
                CancellationToken.None
            );
            DbContext.Add(notice);
            await DbContext.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task SearchCrowdfundingOfferings_ServesOneRowPerOfferingFromItsNewestTerms()
    {
        await SeedCrowdfunding();

        var all = await Crowdfunding().SearchCrowdfundingOfferings();
        var eliaz = await Crowdfunding().SearchCrowdfundingOfferings(query: "eliaz therapeutics");

        all.Should().Contain("(3 matches)");
        // The C/A of 4 December supersedes the June C; the C-U carries no terms of its own.
        eliaz
            .Should()
            .Contain("| 2026-12-04 | C/A | Eliaz Therapeutics Inc. | 2042609 | 020-37169 |");
        eliaz.Should().Contain("(1 match)");
        eliaz.Should().NotContain("2026-06-10");
    }

    [Theory]
    // The backfill reads newest first, so the withdrawal can arrive before the terms it ends.
    [InlineData(true)]
    [InlineData(false)]
    public async Task SearchCrowdfundingOfferings_WithdrawnOffering_ShowsItsWithdrawalBesideTheDeadline(
        bool withdrawalFirst
    )
    {
        (string Fixture, string Form)[] notices =
        [
            ("ca-stoke-factory-0002134309-26-000006", "C/A"),
            ("cw-stoke-factory-0002134309-26-000007", "C-W"),
        ];
        await StoreCrowdfunding(withdrawalFirst ? [notices[1], notices[0]] : notices);

        var search = await Crowdfunding().SearchCrowdfundingOfferings(query: "stoke factory");
        var history = await Crowdfunding().GetCrowdfundingOfferings(fileNumber: "020-37105");

        search.Should().Contain("| 2026-08-19 | C/A | Stoke Factory, Inc. | 2134309 | 020-37105 |");
        search.Should().Contain("| 2026-11-17 (withdrawn 2026-11-30) |").And.Contain("(1 match)");
        history.Should().Contain("| 2026-11-30 | C-W | 020-37105 |");
        history.Should().Contain("| 2026-11-17 (withdrawn 2026-11-30) |");
    }

    [Fact]
    public async Task SearchCrowdfundingOfferings_FiltersByPortalSecurityStateAndAmount()
    {
        await SeedCrowdfunding();
        var tools = Crowdfunding();

        (await tools.SearchCrowdfundingOfferings(fundingPortal: "wefunder"))
            .Should()
            .Contain("My Trail Company, PBC")
            .And.Contain("(1 match)");
        (await tools.SearchCrowdfundingOfferings(fundingPortal: "1751525"))
            .Should()
            .Contain("Violet & Marlowe LLC")
            .And.Contain("(1 match)");
        (await tools.SearchCrowdfundingOfferings(securityType: "preferred stock"))
            .Should()
            .Contain("My Trail Company, PBC");
        (await tools.SearchCrowdfundingOfferings(state: "ny"))
            .Should()
            .Contain("Violet & Marlowe LLC")
            .And.Contain("(1 match)");
        (await tools.SearchCrowdfundingOfferings(minTargetAmount: 50000, maxTargetAmount: 60000))
            .Should()
            .Contain("My Trail Company, PBC")
            .And.Contain("(1 match)");
        (await tools.SearchCrowdfundingOfferings(query: "2165143"))
            .Should()
            .Contain("Violet & Marlowe LLC");
        (await tools.SearchCrowdfundingOfferings(fromDate: "2026-12-05"))
            .Should()
            .Be("No crowdfunding offerings match these filters.");
    }

    [Fact]
    public async Task GetCrowdfundingOfferings_ListsEveryNoticeOfAFilerAnOfferingOrAHeldIssuer()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "EZTX",
            Name: "Eliaz Therapeutics",
            Cik: "0002042609"
        );
        DbContext.Set<EquityIssuer>().Add(issuer);
        await DbContext.SaveChangesAsync();
        await SeedCrowdfunding(issuer.Id);
        var tools = Crowdfunding();

        var byCik = await tools.GetCrowdfundingOfferings(cik: "2042609");
        var byFileNumber = await tools.GetCrowdfundingOfferings(fileNumber: "020-37169");
        var byTicker = await tools.GetCrowdfundingOfferings(ticker: "EZTX");

        foreach (var output in new[] { byCik, byFileNumber, byTicker })
        {
            output.Should().Contain("| 2026-12-04 | C/A | 020-37169 |");
            output.Should().Contain("| 2026-07-07 | C-U | 020-37169 |");
            output.Should().Contain("| 2026-06-10 | C | 020-37169 |");
            output.Should().Contain("The Offering successfully reached its Target Offering Amount");
        }
        byCik.Should().Contain("| $332,235 | -$1,745,041 |");
        (await tools.GetCrowdfundingOfferings(cik: "2042609", ticker: "EZTX"))
            .Should()
            .Be("Pass exactly one of cik, ticker or fileNumber.");
    }

    [Fact]
    public async Task SearchFormDOfferings_ServesTheLatestNoticeOfEachOfferingAcrossFilers()
    {
        var berkshire = ParseFormD("d-berkshire-lending-0002166715-26-000001.txt", "D");
        var ecp = ParseFormD("da-ecp-liquid-fund-0001161148-26-000001.txt", "D/A");
        // An earlier notice of ECP's offering, superseded by the recorded D/A.
        var ecpOriginal = ParseFormD("da-ecp-liquid-fund-0001161148-26-000001.txt", "D/A");
        ecpOriginal.Id = Guid.NewGuid();
        ecpOriginal.AccessionNumber = "0001161148-25-000001";
        ecpOriginal.FilingDate = new DateOnly(2025, 12, 4);
        ecpOriginal.RelatedPersons = [];
        await StoreFormD(berkshire, ecp, ecpOriginal);
        var tools = FormD();

        var all = await tools.SearchFormDOfferings();
        var byName = await tools.SearchFormDOfferings(query: "berkshire lending");
        var byCik = await tools.SearchFormDOfferings(query: "0001161148");
        var byIndustry = await tools.SearchFormDOfferings(industryGroup: "pooled investment fund");

        all.Should().Contain("(2 matches)").And.NotContain("0001161148-25-000001");
        byName
            .Should()
            .Contain(
                "| 2026-12-04 | D | Berkshire Lending Fund IV, L.P. | 2166715 | 021-606990 | Pooled Investment Fund |"
            )
            .And.Contain("| Indefinite | $0 | Indefinite |");
        byCik.Should().Contain("ECP Liquid Fund 1 LLC").And.Contain("(1 match)");
        byIndustry.Should().Contain("(2 matches)");
    }

    private static CrowdfundingOffering ParseNotice(string fixture, string form)
    {
        var directory = Path.Combine("TestAssets", "Sec", "Crowdfunding");
        var root = XDocument
            .Parse(
                EdgarXmlSubmissionParser.SanitizeXml(
                    File.ReadAllText(Path.Combine(directory, fixture + ".xml"))
                )
            )
            .Root;
        var header = SecSubmissionFilers.Parse(
            File.ReadAllText(Path.Combine(directory, fixture + ".hdr.sgml"))
        );
        return CrowdfundingNoticeParser.Parse(
            root,
            header,
            fixture[^20..],
            "1",
            form,
            new DateOnly(2026, 12, 4)
        );
    }

    private static FormDFiling ParseFormD(string fixture, string form)
    {
        var content = File.ReadAllText(Path.Combine("TestAssets", "Sec", "FormD", fixture));
        var root = XDocument.Parse(EdgarXmlSubmissionParser.SanitizeXml(content)).Root;
        var notice = FormDFilingProcessor.ParseEntity(
            root,
            null,
            new FilingData
            {
                AccessionNumber = fixture[^24..^4],
                FilingDate = new DateOnly(2026, 12, 4),
                Form = form,
            }
        );
        FormDFilingProcessor.ApplyHeader(notice, SecSubmissionFilers.Parse(content));
        return notice;
    }
}

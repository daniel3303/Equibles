using Equibles.CommonStocks.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Mcp.Tools;
using Equibles.Sec.Repositories;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// Pins the market-wide crowdfunding and Form D tools against ParadeDB: their name, portal and
/// industry filters run <c>ILIKE</c>, which has no in-memory translation. Lists serve only the
/// latest notice of each offering, so a restated amount is never counted twice.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class OfferingSearchToolsTests : ParadeDbMcpTestBase
{
    public OfferingSearchToolsTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private CrowdfundingTools Crowdfunding() =>
        new(
            new CrowdfundingOfferingRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            errorManager: null,
            NullLogger<CrowdfundingTools>()
        );

    private FormDTools FormD() =>
        new(
            new FormDFilingRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            errorManager: null,
            NullLogger<FormDTools>()
        );

    private static CrowdfundingOffering Notice(
        string accession,
        DocumentType form,
        DateOnly filed,
        string fileNumber,
        string filerCik,
        string issuer,
        string portal,
        string state,
        decimal? target,
        bool latest
    ) =>
        new()
        {
            AccessionNumber = accession,
            FormType = form,
            FilingDate = filed,
            FileNumber = fileNumber,
            FilerCik = filerCik,
            IssuerName = issuer,
            IntermediaryName = portal,
            IntermediaryCik = portal == null ? null : "1725012",
            StateOrCountry = state,
            SecurityType = "Common Stock",
            Price = 13.5m,
            TargetAmount = target,
            MaximumAmount = target * 5,
            IsLatestNotice = latest,
        };

    private async Task SeedCrowdfunding()
    {
        DbContext
            .Set<CrowdfundingOffering>()
            .AddRange(
                Notice(
                    "0001446275-26-000005",
                    DocumentType.FormC,
                    new DateOnly(2026, 4, 14),
                    "020-36993",
                    "1446275",
                    "LiquidPiston, Inc.",
                    "StartEngine Primary, LLC",
                    "CT",
                    999_985.50m,
                    latest: false
                ),
                Notice(
                    "0001446275-26-000014",
                    DocumentType.FormCu,
                    new DateOnly(2026, 11, 30),
                    "020-36993",
                    "1446275",
                    "LiquidPiston, Inc.",
                    "StartEngine Primary, LLC",
                    "CT",
                    999_985.50m,
                    latest: true
                ),
                Notice(
                    "0001821982-26-000047",
                    DocumentType.FormCa,
                    new DateOnly(2026, 11, 24),
                    "020-37019",
                    "2108670",
                    "Greenville Pro Soccer LLC",
                    "Honeycomb Portal LLC",
                    "SC",
                    50_000m,
                    latest: true
                )
            );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }

    [Fact]
    public async Task SearchCrowdfundingOfferings_ByFundingPortal_ReturnsTheLatestNoticeOnly()
    {
        await SeedCrowdfunding();

        var result = await Crowdfunding().SearchCrowdfundingOfferings(fundingPortal: "startengine");

        result.Should().Contain("0001446275-26-000014");
        result.Should().NotContain("0001446275-26-000005");
        result.Should().NotContain("Greenville");
        result.Should().Contain("$999,985.5");
    }

    [Fact]
    public async Task SearchCrowdfundingOfferings_StateAndTargetRange_Combine()
    {
        await SeedCrowdfunding();

        var result = await Crowdfunding()
            .SearchCrowdfundingOfferings(
                state: "sc",
                minTargetAmount: 10_000,
                maxTargetAmount: 100_000
            );

        result.Should().Contain("Greenville Pro Soccer LLC");
        result.Should().NotContain("LiquidPiston");
    }

    [Fact]
    public async Task SearchCrowdfundingOfferings_DigitsMatchTheFilerCik()
    {
        await SeedCrowdfunding();

        var result = await Crowdfunding().SearchCrowdfundingOfferings(query: "0002108670");

        result.Should().Contain("Greenville Pro Soccer LLC");
        result.Should().NotContain("LiquidPiston");
    }

    [Fact]
    public async Task SearchCrowdfundingOfferings_InvertedTargetRange_IsRejected()
    {
        var result = await Crowdfunding()
            .SearchCrowdfundingOfferings(minTargetAmount: 100, maxTargetAmount: 10);

        result.Should().Be("minTargetAmount must be at most maxTargetAmount.");
    }

    [Fact]
    public async Task GetCrowdfundingOfferings_ByCik_ReturnsEveryNoticeNewestFirst()
    {
        await SeedCrowdfunding();

        var result = await Crowdfunding().GetCrowdfundingOfferings(cik: "1446275");

        result.Should().Contain("filed by CIK 1446275");
        result
            .IndexOf("0001446275-26-000014", StringComparison.Ordinal)
            .Should()
            .BeLessThan(result.IndexOf("0001446275-26-000005", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetCrowdfundingOfferings_WithoutAFiler_ListsTheLatestNoticeOfEachOffering()
    {
        await SeedCrowdfunding();

        var result = await Crowdfunding().GetCrowdfundingOfferings();

        result.Should().Contain("showing 1-2 of 2");
        result.Should().NotContain("0001446275-26-000005");
    }

    [Fact]
    public async Task GetCrowdfundingOfferings_MalformedCik_IsRejected()
    {
        var result = await Crowdfunding().GetCrowdfundingOfferings(cik: "abc");

        result.Should().Be("Unknown cik 'abc'. Accepted: a numeric SEC CIK.");
    }

    private async Task SeedFormD()
    {
        DbContext
            .Set<FormDFiling>()
            .AddRange(
                new FormDFiling
                {
                    AccessionNumber = "0001446275-19-000002",
                    FilingDate = new DateOnly(2019, 3, 22),
                    FilerCik = "1446275",
                    FileNumber = "021-335529",
                    EntityName = "LiquidPiston, Inc.",
                    IndustryGroup = "Other Energy",
                    TotalOfferingAmount = 100_000,
                    IsLatestNotice = false,
                },
                new FormDFiling
                {
                    AccessionNumber = "0001446275-19-000003",
                    FilingDate = new DateOnly(2019, 6, 7),
                    FilerCik = "1446275",
                    FileNumber = "021-335529",
                    EntityName = "LiquidPiston, Inc.",
                    IndustryGroup = "Other Energy",
                    IsAmendment = true,
                    TotalOfferingAmount = 250_000,
                    IsLatestNotice = true,
                },
                new FormDFiling
                {
                    AccessionNumber = "0001161148-26-000001",
                    FilingDate = new DateOnly(2026, 12, 4),
                    FilerCik = "1161148",
                    FileNumber = "021-192113",
                    EntityName = "ECP Liquid Fund 1 LLC",
                    IndustryGroup = "Pooled Investment Fund",
                    IsAmendment = true,
                    IsOfferingAmountIndefinite = true,
                    IsLatestNotice = true,
                }
            );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }

    [Fact]
    public async Task SearchFormDOfferings_ByName_ReturnsTheLatestNoticeOfTheChain()
    {
        await SeedFormD();

        var result = await FormD().SearchFormDOfferings(query: "liquidpiston");

        result.Should().Contain("0001446275-19-000003").And.Contain("$250,000");
        result.Should().NotContain("0001446275-19-000002");
        result.Should().NotContain("ECP Liquid Fund");
    }

    [Fact]
    public async Task SearchFormDOfferings_ByIndustryGroup_RendersIndefiniteAmounts()
    {
        await SeedFormD();

        var result = await FormD().SearchFormDOfferings(industryGroup: "pooled investment fund");

        result.Should().Contain("ECP Liquid Fund 1 LLC").And.Contain("Indefinite");
        result.Should().NotContain("LiquidPiston");
    }

    [Fact]
    public async Task SearchFormDOfferings_ByCik_MatchesFilersWithoutAListing()
    {
        await SeedFormD();

        var result = await FormD().SearchFormDOfferings(query: "1161148");

        result.Should().Contain("ECP Liquid Fund 1 LLC");
        result.Should().NotContain("LiquidPiston");
    }
}

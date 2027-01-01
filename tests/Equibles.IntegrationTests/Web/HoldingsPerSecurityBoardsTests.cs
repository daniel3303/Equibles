using System.Net;
using System.Text.RegularExpressions;
using Equibles.Holdings.Repositories.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp.Contracts;
using Equibles.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Equibles.IntegrationTests.Web;

/// <summary>
/// The market-wide 13F pages and their CSV over recorded books: each fund on its own row with its
/// own holders, linked as a fund, and never under its trust's name.
/// </summary>
[Collection(WebHostCollection.Name)]
public class HoldingsPerSecurityBoardsTests
{
    private readonly WebHostFixture _fixture;

    public HoldingsPerSecurityBoardsTests(WebHostFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task MostHeld_RecordedBooks_ListsEachFundWithItsOwnHoldersAndLink()
    {
        await Seed();

        var html = await Page("/holdings/most-held");

        Cells(html)
            .Select(row => $"{row[1]} {row[3]}")
            .Should()
            .Equal(
                "NVDA 12",
                "GOOGL 10",
                "SPY 9",
                "IVV 9",
                "QQQ 8",
                "VOO 8",
                "VTI 7",
                "IWM 6",
                "CRWD 6",
                "VB 5",
                "IJH 4",
                "BMO 4",
                "AGG 3",
                "BKLC 3",
                "VUG 3",
                "BKIE 2",
                "EFA 2",
                "FNGU 2",
                "BKAG 1",
                "ITOT 1",
                "GDXU 1",
                "DGRO 1"
            );
        html.Should().NotContain("iShares Trust").And.NotContain("Unknown");
        Cells(html).Single(row => row[1] == "ITOT")[2].Should().Be("—", "no series names it");
        // The holdings tab is the whole issuer's, so a fund links to its own page.
        html.Should().Contain("href=\"/stocks/ivv\"").And.NotContain("/stocks/ivv/holdings");
        html.Should().Contain("/stocks/nvda/holdings?date=2026-09-30");
    }

    [Fact]
    public async Task Activity_RecordedBooks_ShowsFundsAndTheirSplitAdjustedMoves()
    {
        await Seed();

        var html = await Page("/holdings/activity");

        var sells = html[
            html.IndexOf("activity-top-sells", StringComparison.Ordinal)..html.IndexOf(
                "activity-new-positions",
                StringComparison.Ordinal
            )
        ];
        Cells(sells)
            .Select(row => row[0])
            .Should()
            .Equal("BKIE", "VTI", "VOO", "BKAG", "VUG", "BKLC", "GDXU", "BULZ", "NVDA");
        html.Should().Contain("VANGUARD 500 INDEX FUND").And.NotContain("Vanguard Index Funds");
    }

    // One trust has many bubbles, each with the entries and exits of its own holders.
    [Fact]
    public async Task HeatMap_RecordedBooks_ScoresEachFundOnItsOwnChurn()
    {
        await Seed();

        var html = await Page("/holdings/conviction-heat-map");

        var scores = Cells(html).ToDictionary(row => row[0], row => row[3]);
        scores
            .Keys.Should()
            .BeEquivalentTo(
                "NVDA",
                "GOOGL",
                "SPY",
                "IVV",
                "QQQ",
                "VOO",
                "VTI",
                "IWM",
                "CRWD",
                "VB",
                "IJH",
                "BMO",
                "AGG",
                "BKLC",
                "VUG"
            );
        scores["IVV"].Should().Be("+22.2%", "two of its nine filers are new and none left");
        scores["VUG"].Should().Be("-33.3%", "one of its three filers' neighbours left");
    }

    [Fact]
    public async Task ActivityCsv_RecordedBooks_ExportsOneRowPerSecurity()
    {
        await Seed();

        var csv = await Page("/holdings/export/activity");

        var rows = csv.Split('\n').Skip(1).Select(line => line.Trim().Split(',')).ToList();
        rows.Where(row => row[0] == "TopBuys")
            .Select(row => row[3])
            .Should()
            .Equal(
                "SPY",
                "IWM",
                "QQQ",
                "IVV",
                "CRWD",
                "BMO",
                "ITOT",
                "FNGU",
                "AGG",
                "VB",
                "IJH",
                "GOOGL"
            );
        rows.Single(row => row[0] == "TopBuys" && row[3] == "IVV")[4]
            .Should()
            .Be("iShares Core S&P 500 ETF");
        rows.Single(row => row[0] == "TopBuys" && row[3] == "ITOT")[4].Should().BeEmpty();
        rows.Count(row => row[0] == "NewPositions").Should().Be(14);
        rows.Count(row => row[0] == "SoldOutPositions").Should().Be(8);
    }

    // The first 13Fs of a new quarter are in and the worker has not ranked it: the pages show the
    // newest ranked quarter, and one asked for the new quarter says that it is not computed yet.
    [Fact]
    public async Task Boards_NewQuarterNotRankedYet_ShowTheNewestRankedQuarter()
    {
        var open = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-20);
        var recorded = new RecordedMostHeldQuarter(open.AddDays(-92), open);
        await Seed(recorded);

        var newest = await Page("/holdings/most-held");
        var combined = await Page("/holdings/most-held?combined=true");
        var csv = await _fixture.Client.GetAsync(
            $"/holdings/export/activity?date={open:yyyy-MM-dd}"
        );

        foreach (var html in new[] { newest, combined })
        {
            html.Should().Contain($"value=\"{recorded.Previous:yyyy-MM-dd}\" selected");
            html.Should()
                .NotContain($"value=\"{open:yyyy-MM-dd}\"")
                .And.NotContain("Current Combined");
            Cells(html).Single(row => row[1] == "IVV")[3].Should().Be("5");
        }
        foreach (var page in new[] { "most-held", "activity", "conviction-heat-map" })
        {
            var named = await Page($"/holdings/{page}?date={open:yyyy-MM-dd}");
            named.Should().Contain("is not computed yet");
            Cells(named).Should().BeEmpty();
        }
        csv.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await csv.Content.ReadAsStringAsync()).Should().Contain("is not computed yet");
    }

    // A host with verified product names leads with them on the pages and in the CSV too.
    [Fact]
    public async Task Label_HostWithProductNames_NamesTheFundFromIt()
    {
        var recorded = new RecordedMostHeldQuarter();
        await Seed(recorded);
        var itot = recorded.Listing("ITOT");
        var names = Substitute.For<IListedProductNameSource>();
        names
            .ResolveExchangeTraded(
                Arg.Any<IReadOnlyCollection<Guid>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new Dictionary<Guid, string> { [itot.Id] = "Total market, by the host" });
        using var scope = _fixture.Services.CreateScope();
        var fund = new RankedSecurity(itot.Security.EquityIssuerId, itot.Id);

        var loader = ActivatorUtilities.CreateInstance<MarketActivityLoader>(
            scope.ServiceProvider,
            names
        );
        var labels = await loader.Label([fund]);

        labels[fund].Name.Should().Be("Total market, by the host");
    }

    private Task Seed() => Seed(new RecordedMostHeldQuarter());

    private Task Seed(RecordedMostHeldQuarter recorded) =>
        _fixture.ResetAndSeedAsync(db =>
        {
            db.AddRange(recorded.Entities);
            return Task.CompletedTask;
        });

    private async Task<string> Page(string path)
    {
        var response = await _fixture.Client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadAsStringAsync();
    }

    private static List<List<string>> Cells(string html) =>
        Regex
            .Matches(html, "<tr>.*?</tr>", RegexOptions.Singleline)
            .Select(row =>
                Regex
                    .Matches(row.Value, "<td[^>]*>(.*?)</td>", RegexOptions.Singleline)
                    .Select(cell =>
                        WebUtility
                            .HtmlDecode(Regex.Replace(cell.Groups[1].Value, "<[^>]+>", ""))
                            .Trim()
                    )
                    .ToList()
            )
            .Where(row => row.Count > 1)
            .ToList();
}

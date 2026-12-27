using System.Net;
using System.Text.Json;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.Web;

[Collection(WebHostCollection.Name)]
public class StatusPageEstimatesTests
{
    private readonly WebHostFixture _fixture;

    public StatusPageEstimatesTests(WebHostFixture fixture) => _fixture = fixture;

    // The holdings table is empty here, so the figure can only come from the statistics.
    [Fact]
    public async Task Index_ShowsLabelledEstimates_AndUnknownForATableNeverAnalyzed()
    {
        await SeedHoldingsEstimate();

        var response = await _fixture.Client.GetAsync("/status");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        html.Should().Contain("Data (estimated rows)");
        html.Should().Contain("data-status-count=\"InstitutionalHoldingCount\">≈ 9,000<");
        html.Should().Contain("data-status-count=\"CboeVixDailyCount\">Unknown<");
        html.Should().NotContain("data-status-errors-unavailable");
    }

    [Fact]
    public async Task Data_ReturnsTheEstimate_AndNullForATableNeverAnalyzed()
    {
        await SeedHoldingsEstimate();

        using var body = JsonDocument.Parse(await _fixture.Client.GetStringAsync("/status/data"));

        var counts = body.RootElement.GetProperty("dataCounts");
        counts.GetProperty("InstitutionalHoldingCount").GetInt64().Should().Be(9000);
        counts.GetProperty("CboeVixDailyCount").ValueKind.Should().Be(JsonValueKind.Null);
    }

    private Task SeedHoldingsEstimate() =>
        _fixture.ResetAndSeedAsync(db =>
            db.Database.ExecuteSqlRawAsync(
                """
                UPDATE pg_class SET reltuples = 9000
                WHERE oid = '"InstitutionalHolding"'::regclass
                """
            )
        );
}

using System.Data.Common;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Repositories;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace Equibles.IntegrationTests.CommonStocks;

/// <summary>
/// Proves the CUSIP lookup finds its securities by CUSIP instead of reading the whole directory:
/// every fund page and every holdings import asks it, and it reads the securities twice. The
/// directory has the live one's size and the planner chooses freely.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class CusipResolutionIndexPlanTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const int Securities = 69_110;
    private const int SecuritiesPerCusip = 7;

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    // A small fund's holdings, and those of one that holds a third of all known CUSIPs.
    [Theory]
    [InlineData(150)]
    [InlineData(3_000)]
    public async Task Load_FindsTheAskedSecuritiesThroughTheCusipIndex(int asked)
    {
        await Seed();
        var cusips = Enumerable
            .Range(1, asked)
            .Select(i => $"C{i * SecuritiesPerCusip:D8}")
            .ToList();
        var capture = new CommandCapture();
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(capture)
        );
        var stocks = new EquityIssuerRepository(context);

        var claims = await CusipResolution.Load(
            stocks,
            stocks.GetAll(),
            cusips,
            CancellationToken.None
        );

        claims.Securities.Select(claim => claim.Cusip).Order().Should().Equal(cusips);
        claims.Securities.Should().OnlyContain(claim => claim.UsTickers.Count == 1);
        // The securities with their presentation, and their US symbols.
        var reads = capture
            .Commands.Where(command => command.Text.Contains("\"EquitySecurity\""))
            .Take(2)
            .ToList();
        reads.Should().HaveCount(2);
        foreach (var read in reads)
        {
            var plan = await Explain(read);
            plan.Should().Contain("IX_EquitySecurity_Cusip");
            plan.Should().NotContain("Seq Scan on \"EquitySecurity\"");
        }
    }

    // One issuer, security, US listing and presentation each, inserted by the server because the
    // directory's size is what makes the planner's choice real.
    private async Task Seed()
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            INSERT INTO "EquityIssuer" ("Id", "Name")
            SELECT md5('issuer' || i)::uuid, 'Company ' || i FROM generate_series(1, {Securities}) i;
            INSERT INTO "EquitySecurity" ("Id", "EquityIssuerId", "SecurityType", "Cusip")
            SELECT md5('security' || i)::uuid, md5('issuer' || i)::uuid, 0,
                CASE WHEN i % {SecuritiesPerCusip} = 0 THEN 'C' || lpad(i::text, 8, '0') END
            FROM generate_series(1, {Securities}) i;
            INSERT INTO "EquityListing" ("Id", "EquitySecurityId", "Ticker", "Active", "MarketCountryCode")
            SELECT md5('listing' || i)::uuid, md5('security' || i)::uuid, 'T' || i, TRUE, 'US'
            FROM generate_series(1, {Securities}) i;
            INSERT INTO "EquityIssuerPresentation" ("EquityIssuerId", "EquityListingId")
            SELECT md5('issuer' || i)::uuid, md5('listing' || i)::uuid
            FROM generate_series(1, {Securities}) i;
            ANALYZE "EquityIssuer", "EquitySecurity", "EquityListing", "EquityIssuerPresentation";
            """;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<string> Explain(CapturedCommand command)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var explain = new NpgsqlCommand("EXPLAIN " + command.Text, connection);
        foreach (var parameter in command.Parameters)
        {
            explain.Parameters.Add(parameter.Clone());
        }
        await using var reader = await explain.ExecuteReaderAsync();
        var lines = new List<string>();
        while (await reader.ReadAsync())
        {
            lines.Add(reader.GetString(0));
        }
        return string.Join('\n', lines);
    }

    private sealed record CapturedCommand(string Text, List<NpgsqlParameter> Parameters);

    private sealed class CommandCapture : DbCommandInterceptor
    {
        public List<CapturedCommand> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Commands.Add(
                new CapturedCommand(
                    command.CommandText,
                    command.Parameters.Cast<NpgsqlParameter>().Select(p => p.Clone()).ToList()
                )
            );
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}

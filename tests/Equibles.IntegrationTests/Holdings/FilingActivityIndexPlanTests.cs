using System.Data.Common;
using Equibles.CommonStocks.Data.Models;
using Equibles.Holdings.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// Proves the planner's choice for the stock shell's filing badge: the exact command the
/// repository sends, parameters included, is re-run under EXPLAIN against the migrated schema and
/// must read the issuer's recent window from the filing-activity index alone, for a secondary
/// listing (ListedTicker = @ticker) and a primary one (no listed ticker, or its own). With the
/// listed ticker and filing type left on the heap, this seed's window is read with a heap visit a
/// row; on a large issuer the secondary branch was served by the unique key instead.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FilingActivityIndexPlanTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string Primary = "PRIM";
    private const string Sibling = "SIBL";
    private const int Holders = 400;
    private static readonly DateOnly Since = new(2025, 1, 15);

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    // Ten holders filed the sibling in the window and the other 390 the primary line; the rest of
    // both histories stays out.
    [Theory]
    [InlineData(Sibling, 10)]
    [InlineData(Primary, Holders - 10)]
    public async Task Badge_ReadsTheIssuersRecentWindowFromTheFilingActivityIndexOnly(
        string listedTicker,
        int filed
    )
    {
        var stock = await Seed();
        var capture = new CommandCapture();
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(capture)
        );
        var issuer = await context
            .Set<EquityIssuer>()
            .Include(row => row.Presentation)
                .ThenInclude(row => row.Listing)
            .SingleAsync(row => row.Id == stock);

        var summary = await new InstitutionalHoldingRepository(context)
            .GetFilingActivitySummary(issuer, listedTicker, Since)
            .FirstOrDefaultAsync();

        summary.Should().NotBeNull();
        summary.FilingCount.Should().Be(filed);
        summary.FilerCount.Should().Be(filed);
        var command = capture
            .Commands.Should()
            .ContainSingle(c => c.Text.Contains("count(DISTINCT"))
            .Subject;
        var plan = await Explain(command);
        plan.Should()
            .Contain(
                $"Index Only Scan using \"{HoldingsModuleConfiguration.FilingActivityIndex}\"",
                plan
            );
    }

    // One issuer whose sibling listing has eight years of quarterly positions from every holder,
    // beside the same history on the primary line; inside the badge's window ten holders filed
    // the sibling and the rest the primary.
    private async Task<Guid> Seed()
    {
        await using var context = fixture.CreateDbContext();
        EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: Primary,
            Name: "Primary Corp.",
            Cik: "0000000777"
        );
        context.Add(issuer);
        var holders = Enumerable
            .Range(0, Holders)
            .Select(h => new InstitutionalHolder { Cik = $"9{h:D9}", Name = $"Holder {h}" })
            .ToList();
        context.AddRange(holders);
        for (var h = 0; h < Holders; h++)
        {
            for (var q = 0; q < 32; q++)
            {
                var reportDate = new DateOnly(2016, 3, 31).AddMonths(3 * q);
                var filingDate = reportDate.AddDays(40);
                foreach (var listed in new[] { Sibling, null })
                {
                    context.Add(
                        new InstitutionalHolding
                        {
                            EquityIssuerId = issuer.Id,
                            InstitutionalHolderId = holders[h].Id,
                            ListedTicker = listed,
                            ReportDate = reportDate,
                            FilingDate = filingDate,
                            Shares = 1_000,
                            Value = 50_000,
                            ShareType = ShareType.Shares,
                            InvestmentDiscretion = InvestmentDiscretion.Sole,
                            AccessionNumber = $"acc-{h}-{q}",
                        }
                    );
                }
            }
        }
        for (var h = 0; h < Holders; h++)
        {
            context.Add(
                new InstitutionalHolding
                {
                    EquityIssuerId = issuer.Id,
                    InstitutionalHolderId = holders[h].Id,
                    ListedTicker = h < 10 ? Sibling : null,
                    ReportDate = new DateOnly(2024, 12, 31),
                    FilingDate = Since.AddDays(20),
                    Shares = 1_000,
                    Value = 50_000,
                    ShareType = ShareType.Shares,
                    InvestmentDiscretion = InvestmentDiscretion.Sole,
                    AccessionNumber = $"acc-recent-{h}",
                }
            );
        }
        await context.SaveChangesAsync();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        // Testcontainers runs Postgres with synchronous_commit off; the checkpoint flushes the
        // seed's commit record so VACUUM can mark the pages all-visible for an index-only scan.
        await using (var checkpoint = new NpgsqlCommand("CHECKPOINT;", connection))
            await checkpoint.ExecuteNonQueryAsync();
        await using var vacuum = new NpgsqlCommand(
            "VACUUM (ANALYZE) \"InstitutionalHolding\";",
            connection
        );
        await vacuum.ExecuteNonQueryAsync();
        return issuer.Id;
    }

    private async Task<string> Explain(CapturedCommand command)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using (
            var settings = new NpgsqlCommand(
                "SET enable_seqscan = off; SET enable_bitmapscan = off; "
                    + "SET max_parallel_workers_per_gather = 0;",
                connection
            )
        )
        {
            await settings.ExecuteNonQueryAsync();
        }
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

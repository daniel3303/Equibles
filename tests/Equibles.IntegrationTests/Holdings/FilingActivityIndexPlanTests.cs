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
/// Proves the planner's choice for the stock shell's filing badge of one listed security: the
/// exact command the repository sends, parameters included, is re-run under EXPLAIN against the
/// migrated schema and must read each label's recent window from the listing filing-activity
/// index alone. A primary listing's rows sit under no listed ticker or its own; read as one
/// filter, they cost a walk of the issuer's whole window, every sibling series of a fund trust.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FilingActivityIndexPlanTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string Primary = "PRIM";
    private const string Sibling = "SIBL";
    private const string Absent = "NONE";
    private const int Holders = 400;
    private const int BothLabels = 3;
    private static readonly DateOnly Since = new(2025, 1, 15);

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    // The first holders filed the sibling in the window and the others the primary line: a
    // company with a small second class, then a trust whose own listing is the small one. The
    // primary line's last three filers hold it under both labels in one filing, counted once.
    [Theory]
    [InlineData(Sibling, 10, 10)]
    [InlineData(Primary, 10, Holders - 10)]
    [InlineData(Primary, Holders - 10, 10)]
    [InlineData(Sibling, Holders - 10, Holders - 10)]
    [InlineData(Absent, 10, 0)]
    public async Task Badge_ReadsEachLabelsRecentWindowFromTheListingFilingActivityIndexOnly(
        string listedTicker,
        int siblingFilers,
        int filed
    )
    {
        var stock = await Seed(siblingFilers);
        var capture = new CommandCapture();
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(capture)
        );
        var issuer = await context
            .Set<EquityIssuer>()
            .Include(row => row.Presentation)
                .ThenInclude(row => row.Listing)
            .SingleAsync(row => row.Id == stock);
        var repository = new InstitutionalHoldingRepository(context);

        var summary = await repository
            .GetFilingActivitySummary(issuer, listedTicker, Since)
            .FirstOrDefaultAsync();

        (summary?.FilingCount ?? 0).Should().Be(filed);
        (summary?.FilerCount ?? 0).Should().Be(filed);
        var command = capture
            .Commands.Should()
            .ContainSingle(c => c.Text.Contains("count(DISTINCT"))
            .Subject;
        // The same counts as the listing's rows read as one filter.
        var asOneFilter = await repository
            .Get13FHistoryByListing(issuer, listedTicker)
            .Where(h => h.FilingDate >= Since)
            .GroupBy(h => h.EquityIssuerId)
            .Select(g => new
            {
                FilingCount = g.Select(h => h.AccessionNumber).Distinct().Count(),
                FilerCount = g.Select(h => h.InstitutionalHolderId).Distinct().Count(),
            })
            .FirstOrDefaultAsync();
        (asOneFilter?.FilingCount ?? 0).Should().Be(filed);
        (asOneFilter?.FilerCount ?? 0).Should().Be(filed);

        var plan = await Explain(command);
        var scans = plan.Split('\n')
            .Where(line => line.Contains(" on \"InstitutionalHolding\""))
            .ToList();
        scans.Should().HaveCount(listedTicker == Primary ? 2 : 1, plan);
        scans
            .Should()
            .OnlyContain(
                line =>
                    line.Contains(
                        $"Index Only Scan using \"{HoldingsModuleConfiguration.ListingFilingActivityIndex}\""
                    ),
                plan
            );
    }

    // The whole issuer's badge counts every label at once, so it keeps the index that orders the
    // issuer's rows by filing date alone: one range, where the label-keyed index is one per label.
    [Fact]
    public async Task Badge_OfTheWholeIssuer_ReadsTheFilingActivityIndexOnly()
    {
        var stock = await Seed(10);
        var capture = new CommandCapture();
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(capture)
        );
        var issuer = await context.Set<EquityIssuer>().SingleAsync(row => row.Id == stock);
        var repository = new InstitutionalHoldingRepository(context);

        var summary = await repository
            .GetFilingActivitySummary(issuer, Since)
            .FirstOrDefaultAsync();

        summary.FilingCount.Should().Be(Holders);
        summary.FilerCount.Should().Be(Holders);
        var command = capture
            .Commands.Should()
            .ContainSingle(c => c.Text.Contains("count(DISTINCT"))
            .Subject;
        var plan = await Explain(command);
        plan.Split('\n')
            .Where(line => line.Contains(" on \"InstitutionalHolding\""))
            .Should()
            .ContainSingle(plan)
            .Which.Should()
            .Contain(
                $"Index Only Scan using \"{HoldingsModuleConfiguration.FilingActivityIndex}\"",
                plan
            );
    }

    // One issuer whose sibling listing has eight years of quarterly positions from every holder,
    // beside the same history on the primary line; inside the badge's window the given number of
    // holders filed the sibling and the rest the primary, the last three of them under the
    // primary's own ticker as well.
    private async Task<Guid> Seed(int siblingFilers)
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
                    ListedTicker = h < siblingFilers ? Sibling : null,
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
        for (var h = Holders - BothLabels; h < Holders; h++)
        {
            context.Add(
                new InstitutionalHolding
                {
                    EquityIssuerId = issuer.Id,
                    InstitutionalHolderId = holders[h].Id,
                    ListedTicker = Primary,
                    ReportDate = new DateOnly(2024, 12, 31),
                    FilingDate = Since.AddDays(20),
                    Shares = 500,
                    Value = 25_000,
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

using System.Diagnostics;
using Equibles.CommonStocks.Data.Models;
using Equibles.Holdings.Data.Models;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Equibles.IntegrationTests.Helpers;

[Collection(ParadeDbCollection.Name)]
public class ParadeDbFixtureVisibilityTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Fixture_DisablesAutovacuum()
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var show = new NpgsqlCommand("SHOW autovacuum;", connection);
        var value = (string)await show.ExecuteScalarAsync();

        value.Should().Be("off");
    }

    [Fact]
    public async Task FlushEarlierCommitsAsync_CoversAsyncSeedCommit()
    {
        var inserted = await SeedHoldings();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();

        var flushed = await ParadeDbFixture.FlushEarlierCommitsAsync(connection);

        flushed.Should().BeGreaterThanOrEqualTo(inserted);
    }

    [Fact]
    public async Task SettleForIndexOnlyReadsAsync_FlushesAsyncSeedBeforeVacuum()
    {
        await SeedHoldings();

        var statements = new List<string>();
        using (var trace = new Activity("SettleForIndexOnlyReads").Start())
        using (
            var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Npgsql",
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                    options.Parent == trace.Context
                        ? ActivitySamplingResult.AllData
                        : ActivitySamplingResult.None,
                ActivityStopped = activity =>
                {
                    if (
                        activity.Parent == trace
                        && activity.GetTagItem("db.query.text") is string sql
                    )
                        statements.Add(sql);
                },
            }
        )
        {
            ActivitySource.AddActivityListener(listener);
            await fixture.SettleForIndexOnlyReadsAsync("InstitutionalHolding");
        }

        statements
            .SkipLast(1)
            .Should()
            .Equal(
                "SET synchronous_commit = on;",
                "SELECT pg_catalog.pg_logical_emit_message(false, 'test-settle', ''::text, true);",
                "SELECT pg_catalog.pg_current_wal_flush_lsn();",
                "VACUUM (FREEZE, DISABLE_PAGE_SKIPPING) \"InstitutionalHolding\";",
                "ANALYZE \"InstitutionalHolding\";"
            );
        statements.Last().Should().Contain("relallvisible");

        var settings = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            Pooling = false,
        };
        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync();
        await using var show = new NpgsqlCommand("SHOW synchronous_commit;", connection);
        (await show.ExecuteScalarAsync()).Should().Be("off");

        await using var check = new NpgsqlCommand(
            """
            SELECT relpages > 0 AND relallvisible = relpages
            FROM pg_class
            WHERE oid = '"InstitutionalHolding"'::regclass
            """,
            connection
        );
        (await check.ExecuteScalarAsync()).Should().Be(true);
    }

    [Fact]
    public async Task SettleForIndexOnlyReadsAsync_MarksEveryTableAllVisible_WhenSettlingMultipleTables()
    {
        await SeedHoldings(includeFilings: true);

        await fixture.SettleForIndexOnlyReadsAsync("InstitutionalHolding", "InstitutionalFiling");

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var check = new NpgsqlCommand(
            """
            SELECT count(*)
            FROM pg_class
            WHERE relnamespace = 'public'::regnamespace
              AND relname IN ('InstitutionalHolding', 'InstitutionalFiling')
              AND relpages > 0
              AND relallvisible = relpages
            """,
            connection
        );
        (await check.ExecuteScalarAsync()).Should().Be(2L);
    }

    [Fact]
    public async Task SettleForIndexOnlyReadsAsync_ReportsHoldingSession_WhenAnOlderSnapshotBlocksVisibility()
    {
        await using var blocker = new NpgsqlConnection(fixture.ConnectionString);
        await blocker.OpenAsync();
        await using var tx = await blocker.BeginTransactionAsync(
            System.Data.IsolationLevel.RepeatableRead
        );
        int blockerPid;
        await using (
            var takeSnapshot = new NpgsqlCommand(
                "SELECT pg_backend_pid(), count(*) FROM \"InstitutionalHolding\";",
                blocker,
                tx
            )
        )
        await using (var reader = await takeSnapshot.ExecuteReaderAsync())
        {
            await reader.ReadAsync();
            blockerPid = reader.GetInt32(0);
        }

        try
        {
            await SeedHoldings();

            var act = () => fixture.SettleForIndexOnlyReadsAsync("InstitutionalHolding");

            var exception = await act.Should().ThrowAsync<InvalidOperationException>();
            exception
                .Which.Message.Should()
                .Contain("InstitutionalHolding: relpages=")
                .And.Contain("relallvisible=0")
                .And.Contain("flush_lsn=")
                .And.Contain($"pid={blockerPid}")
                .And.Contain("xmin=");
        }
        finally
        {
            await tx.RollbackAsync();
        }
    }

    private async Task<NpgsqlLogSequenceNumber> SeedHoldings(bool includeFilings = false)
    {
        await using var context = fixture.CreateDbContext();
        EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "VIS",
            Name: "Visibility Corp",
            MarketCapitalization: 1_000_000_000,
            SharesOutStanding: 100_000_000
        );
        var holder = new InstitutionalHolder
        {
            Id = Guid.NewGuid(),
            Cik = "0000000099",
            Name = "Visibility Filer",
        };
        context.Set<EquityIssuer>().Add(issuer);
        context.Set<InstitutionalHolder>().Add(holder);
        for (var i = 0; i < 200; i++)
        {
            // The row identity index is (issuer, holder, report date, ...), so each row takes its own date.
            var reportDate = new DateOnly(2024, 1, 1).AddDays(i);
            var filingDate = reportDate.AddDays(45);
            var accession = $"0000000099-24-{i:D6}";
            if (includeFilings)
            {
                context
                    .Set<InstitutionalFiling>()
                    .Add(
                        new InstitutionalFiling
                        {
                            AccessionNumber = accession,
                            InstitutionalHolderId = holder.Id,
                            ReportDate = reportDate,
                            FilingDate = filingDate,
                            FilingType = FilingType.Form13F,
                            PositionCount = 1,
                            TotalValue = 50_000,
                        }
                    );
            }
            context
                .Set<InstitutionalHolding>()
                .Add(
                    new InstitutionalHolding
                    {
                        Id = Guid.NewGuid(),
                        EquityIssuerId = issuer.Id,
                        InstitutionalHolderId = holder.Id,
                        ReportDate = reportDate,
                        FilingDate = filingDate,
                        Shares = 1_000,
                        Value = 50_000,
                        ShareType = ShareType.Shares,
                        InvestmentDiscretion = InvestmentDiscretion.Sole,
                        AccessionNumber = accession,
                    }
                );
        }
        await context.Database.OpenConnectionAsync();
        await using var transaction = await context.Database.BeginTransactionAsync();
        await context.Database.ExecuteSqlRawAsync("SET LOCAL synchronous_commit = off;");
        await context.SaveChangesAsync();
        await transaction.CommitAsync();
        await using var insert = new NpgsqlCommand(
            "SELECT pg_catalog.pg_current_wal_insert_lsn();",
            (NpgsqlConnection)context.Database.GetDbConnection()
        );
        return (NpgsqlLogSequenceNumber)await insert.ExecuteScalarAsync();
    }
}

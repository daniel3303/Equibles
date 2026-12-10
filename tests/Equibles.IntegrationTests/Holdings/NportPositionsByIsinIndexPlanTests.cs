using System.Data.Common;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// Proves the planner's choice for ISIN-keyed NPORT fund-owner reads against the migrated schema:
/// both a two-step current-report page (Portal / ALVIS) and a joined latest-per-series page
/// (MCP / REST) must run as index-only scans on <see cref="SecModuleConfiguration.PositionsByIsinIndex"/>
/// with zero heap fetches, and the two-step read must seek both Isin and NportFilingId in the index
/// condition instead of filtering historical lines after scanning the whole ISIN range.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class NportPositionsByIsinIndexPlanTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string TargetIsin = "NL0010273215";
    private const int HoldingSeries = 60;
    private const int ExitedSeries = 20;
    private const int Reports = 8;
    private const int OtherLinesPerReport = 150;
    private const int OtherSecurities = 10_000;
    private static readonly DateOnly Floor = new(2020, 1, 1);

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task IsinCurrentPositions_ReadIndexOnlyFromPositionsByIsinIndex()
    {
        await Seed();
        var capture = new CommandCapture();
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(capture)
        );
        var nportRepository = new NportFilingRepository(context);
        var fundSeriesRepository = new FundSeriesRepository(context);

        var currentSeries = fundSeriesRepository
            .GetAll()
            .Where(s => s.LatestReportPeriodDate >= Floor);

        // Two-step read: list the current filings holding the ISIN, then read the top page of
        // only those filings' lines.
        var lineFilings = await nportRepository
            .GetHoldingsByIsin(TargetIsin)
            .Join(
                currentSeries,
                h => h.NportFilingId,
                s => s.LatestNportFilingId,
                (h, _) => h.NportFilingId
            )
            .ToListAsync();
        var filings = lineFilings.Distinct().ToList();
        var twoStepPage = await nportRepository
            .GetHoldingsByIsin(TargetIsin)
            .Where(h => filings.Contains(h.NportFilingId))
            .Join(
                currentSeries,
                h => h.NportFilingId,
                s => s.LatestNportFilingId,
                (h, s) =>
                    new
                    {
                        h.Id,
                        s.RegistrantName,
                        s.SeriesName,
                        s.LatestReportPeriodDate,
                        h.Balance,
                        h.Units,
                        h.ValueUsd,
                        h.PercentValue,
                        h.PayoffProfile,
                    }
            )
            .OrderByDescending(row => row.ValueUsd)
            .ThenByDescending(row => row.Id)
            .Take(20)
            .ToListAsync();

        lineFilings.Should().HaveCount(HoldingSeries);
        twoStepPage.Should().HaveCount(20);
        twoStepPage[0].ValueUsd.Should().Be(HoldingSeries * 1000 + Reports - 1);
        twoStepPage
            .Should()
            .OnlyContain(row =>
                row.LatestReportPeriodDate == new DateOnly(2023, 3, 31).AddDays((Reports - 1) * 91)
            );

        var holdingCommands = capture
            .Commands.Where(c => c.Text.Contains("FROM \"NportHolding\""))
            .ToList();
        holdingCommands.Should().HaveCount(2);

        // Step 1 lists current reports from an ISIN index without touching the heap.
        var step1Plan = await Explain(holdingCommands[0]);
        step1Plan.Should().Contain("Index Only Scan", step1Plan);
        step1Plan.Should().Contain("Heap Fetches: 0", step1Plan);

        // Step 2 must use IX_NportHolding_PositionsByIsin with both Isin and NportFilingId in the
        // index condition (not a post-scan Filter) and zero heap fetches.
        var step2Plan = await Explain(holdingCommands[1]);
        step2Plan
            .Should()
            .Contain(
                $"Index Only Scan using \"{SecModuleConfiguration.PositionsByIsinIndex}\"",
                step2Plan
            );
        step2Plan
            .Split('\n')
            .Should()
            .Contain(
                line =>
                    line.Contains("Index Cond:")
                    && line.Contains("\"Isin\"")
                    && line.Contains("\"NportFilingId\""),
                step2Plan
            );
        step2Plan.Should().Contain("Heap Fetches: 0", step2Plan);

        // Joined latest-per-series read (the shape MCP GetFundsHoldingStock and REST fund-owners
        // execute): must also stay index-only on IX_NportHolding_PositionsByIsin.
        capture.Commands.Clear();
        var joinedPage = await nportRepository
            .GetHoldingsByIsin(TargetIsin)
            .Join(
                nportRepository.GetLatestPerSeries(Floor),
                h => h.NportFilingId,
                f => f.Id,
                (h, f) =>
                    new
                    {
                        h.Id,
                        f.RegistrantName,
                        f.SeriesName,
                        f.ReportPeriodDate,
                        h.Balance,
                        h.Units,
                        h.ValueUsd,
                        h.PercentValue,
                        h.PayoffProfile,
                    }
            )
            .OrderByDescending(row => row.ValueUsd)
            .ThenByDescending(row => row.Id)
            .Take(20)
            .ToListAsync();

        joinedPage.Select(row => row.Id).Should().Equal(twoStepPage.Select(row => row.Id));
        var joinedCommand = capture
            .Commands.Should()
            .ContainSingle(c => c.Text.Contains("FROM \"NportHolding\""))
            .Subject;
        var joinedPlan = await Explain(joinedCommand);
        joinedPlan
            .Should()
            .Contain(
                $"Index Only Scan using \"{SecModuleConfiguration.PositionsByIsinIndex}\"",
                joinedPlan
            );
        joinedPlan.Should().Contain("Heap Fetches: 0", joinedPlan);
    }

    // 80 series across 8 quarters (~96k lines, ~35% null ISIN like production): 60 hold TargetIsin
    // in every report, 20 exited before the latest report. Bulk SQL keeps seeding under a second
    // while giving PostgreSQL realistic table/index selectivity.
    private async Task Seed()
    {
        var series = HoldingSeries + ExitedSeries;
        var latest = Reports - 1;
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using (
            var seed = new NpgsqlCommand(
                $$"""
                INSERT INTO "NportFiling" ("Id", "RegistrantCik", "AccessionNumber", "FilingDate", "IsAmendment",
                    "RegistrantName", "SeriesName", "SeriesId", "ReportPeriodDate", "ReportPeriodEnd", "TotalAssets",
                    "TotalLiabilities", "NetAssets", "IsFinalFiling", "ParserVersion", "ReprocessAttempts", "CreationTime")
                SELECT md5('f' || s || '-' || q)::uuid, lpad(s::text, 10, '0'), 'ACC-' || s || '-' || q,
                    DATE '2023-03-31' + q * 91 + 30, false, 'Registrant ' || s, 'Series ' || s, 'S' || lpad(s::text, 9, '0'),
                    DATE '2023-03-31' + q * 91, DATE '2023-03-31' + q * 91, 1, 0, 1, false, 3, 0, now()
                FROM generate_series(1, {{series}}) s, generate_series(0, {{latest}}) q;

                INSERT INTO "FundSeries" ("Id", "IdentityKey", "Slug", "RegistrantCik", "SeriesId", "SeriesName",
                    "RegistrantName", "ClassTickers", "LatestReportPeriodDate", "LatestFilingDate", "LatestNportFilingId",
                    "NetAssets", "TotalAssets", "PositionCount", "ComputedAt")
                SELECT md5('s' || s)::uuid, 'key-' || s, 'series-' || s, lpad(s::text, 10, '0'), 'S' || lpad(s::text, 9, '0'),
                    'Series ' || s, 'Registrant ' || s, '{}', DATE '2023-03-31' + {{latest}} * 91,
                    DATE '2023-03-31' + {{latest}} * 91 + 30, md5('f' || s || '-' || {{latest}})::uuid, 1, 1, 1, now()
                FROM generate_series(1, {{series}}) s;

                INSERT INTO "NportHolding" ("Id", "NportFilingId", "Name", "Isin", "Balance", "Units", "ValueUsd",
                    "PercentValue", "PayoffProfile", "AssetCategory")
                SELECT md5('h' || s || '-' || q || '-' || k)::uuid, md5('f' || s || '-' || q)::uuid, 'Holding',
                    CASE
                        WHEN k = 0 THEN '{{TargetIsin}}'
                        WHEN k % 3 = 0 THEN NULL
                        ELSE 'XX' || lpad(((s * 7919 + q * 104729 + k * 31) % {{OtherSecurities}})::text, 10, '0')
                    END,
                    100 + s, 'NS', s * 1000 + q, 0.5, 'Long', 'EC'
                FROM generate_series(1, {{series}}) s, generate_series(0, {{latest}}) q, generate_series(0, {{OtherLinesPerReport}}) k
                WHERE NOT (k = 0 AND s > {{HoldingSeries}} AND q = {{latest}});
                """,
                connection
            )
        )
        {
            await seed.ExecuteNonQueryAsync();
        }
        // Flush commits so VACUUM marks every page all-visible for index-only scans.
        await using (var checkpoint = new NpgsqlCommand("CHECKPOINT;", connection))
            await checkpoint.ExecuteNonQueryAsync();
        await using (
            var vacuum = new NpgsqlCommand(
                "VACUUM (ANALYZE) \"NportHolding\", \"NportFiling\", \"FundSeries\";",
                connection
            )
        )
            await vacuum.ExecuteNonQueryAsync();
    }

    // Real planner settings — no enable_seqscan = off — so the test proves IX_NportHolding_PositionsByIsin
    // actually wins on cost over both IX_NportHolding_IsinFiling and sequential/bitmap scans.
    private async Task<string> Explain(CapturedCommand command)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var explain = new NpgsqlCommand(
            "EXPLAIN (ANALYZE, BUFFERS) " + command.Text,
            connection
        );
        foreach (var parameter in command.Parameters)
            explain.Parameters.Add(parameter.Clone());
        await using var reader = await explain.ExecuteReaderAsync();
        var lines = new List<string>();
        while (await reader.ReadAsync())
            lines.Add(reader.GetString(0));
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

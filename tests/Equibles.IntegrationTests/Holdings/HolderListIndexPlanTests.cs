using System.Data.Common;
using System.Text.RegularExpressions;
using Equibles.CommonStocks.Data.Models;
using Equibles.Holdings.BusinessLogic.Models;
using Equibles.Holdings.BusinessLogic.Ownership;
using Equibles.Holdings.BusinessLogic.Ownership.Models;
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
/// Proves the holder list's 13F lane and its cache fingerprint can be read inside their indexes:
/// the exact commands are re-run under EXPLAIN against the migrated schema with sequential and
/// bitmap scans disabled, so these tests pin index coverage, not the planner's choice on
/// production statistics, which the production EXPLAIN checks. A large stock has thousands of
/// filers a quarter, and a heap visit per row was most of its cold read.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class HolderListIndexPlanTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string Ticker = "BIG";
    private const int Holders = 80;
    private const int OtherIssuers = 30;
    private static readonly DateOnly Q1 = new(2026, 3, 31);
    private static readonly DateOnly Q2 = new(2026, 6, 30);
    private static readonly DateOnly Q3 = new(2026, 9, 30);

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    // The presented rows, the combined view's carried ones included, and the compared quarters'
    // summed shares come out of the positions index; option legs and principal amounts stay out.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Form13FLane_ReadsTheIssuersRowsInsideThePositionsIndex(bool combined)
    {
        var stock = await Seed();
        var capture = new CommandCapture();
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(capture)
        );
        var issuer = await LoadIssuer(context, stock);

        var rows = await new Form13FContributor(
            new InstitutionalHoldingRepository(context),
            new InstitutionalHolderRepository(context)
        ).Read(
            new StockOwnershipScope
            {
                Stock = issuer,
                ListedTicker = Ticker,
                Anchor = new StockQuarterAnchor
                {
                    ReportDate = Q3,
                    PreviousReportDate = Q2,
                    FilingWindowOpen = combined,
                },
                Today = Q3.AddDays(combined ? 30 : 60),
            }
        );

        // Holder 0 has not filed Q3, so only the combined view carries its Q2 position forward.
        rows.Should().HaveCount(combined ? Holders : Holders - 1);
        rows.Single(row => row.Name == "Holder 01").Shares.Should().Be(1_301);
        rows.Single(row => row.Name == "Holder 01").ChangeShares.Should().Be(100);
        var reads = capture
            .Commands.Where(c =>
                c.Text.Contains("FROM \"InstitutionalHolding\"")
                && c.Text.Contains("\"ShareType\" = 0")
            )
            .ToList();
        reads.Should().HaveCount(2, "the presented rows and the compared shares are one read each");
        foreach (var command in reads)
        {
            // A bound parameter could not prove the index's filter under a generic plan.
            command
                .Text.Should()
                .Contain("\"FilingType\" = 0")
                .And.Contain("\"OptionType\" IS NULL");
            var plan = await Explain(command);
            OuterHoldingScan(plan)
                .Should()
                .Be(
                    $"Index Only Scan using \"{HoldingsModuleConfiguration.StockQuarterPositionsIndex}\"",
                    plan
                );
        }
    }

    // The fingerprint's own reads: the stock's rows from the positions index and the compared
    // quarters' filings from the filings index, neither visiting its table.
    [Fact]
    public async Task HolderListFingerprint_ReadsEachPartInsideItsIndex()
    {
        var stock = await Seed();
        var capture = new CommandCapture();
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(capture)
        );
        var issuer = await LoadIssuer(context, stock);

        var repository = new InstitutionalHoldingRepository(context);
        await repository.GetHolderListFingerprint(issuer, null, [Q2, Q3]);
        await repository.GetQuarterFilingsHash([Q2, Q3]);

        var positions = capture.Commands.Single(c =>
            c.Text.Contains("FROM \"InstitutionalHolding\"")
        );
        positions.Text.Should().Contain("\"FilingType\" = 0").And.Contain("\"OptionType\" IS NULL");
        (await Explain(positions))
            .Should()
            .Contain(
                $"Index Only Scan using \"{HoldingsModuleConfiguration.StockQuarterPositionsIndex}\""
            );
        var filings = capture.Commands.Single(c => c.Text.Contains("FROM \"InstitutionalFiling\""));
        filings.Text.Should().Contain("\"FilingType\" = 0");
        (await Explain(filings))
            .Should()
            .Contain(
                $"Index Only Scan using \"{HoldingsModuleConfiguration.Quarter13FFilingsIndex}\""
            );
    }

    // The first scan of the holdings table in the plan, which is the read's own rows; the
    // combined view's has-filed probes come after it.
    private static string OuterHoldingScan(string plan) =>
        Regex
            .Match(
                plan,
                "(Index Only Scan|Index Scan|Bitmap Heap Scan|Seq Scan)( using \"\\w+\")? on \"InstitutionalHolding\""
            )
            .Value.Replace(" on \"InstitutionalHolding\"", "");

    private static Task<EquityIssuer> LoadIssuer(DbContext context, Guid stock) =>
        context
            .Set<EquityIssuer>()
            .Include(row => row.Presentation)
                .ThenInclude(row => row.Listing)
            .SingleAsync(row => row.Id == stock);

    // Every holder holds the stock and one of thirty other issuers in Q1 to Q3, files one 13F a
    // quarter and holds 100 more of the stock each quarter; holder 0 has not filed Q3. The stock
    // also has a put and a principal amount that stay out of every read.
    private async Task<Guid> Seed()
    {
        await using var context = fixture.CreateDbContext();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: Ticker,
            Name: "Big Corp",
            Cik: "0000000777",
            Cusip: "111111AA1"
        );
        context.Add(stock);
        var others = Enumerable
            .Range(0, OtherIssuers)
            .Select(i =>
                Equibles.TestSupport.EquityIssuerSeed.Create(
                    Ticker: $"OT{i:D2}",
                    Name: $"Other {i:D2}",
                    Cik: $"{1000 + i:D10}"
                )
            )
            .ToList();
        context.AddRange(others);
        var holders = Enumerable
            .Range(0, Holders)
            .Select(h => new InstitutionalHolder { Cik = $"8{h:D9}", Name = $"Holder {h:D2}" })
            .ToList();
        context.AddRange(holders);
        DateOnly[] quarters = [Q1, Q2, Q3];
        for (var q = 0; q < quarters.Length; q++)
        {
            var quarter = quarters[q];
            var filers = holders
                .Select((holder, h) => (holder, h))
                .Where(filer => filer.h > 0 || quarter != Q3);
            foreach (var (holder, h) in filers)
            {
                var accession = $"13f-{holder.Cik}-{quarter:yyyyMMdd}";
                context.Add(Holding(stock, holder, quarter, 1_100 + 100 * q + h, accession));
                foreach (var other in others)
                {
                    context.Add(Holding(other, holder, quarter, 500, accession));
                }
                context.Add(
                    new InstitutionalFiling
                    {
                        AccessionNumber = accession,
                        InstitutionalHolderId = holder.Id,
                        ReportDate = quarter,
                        FilingDate = quarter.AddDays(40),
                        FilingType = FilingType.Form13F,
                        PositionCount = 1 + OtherIssuers,
                        TotalValue = 1_000_000,
                    }
                );
            }
        }
        var put = Holding(stock, holders[2], Q3, 9_000, $"13f-{holders[2].Cik}-{Q3:yyyyMMdd}");
        put.OptionType = OptionType.Put;
        var principal = Holding(
            stock,
            holders[3],
            Q3,
            8_000,
            $"13f-{holders[3].Cik}-{Q3:yyyyMMdd}"
        );
        principal.ShareType = ShareType.Principal;
        context.AddRange(put, principal);
        await context.SaveChangesAsync();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        // Testcontainers runs Postgres with synchronous_commit off; the checkpoint flushes the
        // seed's commit record so VACUUM can mark the pages all-visible for an index-only scan.
        await using var command = connection.CreateCommand();
        foreach (
            var statement in new[]
            {
                "CHECKPOINT;",
                "VACUUM (ANALYZE) \"InstitutionalHolding\";",
                "VACUUM (ANALYZE) \"InstitutionalFiling\";",
                "ANALYZE \"InstitutionalHolder\";",
            }
        )
        {
            command.CommandText = statement;
            await command.ExecuteNonQueryAsync();
        }
        return stock.Id;
    }

    private static InstitutionalHolding Holding(
        EquityIssuer issuer,
        InstitutionalHolder holder,
        DateOnly reportDate,
        long shares,
        string accession
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            InstitutionalHolderId = holder.Id,
            ReportDate = reportDate,
            FilingDate = reportDate.AddDays(40),
            FilingType = FilingType.Form13F,
            Shares = shares,
            Value = 50 * shares,
            FiledValue = 50 * shares,
            ShareType = ShareType.Shares,
            InvestmentDiscretion = InvestmentDiscretion.Sole,
            AccessionNumber = accession,
        };

    // A test table holds too few rows for the planner to prefer an index on cost, so sequential
    // and bitmap scans are switched off and the plan shows which index can serve the read.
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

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
/// Proves the planner's choice for the reads of one listed security inside an issuer that files
/// many: the exact commands the repository sends are re-run under EXPLAIN against the migrated
/// schema. A fund trust keeps hundreds of series under one issuer, so a read served by an
/// issuer-keyed index walks every series' rows, and a Schedule 13D/G read served by the
/// filing-type index walks every such row on record.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class ListingScopedHoldingIndexPlanTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string Primary = "TRST";
    private const string Retired = "OLDS";
    private const string Empty = "NONE";
    private const string Disclosed = "SER03";
    private const int Series = 30;
    private const int Holders = 30;
    private const int Quarters = 20;
    private const int RetiredQuarters = 4;
    private static readonly DateOnly FirstQuarter = new(2020, 3, 31);

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    // A series that stopped filing years ago still answers its own quarters, and one that never
    // filed answers none; both are found without reading the trust's other series.
    [Theory]
    [InlineData(Retired, RetiredQuarters)]
    [InlineData(Empty, 0)]
    public async Task ReportDates_ReadOneSeriesFromTheListingIndexOnly(
        string listedTicker,
        int quarters
    )
    {
        var stock = await Seed();
        var capture = new CommandCapture();
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(capture)
        );
        var issuer = await LoadIssuer(context, stock);

        var dates = await new InstitutionalHoldingRepository(
            context
        ).Get13FReportDatesByListingSnapshotBacked(issuer, listedTicker);

        dates
            .Should()
            .Equal(
                Enumerable
                    .Range(0, quarters)
                    .Select(q => FirstQuarter.AddMonths(3 * q))
                    .OrderByDescending(date => date)
            );
        var newest = capture
            .Commands.Should()
            .ContainSingle(c =>
                c.Text.Contains("\"InstitutionalHolding\"") && c.Text.Contains("LIMIT")
            )
            .Subject;
        var plan = await Explain(newest);
        plan.Should()
            .Contain(
                $"Index Only Scan Backward using \"{HoldingsModuleConfiguration.ListingQuarterIndex}\"",
                plan
            );
    }

    // A trust whose own listing is itself a listed fund reads that listing exactly. Its rows sit
    // under no ticker, under its own, or both, and the newest quarter of each label is one seek
    // of the listing index, never a walk of the trust's quarters through every sibling series.
    [Theory]
    [InlineData(0, Quarters, 0, 0)]
    [InlineData(0, 0, 0, 4)]
    [InlineData(4, 4, 0, 4)]
    [InlineData(0, 4, 4, 4)]
    [InlineData(0, 0, 0, 0)]
    public async Task ReportDates_ReadAFundTrustsOwnListingFromTheListingIndexOnly(
        int unlabelledFrom,
        int unlabelledQuarters,
        int labelledFrom,
        int labelledQuarters
    )
    {
        var stock = await Seed(
            [Primary],
            (null, unlabelledFrom, unlabelledQuarters),
            (Primary, labelledFrom, labelledQuarters)
        );
        // One snapshot row at the first quarter: the read then answers that quarter and the
        // newest live one, so a wrong newest quarter shows in the dates.
        await using (var seed = fixture.CreateDbContext())
        {
            seed.Add(
                new StockQuarterlyListingActivity
                {
                    EquityIssuerId = stock,
                    ReportDate = FirstQuarter,
                    PriceSeriesTicker = Primary,
                    CurrentFilerCount = Holders,
                }
            );
            await seed.SaveChangesAsync();
        }
        var capture = new CommandCapture();
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(capture)
        );
        var issuer = await LoadIssuer(context, stock);

        var dates = await new InstitutionalHoldingRepository(
            context
        ).Get13FReportDatesByListingSnapshotBacked(issuer, Primary);

        var newestQuarter = Math.Max(
            unlabelledFrom + unlabelledQuarters,
            labelledFrom + labelledQuarters
        );
        dates
            .Should()
            .Equal(
                newestQuarter == 0
                    ? []
                    : [FirstQuarter.AddMonths(3 * (newestQuarter - 1)), FirstQuarter]
            );
        var newest = capture
            .Commands.Should()
            .ContainSingle(c =>
                c.Text.Contains("\"InstitutionalHolding\"") && c.Text.Contains("LIMIT")
            )
            .Subject;
        var plan = await Explain(newest);
        var scans = plan.Split('\n')
            .Where(line => line.Contains(" on \"InstitutionalHolding\""))
            .ToList();
        scans.Should().HaveCount(2, plan);
        scans
            .Should()
            .OnlyContain(
                line =>
                    line.Contains(
                        $"Index Only Scan Backward using \"{HoldingsModuleConfiguration.ListingQuarterIndex}\""
                    ),
                plan
            );
        plan.Should().NotContain("Sort", plan);
    }

    // The series' filers, then the trust's own line: rows with no listed ticker or the
    // presentation one. Each is read from the Schedule 13D/G index without a heap visit.
    [Theory]
    [InlineData(Disclosed, 5)]
    [InlineData(Primary, 4)]
    public async Task Schedule13DG_ReadsOneListingsFilersFromTheirOwnIndexOnly(
        string listedTicker,
        int filers
    )
    {
        var stock = await Seed();
        var capture = new CommandCapture();
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(capture)
        );
        var issuer = await LoadIssuer(context, stock);

        var positions = await new InstitutionalHoldingRepository(context).GetSchedule13DGByListing(
            issuer,
            listedTicker
        );

        positions.Should().HaveCount(filers);
        positions.Should().OnlyContain(position => position.Shares == 2_000);
        var command = capture
            .Commands.Should()
            .ContainSingle(c => c.Text.Contains("\"BeneficialOwnershipFiling\""))
            .Subject;
        var plan = await Explain(command);
        plan.Should()
            .Contain(
                $"Index Only Scan using \"{HoldingsModuleConfiguration.Schedule13DGByIssuerIndex}\"",
                plan
            );
    }

    private static Task<EquityIssuer> LoadIssuer(DbContext context, Guid stock) =>
        context
            .Set<EquityIssuer>()
            .Include(row => row.Presentation)
                .ThenInclude(row => row.Listing)
            .SingleAsync(row => row.Id == stock);

    private Task<Guid> Seed() => Seed([], (null, 0, Quarters));

    // A trust whose thirty series each have five years of quarterly 13F positions from every
    // holder, one more series that stopped after its first year, and Schedule 13G filings on one
    // series and on the trust's own line: an older and a newer one per filer, 2,000 shares last.
    // Its own listing's 13F rows are the given runs of quarters, each under the given label.
    private async Task<Guid> Seed(
        List<string> exchangeTradedTickers,
        params (string Ticker, int From, int Quarters)[] ownListing
    )
    {
        await using var context = fixture.CreateDbContext();
        EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: Primary,
            Name: "Series Trust",
            Cik: "0000000778",
            ReferenceTickers: exchangeTradedTickers
        );
        context.Add(issuer);
        var holders = Enumerable
            .Range(0, Holders)
            .Select(h => new InstitutionalHolder { Cik = $"8{h:D9}", Name = $"Holder {h}" })
            .ToList();
        context.AddRange(holders);
        var listings = ownListing
            .Concat(
                Enumerable
                    .Range(1, Series - 1)
                    .Select(s => (Ticker: $"SER{s:D2}", From: 0, Quarters))
            )
            .Append((Ticker: Retired, From: 0, Quarters: RetiredQuarters));
        foreach (var (ticker, from, quarters) in listings)
        {
            for (var q = from; q < from + quarters; q++)
            {
                var reportDate = FirstQuarter.AddMonths(3 * q);
                foreach (var holder in holders)
                {
                    context.Add(
                        Holding(
                            issuer,
                            holder,
                            ticker,
                            reportDate,
                            FilingType.Form13F,
                            $"13f-{holder.Cik}-{q}"
                        )
                    );
                }
            }
        }
        var disclosures = Enumerable
            .Range(0, 5)
            .Select(h => (Holder: holders[h], Ticker: Disclosed))
            .Concat(Enumerable.Range(5, 3).Select(h => (Holder: holders[h], Ticker: (string)null)))
            .Append((Holder: holders[8], Ticker: Primary));
        foreach (var (holder, ticker) in disclosures)
        {
            for (var filing = 0; filing < 2; filing++)
            {
                var holding = Holding(
                    issuer,
                    holder,
                    ticker,
                    new DateOnly(2024, 2, 14).AddYears(filing),
                    FilingType.Schedule13G,
                    $"13g-{holder.Cik}-{filing}"
                );
                holding.Shares = 1_000 * (filing + 1);
                holding.PercentOfClass = 6.5m;
                context.Add(holding);
            }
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

    private static InstitutionalHolding Holding(
        EquityIssuer issuer,
        InstitutionalHolder holder,
        string listedTicker,
        DateOnly reportDate,
        FilingType filingType,
        string accession
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            InstitutionalHolderId = holder.Id,
            ListedTicker = listedTicker,
            ReportDate = reportDate,
            FilingDate = reportDate.AddDays(40),
            FilingType = filingType,
            Shares = 1_000,
            Value = 50_000,
            ShareType = ShareType.Shares,
            InvestmentDiscretion = InvestmentDiscretion.Sole,
            AccessionNumber = accession,
        };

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

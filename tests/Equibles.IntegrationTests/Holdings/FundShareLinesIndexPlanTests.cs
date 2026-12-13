using System.Data.Common;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Repositories;
using Equibles.Holdings.BusinessLogic.Links;
using Equibles.Holdings.BusinessLogic.Ownership;
using Equibles.Holdings.BusinessLogic.Ownership.Models;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Mcp.Tools;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Npgsql;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// Proves the planner's choice for the fund lane of the unified holder list, and for the
/// fund-owner tool's ISIN leg: the exact commands they send are re-run under EXPLAIN against the
/// migrated schema. A widely held stock has a share line in every report of thousands of fund
/// series, and the lane keeps only each series' latest report and the one before, so a read that
/// visits the heap once per line on record costs seconds.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FundShareLinesIndexPlanTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string Ticker = "WIDE";
    private const string Cusip = "111111AA1";
    private const int Series = 40;
    private const int OtherSeries = 60;
    private const int Reports = 8;
    private const int OtherLines = 10;
    private const int ShortSeries = 0;
    private const int PrincipalSeries = 1;
    private const int UnstatedProfileSeries = 2;
    private static readonly DateOnly Today = new(2026, 12, 1);
    private static readonly DateOnly LatestPeriod = new(2026, 9, 30);

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    // Each series' latest share balance and its change since the report before; a short line and
    // a principal amount of the same security stay out, and a line with no stated profile counts.
    [Fact]
    public async Task FundLane_ReadsLatestAndPriorShareLinesFromTheirOwnIndexOnly()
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
            .Include(row => row.Securities)
                .ThenInclude(row => row.Listings)
            .SingleAsync(row => row.Id == stock);
        var contributor = new FundContributor(
            new NportFilingRepository(context),
            new FundSeriesRepository(context),
            new HolderRollupReader(new InstitutionalHolderRepository(context))
        );

        var rows = await contributor.Read(
            new StockOwnershipScope
            {
                Stock = issuer,
                ListedTicker = Ticker,
                Today = Today,
            }
        );

        rows.Should().HaveCount(Series);
        var bySeries = rows.ToDictionary(row => row.SeriesId);
        foreach (var series in Enumerable.Range(0, Series))
        {
            var row = bySeries[SeriesId(series)];
            var unstated = series == UnstatedProfileSeries ? UnstatedProfileBalance : 0;
            row.Shares.Should().Be(Balance(series, 0) + unstated);
            row.ChangeShares.Should().Be(Balance(series, 0) + unstated - Balance(series, 1));
            row.PriorAsOf.Should().Be(Period(1));
            row.AsOf.Should().Be(LatestPeriod);
            row.Value.Should().Be((Balance(series, 0) + unstated) * 100);
        }

        var lanes = capture.Commands.Where(c => c.Text.Contains("FROM \"NportHolding\"")).ToList();
        lanes.Should().HaveCount(2, "the latest lines and the prior balances are one read each");
        foreach (var command in lanes)
        {
            // A bound parameter could not prove the index's filter under a generic plan.
            command.Text.Should().Contain("\"Units\" = 'NS'");
            var plan = await Explain(command);
            plan.Should()
                .Contain(
                    $"Index Only Scan using \"{SecModuleConfiguration.ShareLinesByCusipIndex}\"",
                    plan
                );
        }
    }

    // A foreign-domiciled US listing: some filers state its CUSIP, others only its ISIN (masked
    // as zeros or left out). Each series counts once whatever form its lines take, its change
    // spans a CUSIP report and an ISIN report, and both legs stay index-only: most lines carrying
    // the ISIN also state the CUSIP, so the ISIN leg reads only the no-CUSIP lines' own index.
    [Fact]
    public async Task FundLane_FoldsIsinOnlyLinesIntoTheListingOnce()
    {
        var stock = await SeedForeignIsin();
        var capture = new CommandCapture();
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(capture)
        );
        var issuer = await context
            .Set<EquityIssuer>()
            .Include(row => row.Presentation)
                .ThenInclude(row => row.Listing)
            .Include(row => row.Securities)
                .ThenInclude(row => row.Listings)
            .SingleAsync(row => row.Id == stock);
        var contributor = new FundContributor(
            new NportFilingRepository(context),
            new FundSeriesRepository(context),
            new HolderRollupReader(new InstitutionalHolderRepository(context))
        );

        var rows = await contributor.Read(
            new StockOwnershipScope
            {
                Stock = issuer,
                ListedTicker = "LIN",
                Today = Today,
            }
        );

        var bySeries = rows.ToDictionary(row => row.SeriesId);
        bySeries.Keys.Should().BeEquivalentTo([SeriesId(0), SeriesId(1), SeriesId(2), SeriesId(3)]);
        // CUSIP now and before.
        bySeries[SeriesId(0)].Shares.Should().Be(100);
        bySeries[SeriesId(0)].ChangeShares.Should().Be(20);
        // Masked CUSIP now, its CUSIP before.
        bySeries[SeriesId(1)].Shares.Should().Be(50);
        bySeries[SeriesId(1)].ChangeShares.Should().Be(20);
        // No CUSIP now, masked before.
        bySeries[SeriesId(2)].Shares.Should().Be(40);
        bySeries[SeriesId(2)].ChangeShares.Should().Be(-5);
        // CUSIP and ISIN on one line, counted once.
        bySeries[SeriesId(3)].Shares.Should().Be(70);
        bySeries[SeriesId(3)].ChangeShares.Should().Be(10);

        var lanes = capture.Commands.Where(c => c.Text.Contains("FROM \"NportHolding\"")).ToList();
        lanes.Should().HaveCount(4, "each identity leg reads the latest lines and the priors");
        var cusipLegs = lanes.Where(c => !c.Text.Contains("\"Isin\"")).ToList();
        var isinLegs = lanes.Where(c => c.Text.Contains("\"Isin\"")).ToList();
        cusipLegs.Should().HaveCount(2);
        isinLegs.Should().HaveCount(2);
        foreach (var command in cusipLegs)
        {
            var plan = await Explain(command);
            plan.Should()
                .Contain(
                    $"Index Only Scan using \"{SecModuleConfiguration.ShareLinesByCusipIndex}\"",
                    plan
                );
        }
        foreach (var command in isinLegs)
        {
            var plan = await Explain(command);
            plan.Should()
                .Contain(
                    $"Index Only Scan using \"{SecModuleConfiguration.PositionsByIsinWithoutCusipIndex}\"",
                    plan
                );
        }
    }

    // The fund-owner tool reads the same no-CUSIP lines of any unit, so its ISIN leg, counted and
    // paged, stays inside their index too.
    [Fact]
    public async Task FundOwnerTool_ReadsIsinOnlyLinesFromTheirOwnIndexOnly()
    {
        await SeedForeignIsin();
        var capture = new CommandCapture();
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(capture)
        );
        var tools = new NportTools(
            new NportFilingRepository(context),
            new EquityIssuerRepository(context),
            new ErrorManager(new ErrorRepository(context)),
            Substitute.For<ILogger<NportTools>>()
        );

        await tools.GetFundsHoldingStock("LIN");

        var isinLegs = capture
            .Commands.Where(c =>
                c.Text.Contains("FROM \"NportHolding\"") && c.Text.Contains("\"Isin\"")
            )
            .ToList();
        isinLegs.Should().NotBeEmpty();
        foreach (var command in isinLegs)
        {
            var plan = await Explain(command);
            plan.Should()
                .Contain(
                    $"Index Only Scan using \"{SecModuleConfiguration.PositionsByIsinWithoutCusipIndex}\"",
                    plan
                );
        }
    }

    private const string LinCusip = "G54950103";
    private const string LinIsin = "IE000S9YS762";

    // Older reports of series the fund directory no longer lists, each line stating both
    // identifiers: the bulk of a widely held listing's ISIN lines on record, none the ISIN leg's.
    private const int PastHolderSeries = 150;
    private const int PastHolderReports = 4;

    private async Task<Guid> SeedForeignIsin()
    {
        await using var context = fixture.CreateDbContext();
        EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "LIN",
            Name: "Linde",
            Cik: "0001707925",
            Cusip: LinCusip,
            Isin: LinIsin
        );
        context.Add(issuer);
        // Per series: its latest and prior lines as (CUSIP, ISIN, balance).
        (string, string, decimal)[][][] lines =
        [
            [
                [(LinCusip, null, 100)],
                [(LinCusip, null, 80)],
            ],
            [
                [("000000000", LinIsin, 50)],
                [(LinCusip, null, 30)],
            ],
            [
                [(null, LinIsin, 40)],
                [("000000000", LinIsin, 45)],
            ],
            [
                [(LinCusip, LinIsin, 70)],
                [(LinCusip, LinIsin, 60)],
            ],
            // Another security's real CUSIP beside the ISIN is never this listing's line.
            [
                [("123456789", LinIsin, 999)],
                [("123456789", LinIsin, 999)],
            ],
        ];
        foreach (var series in Enumerable.Range(0, lines.Length))
        {
            foreach (var reportsBack in Enumerable.Range(0, 2))
            {
                var period = Period(reportsBack);
                var filing = new NportFiling
                {
                    RegistrantCik = "24238",
                    RegistrantName = "Series Trust",
                    AccessionNumber = $"nport-lin-{series}-{period:yyyyMMdd}",
                    FilingDate = period.AddDays(55),
                    SeriesId = SeriesId(series),
                    SeriesName = $"Fund {series}",
                    ReportPeriodDate = period,
                    ReportPeriodEnd = new DateOnly(period.Year, 12, 31),
                    ParserVersion = NportFiling.CurrentParserVersion,
                };
                foreach (var other in Enumerable.Range(0, OtherLines))
                    filing.Holdings.Add(
                        Line(filing, $"{series:D4}{other:D5}", 5_000, FundContributor.SharesUnit)
                    );
                foreach (var (cusip, isin, balance) in lines[series][reportsBack])
                {
                    var line = Line(filing, cusip, balance, FundContributor.SharesUnit);
                    line.Isin = isin;
                    filing.Holdings.Add(line);
                }
                context.Add(filing);
                if (reportsBack == 0)
                    context.Add(
                        new FundSeries
                        {
                            IdentityKey = $"rc:24238:{SeriesId(series)}",
                            Slug = $"fund-{series}",
                            RegistrantCik = "24238",
                            SeriesId = SeriesId(series),
                            SeriesName = filing.SeriesName,
                            RegistrantName = filing.RegistrantName,
                            LatestReportPeriodDate = period,
                            LatestFilingDate = filing.FilingDate,
                            LatestNportFilingId = filing.Id,
                        }
                    );
            }
        }
        foreach (var series in Enumerable.Range(lines.Length, PastHolderSeries))
        {
            foreach (var reportsBack in Enumerable.Range(2, PastHolderReports))
            {
                var period = Period(reportsBack);
                var filing = new NportFiling
                {
                    RegistrantCik = "24238",
                    RegistrantName = "Series Trust",
                    AccessionNumber = $"nport-lin-{series}-{period:yyyyMMdd}",
                    FilingDate = period.AddDays(55),
                    SeriesId = SeriesId(series),
                    SeriesName = $"Fund {series}",
                    ReportPeriodDate = period,
                    ReportPeriodEnd = new DateOnly(period.Year, 12, 31),
                    ParserVersion = NportFiling.CurrentParserVersion,
                };
                foreach (var other in Enumerable.Range(0, OtherLines))
                    filing.Holdings.Add(
                        Line(filing, $"{series:D4}{other:D5}", 5_000, FundContributor.SharesUnit)
                    );
                var line = Line(filing, LinCusip, 500, FundContributor.SharesUnit);
                line.Isin = LinIsin;
                filing.Holdings.Add(line);
                context.Add(filing);
            }
        }
        await context.SaveChangesAsync();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using (var checkpoint = new NpgsqlCommand("CHECKPOINT;", connection))
            await checkpoint.ExecuteNonQueryAsync();
        await using var vacuum = new NpgsqlCommand(
            "VACUUM (ANALYZE) \"NportHolding\", \"NportFiling\", \"FundSeries\";",
            connection
        );
        await vacuum.ExecuteNonQueryAsync();
        return issuer.Id;
    }

    private const long UnstatedProfileBalance = 7;

    private static string SeriesId(int series) => $"S{series:D9}";

    private static DateOnly Period(int reportsBack) => LatestPeriod.AddMonths(-3 * reportsBack);

    private static long Balance(int series, int reportsBack) =>
        1_000 * (series + 1) + 100 * reportsBack;

    // A hundred series of one trust with two years of quarterly reports, each holding ten
    // securities of its own; forty of them also hold the stock as a long share line in every
    // report, so the stock is the one security found across many funds, as a large company is.
    private async Task<Guid> Seed()
    {
        await using var context = fixture.CreateDbContext();
        EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: Ticker,
            Name: "Widely Held Corp",
            Cik: "0000000779",
            Cusip: Cusip
        );
        context.Add(issuer);
        foreach (var series in Enumerable.Range(0, Series + OtherSeries))
        {
            foreach (var reportsBack in Enumerable.Range(0, Reports))
            {
                var period = Period(reportsBack);
                var filing = new NportFiling
                {
                    RegistrantCik = "24238",
                    RegistrantName = "Series Trust",
                    AccessionNumber = $"nport-{series}-{period:yyyyMMdd}",
                    FilingDate = period.AddDays(55),
                    SeriesId = SeriesId(series),
                    SeriesName = $"Fund {series}",
                    ReportPeriodDate = period,
                    ReportPeriodEnd = new DateOnly(period.Year, 12, 31),
                    ParserVersion = NportFiling.CurrentParserVersion,
                };
                foreach (var other in Enumerable.Range(0, OtherLines))
                    filing.Holdings.Add(
                        Line(filing, $"{series:D4}{other:D5}", 5_000, FundContributor.SharesUnit)
                    );
                if (series < Series)
                    filing.Holdings.Add(
                        Line(
                            filing,
                            Cusip,
                            Balance(series, reportsBack),
                            FundContributor.SharesUnit
                        )
                    );
                if (series == ShortSeries)
                    filing.Holdings.Add(
                        Line(filing, Cusip, 50, FundContributor.SharesUnit, "Short")
                    );
                if (series == PrincipalSeries)
                    filing.Holdings.Add(Line(filing, Cusip, 999_999, "PA"));
                if (series == UnstatedProfileSeries && reportsBack == 0)
                    filing.Holdings.Add(
                        Line(
                            filing,
                            Cusip,
                            UnstatedProfileBalance,
                            FundContributor.SharesUnit,
                            payoffProfile: null
                        )
                    );
                context.Add(filing);
                if (reportsBack == 0)
                    context.Add(
                        new FundSeries
                        {
                            IdentityKey = $"rc:24238:{SeriesId(series)}",
                            Slug = $"fund-{series}",
                            RegistrantCik = "24238",
                            SeriesId = SeriesId(series),
                            SeriesName = filing.SeriesName,
                            RegistrantName = filing.RegistrantName,
                            LatestReportPeriodDate = period,
                            LatestFilingDate = filing.FilingDate,
                            LatestNportFilingId = filing.Id,
                        }
                    );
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
            "VACUUM (ANALYZE) \"NportHolding\", \"NportFiling\", \"FundSeries\";",
            connection
        );
        await vacuum.ExecuteNonQueryAsync();
        return issuer.Id;
    }

    private static NportHolding Line(
        NportFiling filing,
        string cusip,
        decimal balance,
        string units,
        string payoffProfile = "Long"
    ) =>
        new()
        {
            NportFilingId = filing.Id,
            Name = "Holding",
            Cusip = cusip,
            Balance = balance,
            Units = units,
            ValueUsd = balance * 100,
            PercentValue = 1.5m,
            PayoffProfile = payoffProfile,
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

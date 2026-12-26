using System.Data.Common;
using System.Diagnostics;
using Equibles.Cboe.Repositories;
using Equibles.Cftc.Repositories;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Congress.Data.Models;
using Equibles.Congress.Repositories;
using Equibles.Data;
using Equibles.Errors.Data.Models;
using Equibles.Errors.Repositories;
using Equibles.Fred.Repositories;
using Equibles.Holdings.Repositories;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Repositories;
using Equibles.Sec.Repositories;
using Equibles.Web.Models;
using Equibles.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.IntegrationTests.Web;

/// <summary>
/// The status page's counts on a real PostgreSQL, where they come from its table statistics. The
/// in-memory provider has no statistics and counts instead, which the controller tests cover.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class StatusCountServiceTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    // The page used to run an unbounded COUNT(*) on all eleven tables and two on the error log.
    [Fact]
    public async Task ReadInto_ShowsTheStatistics_WithoutReadingAnyCountedTable()
    {
        await using (var seed = fixture.CreateDbContext())
            await seed.Database.ExecuteSqlRawAsync(
                """
                UPDATE pg_class SET reltuples = 43871100
                WHERE oid = '"InstitutionalHolding"'::regclass
                """
            );
        var commands = new CommandRecorder();

        var status = await ReadStatus(commands);

        status.InstitutionalHoldingCount.Should().BeInRange(43_871_000, 43_871_200);
        commands.Texts.Should().HaveCount(13);
        commands
            .Texts.Where(text => text.Contains("count(", StringComparison.OrdinalIgnoreCase))
            .Should()
            .ContainSingle("only the unseen errors are counted, up to a limit")
            .Which.Should()
            .Contain("\"Errors\"")
            .And.Contain("LIMIT");
    }

    [Fact]
    public async Task ReadInto_TableNeverAnalyzed_IsUnknownNotZero()
    {
        await using (var seed = fixture.CreateDbContext())
        {
            seed.Add(Issuer());
            await seed.SaveChangesAsync();
        }

        var status = await ReadStatus();

        status.StockCount.Should().BeNull();
        status.CboeVixDailyCount.Should().BeNull();
        status.TotalErrorCount.Should().BeNull();
    }

    // Statistics cover every stored row, so a count that promises the date filter, or an exact
    // total, must never come from them.
    [Fact]
    public async Task ExactCounts_StayExactAndFiltered_WhereTheEstimateDiffers()
    {
        var issuer = Issuer();
        var owner = new InsiderOwner { OwnerCik = "0000000901", Name = "Owner" };
        var member = new CongressMember { Name = "Member", Position = CongressPosition.Senator };
        await using (var seed = fixture.CreateDbContext())
        {
            seed.AddRange(issuer, owner, member);
            seed.AddRange(
                InsiderTrade(issuer, owner, new DateOnly(2025, 2, 28)),
                InsiderTrade(issuer, owner, new DateOnly(2035, 2, 28)),
                new CongressionalTrade
                {
                    CongressMemberId = member.Id,
                    TransactionDate = new DateOnly(2025, 1, 10),
                    FilingDate = new DateOnly(2025, 2, 1),
                    AssetName = "Common Stock",
                    OwnerType = "self",
                }
            );
            await seed.SaveChangesAsync();
            await seed.Database.ExecuteSqlRawAsync(
                """
                ANALYZE "InsiderTransaction";
                UPDATE pg_class SET reltuples = 9000 WHERE oid = '"CongressionalTrade"'::regclass;
                """
            );
        }

        var status = await ReadStatus();
        await using var context = fixture.CreateDbContext();
        var exact = ExactCounts(context);

        status.InsiderTransactionCount.Should().Be(2);
        (await exact.GetInsiderTransactionCount()).Should().Be(1);
        status.CongressionalTradeCount.Should().Be(9000);
        (await exact.GetCongressionalTradeCount()).Should().Be(1);
    }

    [Fact]
    public async Task ReadInto_OneStatisticsReadFails_OnlyThatCountIsUnknown()
    {
        await using (var seed = fixture.CreateDbContext())
        {
            seed.Add(Issuer());
            seed.Add(
                new Error
                {
                    Source = ErrorSource.Other,
                    Context = "Context",
                    Message = "Message",
                }
            );
            await seed.SaveChangesAsync();
            await seed.Database.ExecuteSqlRawAsync(
                """
                ANALYZE "Errors";
                UPDATE pg_class SET reltuples = 9000
                WHERE oid IN ('"InstitutionalHolding"'::regclass, '"CboeVixDaily"'::regclass);
                """
            );
        }

        var status = await ReadStatus(new FailingRead("InstitutionalHolding"));

        status.InstitutionalHoldingCount.Should().BeNull();
        status.CboeVixDailyCount.Should().Be(9000);
        status.TotalErrorCount.Should().Be(1);
        status.UnseenErrorCount.Should().Be(1);
    }

    [Fact]
    public async Task ReadInto_DatabaseHangs_GivesUpOnTheWholePageNotPerTile()
    {
        var elapsed = Stopwatch.StartNew();

        var status = await ReadStatus(new HangingReads());

        // Thirteen reads at two seconds each would take 26 seconds.
        elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(15));
        status.StockCount.Should().BeNull();
        status.CboeVixDailyCount.Should().BeNull();
        status.UnseenErrorCount.Should().BeNull();
    }

    // None of the counted tables is partitioned today. A partitioned parent holds no rows itself and
    // autovacuum never analyzes it, so an install that partitions one would read as unknown.
    [Fact]
    public async Task ReadInto_PartitionedTable_SumsItsLeafPartitions()
    {
        await using var context = fixture.CreateDbContext();
        await using var transaction = await context.Database.BeginTransactionAsync();
        await context.Database.ExecuteSqlRawAsync(
            """
            ALTER TABLE "FredObservation" RENAME TO "FredObservationBefore";
            CREATE TABLE "FredObservation" ("Day" int) PARTITION BY RANGE ("Day");
            CREATE TABLE fred_low PARTITION OF "FredObservation" FOR VALUES FROM (0) TO (100);
            CREATE TABLE fred_high PARTITION OF "FredObservation"
                FOR VALUES FROM (100) TO (1000) PARTITION BY RANGE ("Day");
            CREATE TABLE fred_high_leaf PARTITION OF fred_high FOR VALUES FROM (100) TO (1000);
            CREATE TABLE fred_empty PARTITION OF "FredObservation" FOR VALUES FROM (1000) TO (2000);
            INSERT INTO "FredObservation" SELECT generate_series(0, 299);
            ANALYZE fred_low;
            ANALYZE fred_high_leaf;
            """
        );
        var status = new SystemStatusViewModel();

        await Service(context).ReadInto(status, CancellationToken.None);

        status.FredObservationCount.Should().Be(300);
    }

    private async Task<SystemStatusViewModel> ReadStatus(IInterceptor interceptor = null)
    {
        await using var context = fixture.CreateDbContext(options =>
        {
            if (interceptor != null)
                options.AddInterceptors(interceptor);
        });
        var status = new SystemStatusViewModel();
        await Service(context).ReadInto(status, CancellationToken.None);
        return status;
    }

    private static StatusCountService Service(EquiblesFinancialDbContext context) =>
        new(
            context,
            ExactCounts(context),
            new ErrorRepository(context),
            NullLogger<StatusCountService>.Instance
        );

    private static DataCountService ExactCounts(EquiblesFinancialDbContext context) =>
        new(
            new EquityIssuerRepository(context),
            new DocumentRepository(context),
            new InsiderTransactionRepository(context),
            new CongressionalTradeRepository(context),
            new InstitutionalHoldingRepository(context),
            new FailToDeliverRepository(context),
            new FredObservationRepository(context),
            new EquityDailyStockPriceRepository(context),
            new CftcPositionReportRepository(context),
            new CboePutCallRatioRepository(context),
            new CboeVixDailyRepository(context)
        );

    private static EquityIssuer Issuer() =>
        Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "LAND",
            Name: "Land Corp.",
            Cik: "0000000801"
        );

    private static InsiderTransaction InsiderTrade(
        EquityIssuer issuer,
        InsiderOwner owner,
        DateOnly transactionDate
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            InsiderOwnerId = owner.Id,
            FilingDate = new DateOnly(2025, 3, 1),
            TransactionDate = transactionDate,
            TransactionCode = TransactionCode.Sale,
            SecurityTitle = "Common Stock",
            AccessionNumber = $"0000000901-25-{transactionDate.Year}",
        };

    private sealed class CommandRecorder : DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Texts.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FailingRead(string table) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            var fails = command
                .Parameters.Cast<DbParameter>()
                .Any(parameter => parameter.Value is string name && name.Contains(table));
            if (fails)
                throw new TimeoutException("Timeout during reading attempt");
            return ValueTask.FromResult(result);
        }
    }

    private sealed class HangingReads : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return result;
        }
    }
}

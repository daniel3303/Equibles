using System.Data.Common;
using System.IO.Compression;
using System.Net;
using System.Text;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Finra.HostedService.Services;
using Equibles.Finra.Repositories;
using Equibles.Integrations.Finra.Contracts;
using Equibles.Integrations.Finra.Models;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Equibles.Worker;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.Finra;

/// <summary>The imports a fund start guards, over made-up files, each scope with its own connection.</summary>
internal static class FundImports
{
    /// <summary>One line of a fails-to-deliver file.</summary>
    public sealed record FailLine(
        DateOnly Date,
        string Cusip,
        string Symbol = FundSymbolSeed.Ticker,
        int Quantity = 5
    );

    public static WorkerOptions Worker(bool acts, DateOnly from, params string[] tickers) =>
        new()
        {
            ReconcileReusedFundSymbols = acts,
            MinSyncDate = from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            TickersToSync = [.. tickers],
        };

    public static ErrorReporter Errors() =>
        new(Substitute.For<IServiceScopeFactory>(), Substitute.For<ILogger<ErrorReporter>>());

    public static IServiceScopeFactory Scopes(
        ParadeDbFixture fixture,
        WorkerOptions options,
        params IInterceptor[] interceptors
    )
    {
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes
            .CreateScope()
            .Returns(_ =>
            {
                var db = fixture.CreateDbContext(builder => builder.AddInterceptors(interceptors));
                var issuers = new EquityIssuerRepository(db);
                object[] services =
                [
                    issuers,
                    new EquityListingRepository(db),
                    new DailyShortVolumeRepository(db),
                    new ShortInterestRepository(db),
                    new ShortInterestSettlementRepository(db),
                    new OffExchangeVolumeRepository(db),
                    new FinraImportPartitionRepository(db),
                    new FinraListingCoverageRepository(db),
                    new FailToDeliverRepository(db),
                    new FailToDeliverCusipSpanRepository(db),
                    new BackfillStateRepository(db),
                    new EquityIdentityManager(issuers, Substitute.For<IBus>()),
                    OverTheCounterLineSeed.Rule(db),
                    new TickerMapService(scopes, workerOptions: Options.Create(options)),
                ];
                var provider = Substitute.For<IServiceProvider>();
                foreach (var service in services)
                    provider.GetService(service.GetType()).Returns(service);
                provider.GetService(typeof(EquiblesFinancialDbContext)).Returns(db);
                var scope = Substitute.For<IServiceScope>();
                scope.ServiceProvider.Returns(provider);
                scope.When(s => s.Dispose()).Do(_ => db.Dispose());
                return scope;
            });
        return scopes;
    }

    public static string FailsFile(DateOnly date) =>
        $"cnsfails{date:yyyyMM}{(date.Day < 16 ? 'a' : 'b')}.zip";

    // Every line is served by the file of its own half-month; a file without one is not found.
    public static FtdImportService Fails(
        ParadeDbFixture fixture,
        WorkerOptions options,
        IReadOnlyCollection<FailLine> lines,
        Func<string, Task> onDownload = null,
        params IInterceptor[] interceptors
    )
    {
        var client = Substitute.For<ISecEdgarClient>();
        client
            .DownloadStream(Arg.Any<string>())
            .Returns(async call =>
            {
                var file = call.Arg<string>().Split('/')[^1];
                if (onDownload != null)
                    await onDownload(file);
                var rows = lines
                    .Where(line => file == FailsFile(line.Date))
                    .Select(line =>
                        $"{line.Date:yyyyMMdd}|{line.Cusip}|{line.Symbol}|{line.Quantity}|SAMPLE LINE|10.00"
                    )
                    .ToList();
                return rows.Count > 0
                    ? Zip(rows)
                    : throw new HttpRequestException("Not Found", null, HttpStatusCode.NotFound);
            });
        return new FtdImportService(
            Scopes(fixture, options, interceptors),
            client,
            Substitute.For<ILogger<FtdImportService>>(),
            Errors(),
            Options.Create(options)
        );
    }

    private static Stream Zip(IEnumerable<string> rows)
    {
        var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var stream = archive.CreateEntry("cnsfails.txt").Open();
            stream.Write(
                Encoding.UTF8.GetBytes(
                    "SETTLEMENT DATE|CUSIP|SYMBOL|QUANTITY (FAILS)|DESCRIPTION|PRICE\n"
                        + string.Join('\n', rows)
                        + "\n"
                )
            );
        }
        buffer.Position = 0;
        return buffer;
    }

    /// <summary>
    /// A source that publishes the settlements given, each with its symbols, and answers every request
    /// as the real one does: only the range, the date and the symbols asked for.
    /// </summary>
    public static IFinraClient ShortInterestSource(
        IReadOnlyDictionary<DateOnly, string[]> settlements,
        HashSet<DateOnly> failOnceOn = null
    )
    {
        var client = Substitute.For<IFinraClient>();
        client.GetShortInterestSettlementDates().Returns(_ => settlements.Keys.Order().ToList());
        client
            .GetShortInterestSettlementDatesAfter(Arg.Any<DateOnly>())
            .Returns(call =>
                settlements.Keys.Where(date => date > call.Arg<DateOnly>()).Order().ToList()
            );
        client
            .GetShortInterestSettlementDatesBetween(Arg.Any<DateOnly>(), Arg.Any<DateOnly>())
            .Returns(call =>
                settlements
                    .Keys.Where(date =>
                        date >= call.ArgAt<DateOnly>(0) && date <= call.ArgAt<DateOnly>(1)
                    )
                    .Order()
                    .ToList()
            );
        List<ShortInterestRecord> Records(DateOnly date, List<string> symbols) =>
            failOnceOn?.Remove(date) == true
                ? throw new HttpRequestException("Unavailable")
                : settlements
                    .GetValueOrDefault(date, [])
                    .Where(symbol => symbols == null || symbols.Contains(symbol))
                    .Select(symbol => new ShortInterestRecord
                    {
                        Symbol = symbol,
                        CurrentShortPosition = 5,
                    })
                    .ToList();
        client
            .GetShortInterest(Arg.Any<DateOnly>())
            .Returns(call => Records(call.Arg<DateOnly>(), null));
        client
            .GetShortInterest(Arg.Any<DateOnly>(), Arg.Any<List<string>>())
            .Returns(call => Records(call.ArgAt<DateOnly>(0), call.ArgAt<List<string>>(1)));
        return client;
    }

    public static async Task ImportShortInterest(
        ParadeDbFixture fixture,
        WorkerOptions options,
        IFinraClient client
    )
    {
        var scopes = Scopes(fixture, options);
        await new ShortInterestImportService(
            scopes,
            Substitute.For<ILogger<ShortInterestImportService>>(),
            client,
            new TickerMapService(scopes, workerOptions: Options.Create(options)),
            Errors(),
            Options.Create(options),
            new OverTheCounterUnlistedLines()
        ).Import(CancellationToken.None);
    }

    /// <summary>
    /// Waits until the task ends or some connection waits for an advisory lock, and says whether the
    /// task still runs.
    /// </summary>
    public static async Task<bool> IsHeldBack(ParadeDbFixture fixture, Task task)
    {
        await using var db = fixture.CreateDbContext();
        for (var attempt = 0; attempt < 400 && !task.IsCompleted; attempt++)
        {
            var waiting = await db
                .Database.SqlQuery<int>(
                    $"SELECT count(*)::int AS \"Value\" FROM pg_locks WHERE locktype = 'advisory' AND NOT granted"
                )
                .SingleAsync();
            if (waiting > 0)
                break;
            await Task.Delay(25);
        }
        return !task.IsCompleted;
    }

    /// <summary>Runs an action once, right before the first command that matches.</summary>
    public sealed class BeforeCommand(Func<string, bool> matches, Func<Task> action)
        : DbCommandInterceptor
    {
        private int _ran;

        public bool Ran => _ran > 0;

        private async Task Run(DbCommand command)
        {
            if (matches(command.CommandText) && Interlocked.Exchange(ref _ran, 1) == 0)
                await action();
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            await Run(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            await Run(command);
            return result;
        }
    }
}
